using FlowLedger.Application.Features.Setup;
using FluentAssertions;

namespace FlowLedger.Application.Tests.Features.Setup;

/// <summary>The SimpleFIN and MX read-only checks (#312) against fake probes: no network, and no credential in any message.</summary>
public sealed class SetupProviderVerifierTests
{
    private const string AccessUrl = "https://user123:pass456@beta-bridge.simplefin.org/simplefin";

    private sealed class SimpleFin : ISimpleFinProbe
    {
        public int Calls { get; private set; }

        public string? Fail { get; set; }

        public Task ProbeAsync(string accessUrl, CancellationToken ct)
        {
            Calls++;
            return Fail is null ? Task.CompletedTask : throw new SetupProbeException(Fail);
        }
    }

    private sealed class Mx : IMxProbe
    {
        public (string Environment, string ClientId, string ApiKey)? Last { get; private set; }

        public string? Fail { get; set; }

        public Task ProbeAsync(string environment, string clientId, string apiKey, CancellationToken ct)
        {
            Last = (environment, clientId, apiKey);
            return Fail is null ? Task.CompletedTask : throw new SetupProbeException(Fail);
        }
    }

    private sealed class Host(bool development = false) : ISetupHost
    {
        public DateTimeOffset StartedUtc => default;

        public bool Enabled => true;

        public bool IsDevelopment => development;

        public string? EnvironmentValue(string configKey) => null;

        public string? ConfigValue(string configKey) => null;
    }

    private static SetupVerifyContext Context(string step, params (string, string?)[] values) =>
        new(SetupRegistry.Find(step)!, values.ToDictionary(v => v.Item1, v => v.Item2, StringComparer.Ordinal), new Dictionary<string, string?>(), false, "https://flow.example.test");

    [Fact]
    public void The_registry_routes_simplefin_and_mx_to_real_verifiers_and_quiltt_stays_presence_only()
    {
        SetupRegistry.Find("simplefin")!.VerifierId.Should().Be(SetupRegistry.SimpleFin);
        SetupRegistry.Find("mx")!.VerifierId.Should().Be(SetupRegistry.Mx);
        SetupRegistry.Find("quiltt")!.VerifierId.Should().Be("presence");
    }

    [Fact]
    public async Task SimpleFin_probes_a_well_formed_https_access_url_and_reports_success_without_repeating_it()
    {
        var probe = new SimpleFin();

        var result = await new SimpleFinSetupVerifier(probe, new Host()).VerifyAsync(Context("simplefin", ("access-url", AccessUrl)), default);

        result.Ok.Should().BeTrue();
        probe.Calls.Should().Be(1);
        result.Message.Should().NotContain("pass456").And.NotContain("user123").And.NotContain("simplefin.org");
    }

    [Theory]
    [InlineData("not a url", "not a valid URL")]
    [InlineData("http://u:p@bridge.example.test/simplefin", "https")]
    [InlineData("https://bridge.example.test/simplefin", "no credentials")]
    [InlineData("https://onlyuser@bridge.example.test/simplefin", "no credentials")]
    public async Task SimpleFin_refuses_a_malformed_or_clear_text_access_url_before_calling_the_bridge(string url, string expected)
    {
        var probe = new SimpleFin();

        var result = await new SimpleFinSetupVerifier(probe, new Host()).VerifyAsync(Context("simplefin", ("access-url", url)), default);

        result.Ok.Should().BeFalse();
        result.Message.Should().Contain(expected);
        probe.Calls.Should().Be(0);
    }

    [Fact]
    public async Task SimpleFin_accepts_http_only_in_development()
    {
        var result = await new SimpleFinSetupVerifier(new SimpleFin(), new Host(development: true))
            .VerifyAsync(Context("simplefin", ("access-url", "http://u:p@localhost:8080/simplefin")), default);

        result.Ok.Should().BeTrue();
    }

    [Fact]
    public async Task SimpleFin_failure_text_comes_from_the_probe()
    {
        var result = await new SimpleFinSetupVerifier(new SimpleFin { Fail = "Bridge rejected it." }, new Host())
            .VerifyAsync(Context("simplefin", ("access-url", AccessUrl)), default);

        result.Ok.Should().BeFalse();
        result.Message.Should().Be("Bridge rejected it.");
    }

    [Theory]
    [InlineData("production", "production")]
    [InlineData("sandbox", "sandbox")]
    [InlineData(null, "sandbox")]
    public async Task Mx_probes_with_the_chosen_environment_defaulting_to_sandbox(string? environment, string expected)
    {
        var probe = new Mx();

        var result = await new MxSetupVerifier(probe).VerifyAsync(Context("mx", ("environment", environment), ("client-id", "client-xyz"), ("api-key", "secret-xyz")), default);

        result.Ok.Should().BeTrue();
        probe.Last.Should().Be((expected, "client-xyz", "secret-xyz"));
        result.Message.Should().NotContain("client-xyz").And.NotContain("secret-xyz");
    }

    [Fact]
    public async Task Mx_failure_text_comes_from_the_probe()
    {
        var result = await new MxSetupVerifier(new Mx { Fail = "MX rejected the key." })
            .VerifyAsync(Context("mx", ("environment", "sandbox"), ("client-id", "cid"), ("api-key", "key")), default);

        result.Ok.Should().BeFalse();
        result.Message.Should().Be("MX rejected the key.");
    }
}
