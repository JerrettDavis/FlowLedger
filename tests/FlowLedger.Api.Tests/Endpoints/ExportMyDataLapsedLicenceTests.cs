using System.Net;
using FlowLedger.Api.Endpoints;
using FlowLedger.Application.Features.Billing;
using FlowLedger.Application.Features.DataSafety;
using FlowLedger.SharedKernel;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace FlowLedger.Api.Tests.Endpoints;

/// <summary>#316: with billing Enabled and no active licence a plan-gated route is refused (403), yet the self-service export still answers 200: people are never locked out of their own data.</summary>
public sealed class ExportMyDataLapsedLicenceTests
{
    [RequiresFeature("tax.estimator")]
    private static class GatedHost;

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class FixedLicence(LicenceRecord? licence) : ILicenceProvider
    {
        public LicenceRecord? Current() => licence;
    }

    private sealed class Tenant : ITenantContext
    {
        public Guid TenantId { get; } = Guid.NewGuid();

        public Guid UserId { get; } = Guid.NewGuid();
    }

    private sealed class Archive : IDataArchive
    {
        public Task<string> ExportAsync(Guid? onlyTenant, CancellationToken ct = default)
        {
            var path = Path.Combine(Path.GetTempPath(), $"fl-export-test-{Guid.NewGuid():N}.zip");
            File.WriteAllBytes(path, [0x50, 0x4B, 0x05, 0x06, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]);
            return Task.FromResult(path);
        }

        public Task<DataImportOutcome> ImportAsync(Stream zip, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private static readonly DateTimeOffset Now = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task No_active_licence_blocks_gated_features_but_never_the_export()
    {
        var options = new BillingOptions
        {
            Mode = BillingMode.Enabled,
            AppReleaseTrain = "2026.1",
            Trains = [new TrainReleaseOptions { Train = "2026.1", ReleasedOn = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero) }],
            BasePlan = new PlanOptions { Name = "Base", MonthlyPrice = 5m, Features = ["tax.estimator"] },
            Licence = new LicenceBillingOptions { AccrualMode = LicenceAccrualMode.Monthly, MonthsPerTrain = 12 },
        };

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<IEntitlementService>(new EntitlementService(options, new FixedLicence(null), new FixedTime(Now)));
        builder.Services.AddSingleton<ITenantContext, Tenant>();
        builder.Services.AddSingleton<IDataArchive, Archive>();
        builder.Services.AddSingleton<ExportMyAccountDataHandler>();
        builder.Services.AddSingleton(new FlowLedger.Application.Features.Users.AccountLifecycleOptions(false, 30));
        builder.Services.AddSingleton(new FlowLedger.Application.Features.Users.GetAccountDeletionStatusHandler(null!));
        builder.Services.AddSingleton(new FlowLedger.Application.Features.Users.CancelAccountDeletionHandler(null!)); // bound only, never invoked: the lifecycle is off
        builder.Services.AddSingleton(new FlowLedger.Application.Features.Users.DeleteMyDataHandler(null!, null!)); // only bound for the delete route, never invoked here
        var app = builder.Build();
        app.MapGroup("/gated").RequireFeatureOf(typeof(GatedHost)).MapGet("/ping", () => Results.Ok("pong"));
        app.MapPrivacyEndpoints();
        await app.StartAsync();
        var client = app.GetTestClient();

        (await client.GetAsync("/gated/ping")).StatusCode.Should().Be(HttpStatusCode.Forbidden, "control: no active licence, so plan-gated features are refused");

        var export = await client.GetAsync("/api/account/export");
        export.StatusCode.Should().Be(HttpStatusCode.OK);
        export.Content.Headers.ContentType!.MediaType.Should().Be("application/zip");
    }
}
