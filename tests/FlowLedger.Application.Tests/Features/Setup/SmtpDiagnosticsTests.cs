using FlowLedger.Application.Features.Setup;
using FluentAssertions;

namespace FlowLedger.Application.Tests.Features.Setup;

/// <summary>The SMTP step's test-send and SPF/DKIM/DMARC check (#338) with fake sender and fake DNS: no network, no real credentials, nothing echoed.</summary>
public sealed class SmtpDiagnosticsTests
{
    private const string Password = "smtp-FAKE-password-1234";

    private sealed class FakeSender : ISmtpTestSender
    {
        public List<SmtpTestMessage> Sent { get; } = [];

        public string? Fail { get; set; }

        public Task SendAsync(SmtpTestMessage message, CancellationToken ct)
        {
            Sent.Add(message);
            return Fail is null ? Task.CompletedTask : throw new SetupProbeException(Fail);
        }
    }

    private sealed class FakeDns : IDnsTxtResolver
    {
        public Dictionary<string, string[]> Records { get; } = new(StringComparer.OrdinalIgnoreCase);

        public List<string> Lookups { get; } = [];

        public bool Down { get; set; }

        public Task<IReadOnlyList<string>> LookupTxtAsync(string name, CancellationToken ct)
        {
            Lookups.Add(name);
            return Down
                ? throw new SetupProbeException("Could not reach the DNS resolver.")
                : Task.FromResult<IReadOnlyList<string>>(Records.GetValueOrDefault(name) ?? []);
        }
    }

    private sealed class MemoryStore : ISetupStore
    {
        public Dictionary<string, SetupStoredValue> Values { get; } = [];

        public bool CanStoreSecrets => true;

        public Task<IReadOnlyList<SetupStepState>> LoadStatesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<SetupStepState>>([]);

        public Task<IReadOnlyList<SetupStoredValue>> LoadValuesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<SetupStoredValue>>([.. Values.Values]);

        public Task SaveValuesAsync(string stepId, IReadOnlyList<SetupValueWrite> writes, DateTimeOffset now, CancellationToken ct)
        {
            // Diagnostics change no step's own state: the only thing they record is the rehearsal hub's non-secret result flags.
            if (stepId != SetupRegistry.Rehearsal)
            {
                throw new InvalidOperationException("diagnostics must not write wizard state");
            }

            foreach (var w in writes)
            {
                w.IsSecret.Should().BeFalse();
                Values[w.ConfigKey] = new SetupStoredValue(w.ConfigKey, stepId, w.Value, false, now);
            }

            return Task.CompletedTask;
        }

        public Task SetStateAsync(SetupStepState state, CancellationToken ct) => throw new InvalidOperationException("diagnostics must not write wizard state");
    }

    private sealed class FakeHost : ISetupHost
    {
        public Dictionary<string, string> Environment { get; } = [];

        public DateTimeOffset StartedUtc => default;

        public bool Enabled => true;

        public bool IsDevelopment => false;

        public string? EnvironmentValue(string configKey) => Environment.GetValueOrDefault(configKey);

        public string? ConfigValue(string configKey) => Environment.GetValueOrDefault(configKey);
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
    }

    private static (SmtpDiagnosticsService Service, FakeSender Sender, FakeDns Dns, MemoryStore Store) Build(string smtpHost = "smtp.postmarkapp.com", string from = "no-reply@flow.example.test")
    {
        var store = new MemoryStore();
        var sender = new FakeSender();
        var dns = new FakeDns();
        var now = new DateTimeOffset(2026, 12, 4, 0, 0, 0, TimeSpan.Zero);
        void Put(string key, string value) => store.Values[key] = new SetupStoredValue(key, "smtp", value, key.EndsWith("Password", StringComparison.Ordinal), now);
        Put("Email:Smtp:Host", smtpHost);
        Put("Email:Smtp:Port", "587");
        Put("Email:Smtp:UserName", "apikey");
        Put("Email:Smtp:Password", Password);
        Put("Email:Smtp:FromAddress", from);
        Put("Email:Smtp:FromName", "FlowLedger");
        return (new SmtpDiagnosticsService(store, new FakeHost(), sender, dns, new FixedClock()), sender, dns, store);
    }

    [Fact]
    public async Task A_test_send_goes_through_the_saved_settings_to_the_named_recipient_once()
    {
        var (service, sender, _, _) = Build();

        var result = await service.SendTestAsync("owner@example.test", default);

        result.Value!.Ok.Should().BeTrue();
        var sent = sender.Sent.Should().ContainSingle().Subject;
        sent.To.Should().Be("owner@example.test");
        sent.FromAddress.Should().Be("no-reply@flow.example.test");
        sent.FromName.Should().Be("FlowLedger");
        sent.Connection.Should().Be(new SmtpProbeRequest("smtp.postmarkapp.com", 587, true, "apikey", Password));
        sent.Body.Should().Contain("2026-12-04").And.NotContain(Password);
        result.Value.Message.Should().NotContain(Password);
    }

    [Fact]
    public async Task A_test_send_records_its_outcome_for_the_rehearsal_hub_without_the_recipient_or_the_password()
    {
        var (service, sender, _, store) = Build();

        await service.SendTestAsync("owner@example.test", default);
        sender.Fail = "Authentication failed";
        await service.SendTestAsync("owner@example.test", default);

        store.Values[SetupRegistry.RehearsalFlag("smtp", "send-status")].Value.Should().Be("failed");
        store.Values[SetupRegistry.RehearsalFlag("smtp", "send-detail")].Value.Should().Be("Authentication failed");
        store.Values.Where(v => v.Key.StartsWith(SetupRegistry.FlagPrefix, StringComparison.Ordinal))
            .Select(v => v.Value.Value).Should().NotContain(v => v!.Contains("owner@example.test", StringComparison.Ordinal) || v.Contains(Password, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_dns_check_records_its_worst_result_for_the_rehearsal_hub()
    {
        var (service, _, _, store) = Build();

        var result = await service.CheckDnsAsync(null, default);

        result.Ok.Should().BeTrue();
        store.Values[SetupRegistry.RehearsalFlag("smtp", "dns-status")].Value.Should().Be("fail", "nothing is published for the test domain");
        store.Values[SetupRegistry.RehearsalFlag("smtp", "dns-date")].Value.Should().StartWith("2026-12-04T12:00:00");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-an-address")]
    [InlineData("a@example.test, b@example.test")]
    [InlineData("a@example.test;b@example.test")]
    [InlineData("Name <a@example.test>")]
    public async Task A_bad_recipient_is_refused_before_anything_is_sent(string? to)
    {
        var (service, sender, _, _) = Build();

        var result = await service.SendTestAsync(to, default);

        result.Status.Should().Be(400);
        sender.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task A_send_failure_is_returned_as_a_not_ok_outcome_with_the_password_masked()
    {
        var (service, sender, _, _) = Build();
        sender.Fail = $"The server refused the login for {Password}.";

        var result = await service.SendTestAsync("owner@example.test", default);

        result.Ok.Should().BeTrue();
        result.Value!.Ok.Should().BeFalse();
        result.Value.Message.Should().Contain("refused the login").And.NotContain(Password);
    }

    [Fact]
    public async Task Incomplete_settings_say_what_is_missing_and_send_nothing()
    {
        var (service, sender, _, store) = Build();
        store.Values.Remove("Email:Smtp:FromAddress");
        (await service.SendTestAsync("owner@example.test", default)).Detail.Should().Contain("From address");

        store.Values.Remove("Email:Smtp:Host");
        (await service.SendTestAsync("owner@example.test", default)).Detail.Should().Contain("SMTP host");
        sender.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task With_no_records_every_check_fails_and_the_report_has_copy_paste_records_for_spf_and_dmarc()
    {
        var (service, _, _, _) = Build();

        var report = (await service.CheckDnsAsync(null, default)).Value!;

        report.Domain.Should().Be("flow.example.test");
        report.Provider.Should().Be("Postmark");
        report.Checks.Select(c => (c.Name, c.Status)).Should().Equal(("SPF", "fail"), ("DKIM", "warn"), ("DMARC", "fail"));
        report.Records.Should().BeEquivalentTo(
        [
            new DnsRecordSuggestion("TXT", "@", "flow.example.test", "v=spf1 include:spf.mtasv.net ~all", "x"),
            new DnsRecordSuggestion("TXT", "_dmarc", "_dmarc.flow.example.test", "v=DMARC1; p=none; adkim=r; aspf=r", "x"),
        ], o => o.Excluding(r => r.Purpose));
        report.Checks.Single(c => c.Name == "DKIM").Detail.Should().Contain("provider").And.Contain("_domainkey");
    }

    [Fact]
    public async Task When_everything_is_published_everything_passes()
    {
        var (service, _, dns, _) = Build();
        dns.Records["flow.example.test"] = ["google-site-verification=abc", "v=spf1 include:spf.mtasv.net -all"];
        dns.Records["pm._domainkey.flow.example.test"] = ["k=rsa; p=MIGfMA0GCSqGSIb3DQEBAQUAA4GN"];
        dns.Records["_dmarc.flow.example.test"] = ["v=DMARC1; p=quarantine; rua=mailto:r@flow.example.test"];

        var report = (await service.CheckDnsAsync(null, default)).Value!;

        report.Checks.Select(c => c.Status).Should().OnlyContain(s => s == "pass");
        report.Records.Should().BeEmpty();
        report.Summary.Should().Contain("look right");
    }

    [Fact]
    public async Task An_existing_spf_without_the_provider_gets_a_merged_record_that_keeps_its_entries()
    {
        var (service, _, dns, _) = Build();
        dns.Records["flow.example.test"] = ["v=spf1 include:_spf.google.com ip4:203.0.113.5 ~all"];

        var report = (await service.CheckDnsAsync(null, default)).Value!;

        report.Checks.Single(c => c.Name == "SPF").Status.Should().Be("warn");
        report.Records.Single(r => r.Host == "@").Value.Should().Be("v=spf1 include:_spf.google.com ip4:203.0.113.5 include:spf.mtasv.net ~all");
    }

    [Fact]
    public async Task Two_spf_records_are_an_error_and_no_replacement_is_guessed()
    {
        var (service, _, dns, _) = Build();
        dns.Records["flow.example.test"] = ["v=spf1 include:a.example ~all", "v=spf1 include:b.example ~all"];

        var report = (await service.CheckDnsAsync(null, default)).Value!;

        report.Checks.Single(c => c.Name == "SPF").Should().Match<SmtpDnsCheck>(c => c.Status == "fail" && c.Detail.Contains("Merge", StringComparison.Ordinal));
        report.Records.Should().NotContain(r => r.Host == "@");
    }

    [Fact]
    public async Task A_permissive_spf_is_a_warning()
    {
        var (service, _, dns, _) = Build();
        dns.Records["flow.example.test"] = ["v=spf1 include:spf.mtasv.net +all"];

        (await service.CheckDnsAsync(null, default)).Value!.Checks.Single(c => c.Name == "SPF").Status.Should().Be("warn");
    }

    [Fact]
    public async Task An_unknown_provider_gets_a_host_based_spf_with_an_honest_caveat()
    {
        var (service, _, _, _) = Build("mail.relay.example.net");

        var report = (await service.CheckDnsAsync(null, default)).Value!;

        report.Provider.Should().BeNull();
        var spf = report.Records.Single(r => r.Host == "@");
        spf.Value.Should().Be("v=spf1 a:mail.relay.example.net ~all");
        spf.Purpose.Should().Contain("include:");
    }

    [Fact]
    public async Task A_named_dkim_selector_is_the_only_one_checked_and_missing_is_a_failure()
    {
        var (service, _, dns, _) = Build();

        var report = (await service.CheckDnsAsync("selector1", default)).Value!;

        dns.Lookups.Where(l => l.Contains("_domainkey", StringComparison.Ordinal)).Should().Equal("selector1._domainkey.flow.example.test");
        report.Checks.Single(c => c.Name == "DKIM").Status.Should().Be("fail");

        dns.Records["selector1._domainkey.flow.example.test"] = ["v=DKIM1; k=rsa; p=ABCDEF"];
        (await service.CheckDnsAsync("selector1", default)).Value!.Checks.Single(c => c.Name == "DKIM").Status.Should().Be("pass");
    }

    [Theory]
    [InlineData("bad selector")]
    [InlineData("a/b")]
    [InlineData("x._domainkey.evil.test;")]
    public async Task A_malformed_selector_is_refused_before_any_lookup(string selector)
    {
        var (service, _, dns, _) = Build();

        (await service.CheckDnsAsync(selector, default)).Status.Should().Be(400);
        dns.Lookups.Should().BeEmpty();
    }

    [Fact]
    public async Task A_monitor_only_dmarc_is_info_and_a_subdomain_inherits_the_parent_policy()
    {
        var (service, _, dns, _) = Build(from: "no-reply@mail.flow.example.test");
        dns.Records["_dmarc.flow.example.test"] = ["v=DMARC1; p=reject"];

        var inherited = (await service.CheckDnsAsync(null, default)).Value!.Checks.Single(c => c.Name == "DMARC");

        inherited.Status.Should().Be("pass");
        inherited.Detail.Should().Contain("parent");

        dns.Records["_dmarc.flow.example.test"] = ["v=DMARC1; p=none"];
        (await service.CheckDnsAsync(null, default)).Value!.Checks.Single(c => c.Name == "DMARC").Status.Should().Be("info");
    }

    [Fact]
    public async Task A_mailbox_provider_domain_cannot_be_fixed_in_dns_and_says_so_without_any_lookup()
    {
        var (service, _, dns, _) = Build(from: "me@gmail.com");

        var report = (await service.CheckDnsAsync(null, default)).Value!;

        report.Checks.Should().ContainSingle().Which.Detail.Should().Contain("domain you own");
        dns.Lookups.Should().BeEmpty();
    }

    [Fact]
    public async Task A_resolver_failure_is_reported_as_a_failed_check_not_an_exception()
    {
        var (service, _, dns, _) = Build();
        dns.Down = true;

        var result = await service.CheckDnsAsync(null, default);

        result.Value!.Checks.Should().ContainSingle(c => c.Name == "DNS lookup" && c.Status == "fail");
    }

    [Fact]
    public async Task Diagnostics_never_write_wizard_state()
    {
        var (service, _, _, _) = Build();

        // MemoryStore throws on any write: reaching here without an exception is the assertion.
        await service.SendTestAsync("owner@example.test", default);
        await service.CheckDnsAsync(null, default);
    }

    [Fact]
    public void The_smtp_message_hides_the_password_in_its_text_form()
    {
        var message = new SmtpTestMessage(new SmtpProbeRequest("h", 587, true, "u", Password), "a@b.test", null, "c@d.test", "s", "b");

        message.ToString().Should().NotContain(Password);
    }
}
