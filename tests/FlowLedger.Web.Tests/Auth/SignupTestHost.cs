using System.Net;
using System.Text.RegularExpressions;
using FlowLedger.Identity;
using FlowLedger.Web.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace FlowLedger.Web.Tests.Auth;

/// <summary>A resolver that answers locally and records what it was asked. <see cref="Closed"/> mimics the API refusing to create a tenant (403).</summary>
internal sealed class FakeUserResolver : IUserResolver
{
    public List<ResolveRequest> Requests { get; } = [];

    public bool Closed { get; set; }

    public Task<ResolvedLogin?> ResolveAsync(ResolveRequest request, CancellationToken ct)
    {
        Requests.Add(request);
        return Task.FromResult<ResolvedLogin?>(Closed ? null : new ResolvedLogin(Guid.NewGuid(), Guid.NewGuid(), IsHousehold: false));
    }
}

internal sealed class CapturingEmailSender : IAccountEmailSender
{
    public List<(string To, Uri Link)> Confirmations { get; } = [];

    public List<(string To, Uri Link)> Resets { get; } = [];

    public Task SendConfirmationAsync(Guid userId, string toEmail, Uri confirmationLink, CancellationToken ct = default)
    {
        Confirmations.Add((toEmail, confirmationLink));
        return Task.CompletedTask;
    }

    public Task SendPasswordResetAsync(Guid userId, string toEmail, Uri resetLink, CancellationToken ct = default)
    {
        Resets.Add((toEmail, resetLink));
        return Task.CompletedTask;
    }
}

internal sealed class FakeBreachChecker(params string[] breached) : IBreachedPasswordChecker
{
    public Task<bool> IsBreachedAsync(string password, CancellationToken ct = default) => Task.FromResult(breached.Contains(password, StringComparer.Ordinal));
}

/// <summary>A CAPTCHA verifier that accepts exactly <see cref="GoodToken"/> and records every call.</summary>
internal sealed class FakeCaptchaVerifier : ICaptchaVerifier
{
    public const string GoodToken = "good-token";

    public List<(string? Token, string? Ip)> Calls { get; } = [];

    public Task<bool> VerifyAsync(string? token, string? remoteIp, CancellationToken ct = default)
    {
        Calls.Add((token, remoteIp));
        return Task.FromResult(token == GoodToken);
    }
}

/// <summary>A clock the test moves by hand: nothing here ever sleeps.</summary>
internal sealed class ManualClock(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}

/// <summary>The real auth setup and endpoints on an in-memory TestServer: no network, no database server, no API.</summary>
internal sealed class SignupTestHost : IAsyncDisposable
{
    private readonly WebApplication _app;

    private SignupTestHost(WebApplication app, OidcOptions oidc)
    {
        _app = app;
        Oidc = oidc;
    }

    public OidcOptions Oidc { get; }

    public IServiceProvider Services => _app.Services;

    public FakeUserResolver Resolver => _app.Services.GetRequiredService<FakeUserResolver>();

    public CapturingEmailSender Email => _app.Services.GetRequiredService<CapturingEmailSender>();

    public IReadOnlyList<string> RoutePatterns =>
        _app.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>().Select(e => e.RoutePattern.RawText ?? string.Empty).ToList();

    public static Task<SignupTestHost> StartAsync(Dictionary<string, string?> config, params string[] breachedPasswords) =>
        StartAsync(config, configure: null, breachedPasswords);

    /// <param name="configure">Runs after the defaults (fake email sender, resolver, breach checker) so a test can swap in its own clock, CAPTCHA verifier, etc.</param>
    public static async Task<SignupTestHost> StartAsync(Dictionary<string, string?> config, Action<IServiceCollection>? configure, params string[] breachedPasswords)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(config);
        var oidc = builder.AddFlowLedgerAuth();
        builder.Services.AddSingleton(oidc);
        builder.Services.AddAntiforgery();

        builder.Services.RemoveAll<IUserResolver>();
        builder.Services.AddSingleton<FakeUserResolver>();
        builder.Services.AddSingleton<IUserResolver>(sp => sp.GetRequiredService<FakeUserResolver>());

        if (oidc.SignupEnabled)
        {
            builder.Services.RemoveAll<IAccountEmailSender>();
            builder.Services.AddSingleton<CapturingEmailSender>();
            builder.Services.AddSingleton<IAccountEmailSender>(sp => sp.GetRequiredService<CapturingEmailSender>());
            builder.Services.RemoveAll<IBreachedPasswordChecker>();
            builder.Services.AddSingleton<IBreachedPasswordChecker>(new FakeBreachChecker(breachedPasswords));

            // Swap Npgsql for an in-memory store.
            var name = Guid.NewGuid().ToString("N");
            builder.Services.RemoveAll<IDbContextOptionsConfiguration<IdentityStoreDbContext>>();
            builder.Services.RemoveAll<DbContextOptions<IdentityStoreDbContext>>();
            builder.Services.AddDbContext<IdentityStoreDbContext>(o => o.UseInMemoryDatabase(name));
        }

        configure?.Invoke(builder.Services);

        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        if (oidc.SignupEnabled)
        {
            app.UseRateLimiter();
        }

        app.UseAntiforgery();
        if (oidc.SignInEnabled)
        {
            app.MapFlowLedgerAuthEndpoints();
        }

        app.MapGet("/probe", (HttpContext ctx) => Results.Text(string.Join("\n", ctx.User.Claims.Select(c => $"{c.Type}={c.Value}")))).RequireAuthorization();
        await app.StartAsync();
        return new SignupTestHost(app, oidc);
    }

    public static Dictionary<string, string?> Config(string mode = "Open", bool oidc = false, params (string Key, string Value)[] extra)
    {
        var cfg = new Dictionary<string, string?>
        {
            ["Signup:Mode"] = mode,
            ["Signup:BreachCheck"] = "false",
            ["ConnectionStrings:identity"] = "Host=unused;Database=unused",
        };
        if (oidc)
        {
            cfg["Auth:Oidc:Authority"] = "https://idp.invalid/application/o/flowledger/";
            cfg["Auth:Oidc:ClientId"] = "flowledger";
        }

        foreach (var (key, value) in extra)
        {
            cfg[key] = value;
        }

        return cfg;
    }

    public TestBrowser Browser(string? host = null) => new(_app.GetTestClient(), host);

    /// <summary>A plain client with no cookie jar and no antiforgery handling.</summary>
    public HttpClient RawClient() => _app.GetTestClient();

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}

/// <summary>An HttpClient with a minimal cookie jar and form helpers (the TestServer client keeps no cookies and never follows redirects here).</summary>
internal sealed partial class TestBrowser
{
    private readonly HttpClient _http;
    private readonly Dictionary<string, string> _cookies = new(StringComparer.Ordinal);

    public TestBrowser(HttpClient http, string? host)
    {
        _http = http;
        if (host is not null)
        {
            _http.DefaultRequestHeaders.Host = host;
        }
    }

    public IReadOnlyDictionary<string, string> Cookies => _cookies;

    public async Task<(HttpResponseMessage Response, string Body)> GetAsync(string url)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        return await SendAsync(request);
    }

    /// <summary>Fetches <paramref name="formPageUrl"/> for its antiforgery cookie and token, then posts <paramref name="fields"/> to <paramref name="postUrl"/>.</summary>
    public async Task<(HttpResponseMessage Response, string Body)> PostFormAsync(string formPageUrl, string postUrl, Dictionary<string, string> fields)
    {
        var (_, page) = await GetAsync(formPageUrl);
        var token = AntiforgeryField().Match(page);
        var all = new Dictionary<string, string>(fields);
        if (token.Success)
        {
            all[WebUtility.HtmlDecode(token.Groups[1].Value)] = WebUtility.HtmlDecode(token.Groups[2].Value);
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, postUrl) { Content = new FormUrlEncodedContent(all) };
        return await SendAsync(request);
    }

    /// <summary>A raw request (JSON bodies, custom headers) that still carries and records cookies.</summary>
    public async Task<(HttpResponseMessage Response, string Body)> PostAsync(string url, HttpContent content, Dictionary<string, string>? headers = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = content };
        foreach (var (name, value) in headers ?? [])
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        return await SendAsync(request);
    }

    private async Task<(HttpResponseMessage Response, string Body)> SendAsync(HttpRequestMessage request)
    {
        if (_cookies.Count > 0)
        {
            request.Headers.TryAddWithoutValidation("Cookie", string.Join("; ", _cookies.Select(c => $"{c.Key}={c.Value}")));
        }

        var response = await _http.SendAsync(request);
        if (response.Headers.TryGetValues("Set-Cookie", out var setCookies))
        {
            foreach (var header in setCookies)
            {
                var pair = header.Split(';', 2)[0];
                var eq = pair.IndexOf('=', StringComparison.Ordinal);
                if (eq <= 0)
                {
                    continue;
                }

                var value = pair[(eq + 1)..];
                if (value.Length == 0 || header.Contains("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase))
                {
                    _cookies.Remove(pair[..eq]);
                }
                else
                {
                    _cookies[pair[..eq]] = value;
                }
            }
        }

        return (response, await response.Content.ReadAsStringAsync());
    }

    [GeneratedRegex("<input type=\"hidden\" name=\"([^\"]+)\" value=\"([^\"]+)\">")]
    private static partial Regex AntiforgeryField();
}
