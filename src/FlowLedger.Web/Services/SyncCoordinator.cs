using FlowLedger.Web.ApiClient;
using FlowLedger.Web.Shared;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using MudBlazor;

namespace FlowLedger.Web.Services;

/// <summary>
/// The app bar's sync and bank-connect behaviour, kept out of the layout so it can be tested on its own.
/// While the app is on screen it syncs on load if the last sync is more than an hour old, then re-checks every few minutes.
/// Hidden tabs never sync (the Worker covers that daily). The server still enforces single-flight, its minimum interval and the
/// provider call budget; any failure or throttle backs the browser off so it never hammers a limited API.
/// </summary>
public sealed partial class SyncCoordinator(
    FlowLedgerApiClient api,
    ISnackbar snackbar,
    IJSRuntime js,
    IDialogService dialogs,
    NavigationManager nav,
    ILogger<SyncCoordinator> logger,
    IConfiguration? configuration = null) : IDisposable
{
    private static readonly TimeSpan AutoSyncInterval = TimeSpan.FromHours(1);
    private static readonly TimeSpan AutoSyncTick = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan AutoSyncBackoff = TimeSpan.FromHours(2);

    private readonly CancellationTokenSource _cts = new();
    private DateTimeOffset _backoffUntil = DateTimeOffset.MinValue;
    private bool _started;

    /// <summary>True while a sync or connect is running (the buttons disable themselves).</summary>
    public bool Syncing { get; private set; }

    /// <summary>When the server last completed a sync for this household (null = never or not yet known); shown in the app bar.</summary>
    public DateTimeOffset? LastSyncedAt { get; private set; }

    public bool NeedsBankSetup { get; private set; }

    private void ApplyStatus(SyncStatusDto status)
    {
        LastSyncedAt = status.LastSyncedAt ?? LastSyncedAt;
        NeedsBankSetup = status.NeedsBankSetup;
        Changed?.Invoke();
    }

    /// <summary>Reads the last-sync time from the server; a failure leaves the previous value in place.</summary>
    public async Task RefreshLastSyncedAsync()
    {
        try
        {
            var status = await api.GetSyncStatusAsync();
            if (status is not null)
            {
                ApplyStatus(status);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogLastSyncedRefreshFailed(ex);
        }
    }

    /// <summary>Text for the polite live region: what just happened ("Syncing", "Sync complete: 3 new transactions").</summary>
    public string Announcement { get; private set; } = "";

    /// <summary>Raised whenever <see cref="Syncing"/> or <see cref="Announcement"/> changes.</summary>
    public event Action? Changed;

    /// <summary>Begins the auto-sync loop once per circuit; later calls do nothing.</summary>
    public void StartAutoSync()
    {
        if (_started)
        {
            return;
        }

        _started = true;
        _ = RunLoopAsync(_cts.Token);
    }

    public void Dispose()
    {
        _cts.Cancel();
        _cts.Dispose();
    }

    public Task SyncNowAsync() => RunSyncAsync(auto: false);
    internal Task<bool> SyncBridgeAsync()
    {
        // The selection has been saved, so even a failed first fetch can be retried.
        NeedsBankSetup = false;
        return RunSyncAsync(auto: false);
    }

    internal async Task OpenSimpleFinAsync()
    {
        var dialog = await dialogs.ShowAsync<Components.Dialogs.SimpleFinDialog>("Connect SimpleFIN Bridge",
            new DialogOptions { FullWidth = true, MaxWidth = MaxWidth.Small, BackdropClick = false });
        if (await dialog.Result is { Canceled: false, Data: true })
        {
            nav.NavigateTo("accounts", forceLoad: true);
        }
    }

    public async Task ConnectAndSyncAsync()
    {
        Set(syncing: true, "Syncing");
        try
        {
            await api.ConnectAsync();
            var result = await api.SyncAsync();
            LastSyncedAt = DateTimeOffset.UtcNow;
            var msg = result is not null
                ? $"Sync complete — {result.AccountsUpserted} accounts, {result.TransactionsAdded} transactions added, {result.TransactionsSkipped} skipped, {result.RecurringFlowsAdded} recurring flows added"
                : "Sync complete";
            Announcement = msg;
            snackbar.Add(msg, Severity.Success);
        }
        catch (Exception ex)
        {
            LogConnectAndSyncFailed(ex);
            Announcement = "Sync failed";
            snackbar.AddFailure(ex, "Sync failed");
        }
        finally
        {
            Set(syncing: false, Announcement);
        }
    }

    /// <summary>
    /// "Connect bank": asks the server which connectors this user may link with. One option starts straight away; several let the user
    /// pick; and when the chosen one cannot be started (for example the Quiltt Connector is blocked or misconfigured) the user is
    /// offered the others instead of being left with a generic error. Without usable options it falls back to the single-provider flow.
    /// </summary>
    public async Task ConnectBankAsync()
    {
        IReadOnlyList<LinkOptionDto>? options = null;
        try
        {
            options = await api.GetLinkOptionsAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogLinkOptionsFailed(ex);
        }

        if (options is { Count: > 0 })
        {
            await ConnectWithChoiceAsync(options);
            return;
        }

        await ConnectSingleProviderAsync();
    }

    private async Task ConnectWithChoiceAsync(IReadOnlyList<LinkOptionDto> options)
    {
        var remaining = options.ToList();
        while (remaining.Count > 0)
        {
            var choice = remaining.Count == 1 ? remaining[0] : await ChooseProviderAsync(remaining);
            if (choice is null)
            {
                return; // the user closed the chooser
            }

            var failure = await TryStartLinkAsync(choice);
            if (failure is null)
            {
                return;
            }

            LogConnectBankFailed(failure);
            remaining.Remove(choice);
            if (remaining.Count == 0)
            {
                ReportConnectFailure(failure);
                return;
            }

            snackbar.Add($"{choice.Name} could not be started. Choose another way to connect.", Severity.Warning);
        }
    }

    private async Task<LinkOptionDto?> ChooseProviderAsync(IReadOnlyList<LinkOptionDto> options)
    {
        var dialog = await dialogs.ShowAsync<Components.Dialogs.ConnectProviderDialog>(
            "Connect a bank", new DialogParameters { ["Options"] = options });
        var result = await dialog.Result;
        return result is { Canceled: false, Data: string id } ? options.FirstOrDefault(o => o.Id == id) : null;
    }

    /// <summary>Starts one connector's linking flow. Null when it started (or the user cancelled); the exception when it could not.</summary>
    private async Task<Exception?> TryStartLinkAsync(LinkOptionDto option)
    {
        try
        {
            switch (option.Flow)
            {
                case "personal-bridge":
                    await OpenSimpleFinAsync();

                    return null;
                case "embedded":
                    return await TryStartQuilttAsync();
                case "bridge" when !string.IsNullOrWhiteSpace(option.Url):
                    await js.InvokeVoidAsync("open", option.Url, "_blank");
                    snackbar.Add($"{option.Name}: link or re-authenticate institutions on the Bridge page, then press Sync now.", Severity.Info);
                    return null;
                default:
                    return await TryStartWidgetAsync();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ex;
        }
    }

    private async Task ConnectSingleProviderAsync()
    {
        // In-app flow first: when Quiltt is enabled the user links a bank in the Connector without leaving FlowLedger.
        var quiltt = await api.GetQuilttConfigAsync();
        if (quiltt.Enabled)
        {
            await ConnectViaQuilttAsync();
            return;
        }

        var info = await api.GetProviderInfoAsync();
        if (info is { UsesWidget: false, ManageUrl: { Length: > 0 } manage })
        {
            // SimpleFIN Bridge: institutions are linked on the Bridge site; the access URL is already configured here.
            await js.InvokeVoidAsync("open", manage, "_blank");
            snackbar.Add($"{info.Provider}: link or re-authenticate institutions on the Bridge page, then press Sync now.", Severity.Info);
            return;
        }

        var failure = await TryStartWidgetAsync();
        if (failure is not null)
        {
            LogConnectBankFailed(failure);
            ReportConnectFailure(failure);
        }
    }

    private async Task<Exception?> TryStartWidgetAsync()
    {
        var ok = await dialogs.ShowMessageBoxAsync(
            "Connect a bank",
            "This opens your provider's secure connection widget. Creating the connection is a billable provider call, and it is only made once. Continue?",
            yesText: "Continue", cancelText: "Cancel");
        if (ok != true)
        {
            return null;
        }

        try
        {
            var url = await api.BeginBankConnectionAsync();
            if (string.IsNullOrWhiteSpace(url))
            {
                snackbar.Add("The provider did not return a connection link.", Severity.Warning);
                return null;
            }

            await js.InvokeVoidAsync("open", url, "_blank");
            snackbar.Add("Finish linking in the new tab, then press Sync now.", Severity.Info);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ex;
        }
    }

    private async Task ConnectViaQuilttAsync()
    {
        var failure = await TryStartQuilttAsync();
        if (failure is not null)
        {
            LogQuilttConnectFailed(failure);
            ReportConnectFailure(failure);
        }
    }

    private async Task<Exception?> TryStartQuilttAsync()
    {
        try
        {
            var session = await api.StartQuilttSessionAsync();
            if (session is null)
            {
                snackbar.Add("Could not start the bank connection.", Severity.Warning);
                return null;
            }

            var result = await js.InvokeAsync<QuilttConnectResult>(
                "flowledgerQuiltt.open", session.ScriptUrl, session.ConnectorId, session.Token);
            if (result.Status == "success")
            {
                snackbar.Add("Bank linked. Syncing your accounts…", Severity.Success);
                NeedsBankSetup = false;
                await SyncNowAsync();
            }
            else if (result.Status == "error")
            {
                snackbar.Add("The bank connection did not complete. Please try again.", Severity.Warning);
            }

            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ex;
        }
    }

    /// <summary>A 402 means the account needs an active subscription to link a bank: say so and point at the Subscription page instead of a generic failure.</summary>
    private void ReportConnectFailure(Exception ex)
    {
        if (BillingUi.IsSubscriptionRequired(ex))
        {
            if (BillingUi.IsEnabled(configuration))
            {
                snackbar.AddSubscriptionRequired(() => nav.NavigateTo(BillingUi.SubscriptionPath));
            }
            else
            {
                snackbar.Add("Could not connect to the bank provider.", Severity.Warning);
            }

            return;
        }

        snackbar.AddFailure(ex, "Connect failed");
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        try
        {
            await AutoSyncIfDueAsync();
            using var timer = new PeriodicTimer(AutoSyncTick);
            while (await timer.WaitForNextTickAsync(ct))
            {
                await AutoSyncIfDueAsync();
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            LogAutoSyncLoopStopped(ex);
        }
    }

    private async Task AutoSyncIfDueAsync()
    {
        if (Syncing || DateTimeOffset.UtcNow < _backoffUntil)
        {
            return;
        }

        try
        {
            if (!await js.InvokeAsync<bool>("FlowLedgerPage.isVisible"))
            {
                return; // not on display: leave it to the daily Worker sync
            }

            // Source of truth is the server (survives reloads and covers syncs from other processes).
            var status = await api.GetSyncStatusAsync();
            if (status is null)
            {
                return;
            }

            ApplyStatus(status);
            if (NeedsBankSetup || status.Paused)
            {
                return; // ADR 0024 B3: connectivity subscription inactive; the server would only skip it
            }

            var wait = (status.LastSyncedAt is { } last ? last + AutoSyncInterval : DateTimeOffset.MinValue) - DateTimeOffset.UtcNow;
            if (wait > TimeSpan.Zero || status.Provider == "Simulated")
            {
                return;
            }

            await RunSyncAsync(auto: true);
        }
        catch (Exception ex)
        {
            _backoffUntil = DateTimeOffset.UtcNow + AutoSyncBackoff;
            LogAutoSyncCheckFailed(ex, AutoSyncBackoff);
        }
    }

    private async Task<bool> RunSyncAsync(bool auto)
    {
        Set(syncing: true, "Syncing");
        try
        {
            var result = await api.SyncAsync();
            if (result is { Paused: true })
            {
                // Skipped, not failed: nothing was called. Say why, never as an error, and do not claim a fresh sync.
                Announcement = result.PausedReason ?? "Sync paused";
                if (!auto)
                {
                    snackbar.Add($"Sync {Announcement}", Severity.Info);
                }

                return false;
            }

            LastSyncedAt = DateTimeOffset.UtcNow;
            if (auto)
            {
                if (result is { TransactionsAdded: > 0 })
                {
                    snackbar.Add($"Auto-sync: {result.TransactionsAdded} new transactions", Severity.Info);
                    Announcement = $"Sync finished: {result.TransactionsAdded} new transactions";
                }
                else
                {
                    Announcement = "Sync finished";
                }

                return result is not null;
            }

            Announcement = result is not null ? $"Sync complete: {result.TransactionsAdded} new transactions" : "Sync complete";
            snackbar.Add(result is not null ? $"Sync complete — {result.TransactionsAdded} new transactions" : "Sync complete", Severity.Success);
            return result is not null;
        }
        catch (Exception ex)
        {
            LogSyncFailed(ex);
            if (auto)
            {
                // Throttled / budget / needs-reauth / provider outage: stay quiet and back off.
                _backoffUntil = DateTimeOffset.UtcNow + AutoSyncBackoff;
                Announcement = "";
            }
            else
            {
                Announcement = "Sync failed";
                snackbar.AddFailure(ex, "Sync failed");
            }

            return false;
        }
        finally
        {
            Set(syncing: false, Announcement);
        }
    }

    private void Set(bool syncing, string announcement)
    {
        Syncing = syncing;
        Announcement = announcement;
        Changed?.Invoke();
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Could not read the last sync time")]
    private partial void LogLastSyncedRefreshFailed(Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Connect & Sync failed")]
    private partial void LogConnectAndSyncFailed(Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not read the available bank connectors; using the single-provider flow")]
    private partial void LogLinkOptionsFailed(Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Connect bank failed")]
    private partial void LogConnectBankFailed(Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Quiltt connect failed")]
    private partial void LogQuilttConnectFailed(Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Auto-sync loop stopped")]
    private partial void LogAutoSyncLoopStopped(Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Auto-sync check failed; backing off for {Backoff}")]
    private partial void LogAutoSyncCheckFailed(Exception exception, TimeSpan backoff);

    [LoggerMessage(Level = LogLevel.Error, Message = "Sync failed")]
    private partial void LogSyncFailed(Exception exception);
}
