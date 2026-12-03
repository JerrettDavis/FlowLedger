using System.Security.Cryptography;
using FlowLedger.Application.Features.Billing;
using FlowLedger.Infrastructure.TenantDirectory;
using FlowLedger.Infrastructure.Tests.Helpers;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace FlowLedger.Infrastructure.Tests.Billing;

/// <summary>
/// ADR 0024 B3 against a real Postgres: connectivity metering is idempotent, keyed on the directory tenant reference only (no personal
/// data), counts a tenant once per provider per UTC month, and feeds the operator margin report at the 49/50/51 active-user boundary.
/// </summary>
[Collection("Integration")]
public sealed class DirectoryUsageStoreTests(IntegrationTestFixture fixture)
{
    private static DateTimeOffset D(int y, int m, int d) => new(y, m, d, 0, 0, 0, TimeSpan.Zero);

    private sealed class MutableClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed record Harness(DirectoryDb Directory, DirectoryUsageStore Store, MutableClock Clock, HmacLedgerTenantIdDeriver Deriver)
    {
        public Guid AddTenant()
        {
            var tenantRef = Guid.NewGuid();
            var ledgerId = Guid.NewGuid();
            using var db = Directory.Create();
            db.Tenants.Add(new DirectoryTenantRecord { TenantRef = tenantRef, LegacyTenantId = ledgerId, CreatedUtc = Clock.Now });
            db.SaveChanges();
            return ledgerId;
        }

        public Guid RefOf(Guid ledgerId)
        {
            using var db = Directory.Create();
            return db.Tenants.Single(t => t.LegacyTenantId == ledgerId).TenantRef;
        }
    }

    private async Task<Harness> NewAsync(DateTimeOffset? now = null)
    {
        var name = "usage_" + Guid.NewGuid().ToString("N");
        await using (var admin = new NpgsqlConnection(fixture.ConnectionString))
        {
            await admin.OpenAsync();
            await using var create = new NpgsqlCommand($"CREATE DATABASE {name}", admin);
            await create.ExecuteNonQueryAsync();
        }

        var cs = new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { Database = name, Pooling = false }.ConnectionString;
        var directory = new DirectoryDb(cs);
        await using (var ctx = directory.Create())
        {
            await ctx.Database.MigrateAsync();
        }

        var clock = new MutableClock(now ?? D(2026, 3, 10));
        var deriver = new HmacLedgerTenantIdDeriver(RandomNumberGenerator.GetBytes(32));
        return new Harness(directory, new DirectoryUsageStore(directory, new DirectoryTenantRefResolver(directory, deriver, clock), clock), clock, deriver);
    }

    private static async Task<int> RowsAsync(Harness h)
    {
        await using var db = h.Directory.Create();
        return await db.UsageSnapshots.CountAsync();
    }

    [DockerFact]
    public async Task Recording_the_same_tenant_provider_and_month_again_is_a_no_op()
    {
        var h = await NewAsync();
        var tenant = h.AddTenant();

        await h.Store.RecordActiveAsync(tenant, "Quiltt", D(2026, 3, 10), default);
        await h.Store.RecordActiveAsync(tenant, "Quiltt", D(2026, 3, 28), default);
        await h.Store.RecordActiveAsync(tenant, "quiltt", D(2026, 3, 31), default);

        (await RowsAsync(h)).Should().Be(1);
    }

    [DockerFact]
    public async Task A_second_process_recording_the_same_usage_does_not_duplicate_it()
    {
        var h = await NewAsync();
        var tenant = h.AddTenant();
        // A fresh store has an empty per-process memo, like a restarted host or the Worker next to the API.
        var other = new DirectoryUsageStore(h.Directory, new DirectoryTenantRefResolver(h.Directory, h.Deriver, h.Clock), h.Clock);

        await h.Store.RecordActiveAsync(tenant, "Quiltt", D(2026, 3, 10), default);
        await other.RecordActiveAsync(tenant, "Quiltt", D(2026, 3, 11), default);

        (await RowsAsync(h)).Should().Be(1);
    }

    [DockerFact]
    public async Task A_new_month_or_a_new_provider_is_a_new_row_and_the_month_boundary_is_UTC()
    {
        var h = await NewAsync();
        var tenant = h.AddTenant();

        await h.Store.RecordActiveAsync(tenant, "Quiltt", new DateTimeOffset(2026, 3, 31, 23, 59, 59, TimeSpan.Zero), default);
        await h.Store.RecordActiveAsync(tenant, "Quiltt", new DateTimeOffset(2026, 3, 31, 23, 59, 59, TimeSpan.FromHours(-5)), default);   // is April 1 in UTC
        await h.Store.RecordActiveAsync(tenant, "SimpleFIN", D(2026, 3, 5), default);

        var usage = await h.Store.ReadUsageAsync(new DateOnly(2026, 3, 1), new DateOnly(2026, 4, 1), default);
        usage.Select(u => (u.Month, u.Provider, u.ActiveTenants)).Should().BeEquivalentTo(
        [
            (new DateOnly(2026, 3, 1), "quiltt", 1),
            (new DateOnly(2026, 4, 1), "quiltt", 1),
            (new DateOnly(2026, 3, 1), "simplefin", 1),
        ]);
    }

    [DockerFact]
    public async Task A_tenant_missing_from_the_directory_is_not_recorded_and_does_not_fail()
    {
        var h = await NewAsync();

        await h.Store.RecordActiveAsync(Guid.NewGuid(), "Quiltt", D(2026, 3, 10), default);

        (await RowsAsync(h)).Should().Be(0);
    }

    [DockerFact]
    public async Task The_snapshot_row_carries_no_personal_data_only_the_opaque_tenant_ref_provider_and_month()
    {
        var h = await NewAsync();
        var tenant = h.AddTenant();
        await h.Store.RecordActiveAsync(tenant, "Quiltt", D(2026, 3, 10), default);

        await using var db = h.Directory.Create();
        var columns = new List<string>();
        await db.Database.OpenConnectionAsync();
        await using (var cmd = new NpgsqlCommand(
            "SELECT column_name FROM information_schema.columns WHERE table_schema = 'directory' AND table_name = 'usage_snapshots' ORDER BY column_name",
            (NpgsqlConnection)db.Database.GetDbConnection()))
        await using (var reader = await cmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                columns.Add(reader.GetString(0));
            }
        }

        columns.Should().BeEquivalentTo("first_active_utc", "month", "provider", "tenant_ref");
        var row = await db.UsageSnapshots.AsNoTracking().SingleAsync();
        row.TenantRef.Should().Be(h.RefOf(tenant)).And.NotBe(tenant, "the ledger tenant id must never be stored here");
    }

    [DockerFact]
    public async Task The_margin_report_over_stored_usage_crosses_the_Quiltt_included_user_boundary_at_51()
    {
        var h = await NewAsync(D(2026, 3, 20));
        var options = BillingDefaults();
        var service = new ConnectivityMarginService(options, h.Store, h.Clock);

        foreach (var users in new[] { 49, 50, 51 })
        {
            var month = new DateTimeOffset(2026, users - 48, 10, 0, 0, 0, TimeSpan.Zero);   // Jan, Feb, Mar
            for (var i = 0; i < users; i++)
            {
                await h.Store.RecordActiveAsync(h.AddTenant(), "Quiltt", month, default);
            }
        }

        var report = await service.BuildAsync(new DateOnly(2026, 1, 1), new DateOnly(2026, 3, 1), default);

        report.Months.Select(m => (m.Month, m.ActiveUsers, m.ProviderCost)).Should().Equal(("2026-01", 49, 100m), ("2026-02", 50, 100m), ("2026-03", 51, 102m));
    }

    [DockerFact]
    public async Task Revenue_comes_from_stored_paid_periods_and_each_tenants_add_ons()
    {
        var h = await NewAsync(D(2026, 3, 20));
        var paying = h.AddTenant();
        var lapsed = h.AddTenant();
        await using (var db = h.Directory.Create())
        {
            db.Subscriptions.Add(new DirectorySubscriptionRecord
            {
                StripeSubscriptionId = "sub_a",
                TenantRef = h.RefOf(paying),
                StripeCustomerId = "cus_a",
                Status = "active",
                AddOnIds = ["plus"],
                Connectivity = true,
                UpdatedUtc = h.Clock.Now,
            });
            db.Licences.Add(new DirectoryLicenceRecord { Id = Guid.NewGuid(), TenantRef = h.RefOf(paying), StripeSubscriptionId = "sub_a", PeriodStart = D(2026, 3, 1), PeriodEnd = D(2026, 4, 1), SourceEventId = "evt_1", CreatedUtc = h.Clock.Now });
            db.Licences.Add(new DirectoryLicenceRecord { Id = Guid.NewGuid(), TenantRef = h.RefOf(lapsed), StripeSubscriptionId = "sub_b", PeriodStart = D(2026, 1, 1), PeriodEnd = D(2026, 2, 1), SourceEventId = "evt_2", CreatedUtc = h.Clock.Now });
            await db.SaveChangesAsync();
        }

        await h.Store.RecordActiveAsync(paying, "Quiltt", D(2026, 3, 12), default);
        var report = await new ConnectivityMarginService(BillingDefaults(), h.Store, h.Clock).BuildAsync(new DateOnly(2026, 2, 1), new DateOnly(2026, 3, 1), default);

        report.Months[0].Month.Should().Be("2026-02");
        report.Months[0].PayingTenants.Should().Be(0);
        report.Months[1].PayingTenants.Should().Be(1);
        report.Months[1].Revenue.Should().Be(5m + 5m + 10m, "base 5 + connectivity 5 for the one active user + the plus add-on 10");
        report.Months[1].ProviderCost.Should().Be(100m, "the plan base is owed even for one user");
    }

    private static BillingOptions BillingDefaults() => new()
    {
        Mode = BillingMode.Enabled,
        BasePlan = new() { Name = "Base", MonthlyPrice = 5m },
        AddOns = [new() { Id = "plus", Name = "Plus", MonthlyPrice = 10m }],
        Connectivity = new() { MonthlyMinimum = 5m, Included = false },
        ProviderCostPlans = [new() { Name = "Quiltt", MonthlyBase = 100m, IncludedActiveUsers = 50, PerAdditionalUser = 2m }],
    };
}
