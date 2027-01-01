using FlowLedger.Application.Features.Integrations.Hosts;
using FlowLedger.Application.Features.Integrations.Plugins;
using FluentAssertions;

namespace FlowLedger.Application.Tests.Integrations;

/// <summary>
/// An operator decision and the connection marking that follows it run as one step under the host's lock, the same lock a connection takes to
/// re-read the decision and save itself after a ping, so the two can never interleave.
/// </summary>
public sealed class PluginHostDecisionsTests
{
    private const string Host = "https://billing.example.com";

    private static readonly PluginDescriptor Ninja = new(
        "invoice-ninja", "Invoice Ninja", PluginAuthKind.ApiToken, PluginCapabilities.None, "InvoiceNinja-", "invoice-ninja", ["https://invoicing.co"], true);

    private sealed class Journal
    {
        public List<string> Events { get; } = [];
    }

    private sealed class RecordingLock(Journal journal) : IPluginHostLock
    {
        public Task<IAsyncDisposable> AcquireAsync(string pluginId, string normalizedHost, CancellationToken ct)
        {
            journal.Events.Add($"lock {PluginHostDecisions.LockName(pluginId, normalizedHost)}");
            return Task.FromResult<IAsyncDisposable>(new Handle(journal));
        }

        private sealed class Handle(Journal journal) : IAsyncDisposable
        {
            public ValueTask DisposeAsync()
            {
                journal.Events.Add("unlock");
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class Store(Journal journal) : IIntegrationHostStore
    {
        public Task DecideAsync(string pluginId, string host, HostStatus status, string? reason, CancellationToken ct)
        {
            journal.Events.Add($"decide {status}");
            return Task.CompletedTask;
        }

        public Task<HostDecision?> FindAsync(string pluginId, string host, CancellationToken ct) => throw new NotSupportedException();
        public Task<HostDecision> RequestAsync(string pluginId, string host, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<HostDecision>> MineAsync(string pluginId, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<HostDecision>> PendingAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task RecordProbeAsync(string pluginId, string host, HostProbeResult probe, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> ApproveIfPendingAsync(string pluginId, string host, string? reason, CancellationToken ct) => throw new NotSupportedException();
        public Task<DateTimeOffset?> TryClaimProbeAsync(string pluginId, string host, TimeSpan cooldown, TimeSpan lease, CancellationToken ct) => throw new NotSupportedException();
        public Task ReleaseProbeAsync(string pluginId, string host, DateTimeOffset claim, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class Revocation(Journal journal) : IPluginHostRevocation
    {
        public Task<int> MarkRevokedAsync(PluginDescriptor plugin, string normalizedHost, CancellationToken ct)
        {
            journal.Events.Add($"mark {normalizedHost}");
            return Task.FromResult(3);
        }
    }

    [Theory]
    [InlineData(nameof(HostStatus.Revoked))]
    [InlineData(nameof(HostStatus.Rejected))]
    public async Task Revoking_decides_and_marks_inside_the_hosts_lock(string decision)
    {
        var status = Enum.Parse<HostStatus>(decision);
        var journal = new Journal();

        var marked = await PluginHostDecisions.DecideAsync(new Store(journal), new Revocation(journal), new RecordingLock(journal), Ninja, Host, status, "no", default);

        marked.Should().Be(3);
        journal.Events.Should().Equal($"lock flowledger:plugin-host:invoice-ninja|{Host}", $"decide {status}", $"mark {Host}", "unlock");
    }

    [Fact]
    public async Task Approving_marks_nothing_but_still_holds_the_lock()
    {
        var journal = new Journal();

        var marked = await PluginHostDecisions.DecideAsync(new Store(journal), new Revocation(journal), new RecordingLock(journal), Ninja, Host, HostStatus.Approved, null, default);

        marked.Should().Be(0);
        journal.Events.Should().Equal($"lock flowledger:plugin-host:invoice-ninja|{Host}", "decide Approved", "unlock");
    }
}
