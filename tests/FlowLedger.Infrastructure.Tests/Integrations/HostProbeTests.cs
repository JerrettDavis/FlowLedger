using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using FlowLedger.Infrastructure.Integrations;
using FlowLedger.Infrastructure.Outbound;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace FlowLedger.Infrastructure.Tests.Integrations;

/// <summary>
/// The automated host validation probe: one unauthenticated request, never to a private address, never following a redirect, and a fingerprint
/// that only an Invoice Ninja server's unauthenticated ping refusal satisfies (Task 5 notes: 403, or 401, with <c>{"message":"Invalid token"}</c>
/// and an <c>X-APP-VERSION</c>/<c>X-MINIMUM-CLIENT-VERSION</c> header).
/// </summary>
public sealed class HostProbeTests
{
    private const string Plugin = "invoice-ninja";
    private static readonly IPAddress PublicAddress = IPAddress.Parse("93.184.216.34");

    internal sealed class FakeResolver(params IPAddress[] answer) : IHostAddressResolver
    {
        public IPAddress[] Answer { get; set; } = answer;
        public List<string> Asked { get; } = [];

        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct)
        {
            Asked.Add(host);
            return Answer.Length == 0 ? throw new SocketException((int)SocketError.HostNotFound) : Task.FromResult(Answer);
        }
    }

    private sealed class Stub(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(respond(request));
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private static HttpResponseMessage Answer(HttpStatusCode status, string body, bool versionHeader = true)
    {
        var response = new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        if (versionHeader)
        {
            response.Headers.TryAddWithoutValidation("X-APP-VERSION", "5.14.1");
        }

        return response;
    }

    private static (HostProbe Probe, Stub Stub, FakeResolver Resolver) Build(Func<HttpRequestMessage, HttpResponseMessage> respond, params IPAddress[] answer)
    {
        var stub = new Stub(respond);
        var resolver = new FakeResolver(answer.Length == 0 ? [PublicAddress] : answer);
        return (new HostProbe(new Factory(stub), resolver), stub, resolver);
    }

    [Fact]
    public async Task Private_resolution_is_refused()
    {
        var (probe, stub, _) = Build(_ => Answer(HttpStatusCode.Forbidden, """{"message":"Invalid token"}"""), IPAddress.Parse("10.0.0.5"));

        var result = await probe.ProbeAsync(Plugin, "https://billing.example.com", CancellationToken.None);

        result.PublicAddressesOnly.Should().BeFalse();
        result.Reachable.Should().BeFalse();
        result.Fingerprint.Should().BeFalse();
        result.AllPassed.Should().BeFalse();
        stub.Requests.Should().BeEmpty("nothing may be sent towards a private address");
    }

    [Fact]
    public async Task Mixed_public_and_private_answer_is_refused()
    {
        var (probe, stub, _) = Build(_ => Answer(HttpStatusCode.Forbidden, """{"message":"Invalid token"}"""), PublicAddress, IPAddress.Parse("127.0.0.1"));

        var result = await probe.ProbeAsync(Plugin, "https://billing.example.com", CancellationToken.None);

        result.PublicAddressesOnly.Should().BeFalse();
        stub.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task Unresolvable_name_is_unreachable()
    {
        var stub = new Stub(_ => throw new InvalidOperationException("must not be called"));
        var probe = new HostProbe(new Factory(stub), new FakeResolver());

        var result = await probe.ProbeAsync(Plugin, "https://billing.example.com", CancellationToken.None);

        result.Reachable.Should().BeFalse();
        result.PublicAddressesOnly.Should().BeFalse();
        stub.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData("https://127.0.0.1")]
    [InlineData("http://billing.example.com")]
    [InlineData("https://invoicing.co@evil.com")]
    public async Task Invalid_host_is_refused_without_any_lookup(string host)
    {
        var (probe, stub, resolver) = Build(_ => Answer(HttpStatusCode.Forbidden, """{"message":"Invalid token"}"""));

        var result = await probe.ProbeAsync(Plugin, host, CancellationToken.None);

        result.AllPassed.Should().BeFalse();
        resolver.Asked.Should().BeEmpty();
        stub.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.Unauthorized)]
    public async Task Fingerprint_accepts_the_unauthenticated_ping_refusal(HttpStatusCode status)
    {
        var (probe, stub, resolver) = Build(_ => Answer(status, """{"message":"Invalid token"}"""));

        var result = await probe.ProbeAsync(Plugin, "https://Billing.Example.com.", CancellationToken.None);

        result.Should().BeEquivalentTo(new { Reachable = true, TlsValid = true, PublicAddressesOnly = true, Fingerprint = true });
        result.AllPassed.Should().BeTrue();
        var sent = stub.Requests.Should().ContainSingle().Subject;
        sent.Method.Should().Be(HttpMethod.Get);
        sent.RequestUri.Should().Be(new Uri("https://billing.example.com/api/v1/ping"));
        sent.Headers.GetValues("X-Requested-With").Should().Equal("XMLHttpRequest");
        sent.Headers.Accept.ToString().Should().Contain("application/json");
        sent.Headers.Contains("X-API-TOKEN").Should().BeFalse("the probe never sends a token");
        resolver.Asked.Should().Equal("billing.example.com");
    }

    [Fact]
    public async Task Fingerprint_accepts_the_minimum_client_version_header_alone()
    {
        var (probe, _, _) = Build(_ =>
        {
            var r = Answer(HttpStatusCode.Forbidden, """{"message":"Invalid token"}""", versionHeader: false);
            r.Headers.TryAddWithoutValidation("X-MINIMUM-CLIENT-VERSION", "5.0.16");
            return r;
        });

        (await probe.ProbeAsync(Plugin, "https://billing.example.com", CancellationToken.None)).Fingerprint.Should().BeTrue();
    }

    [Theory]
    [InlineData(403, """{"message":"Forbidden"}""", true)]
    [InlineData(403, """{"message":"Invalid token"}""", false)]
    [InlineData(403, """{"message":5}""", true)]
    [InlineData(403, """["Invalid token"]""", true)]
    [InlineData(403, "Invalid token", true)]
    [InlineData(200, """{"message":"Invalid token"}""", true)]
    [InlineData(404, """{"message":"Invalid token"}""", true)]
    [InlineData(500, """{"message":"Invalid token"}""", true)]
    public async Task Fingerprint_rejects_other_answers(int status, string body, bool versionHeader)
    {
        var (probe, _, _) = Build(_ => Answer((HttpStatusCode)status, body, versionHeader));

        var result = await probe.ProbeAsync(Plugin, "https://billing.example.com", CancellationToken.None);

        result.Fingerprint.Should().BeFalse();
        result.AllPassed.Should().BeFalse();
    }

    [Theory]
    [InlineData(HttpStatusCode.Found)]
    [InlineData(HttpStatusCode.MovedPermanently)]
    [InlineData(HttpStatusCode.TemporaryRedirect)]
    [InlineData(HttpStatusCode.PermanentRedirect)]
    public async Task Redirect_is_not_followed(HttpStatusCode status)
    {
        var (probe, stub, _) = Build(_ =>
        {
            var r = Answer(status, """{"message":"Invalid token"}""");
            r.Headers.Location = new Uri("https://evil.example/api/v1/ping");
            return r;
        });

        var result = await probe.ProbeAsync(Plugin, "https://billing.example.com", CancellationToken.None);

        result.Reachable.Should().BeTrue();
        result.Fingerprint.Should().BeFalse();
        result.Detail.Should().Contain("redirect");
        stub.Requests.Should().ContainSingle("the redirect target is never requested");
    }

    [Fact]
    public async Task Unknown_plugin_has_no_fingerprint()
    {
        var (probe, _, _) = Build(_ => Answer(HttpStatusCode.Forbidden, """{"message":"Invalid token"}"""));

        var result = await probe.ProbeAsync("something-else", "https://billing.example.com", CancellationToken.None);

        result.Fingerprint.Should().BeFalse();
        result.AllPassed.Should().BeFalse();
    }

    [Fact]
    public async Task Bad_certificate_fails()
    {
        // A real TLS handshake against a self-signed certificate: the client's default chain validation must refuse it.
        using var cert = SelfSigned("billing.example.com");
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var server = Task.Run(async () =>
        {
            using var tcp = await listener.AcceptTcpClientAsync();
            await using var tls = new SslStream(tcp.GetStream());
            try
            {
                await tls.AuthenticateAsServerAsync(cert);
            }
            catch (Exception ex) when (ex is IOException or System.Security.Authentication.AuthenticationException)
            {
                // the client aborts the handshake
            }
        });

        // The handler is the production defaults (no certificate callback) with the socket pointed at the local server.
        using var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            ConnectCallback = async (_, ct) =>
            {
                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                await socket.ConnectAsync(new IPEndPoint(IPAddress.Loopback, port), ct);
                return new NetworkStream(socket, ownsSocket: true);
            },
        };
        var probe = new HostProbe(new Factory(handler), new FakeResolver(PublicAddress));

        var result = await probe.ProbeAsync(Plugin, "https://billing.example.com", CancellationToken.None);
        await server.WaitAsync(TimeSpan.FromSeconds(10));

        result.TlsValid.Should().BeFalse();
        result.Fingerprint.Should().BeFalse();
        result.AllPassed.Should().BeFalse();
        result.Detail.Should().Contain("certificate");
    }

    [Fact]
    public void Probe_client_is_pinned_without_redirects_or_a_certificate_override()
    {
        var services = new ServiceCollection();
        DependencyInjection.AddPluginHosts(services, new ConfigurationBuilder().Build());
        using var provider = services.BuildServiceProvider();

        var handler = provider.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(HostProbe.HttpClientName);
        var sockets = Innermost(handler).Should().BeOfType<SocketsHttpHandler>().Subject;
        sockets.AllowAutoRedirect.Should().BeFalse();
        sockets.ConnectCallback.Should().NotBeNull("the pinned-socket guard makes the connection");
        sockets.SslOptions.RemoteCertificateValidationCallback.Should().BeNull("the default chain validation must apply");
        provider.GetRequiredService<IHttpClientFactory>().CreateClient(HostProbe.HttpClientName).Timeout.Should().Be(TimeSpan.FromSeconds(20));
    }

    internal static HttpMessageHandler Innermost(HttpMessageHandler handler)
    {
        while (handler is DelegatingHandler d && d.InnerHandler is not null)
        {
            handler = d.InnerHandler;
        }

        return handler;
    }

    private static X509Certificate2 SelfSigned(string name)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest($"CN={name}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName(name);
        request.CertificateExtensions.Add(san.Build());
        using var created = request.CreateSelfSigned(new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2100, 1, 1, 0, 0, 0, TimeSpan.Zero));
        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), null);
    }
}
