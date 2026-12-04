using FlowLedger.Identity;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FlowLedger.Web.Tests.Auth;

/// <summary>#313: the durable, database-backed account email outbox. Flag-off (<c>Email:Smtp:DurableOutbox</c>); no test opens a socket or sleeps.</summary>
public sealed class EmailOutboxTests
{
    private const string Address = "owner@example.com";
    private const string Secret = "smtp-secret-p@ss";
    private static readonly Uri Link = new("https://app.example.com/auth/confirm-email?uid=8d7c1f0a-0000-4000-8000-000000000001&token=TOKEN-VALUE-123");

    private sealed class ListLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception) + (exception is null ? string.Empty : " " + exception));
    }

    /// <summary>Fails the first <paramref name="failures"/> sends with a message full of secrets (as real SMTP errors can be), then succeeds.</summary>
    private sealed class ScriptedTransport(int failures) : IAccountMailTransport
    {
        private int _calls;

        public List<OutgoingMail> Sent { get; } = [];

        public int Calls => _calls;

        public Task SendAsync(OutgoingMail mail, CancellationToken ct)
        {
            if (Interlocked.Increment(ref _calls) <= failures)
            {
                throw new InvalidOperationException($"535 auth failed for {mail.To} with {Secret} while sending {Link}");
            }

            lock (Sent)
            {
                Sent.Add(mail);
            }

            return Task.CompletedTask;
        }
    }

    private sealed class Rig
    {
        public required ServiceProvider Provider { get; init; }

        public required ManualClock Clock { get; init; }

        public required ScriptedTransport Transport { get; init; }

        public required SmtpOptions Options { get; init; }

        public ListLogger<EmailOutboxDispatcher> DispatchLog { get; } = new();

        public ListLogger<DbAccountEmailSender> SendLog { get; } = new();

        public IServiceScopeFactory Scopes => Provider.GetRequiredService<IServiceScopeFactory>();

        public OutboxPayloadProtector Protector => Provider.GetRequiredService<OutboxPayloadProtector>();

        public DbAccountEmailSender Sender => new(Scopes, Protector, Clock, SendLog);

        public EmailOutboxDispatcher NewDispatcher(OutboxPayloadProtector? protector = null) =>
            new(Scopes, protector ?? Protector, Transport, Microsoft.Extensions.Options.Options.Create(Options), Clock, DispatchLog);

        public async Task<List<EmailOutboxMessage>> RowsAsync()
        {
            await using var scope = Scopes.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<IdentityStoreDbContext>().EmailOutbox.AsNoTracking().ToListAsync();
        }
    }

    private static Rig NewRig(int transportFailures = 0, Action<SmtpOptions>? tune = null)
    {
        var options = new SmtpOptions { Host = "smtp.example.com", FromAddress = "no-reply@example.com", RetryBaseDelaySeconds = 5, MaxAttempts = 4, DurableOutbox = true };
        tune?.Invoke(options);
        var db = Guid.NewGuid().ToString("N");
        var services = new ServiceCollection();
        services.AddDataProtection().UseEphemeralDataProtectionProvider();
        services.AddDbContext<IdentityStoreDbContext>(o => o.UseInMemoryDatabase(db));
        services.AddSingleton<OutboxPayloadProtector>();
        return new Rig
        {
            Provider = services.BuildServiceProvider(),
            Clock = new ManualClock(new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero)),
            Transport = new ScriptedTransport(transportFailures),
            Options = options,
        };
    }

    [Fact]
    public async Task Enqueue_stores_one_pending_row_whose_payload_is_encrypted()
    {
        var rig = NewRig();
        var userId = Guid.NewGuid();

        await rig.Sender.SendConfirmationAsync(userId, Address, Link);

        var row = (await rig.RowsAsync()).Should().ContainSingle().Subject;
        row.Status.Should().Be(OutboxStatus.Pending);
        row.UserId.Should().Be(userId);
        row.Kind.Should().Be("confirmation");
        row.Attempts.Should().Be(0);
        row.Payload.Should().NotBeEmpty().And.NotContain(Address).And.NotContain("TOKEN-VALUE-123").And.NotContain("confirm-email");
    }

    [Fact]
    public async Task A_batch_sends_the_mail_marks_it_sent_and_wipes_the_link_from_the_row()
    {
        var rig = NewRig();
        await rig.Sender.SendPasswordResetAsync(Guid.NewGuid(), Address, Link);

        (await rig.NewDispatcher().ProcessBatchAsync(default)).Should().Be(1);

        var sent = rig.Transport.Sent.Should().ContainSingle().Subject;
        sent.To.Should().Be(Address);
        sent.Kind.Should().Be("password reset");
        sent.TextBody.Should().Contain(Link.AbsoluteUri);
        var row = (await rig.RowsAsync()).Single();
        row.Status.Should().Be(OutboxStatus.Sent);
        row.Payload.Should().BeEmpty("the live link must not outlive the send");
        row.CompletedAt.Should().Be(rig.Clock.GetUtcNow());

        (await rig.NewDispatcher().ProcessBatchAsync(default)).Should().Be(0, "a sent row is never sent again");
        rig.Transport.Calls.Should().Be(1);
    }

    [Fact]
    public async Task A_failed_send_is_retried_with_a_doubling_delay_and_then_succeeds()
    {
        var rig = NewRig(transportFailures: 2);
        await rig.Sender.SendConfirmationAsync(Guid.NewGuid(), Address, Link);
        var dispatcher = rig.NewDispatcher();

        (await dispatcher.ProcessBatchAsync(default)).Should().Be(1);
        var first = (await rig.RowsAsync()).Single();
        first.Attempts.Should().Be(1);
        first.Status.Should().Be(OutboxStatus.Pending);
        first.NextAttemptAt.Should().Be(rig.Clock.GetUtcNow() + TimeSpan.FromSeconds(5));
        first.LastError.Should().Be(nameof(InvalidOperationException));

        (await dispatcher.ProcessBatchAsync(default)).Should().Be(0, "not due yet");
        rig.Clock.Advance(TimeSpan.FromSeconds(5));
        (await dispatcher.ProcessBatchAsync(default)).Should().Be(1);
        (await rig.RowsAsync()).Single().NextAttemptAt.Should().Be(rig.Clock.GetUtcNow() + TimeSpan.FromSeconds(10), "the delay doubles");

        rig.Clock.Advance(TimeSpan.FromSeconds(10));
        (await dispatcher.ProcessBatchAsync(default)).Should().Be(1);
        (await rig.RowsAsync()).Single().Status.Should().Be(OutboxStatus.Sent);
        rig.Transport.Calls.Should().Be(3);
    }

    [Fact]
    public async Task The_retry_state_survives_a_restart_because_it_lives_in_the_database()
    {
        var rig = NewRig(transportFailures: 1);
        await rig.Sender.SendConfirmationAsync(Guid.NewGuid(), Address, Link);
        await rig.NewDispatcher().ProcessBatchAsync(default);

        rig.Clock.Advance(TimeSpan.FromSeconds(5));
        var afterRestart = rig.NewDispatcher(); // a brand new worker (new process) over the same store
        (await afterRestart.ProcessBatchAsync(default)).Should().Be(1);
        (await rig.RowsAsync()).Single().Status.Should().Be(OutboxStatus.Sent);
    }

    [Fact]
    public async Task After_the_last_attempt_the_row_is_dead_wiped_and_nothing_sensitive_is_logged()
    {
        var rig = NewRig(transportFailures: 99, o => o.MaxAttempts = 2);
        await rig.Sender.SendConfirmationAsync(Guid.NewGuid(), Address, Link);
        var dispatcher = rig.NewDispatcher();

        await dispatcher.ProcessBatchAsync(default);
        rig.Clock.Advance(TimeSpan.FromSeconds(5));
        await dispatcher.ProcessBatchAsync(default);

        var row = (await rig.RowsAsync()).Single();
        row.Status.Should().Be(OutboxStatus.Dead);
        row.Attempts.Should().Be(2);
        row.Payload.Should().BeEmpty();
        var logs = string.Join("\n", rig.DispatchLog.Messages);
        logs.Should().Contain("Giving up").And.NotContain(Address).And.NotContain("TOKEN-VALUE").And.NotContain(Secret);
        row.LastError.Should().NotContain(Address);
    }

    [Fact]
    public async Task Two_workers_never_send_the_same_row_twice()
    {
        var rig = NewRig();
        for (var i = 0; i < 5; i++)
        {
            await rig.Sender.SendConfirmationAsync(Guid.NewGuid(), $"u{i}@example.com", Link);
        }

        await Task.WhenAll(rig.NewDispatcher().ProcessBatchAsync(default), rig.NewDispatcher().ProcessBatchAsync(default));

        rig.Transport.Sent.Select(m => m.To).Should().OnlyHaveUniqueItems().And.HaveCount(5);
        (await rig.RowsAsync()).Should().OnlyContain(r => r.Status == OutboxStatus.Sent);
    }

    [Fact]
    public async Task A_claimed_row_is_left_alone_until_the_claim_lapses_so_a_crashed_worker_loses_nothing()
    {
        var rig = NewRig();
        await rig.Sender.SendConfirmationAsync(Guid.NewGuid(), Address, Link);
        await using (var scope = rig.Scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IdentityStoreDbContext>();
            var row = await db.EmailOutbox.SingleAsync();
            row.ClaimedUntil = rig.Clock.GetUtcNow() + TimeSpan.FromMinutes(2); // another worker took it and died
            await db.SaveChangesAsync();
        }

        var dispatcher = rig.NewDispatcher();
        (await dispatcher.ProcessBatchAsync(default)).Should().Be(0);
        rig.Clock.Advance(TimeSpan.FromMinutes(3));
        (await dispatcher.ProcessBatchAsync(default)).Should().Be(1);
        rig.Transport.Sent.Should().ContainSingle();
    }

    [Fact]
    public async Task A_row_this_instance_cannot_decrypt_is_left_for_another_and_expires_after_a_day()
    {
        var rig = NewRig();
        await rig.Sender.SendConfirmationAsync(Guid.NewGuid(), Address, Link);

        // An instance with a DIFFERENT key ring (the misconfiguration the docs warn about).
        var foreign = new OutboxPayloadProtector(DataProtectionProvider.Create("another-ring"));
        var dispatcher = rig.NewDispatcher(foreign);

        (await dispatcher.ProcessBatchAsync(default)).Should().Be(1);
        var row = (await rig.RowsAsync()).Single();
        row.Status.Should().Be(OutboxStatus.Pending);
        row.Attempts.Should().Be(0, "not the mail's fault: no attempt is spent");
        rig.Transport.Calls.Should().Be(0);
        string.Join("\n", rig.DispatchLog.Messages).Should().Contain("DataProtection:KeyPath").And.NotContain(Address);

        // The right instance still delivers it.
        rig.Clock.Advance(TimeSpan.FromMinutes(2));
        (await rig.NewDispatcher().ProcessBatchAsync(default)).Should().Be(1);
        (await rig.RowsAsync()).Single().Status.Should().Be(OutboxStatus.Sent);

        // And one nobody can read dies at the 24 hour mark instead of lingering.
        await rig.Sender.SendConfirmationAsync(Guid.NewGuid(), Address, Link);
        rig.Clock.Advance(TimeSpan.FromHours(25));
        (await dispatcher.ProcessBatchAsync(default)).Should().Be(1);
        (await rig.RowsAsync()).Single(r => r.Status == OutboxStatus.Dead).LastError.Should().Be("Expired");
    }

    [Fact]
    public async Task Finished_rows_are_deleted_after_the_retention_period()
    {
        var rig = NewRig(tune: o => o.OutboxRetentionDays = 3);
        await rig.Sender.SendConfirmationAsync(Guid.NewGuid(), Address, Link);
        var dispatcher = rig.NewDispatcher();
        await dispatcher.ProcessBatchAsync(default);

        rig.Clock.Advance(TimeSpan.FromDays(2));
        await dispatcher.ProcessBatchAsync(default);
        (await rig.RowsAsync()).Should().HaveCount(1);

        rig.Clock.Advance(TimeSpan.FromDays(2));
        await dispatcher.ProcessBatchAsync(default);
        (await rig.RowsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_storage_failure_while_queuing_never_throws_and_logs_no_address()
    {
        var rig = NewRig();
        var log = new ListLogger<DbAccountEmailSender>();
        var sender = new DbAccountEmailSender(new ThrowingScopes(), rig.Protector, rig.Clock, log);

        await FluentActions.Awaiting(() => sender.SendConfirmationAsync(Guid.NewGuid(), Address, Link)).Should().NotThrowAsync();

        string.Join("\n", log.Messages).Should().Contain("not sent").And.NotContain(Address).And.NotContain("TOKEN-VALUE");
    }

    private sealed class ThrowingScopes : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => throw new InvalidOperationException($"db down for {Address}");
    }

    [Theory]
    [InlineData("OutboxPollSeconds", 0)]
    [InlineData("OutboxRetentionDays", 0)]
    public void Invalid_outbox_settings_are_reported_by_key(string key, int value)
    {
        var o = new SmtpOptions { Host = "smtp.example.com", FromAddress = "no-reply@example.com" };
        if (key == "OutboxPollSeconds")
        {
            o.OutboxPollSeconds = value;
        }
        else
        {
            o.OutboxRetentionDays = value;
        }

        o.Validate().Should().ContainSingle(e => e.Contains(key, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false, typeof(SmtpAccountEmailSender))]
    [InlineData(true, typeof(DbAccountEmailSender))]
    public void The_flag_picks_the_sender_and_the_default_is_the_in_memory_queue(bool durable, Type expected)
    {
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Signup:Mode"] = "Open",
            ["Signup:PublicBaseUrl"] = "https://app.example.com",
            ["Email:Smtp:Host"] = "smtp.example.com",
            ["Email:Smtp:FromAddress"] = "no-reply@example.com",
            ["Email:Smtp:DurableOutbox"] = durable ? "true" : null,
        }).Build();
        var services = new ServiceCollection();
        services.AddFlowLedgerIdentity(cfg, new HostEnv(), o => o.UseInMemoryDatabase("x"));

        services.Single(d => d.ServiceType == typeof(IAccountEmailSender)).ImplementationType.Should().Be(expected);
        services.Any(d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(EmailOutboxDispatcher)).Should().Be(durable);
        services.Any(d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(AccountEmailDispatcher)).Should().Be(!durable);
    }

    private sealed class HostEnv : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;

        public string ApplicationName { get; set; } = "t";

        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;

        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = new Microsoft.Extensions.FileProviders.NullFileProvider();
    }
}
