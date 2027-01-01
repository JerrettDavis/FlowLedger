using FlowLedger.Application.Features.Integrations.Hosts;
using FlowLedger.Application.Features.Integrations.Plugins;
using FluentAssertions;

namespace FlowLedger.Application.Tests.Integrations;

/// <summary>
/// The hosted-mode host gate: plugins that need an allowlist reach only official or operator-approved hosts, the household owner keeps the
/// local-network exception on self-hosted installs only, Open mode is a self-hosted escape hatch that SAAS_MODE overrides, and an installation
/// without the directory store fails closed (official hosts only).
/// </summary>
public sealed class IntegrationHostGateTests
{
    private static readonly PluginDescriptor Ninja = new(
        "invoice-ninja", "Invoice Ninja", PluginAuthKind.ApiToken, PluginCapabilities.None, "InvoiceNinja-", "invoice-ninja", ["https://invoicing.co"], true);

    private static readonly PluginDescriptor Open = new(
        "books", "Books", PluginAuthKind.ApiToken, PluginCapabilities.None, "Books-", "books", [], false);

    private sealed class FakeStore(params HostDecision[] decisions) : IIntegrationHostStore
    {
        public int Finds { get; private set; }

        public Task<HostDecision?> FindAsync(string pluginId, string host, CancellationToken ct)
        {
            Finds++;
            return Task.FromResult(decisions.FirstOrDefault(d => d.PluginId == pluginId && d.Host == host));
        }

        public Task<HostDecision> RequestAsync(string pluginId, string host, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<HostDecision>> MineAsync(string pluginId, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<HostDecision>> PendingAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task DecideAsync(string pluginId, string host, HostStatus status, string? reason, CancellationToken ct) => throw new NotSupportedException();
        public Task RecordProbeAsync(string pluginId, string host, HostProbeResult probe, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> ApproveIfPendingAsync(string pluginId, string host, string? reason, CancellationToken ct) => throw new NotSupportedException();
        public Task<DateTimeOffset?> TryClaimProbeAsync(string pluginId, string host, TimeSpan cooldown, TimeSpan lease, CancellationToken ct) => throw new NotSupportedException();
        public Task ReleaseProbeAsync(string pluginId, string host, DateTimeOffset claim, CancellationToken ct) => throw new NotSupportedException();
    }

    private static IntegrationHostOptions Saas(bool open = false) => IntegrationHostOptions.From(k => k switch
    {
        "SAAS_MODE" => "True",
        "IntegrationHosts:Mode" => open ? "Open" : null,
        _ => null,
    });

    private static IntegrationHostOptions SelfHosted(bool open = false) => IntegrationHostOptions.From(k => k switch
    {
        "SAAS_MODE" => "False",
        "IntegrationHosts:Mode" => open ? "Open" : null,
        _ => null,
    });

    private static HostDecision Decision(string host, HostStatus status, string? reason = null) => new("invoice-ninja", host, status, reason, null);

    [Theory]
    [InlineData("https://invoicing.co")]
    [InlineData("HTTPS://Invoicing.Co./api/v1")]
    [InlineData("https://invoicing。co")]
    public async Task Official_allowed(string url)
    {
        var store = new FakeStore();
        var result = await new IntegrationHostGate(store, Saas()).CheckAsync(Ninja, url, isHouseholdOwner: false, CancellationToken.None);

        result.Allowed.Should().BeTrue();
        result.Status.Should().Be(HostStatus.Official);
        result.Normalized.Should().Be("https://invoicing.co", "the connection must use exactly the identity the allowlist matched");
        store.Finds.Should().Be(0, "official hosts come from the descriptor, never from a row");
    }

    [Fact]
    public async Task Unlisted_denied_in_saas()
    {
        var result = await new IntegrationHostGate(new FakeStore(), Saas()).CheckAsync(Ninja, "https://billing.example.com", false, CancellationToken.None);

        result.Allowed.Should().BeFalse();
        result.Status.Should().BeNull();
        result.Normalized.Should().Be("https://billing.example.com");
        result.Reason.Should().Contain("Submit it for validation");
    }

    [Fact]
    public async Task Approved_host_allowed()
    {
        var store = new FakeStore(Decision("https://billing.example.com", HostStatus.Approved));
        var result = await new IntegrationHostGate(store, Saas()).CheckAsync(Ninja, "https://Billing.Example.com/path?q=1", false, CancellationToken.None);

        result.Allowed.Should().BeTrue();
        result.Status.Should().Be(HostStatus.Approved);
        result.Normalized.Should().Be("https://billing.example.com");
    }

    [Theory]
    [InlineData(nameof(HostStatus.Pending))]
    [InlineData(nameof(HostStatus.Rejected))]
    [InlineData(nameof(HostStatus.Revoked))]
    public async Task Pending_denied(string name)
    {
        var status = Enum.Parse<HostStatus>(name);
        var store = new FakeStore(Decision("https://billing.example.com", status, "not ours"));
        var result = await new IntegrationHostGate(store, Saas()).CheckAsync(Ninja, "https://billing.example.com", false, CancellationToken.None);

        result.Allowed.Should().BeFalse();
        result.Status.Should().Be(status);
    }

    [Fact]
    public async Task Open_mode_ignored_when_saas()
    {
        var saas = await new IntegrationHostGate(new FakeStore(), Saas(open: true)).CheckAsync(Ninja, "https://billing.example.com", false, CancellationToken.None);
        saas.Allowed.Should().BeFalse("SAAS_MODE always enforces the allowlist");

        var selfHosted = await new IntegrationHostGate(new FakeStore(), SelfHosted(open: true)).CheckAsync(Ninja, "https://billing.example.com", false, CancellationToken.None);
        selfHosted.Allowed.Should().BeTrue();
        selfHosted.Normalized.Should().Be("https://billing.example.com");
    }

    [Theory]
    [InlineData(nameof(HostStatus.Rejected))]
    [InlineData(nameof(HostStatus.Revoked))]
    public async Task Open_mode_still_denies_an_operator_refusal(string name)
    {
        var status = Enum.Parse<HostStatus>(name);
        var store = new FakeStore(Decision("https://billing.example.com", status, "phishing"));
        var result = await new IntegrationHostGate(store, SelfHosted(open: true)).CheckAsync(Ninja, "https://billing.example.com", false, CancellationToken.None);

        result.Allowed.Should().BeFalse("Open mode never undoes an operator's rejection or revocation");
        result.Status.Should().Be(status);
        result.Reason.Should().Contain("phishing");
    }

    [Fact]
    public async Task Open_mode_allows_an_unlisted_host_after_the_lookup()
    {
        var store = new FakeStore();
        var result = await new IntegrationHostGate(store, SelfHosted(open: true)).CheckAsync(Ninja, "https://billing.example.com", false, CancellationToken.None);

        result.Allowed.Should().BeTrue();
        result.Status.Should().BeNull();
        store.Finds.Should().Be(1, "the store is consulted so a refusal wins over Open mode");
    }

    [Fact]
    public async Task Open_mode_allows_a_pending_host_without_claiming_approval()
    {
        var store = new FakeStore(Decision("https://billing.example.com", HostStatus.Pending));
        var result = await new IntegrationHostGate(store, SelfHosted(open: true)).CheckAsync(Ninja, "https://billing.example.com", false, CancellationToken.None);

        result.Allowed.Should().BeTrue();
        result.Status.Should().BeNull("a pending host is not approved, Open mode merely lets it through");
    }

    [Fact]
    public async Task Open_mode_under_saas_still_denies_a_revoked_host()
    {
        var store = new FakeStore(Decision("https://billing.example.com", HostStatus.Revoked));
        var result = await new IntegrationHostGate(store, Saas(open: true)).CheckAsync(Ninja, "https://billing.example.com", false, CancellationToken.None);

        result.Allowed.Should().BeFalse();
        result.Status.Should().Be(HostStatus.Revoked);
    }

    [Fact]
    public async Task Self_hosted_default_is_the_allowlist()
    {
        var result = await new IntegrationHostGate(new FakeStore(), SelfHosted()).CheckAsync(Ninja, "https://billing.example.com", false, CancellationToken.None);

        result.Allowed.Should().BeFalse("without IntegrationHosts:Mode=Open a self-hosted install also needs an approval");
    }

    [Theory]
    [InlineData("https://192.168.1.20")]
    [InlineData("http://nas.local:8080")]
    [InlineData("https://10.0.0.5")]
    public async Task Household_local_address_allowed_self_hosted_only(string url)
    {
        var owner = await new IntegrationHostGate(new FakeStore(), SelfHosted()).CheckAsync(Ninja, url, isHouseholdOwner: true, CancellationToken.None);
        owner.Allowed.Should().BeTrue();
        owner.LocalNetwork.Should().BeTrue("the request must go through the household-only connection pool");
        owner.Normalized.Should().Be(new Uri(url).GetLeftPart(UriPartial.Authority));

        var member = await new IntegrationHostGate(new FakeStore(), SelfHosted()).CheckAsync(Ninja, url, isHouseholdOwner: false, CancellationToken.None);
        member.Allowed.Should().BeFalse();

        var saasOwner = await new IntegrationHostGate(new FakeStore(), Saas()).CheckAsync(Ninja, url, isHouseholdOwner: true, CancellationToken.None);
        saasOwner.Allowed.Should().BeFalse("the local-network exception is a self-hosted affordance");
    }

    [Fact]
    public async Task Household_owner_public_host_still_needs_approval()
    {
        var result = await new IntegrationHostGate(new FakeStore(), SelfHosted()).CheckAsync(Ninja, "https://billing.example.com", true, CancellationToken.None);

        result.Allowed.Should().BeFalse();
        result.LocalNetwork.Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task No_store_fails_closed_except_official(bool saas)
    {
        var options = saas ? Saas() : SelfHosted();

        var official = await new IntegrationHostGate(null, options).CheckAsync(Ninja, "https://invoicing.co", false, CancellationToken.None);
        official.Allowed.Should().BeTrue();

        var other = await new IntegrationHostGate(null, options).CheckAsync(Ninja, "https://billing.example.com", false, CancellationToken.None);
        other.Allowed.Should().BeFalse();
        other.Reason.Should().Be(IntegrationHostGate.UnavailableReason);
    }

    [Fact]
    public async Task No_store_with_open_mode_on_self_hosted_is_allowed()
    {
        var result = await new IntegrationHostGate(null, SelfHosted(open: true)).CheckAsync(Ninja, "https://billing.example.com", false, CancellationToken.None);

        result.Allowed.Should().BeTrue();
    }

    [Theory]
    [InlineData("http://billing.example.com")]
    [InlineData("https://invoicing.co@evil.com")]
    [InlineData("https://evil.com#@invoicing.co")]
    [InlineData("https://127.0.0.1")]
    [InlineData("https://localhost")]
    [InlineData("not a url")]
    public async Task Invalid_or_lookalike_hosts_are_denied_without_a_lookup(string url)
    {
        var store = new FakeStore(Decision("https://evil.com", HostStatus.Approved));
        var result = await new IntegrationHostGate(store, SelfHosted(open: true)).CheckAsync(Ninja, url, false, CancellationToken.None);

        result.Allowed.Should().BeFalse();
        result.Normalized.Should().BeNull();
        result.Reason.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task Lookalike_subdomain_is_its_own_unapproved_host()
    {
        var result = await new IntegrationHostGate(new FakeStore(), Saas()).CheckAsync(Ninja, "https://invoicing.co.evil.com", false, CancellationToken.None);

        result.Allowed.Should().BeFalse();
        result.Normalized.Should().Be("https://invoicing.co.evil.com");
    }

    [Fact]
    public async Task Plugin_without_allowlist_is_allowed_under_the_url_rules()
    {
        var store = new FakeStore();
        var gate = new IntegrationHostGate(store, Saas());

        var ok = await gate.CheckAsync(Open, "https://books.example.com/api", false, CancellationToken.None);
        ok.Allowed.Should().BeTrue();
        ok.Normalized.Should().Be("https://books.example.com");
        store.Finds.Should().Be(0);

        (await gate.CheckAsync(Open, "https://169.254.169.254", false, CancellationToken.None)).Allowed.Should().BeFalse("metadata addresses are refused for everyone");
        (await gate.CheckAsync(Open, "https://192.168.1.2", false, CancellationToken.None)).Allowed.Should().BeFalse();
    }
}
