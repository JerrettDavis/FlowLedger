using FlowLedger.Identity;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace FlowLedger.Web.Tests.Auth;

/// <summary>The SMTP account email sender: validated options, a bounded background queue with retries, no secrets or links in logs. No test opens a socket.</summary>
public sealed class SmtpAccountEmailTests
{
    private const string Secret = "smtp-secret-p@ss";
    private static readonly Uri Link = new("https://app.example.com/auth/confirm-email?uid=8d7c1f0a-0000-4000-8000-000000000001&token=TOKEN-VALUE-123");

    private sealed class Env(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "FlowLedger.Web";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class ListLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception) + (exception is null ? string.Empty : " " + exception));
    }

    /// <summary>Fails the first <paramref name="failures"/> sends (with a message that contains secrets, as real SMTP errors may), then succeeds.</summary>
    private sealed class ScriptedTransport(int failures) : IAccountMailTransport
    {
        public List<OutgoingMail> Sent { get; } = [];

        public int Calls { get; private set; }

        public Task SendAsync(OutgoingMail mail, CancellationToken ct)
        {
            Calls++;
            if (Calls <= failures)
            {
                throw new InvalidOperationException($"535 auth failed for {mail.To} with {Secret} while sending {Link}");
            }

            Sent.Add(mail);
            return Task.CompletedTask;
        }
    }

    private static SmtpOptions Valid() => new() { Host = "smtp.example.com", FromAddress = "no-reply@example.com", UserName = "user", Password = Secret, RetryBaseDelaySeconds = 0 };

    private static (SmtpAccountEmailSender Sender, AccountEmailQueue Queue, ListLogger<SmtpAccountEmailSender> Log) NewSender(SmtpOptions o)
    {
        var queue = new AccountEmailQueue(Options.Create(o));
        var log = new ListLogger<SmtpAccountEmailSender>();
        return (new SmtpAccountEmailSender(queue, log), queue, log);
    }

    // ── options ─────────────────────────────────────────────────────────────────

    [Fact]
    public void Valid_options_pass_and_unset_host_means_not_configured()
    {
        Valid().Validate().Should().BeEmpty();
        new SmtpOptions().IsConfigured.Should().BeFalse();
    }

    [Theory]
    [InlineData("Port", "0", "Port")]
    [InlineData("Port", "70000", "Port")]
    [InlineData("FromAddress", "", "FromAddress")]
    [InlineData("FromAddress", "not an address", "FromAddress")]
    [InlineData("QueueCapacity", "0", "QueueCapacity")]
    [InlineData("MaxAttempts", "0", "MaxAttempts")]
    [InlineData("TimeoutSeconds", "0", "TimeoutSeconds")]
    public void Invalid_values_are_reported_by_key(string key, string value, string expected)
    {
        var o = Valid();
        switch (key)
        {
            case "Port": o.Port = int.Parse(value, System.Globalization.CultureInfo.InvariantCulture); break;
            case "FromAddress": o.FromAddress = value; break;
            case "QueueCapacity": o.QueueCapacity = int.Parse(value, System.Globalization.CultureInfo.InvariantCulture); break;
            case "MaxAttempts": o.MaxAttempts = int.Parse(value, System.Globalization.CultureInfo.InvariantCulture); break;
            default: o.TimeoutSeconds = int.Parse(value, System.Globalization.CultureInfo.InvariantCulture); break;
        }

        var errors = o.Validate();
        errors.Should().ContainSingle(e => e.Contains(expected, StringComparison.Ordinal));
        string.Join(" ", errors).Should().NotContain(Secret);
    }

    [Fact]
    public void Credentials_need_a_password_and_may_not_cross_in_clear_text()
    {
        var noPassword = Valid();
        noPassword.Password = null;
        noPassword.Validate().Should().ContainSingle(e => e.Contains("no password", StringComparison.Ordinal));

        var both = Valid();
        both.PasswordFile = "x.txt";
        both.Validate().Should().Contain(e => e.Contains("only one of", StringComparison.Ordinal));

        var cleartext = Valid();
        cleartext.StartTls = false;
        cleartext.Validate().Should().ContainSingle(e => e.Contains("clear text", StringComparison.Ordinal));

        cleartext.Port = 465; // implicit TLS is encrypted regardless of the StartTls flag
        cleartext.Validate().Should().BeEmpty();

        var relay = new SmtpOptions { Host = "localhost", Port = 25, FromAddress = "a@example.com", StartTls = false };
        relay.Validate().Should().BeEmpty("a local relay without credentials is allowed");
    }

    [Fact]
    public void Password_file_is_read_once_and_trailing_newlines_trimmed()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, Secret + "\n");
            var o = Valid();
            o.Password = null;
            o.PasswordFile = path;
            o.Validate().Should().BeEmpty();
            o.ResolveSecrets();
            o.Password.Should().Be(Secret);
        }
        finally
        {
            File.Delete(path);
        }

        var missing = Valid();
        missing.Password = null;
        missing.PasswordFile = path;
        missing.Validate().Should().Contain(e => e.Contains("PasswordFile does not exist", StringComparison.Ordinal));
    }

    // ── registration and the startup guard ──────────────────────────────────────

    private static ServiceProvider Register(Dictionary<string, string?> cfg, string environment)
    {
        var all = new Dictionary<string, string?>
        {
            ["Signup:Mode"] = "Open",
            ["Signup:PublicBaseUrl"] = "https://app.example.com",
            ["ConnectionStrings:identity"] = "Host=unused;Database=unused",
        };
        foreach (var (k, v) in cfg)
        {
            all[k] = v;
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(all).Build();
        var services = new ServiceCollection().AddLogging();
        services.AddSingleton<IHostEnvironment>(new Env(environment));
        services.AddFlowLedgerIdentity(configuration, new Env(environment), o => o.UseInMemoryDatabase(Guid.NewGuid().ToString("N")));
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task Configured_smtp_replaces_the_logging_stub_and_satisfies_the_production_startup_guard()
    {
        await using var provider = Register(new() { ["Email:Smtp:Host"] = "smtp.example.com", ["Email:Smtp:FromAddress"] = "no-reply@example.com" }, "Production");

        var sender = provider.GetRequiredService<IAccountEmailSender>();
        sender.Should().BeOfType<SmtpAccountEmailSender>();
        await new IdentityStartupGuard(sender, new Env("Production")).StartAsync(CancellationToken.None);
        provider.GetServices<IHostedService>().Should().ContainSingle(s => s is AccountEmailDispatcher);
    }

    [Fact]
    public async Task Without_smtp_settings_the_logging_stub_stays_and_production_still_refuses_to_start()
    {
        await using var provider = Register([], "Production");

        var sender = provider.GetRequiredService<IAccountEmailSender>();
        sender.Should().BeOfType<LoggingAccountEmailSender>();
        await FluentActions.Awaiting(() => new IdentityStartupGuard(sender, new Env("Production")).StartAsync(CancellationToken.None))
            .Should().ThrowAsync<InvalidOperationException>();
        provider.GetServices<IHostedService>().Should().NotContain(s => s is AccountEmailDispatcher);
    }

    [Fact]
    public void A_host_with_bad_settings_fails_startup_without_echoing_the_password()
    {
        var act = () => Register(new() { ["Email:Smtp:Host"] = "smtp.example.com", ["Email:Smtp:Password"] = Secret, ["Email:Smtp:UserName"] = "u" }, "Production");

        act.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain("FromAddress").And.NotContain(Secret);
    }

    // ── queue, sender, dispatcher ───────────────────────────────────────────────

    [Fact]
    public async Task Sending_only_queues_and_never_touches_the_transport()
    {
        var (sender, queue, _) = NewSender(Valid());
        var id = Guid.NewGuid();

        await sender.SendConfirmationAsync(id, "sam@example.com", Link);
        await sender.SendPasswordResetAsync(id, "sam@example.com", Link);

        queue.Reader.TryRead(out var confirm).Should().BeTrue();
        confirm!.Subject.Should().Contain("Confirm");
        confirm.To.Should().Be("sam@example.com");
        confirm.TextBody.Should().Contain(Link.AbsoluteUri);
        confirm.HtmlBody.Should().Contain("href=\"" + System.Net.WebUtility.HtmlEncode(Link.AbsoluteUri) + "\"").And.Contain("&amp;token=");
        queue.Reader.TryRead(out var reset).Should().BeTrue();
        reset!.Subject.Should().Contain("Reset");
        reset.TextBody.Should().Contain(Link.AbsoluteUri).And.Contain("ignore this email");
    }

    [Fact]
    public async Task A_full_queue_drops_the_email_without_throwing_or_logging_the_address_or_link()
    {
        var (sender, queue, log) = NewSender(new SmtpOptions { Host = "h", FromAddress = "a@example.com", QueueCapacity = 1 });

        await sender.SendConfirmationAsync(Guid.NewGuid(), "one@example.com", Link);
        await sender.SendConfirmationAsync(Guid.NewGuid(), "two@example.com", Link);

        queue.Reader.Count.Should().Be(1);
        log.Messages.Should().ContainSingle(m => m.Contains("queue is full", StringComparison.Ordinal));
        string.Join(" ", log.Messages).Should().NotContain("example.com").And.NotContain("TOKEN-VALUE");
    }

    [Fact]
    public async Task Transient_failures_are_retried_up_to_the_limit_and_then_succeed()
    {
        var transport = new ScriptedTransport(failures: 2);
        var log = new ListLogger<AccountEmailDispatcher>();
        var dispatcher = new AccountEmailDispatcher(new AccountEmailQueue(Options.Create(Valid())), transport, Options.Create(Valid()), TimeProvider.System, log);

        var sent = await dispatcher.DeliverAsync(AccountEmailTemplates.Confirmation(Guid.NewGuid(), "sam@example.com", Link), CancellationToken.None);

        sent.Should().BeTrue();
        transport.Calls.Should().Be(3);
        transport.Sent.Should().ContainSingle();
    }

    [Fact]
    public async Task A_permanent_failure_is_abandoned_after_the_bound_and_logs_no_secrets_address_or_link()
    {
        var transport = new ScriptedTransport(failures: int.MaxValue);
        var log = new ListLogger<AccountEmailDispatcher>();
        var options = Valid();
        options.MaxAttempts = 3;
        var dispatcher = new AccountEmailDispatcher(new AccountEmailQueue(Options.Create(options)), transport, Options.Create(options), TimeProvider.System, log);

        var sent = await dispatcher.DeliverAsync(AccountEmailTemplates.PasswordReset(Guid.NewGuid(), "sam@example.com", Link), CancellationToken.None);

        sent.Should().BeFalse();
        transport.Calls.Should().Be(3);
        var all = string.Join("\n", log.Messages);
        all.Should().Contain("Giving up").And.Contain("InvalidOperationException");
        all.Should().NotContain(Secret).And.NotContain("sam@example.com").And.NotContain("TOKEN-VALUE");
    }

    [Fact]
    public async Task The_background_dispatcher_delivers_what_the_request_queued()
    {
        var delivered = new TaskCompletionSource<OutgoingMail>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = new GatedTransport(gate.Task, delivered);
        var options = Valid();
        var queue = new AccountEmailQueue(Options.Create(options));
        var dispatcher = new AccountEmailDispatcher(queue, transport, Options.Create(options), TimeProvider.System, new ListLogger<AccountEmailDispatcher>());
        var sender = new SmtpAccountEmailSender(queue, new ListLogger<SmtpAccountEmailSender>());
        await dispatcher.StartAsync(CancellationToken.None);

        // The transport is blocked, yet the "request" returns immediately: SMTP latency never reaches the visitor.
        var request = sender.SendConfirmationAsync(Guid.NewGuid(), "sam@example.com", Link);
        request.IsCompleted.Should().BeTrue();
        delivered.Task.IsCompleted.Should().BeFalse();

        gate.SetResult();
        (await delivered.Task.WaitAsync(TimeSpan.FromSeconds(10))).To.Should().Be("sam@example.com");
        await dispatcher.StopAsync(CancellationToken.None);
    }

    private sealed class GatedTransport(Task gate, TaskCompletionSource<OutgoingMail> delivered) : IAccountMailTransport
    {
        public async Task SendAsync(OutgoingMail mail, CancellationToken ct)
        {
            await gate;
            delivered.SetResult(mail);
        }
    }
}
