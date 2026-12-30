using System.Text;
using FlowLedger.Infrastructure.SimpleFin;
using FluentAssertions;

namespace FlowLedger.Infrastructure.Tests.Sync;

public sealed class SimpleFinCredentialsTests
{
    [Theory]
    [InlineData("https://u:p@bridge.simplefin.org/simplefin")]
    [InlineData("https://u:p@beta-bridge.simplefin.org/simplefin/")]
    public async Task AcceptsBridgeCredentials(string url)
    {
        (await SimpleFinCredentials.ResolveAsync(url, CancellationToken.None)).Should().Be(url);
    }

    [Theory]
    [InlineData("https://bridge.simplefin.org/simplefin")]
    [InlineData("https://u:p@bridge.simplefin.org.example.com/simplefin")]
    [InlineData("http://u:p@bridge.simplefin.org/simplefin")]
    [InlineData("https://u:p@bridge.simplefin.org:8443/simplefin")]
    [InlineData("https://127.0.0.1/simplefin/claim/token")]
    [InlineData("https://bridge.simplefin.org/other")]
    [InlineData("https://bridge.simplefin.org/simplefin/claim/../other")]
    public async Task RejectsUntrustedAccessAndClaimUrls(string url)
    {
        (await SimpleFinCredentials.ResolveAsync(url, CancellationToken.None)).Should().BeNull();
        var token = Convert.ToBase64String(Encoding.UTF8.GetBytes(url));
        (await SimpleFinCredentials.ResolveAsync(token, CancellationToken.None)).Should().BeNull();
    }
}
