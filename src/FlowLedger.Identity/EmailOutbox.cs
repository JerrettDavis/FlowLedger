using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace FlowLedger.Identity;

internal enum OutboxStatus
{
    Pending = 0,
    Sent = 1,

    /// <summary>Out of attempts, expired, or unreadable. Kept (without its body) for the retention period so an operator can see it happened.</summary>
    Dead = 2,
}

/// <summary>
/// One account email waiting to be sent, in the identity store (so every instance shares it and a restart loses nothing). The recipient, subject and
/// body hold a live credential (the link), so they are stored ONLY as an encrypted <see cref="Payload"/> and the payload is wiped the moment the row is
/// finished. Nothing in this row is ever logged.
/// </summary>
internal sealed class EmailOutboxMessage
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid UserId { get; set; }

    /// <summary>"confirmation" or "password reset": non-sensitive, safe to log.</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>Data-protected JSON of the mail. Empty once the row is Sent or Dead.</summary>
    public string Payload { get; set; } = string.Empty;

    public OutboxStatus Status { get; set; }

    public int Attempts { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset NextAttemptAt { get; set; }

    /// <summary>While in the future, another instance is working on this row (a crashed worker's claim simply lapses).</summary>
    public DateTimeOffset? ClaimedUntil { get; set; }

    public DateTimeOffset? CompletedAt { get; set; }

    /// <summary>Exception TYPE name of the last failure (never its message, which can carry an address).</summary>
    public string? LastError { get; set; }

    /// <summary>Concurrency token: changes on every claim, so two instances cannot both take the same row.</summary>
    public Guid Version { get; set; } = Guid.NewGuid();
}

/// <summary>Protects the mail payload with the shared data-protection key ring (all instances must share the key path, see the self-hosting docs).</summary>
internal sealed class OutboxPayloadProtector(IDataProtectionProvider provider)
{
    private readonly IDataProtector _protector = provider.CreateProtector("FlowLedger.Identity.EmailOutbox.v1");

    private sealed record Stored(string To, string Subject, string Text, string Html);

    public string Protect(OutgoingMail mail) =>
        _protector.Protect(JsonSerializer.Serialize(new Stored(mail.To, mail.Subject, mail.TextBody, mail.HtmlBody)));

    /// <summary>The mail, or null when this instance cannot read the payload (a key ring it does not have, or corruption).</summary>
    public OutgoingMail? Unprotect(Guid userId, string kind, string payload)
    {
        try
        {
            var s = JsonSerializer.Deserialize<Stored>(_protector.Unprotect(payload));
            return s is null ? null : new OutgoingMail(userId, kind, s.To, s.Subject, s.Text, s.Html);
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException)
        {
            return null;
        }
    }
}

/// <summary>
/// Writes the email to the outbox table and returns. Like the in-memory sender it never throws and never says whether the address exists: a failed
/// write is logged (kind and user id only) and the caller answers exactly as before.
/// </summary>
internal sealed partial class DbAccountEmailSender(
    IServiceScopeFactory scopes, OutboxPayloadProtector protector, TimeProvider clock, ILogger<DbAccountEmailSender> logger) : IAccountEmailSender
{
    public Task SendConfirmationAsync(Guid userId, string toEmail, Uri confirmationLink, CancellationToken ct = default) =>
        EnqueueAsync(AccountEmailTemplates.Confirmation(userId, toEmail, confirmationLink), ct);

    public Task SendPasswordResetAsync(Guid userId, string toEmail, Uri resetLink, CancellationToken ct = default) =>
        EnqueueAsync(AccountEmailTemplates.PasswordReset(userId, toEmail, resetLink), ct);

    private async Task EnqueueAsync(OutgoingMail mail, CancellationToken ct)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<IdentityStoreDbContext>();
            var now = clock.GetUtcNow();
            db.EmailOutbox.Add(new EmailOutboxMessage
            {
                UserId = mail.UserId,
                Kind = mail.Kind,
                Payload = protector.Protect(mail),
                CreatedAt = now,
                NextAttemptAt = now,
            });
            await db.SaveChangesAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // Never reveal (to the visitor) whether an address has an account: a storage failure is logged, not surfaced.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogEnqueueFailed(logger, mail.Kind, mail.UserId, ex.GetType().Name);
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Could not store a {Kind} email for user {UserId} in the outbox ({ErrorType}); it was not sent.")]
    private static partial void LogEnqueueFailed(ILogger logger, string kind, Guid userId, string errorType);
}

/// <summary>
/// Sends what is in the outbox, on every instance at once. A row is claimed with an optimistic token (so no email goes out twice from two instances),
/// tried, and then either finished or rescheduled with a doubling delay; after <see cref="SmtpOptions.MaxAttempts"/> (or 24 hours) it is dead.
/// A worker that dies mid-send leaves a claim that lapses, so the email is retried rather than lost. Logs carry kind, user id and exception type only.
/// </summary>
internal sealed partial class EmailOutboxDispatcher(
    IServiceScopeFactory scopes,
    OutboxPayloadProtector protector,
    IAccountMailTransport transport,
    IOptions<SmtpOptions> options,
    TimeProvider clock,
    ILogger<EmailOutboxDispatcher> logger) : BackgroundService
{
    internal const int BatchSize = 10;
    internal static readonly TimeSpan MaxAge = TimeSpan.FromHours(24);
    private static readonly TimeSpan UnreadableRetry = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var poll = TimeSpan.FromSeconds(Math.Max(1, options.Value.OutboxPollSeconds));
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (await ProcessBatchAsync(stoppingToken) == 0)
                {
                    await Task.Delay(poll, clock, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
#pragma warning disable CA1031 // A storage hiccup must not kill the worker: log the type, wait, try again.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                LogLoopFailed(logger, ex.GetType().Name);
                try
                {
                    await Task.Delay(poll, clock, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    /// <summary>Handles one batch of due rows and returns how many it claimed. Also purges finished rows past retention.</summary>
    internal async Task<int> ProcessBatchAsync(CancellationToken ct)
    {
        var o = options.Value;
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityStoreDbContext>();
        var now = clock.GetUtcNow();

        var due = await db.EmailOutbox
            .Where(m => m.Status == OutboxStatus.Pending && m.NextAttemptAt <= now && (m.ClaimedUntil == null || m.ClaimedUntil <= now))
            .OrderBy(m => m.NextAttemptAt)
            .Take(BatchSize)
            .ToListAsync(ct);

        var handled = 0;
        foreach (var row in due)
        {
            row.ClaimedUntil = now + TimeSpan.FromSeconds(o.TimeoutSeconds * 2 + 30);
            row.Version = Guid.NewGuid();
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateConcurrencyException)
            {
                db.Entry(row).State = EntityState.Detached; // another instance won this row
                continue;
            }

            handled++;
            await DeliverAsync(db, row, o, ct);
        }

        await PurgeAsync(db, now, o, ct);
        return handled;
    }

    private async Task DeliverAsync(IdentityStoreDbContext db, EmailOutboxMessage row, SmtpOptions o, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        if (now - row.CreatedAt > MaxAge)
        {
            Finish(row, OutboxStatus.Dead, now, "Expired");
            LogDead(logger, row.Kind, row.UserId, row.Attempts, "Expired");
        }
        else if (protector.Unprotect(row.UserId, row.Kind, row.Payload) is not { } mail)
        {
            // Not readable HERE (another instance's key ring, most likely): not an attempt. Leave it for an instance that can read it, until it expires.
            row.ClaimedUntil = null;
            row.NextAttemptAt = now + UnreadableRetry;
            row.LastError = "Unreadable";
            LogUnreadable(logger, row.Kind, row.UserId);
        }
        else
        {
            try
            {
                await transport.SendAsync(mail, ct);
                Finish(row, OutboxStatus.Sent, clock.GetUtcNow(), null);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw; // shutting down: the claim lapses and another pass retries
            }
#pragma warning disable CA1031 // Any transport failure (network, auth, protocol) is retried the same way; the type is logged.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                row.Attempts++;
                row.LastError = ex.GetType().Name;
                row.ClaimedUntil = null;
                if (row.Attempts >= o.MaxAttempts)
                {
                    Finish(row, OutboxStatus.Dead, clock.GetUtcNow(), ex.GetType().Name);
                    LogDead(logger, row.Kind, row.UserId, row.Attempts, ex.GetType().Name);
                }
                else
                {
                    row.NextAttemptAt = clock.GetUtcNow() + TimeSpan.FromTicks(o.RetryBaseDelay.Ticks << (row.Attempts - 1));
                    LogRetry(logger, row.Kind, row.UserId, row.Attempts, ex.GetType().Name);
                }
            }
        }

        row.Version = Guid.NewGuid();
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Our claim lapsed and another instance took the row: its outcome stands.
            db.Entry(row).State = EntityState.Detached;
        }
    }

    private static void Finish(EmailOutboxMessage row, OutboxStatus status, DateTimeOffset at, string? error)
    {
        row.Status = status;
        row.Payload = string.Empty; // the live link does not outlive the send
        row.ClaimedUntil = null;
        row.CompletedAt = at;
        if (error is not null)
        {
            row.LastError = error;
        }
    }

    private static async Task PurgeAsync(IdentityStoreDbContext db, DateTimeOffset now, SmtpOptions o, CancellationToken ct)
    {
        var cutoff = now - TimeSpan.FromDays(Math.Max(1, o.OutboxRetentionDays));
        var old = await db.EmailOutbox.Where(m => m.Status != OutboxStatus.Pending && m.CompletedAt != null && m.CompletedAt < cutoff).Take(100).ToListAsync(ct);
        if (old.Count > 0)
        {
            db.EmailOutbox.RemoveRange(old);
            await db.SaveChangesAsync(ct);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Sending a {Kind} email for user {UserId} failed (attempt {Attempt}, {ErrorType}); will retry.")]
    private static partial void LogRetry(ILogger logger, string kind, Guid userId, int attempt, string errorType);

    [LoggerMessage(Level = LogLevel.Error, Message = "Giving up on a {Kind} email for user {UserId} after {Attempt} attempts ({ErrorType}). Check Email:Smtp.")]
    private static partial void LogDead(ILogger logger, string kind, Guid userId, int attempt, string errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A {Kind} email for user {UserId} cannot be read by this instance (data-protection key ring differs); leaving it for another instance. Share DataProtection:KeyPath across instances.")]
    private static partial void LogUnreadable(ILogger logger, string kind, Guid userId);

    [LoggerMessage(Level = LogLevel.Error, Message = "The email outbox worker hit a storage error ({ErrorType}); retrying.")]
    private static partial void LogLoopFailed(ILogger logger, string errorType);
}
