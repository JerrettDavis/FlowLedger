using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;

namespace FlowLedger.Api.Tests.Security;

/// <summary>#322: /ready names the non-Healthy check(s) when the caller asks for JSON; the plain-text status body stays the default.</summary>
public sealed class ReadinessResponseWriterTests
{
    private static HealthReport Report() => new(
        new Dictionary<string, HealthReportEntry>
        {
            ["postgres"] = new(HealthStatus.Healthy, "ok", TimeSpan.Zero, null, null),
            ["protection-state"] = new(HealthStatus.Degraded, "accounts.name holds encrypted values (secret detail)", TimeSpan.Zero, new InvalidOperationException("boom"), null),
        },
        TimeSpan.Zero);

    private static async Task<(DefaultHttpContext Ctx, string Body)> WriteAsync(string? accept)
    {
        var ctx = new DefaultHttpContext();
        if (accept is not null)
        {
            ctx.Request.Headers.Accept = accept;
        }

        ctx.Response.Body = new MemoryStream();
        await Extensions.WriteReadinessResponseAsync(ctx, Report());
        ctx.Response.Body.Position = 0;
        return (ctx, await new StreamReader(ctx.Response.Body).ReadToEndAsync());
    }

    [Fact]
    public async Task Default_response_is_the_plain_text_status()
    {
        var (ctx, body) = await WriteAsync(null);

        body.Should().Be("Degraded");
        ctx.Response.ContentType.Should().StartWith("text/plain");
    }

    [Fact]
    public async Task Json_accept_names_each_check_with_its_status_but_not_the_description_or_exception()
    {
        var (ctx, body) = await WriteAsync("application/json");

        ctx.Response.ContentType.Should().StartWith("application/json");
        using var doc = JsonDocument.Parse(body);
        doc.RootElement.GetProperty("status").GetString().Should().Be("Degraded");
        var checks = doc.RootElement.GetProperty("checks").EnumerateArray().ToDictionary(
            c => c.GetProperty("name").GetString()!, c => c.GetProperty("status").GetString());
        checks.Should().BeEquivalentTo(new Dictionary<string, string?> { ["postgres"] = "Healthy", ["protection-state"] = "Degraded" });
        body.Should().NotContain("secret detail").And.NotContain("boom", "the anonymous endpoint must not leak descriptions or exceptions");
    }
}
