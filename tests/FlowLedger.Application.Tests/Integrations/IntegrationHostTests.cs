using FlowLedger.Application.Features.Integrations.Hosts;
using FluentAssertions;

namespace FlowLedger.Application.Tests.Integrations;

/// <summary>The allowlist is keyed by the normalised host, so every spelling of a host must collapse to one value and no lookalike may reach it.</summary>
public sealed class IntegrationHostTests
{
    private const string Official = "https://invoicing.co";

    private static (bool Ok, string? Host, string? Error) Normalize(string? raw, bool allowPorts = false)
    {
        var ok = IntegrationHost.TryNormalize(raw, allowPorts, out var host, out var error);
        return (ok, host, error);
    }

    [Theory]
    [InlineData("https://invoicing.co")]
    [InlineData("HTTPS://INVOICING.CO")]
    [InlineData("https://Invoicing.Co.")]
    [InlineData("https://invoicing.co/")]
    [InlineData("https://invoicing.co:443")]
    [InlineData("https://invoicing.co:443/api/v1/ping?x=1")]
    [InlineData("  https://invoicing.co/  ")]
    public void Uppercase_and_trailing_dot_normalise_to_invoicing_co(string raw)
    {
        var (ok, host, error) = Normalize(raw);

        ok.Should().BeTrue(error);
        host.Should().Be(Official);
        error.Should().BeNull();
    }

    [Fact]
    public void Lookalike_hosts_are_distinct()
    {
        // A subdomain of another registrable domain is its own host.
        var (ok, host, _) = Normalize("https://invoicing.co.evil.com");
        ok.Should().BeTrue();
        host.Should().Be("https://invoicing.co.evil.com");

        // Userinfo: the real host is evil.com. Refused outright.
        AssertNeverOfficial("https://invoicing.co@evil.com");
        AssertNeverOfficial("https://invoicing.co:443@evil.com");
        AssertNeverOfficial("https://user:pass@invoicing.co");

        // Fragment: the real host is evil.com. Refused outright.
        AssertNeverOfficial("https://evil.com#@invoicing.co");

        // Backslash and percent-encoding tricks are refused, not reinterpreted.
        AssertNeverOfficial(@"https://evil.com\@invoicing.co");
        AssertNeverOfficial("https://evil.com%2F@invoicing.co");
        AssertNeverOfficial("https://%69nvoicing.co");

        // A homoglyph (Cyrillic 'о') is a different host, never the official one.
        var (homoOk, homoHost, _) = Normalize("https://invoicing.cо");
        if (homoOk)
        {
            homoHost.Should().NotBe(Official).And.StartWith("https://invoicing.xn--");
        }
    }

    private static void AssertNeverOfficial(string raw)
    {
        var (ok, host, error) = Normalize(raw);
        ok.Should().BeFalse($"'{raw}' must be refused");
        host.Should().BeNull();
        error.Should().NotBeNullOrWhiteSpace();
        host.Should().NotBe(Official);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("invoicing.co")]
    [InlineData("//invoicing.co")]
    [InlineData("http://invoicing.co")]
    [InlineData("ftp://invoicing.co")]
    [InlineData("javascript:alert(1)")]
    [InlineData("https://127.0.0.1")]
    [InlineData("https://10.0.0.5")]
    [InlineData("https://169.254.169.254")]
    [InlineData("https://[::1]")]
    [InlineData("https://[fe80::1]")]
    [InlineData("https://[::ffff:127.0.0.1]")]
    [InlineData("https://2130706433")]
    [InlineData("https://0x7f.1")]
    [InlineData("https://0x7f000001")]
    [InlineData("https://0177.0.0.1")]
    [InlineData("https://127.1")]
    [InlineData("https://1.2.3.4.5")]
    [InlineData("https://localhost")]
    [InlineData("https://LOCALHOST.")]
    [InlineData("https://app.localhost")]
    [InlineData("https://nas.local")]
    [InlineData("https://billing.internal")]
    [InlineData("https://billing.INTERNAL.")]
    [InlineData("https://intranet")]
    [InlineData("https://invoicing.co:8443")]
    [InlineData("https://invoicing.co:80")]
    [InlineData("https://invoicing.co..")]
    [InlineData("https://.invoicing.co")]
    [InlineData("https://in voicing.co")]
    [InlineData("https://invoicing.co\n.evil.com")]
    public void Refuses_ip_localhost_internal_http_and_ports(string? raw)
    {
        var (ok, host, error) = Normalize(raw);

        ok.Should().BeFalse($"'{raw}' must be refused");
        host.Should().BeNull();
        error.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public void Non_default_ports_need_the_operator_option()
    {
        Normalize("https://billing.example.com:8443").Ok.Should().BeFalse();

        var (ok, host, _) = Normalize("https://Billing.Example.com.:8443/x", allowPorts: true);
        ok.Should().BeTrue();
        host.Should().Be("https://billing.example.com:8443");

        // The option never relaxes anything else.
        Normalize("https://127.0.0.1:8443", allowPorts: true).Ok.Should().BeFalse();
        Normalize("https://localhost:8443", allowPorts: true).Ok.Should().BeFalse();
        Normalize("http://billing.example.com:8443", allowPorts: true).Ok.Should().BeFalse();
    }

    [Theory]
    [InlineData("https://bücher.example", "https://xn--bcher-kva.example")]
    [InlineData("https://BÜCHER.example.", "https://xn--bcher-kva.example")]
    [InlineData("https://xn--bcher-kva.example", "https://xn--bcher-kva.example")]
    [InlineData("https://XN--BCHER-KVA.EXAMPLE", "https://xn--bcher-kva.example")]
    [InlineData("https://münchen.de/rechnung", "https://xn--mnchen-3ya.de")]
    public void Punycode_is_normalised(string raw, string expected)
    {
        var (ok, host, error) = Normalize(raw);

        ok.Should().BeTrue(error);
        host.Should().Be(expected);
    }

    [Fact]
    public void Punycode_and_unicode_spellings_are_the_same_host()
    {
        Normalize("https://bücher.example").Host.Should().Be(Normalize("https://xn--bcher-kva.example").Host);
    }
}
