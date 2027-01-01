using FlowLedger.Application.Features.Integrations.Hosts;
using FlowLedger.Application.Features.Integrations.Plugins;
using FlowLedger.Infrastructure.Persistence;
using FlowLedger.Infrastructure.Persistence.Entities;
using FlowLedger.Infrastructure.TenantDirectory;
using FlowLedger.Infrastructure.Tests.Helpers;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace FlowLedger.Infrastructure.Tests.TenantDirectory;

/// <summary>
/// The hosted-mode host allowlist against a real Postgres: one global decision per (plugin, host) in the directory, one request row per
/// tenant in the ledger, official descriptor hosts that never need a row, and the per-tenant abuse limits.
/// </summary>
[Collection("Integration")]
public sealed class IntegrationHostStoreTests(IntegrationTestFixture fixture) : IAsyncLifetime
{
    private const string Plugin = "invoice-ninja";

    public async Task InitializeAsync() => await fixture.ResetAsync();
    public Task DisposeAsync() => Task.CompletedTask;

    private sealed class MutableClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Plugged(PluginDescriptor descriptor) : IIntegrationPlugin
    {
        public PluginDescriptor Descriptor { get; } = descriptor;
    }

    private static readonly IPluginRegistry Registry = new PluginRegistry(
    [
        new Plugged(new PluginDescriptor(Plugin, "Invoice Ninja", PluginAuthKind.ApiToken, PluginCapabilities.None, "InvoiceNinja-", "invoice-ninja", ["https://invoicing.co"], true)),
        new Plugged(new PluginDescriptor("other", "Other", PluginAuthKind.ApiToken, PluginCapabilities.None, "Other-", "other", ["not a url"], true)),
    ]);

    private sealed class Harness(DirectoryDb directory, IntegrationTestFixture fixture, MutableClock clock) : IAsyncDisposable
    {
        private readonly List<FlowLedgerDbContext> _contexts = [];

        public DirectoryDb Directory { get; } = directory;
        public MutableClock Clock { get; } = clock;

        public DirectoryIntegrationHostStore For(TestTenantContext tenant)
        {
            var ctx = fixture.CreateProductionStyleContext(tenant);
            _contexts.Add(ctx);
            return new DirectoryIntegrationHostStore(Directory, ctx, tenant, Registry, Clock);
        }

        /// <summary>The operator side: no tenant. Only the global methods are valid here.</summary>
        public DirectoryIntegrationHostStore Operator() => For(new TestTenantContext(Guid.Empty));

        public async Task<int> HostRowsAsync()
        {
            await using var db = Directory.Create();
            return await db.IntegrationHosts.CountAsync();
        }

        public async Task<int> RequestRowsAsync(TestTenantContext? tenant = null)
        {
            await using var ctx = fixture.CreateDbContext(tenant);
            return await ctx.Set<IntegrationHostRequest>().CountAsync();
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var ctx in _contexts)
            {
                await ctx.DisposeAsync();
            }
        }
    }

    private async Task<Harness> NewAsync()
    {
        var name = "hosts_" + Guid.NewGuid().ToString("N");
        await using (var admin = new NpgsqlConnection(fixture.ConnectionString))
        {
            await admin.OpenAsync();
            await using var create = new NpgsqlCommand($"CREATE DATABASE {name}", admin);
            await create.ExecuteNonQueryAsync();
        }

        var directory = new DirectoryDb(new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { Database = name, Pooling = false }.ConnectionString);
        await using (var ctx = directory.Create())
        {
            await ctx.Database.MigrateAsync();
        }

        return new Harness(directory, fixture, new MutableClock(new DateTimeOffset(2026, 12, 31, 12, 0, 0, TimeSpan.Zero)));
    }

    private static string Host(int i) => $"https://billing{i}.example.com";

    [DockerFact]
    public async Task Official_host_is_approved_without_row()
    {
        await using var h = await NewAsync();
        var tenant = TestTenantContext.New();
        var store = h.For(tenant);

        var found = await store.FindAsync(Plugin, "HTTPS://Invoicing.Co./", CancellationToken.None);
        found.Should().NotBeNull();
        found!.Status.Should().Be(HostStatus.Official);
        found.Host.Should().Be("https://invoicing.co");
        found.PluginId.Should().Be(Plugin);

        var requested = await store.RequestAsync(Plugin, "https://invoicing.co", CancellationToken.None);
        requested.Status.Should().Be(HostStatus.Official);

        (await h.HostRowsAsync()).Should().Be(0);
        (await h.RequestRowsAsync()).Should().Be(0);

        // A lookalike is not official, and nobody has asked for it.
        (await store.FindAsync(Plugin, "https://invoicing.co.evil.com", CancellationToken.None)).Should().BeNull();
        // Official hosts are per plugin.
        (await store.FindAsync("other", "https://invoicing.co", CancellationToken.None)).Should().BeNull();
    }

    [DockerFact]
    public async Task Official_host_cannot_be_decided()
    {
        await using var h = await NewAsync();
        var op = h.Operator();

        foreach (var status in new[] { HostStatus.Approved, HostStatus.Rejected, HostStatus.Revoked })
        {
            var act = () => op.DecideAsync(Plugin, "https://INVOICING.co", status, "no", CancellationToken.None);
            await act.Should().ThrowAsync<InvalidOperationException>();
        }

        // Nor can anything be made Official by an operator.
        var promote = () => op.DecideAsync(Plugin, Host(1), HostStatus.Official, null, CancellationToken.None);
        await promote.Should().ThrowAsync<ArgumentException>();

        (await h.HostRowsAsync()).Should().Be(0);
        (await op.FindAsync(Plugin, "https://invoicing.co", CancellationToken.None))!.Status.Should().Be(HostStatus.Official);
    }

    [DockerFact]
    public async Task Two_tenants_requesting_same_host_share_one_decision()
    {
        await using var h = await NewAsync();
        var a = TestTenantContext.New();
        var b = TestTenantContext.New();
        var storeA = h.For(a);
        var storeB = h.For(b);

        var results = await Task.WhenAll(
            storeA.RequestAsync(Plugin, "https://Billing.Example.com/app", CancellationToken.None),
            storeB.RequestAsync(Plugin, "https://billing.example.com.", CancellationToken.None));
        results.Should().OnlyContain(d => d.Status == HostStatus.Pending && d.Host == "https://billing.example.com");

        // Asking again is idempotent: no new rows, same decision.
        (await storeA.RequestAsync(Plugin, "https://billing.example.com", CancellationToken.None)).Status.Should().Be(HostStatus.Pending);

        (await h.HostRowsAsync()).Should().Be(1);
        (await h.RequestRowsAsync()).Should().Be(2);
        (await h.RequestRowsAsync(a)).Should().Be(1);
        (await h.RequestRowsAsync(b)).Should().Be(1);

        var op = h.Operator();
        (await op.PendingAsync(CancellationToken.None)).Should().ContainSingle(d => d.Host == "https://billing.example.com");

        await op.DecideAsync(Plugin, "https://billing.example.com", HostStatus.Approved, "Fingerprint ok", CancellationToken.None);

        var found = await storeB.FindAsync(Plugin, "https://billing.example.com", CancellationToken.None);
        found!.Status.Should().Be(HostStatus.Approved);
        found.Reason.Should().Be("Fingerprint ok");
        found.DecidedAt.Should().Be(h.Clock.Now);
        (await storeA.MineAsync(Plugin, CancellationToken.None)).Should().ContainSingle().Which.Status.Should().Be(HostStatus.Approved);
        (await storeB.MineAsync(Plugin, CancellationToken.None)).Should().ContainSingle().Which.Status.Should().Be(HostStatus.Approved);
        (await op.PendingAsync(CancellationToken.None)).Should().BeEmpty();
        (await h.HostRowsAsync()).Should().Be(1);
    }

    [DockerFact]
    public async Task Pending_cap_is_enforced()
    {
        await using var h = await NewAsync();
        var tenant = TestTenantContext.New();
        var store = h.For(tenant);

        for (var i = 0; i < IntegrationHostLimits.MaxPendingPerTenant; i++)
        {
            (await store.RequestAsync(Plugin, Host(i), CancellationToken.None)).Status.Should().Be(HostStatus.Pending);
        }

        var act = () => store.RequestAsync(Plugin, Host(99), CancellationToken.None);
        (await act.Should().ThrowAsync<PluginValidationException>()).Which.Field.Should().Be("baseUrl");

        // The refused request left nothing behind, globally or for the tenant.
        (await h.HostRowsAsync()).Should().Be(IntegrationHostLimits.MaxPendingPerTenant);
        (await h.RequestRowsAsync(tenant)).Should().Be(IntegrationHostLimits.MaxPendingPerTenant);

        // Re-asking for a host already requested is not a new request and is not capped.
        (await store.RequestAsync(Plugin, Host(0), CancellationToken.None)).Status.Should().Be(HostStatus.Pending);

        // The cap is per tenant: another tenant can still ask.
        (await h.For(TestTenantContext.New()).RequestAsync(Plugin, Host(99), CancellationToken.None)).Status.Should().Be(HostStatus.Pending);

        // Once one is decided, the tenant has room again.
        await h.Operator().DecideAsync(Plugin, Host(0), HostStatus.Approved, null, CancellationToken.None);
        (await store.RequestAsync(Plugin, Host(5), CancellationToken.None)).Status.Should().Be(HostStatus.Pending);
    }

    [DockerFact]
    public async Task A_tenant_at_the_pending_cap_can_still_look_up_a_host_that_is_not_pending()
    {
        await using var h = await NewAsync();
        var tenant = TestTenantContext.New();
        var store = h.For(tenant);
        var op = h.Operator();

        // Hosts other tenants asked for and the operator already decided.
        foreach (var (i, status) in new[] { (90, HostStatus.Approved), (91, HostStatus.Rejected), (92, HostStatus.Revoked) })
        {
            await h.For(TestTenantContext.New()).RequestAsync(Plugin, Host(i), CancellationToken.None);
            await op.DecideAsync(Plugin, Host(i), status, null, CancellationToken.None);
        }

        await h.For(TestTenantContext.New()).RequestAsync(Plugin, Host(93), CancellationToken.None);   // someone else's, still pending
        for (var i = 0; i < IntegrationHostLimits.MaxPendingPerTenant; i++)
        {
            await store.RequestAsync(Plugin, Host(i), CancellationToken.None);
        }

        // At the pending cap: a decided host is answered (and recorded as this tenant's request), it does not add a pending one.
        (await store.RequestAsync(Plugin, Host(90), CancellationToken.None)).Status.Should().Be(HostStatus.Approved);
        (await store.RequestAsync(Plugin, Host(91), CancellationToken.None)).Status.Should().Be(HostStatus.Rejected);
        (await store.RequestAsync(Plugin, Host(92), CancellationToken.None)).Status.Should().Be(HostStatus.Revoked);
        (await store.RequestAsync(Plugin, "https://invoicing.co", CancellationToken.None)).Status.Should().Be(HostStatus.Official);
        (await h.RequestRowsAsync(tenant)).Should().Be(IntegrationHostLimits.MaxPendingPerTenant + 3, "official hosts never get a request row");

        // A host that is still pending (new, or pending for someone else) is capped.
        var pendingElsewhere = () => store.RequestAsync(Plugin, Host(93), CancellationToken.None);
        (await pendingElsewhere.Should().ThrowAsync<PluginValidationException>()).Which.Field.Should().Be("baseUrl");
        var brandNew = () => store.RequestAsync(Plugin, Host(94), CancellationToken.None);
        (await brandNew.Should().ThrowAsync<PluginValidationException>()).Which.Field.Should().Be("baseUrl");
    }

    [DockerFact]
    public async Task Looking_up_a_decided_host_still_counts_toward_the_daily_cap()
    {
        await using var h = await NewAsync();
        var tenant = TestTenantContext.New();
        var store = h.For(tenant);
        var op = h.Operator();
        for (var i = 0; i < IntegrationHostLimits.MaxRequestsPerTenantPerDay + 1; i++)
        {
            await h.For(TestTenantContext.New()).RequestAsync(Plugin, Host(i), CancellationToken.None);
            await op.DecideAsync(Plugin, Host(i), HostStatus.Approved, null, CancellationToken.None);
        }

        for (var i = 0; i < IntegrationHostLimits.MaxRequestsPerTenantPerDay; i++)
        {
            (await store.RequestAsync(Plugin, Host(i), CancellationToken.None)).Status.Should().Be(HostStatus.Approved);
        }

        var act = () => store.RequestAsync(Plugin, Host(IntegrationHostLimits.MaxRequestsPerTenantPerDay), CancellationToken.None);
        (await act.Should().ThrowAsync<PluginValidationException>()).Which.Field.Should().Be("baseUrl");
        (await store.RequestAsync(Plugin, Host(0), CancellationToken.None)).Status.Should().Be(HostStatus.Approved, "asking again is not a new request");
    }

    [DockerFact]
    public async Task Daily_cap_is_enforced()
    {
        await using var h = await NewAsync();
        var tenant = TestTenantContext.New();
        var store = h.For(tenant);
        var op = h.Operator();

        for (var i = 0; i < IntegrationHostLimits.MaxRequestsPerTenantPerDay; i++)
        {
            await store.RequestAsync(Plugin, Host(i), CancellationToken.None);
            await op.DecideAsync(Plugin, Host(i), HostStatus.Rejected, "Not Invoice Ninja", CancellationToken.None);   // keep the pending count low
        }

        var act = () => store.RequestAsync(Plugin, Host(50), CancellationToken.None);
        (await act.Should().ThrowAsync<PluginValidationException>()).Which.Field.Should().Be("baseUrl");

        h.Clock.Now = h.Clock.Now.AddDays(1).AddMinutes(1);
        (await store.RequestAsync(Plugin, Host(50), CancellationToken.None)).Status.Should().Be(HostStatus.Pending);
    }

    [DockerFact]
    public async Task Tenant_sees_only_own_requests()
    {
        await using var h = await NewAsync();
        var a = TestTenantContext.New();
        var b = TestTenantContext.New();
        await h.For(a).RequestAsync(Plugin, Host(1), CancellationToken.None);
        await h.For(b).RequestAsync(Plugin, Host(2), CancellationToken.None);

        (await h.For(a).MineAsync(Plugin, CancellationToken.None)).Select(d => d.Host).Should().Equal(Host(1));
        (await h.For(b).MineAsync(Plugin, CancellationToken.None)).Select(d => d.Host).Should().Equal(Host(2));
        (await h.For(a).MineAsync("other", CancellationToken.None)).Should().BeEmpty();

        // The ledger rows are tenant-filtered: B cannot read A's request.
        await using (var read = fixture.CreateDbContext(b))
        {
            (await read.Set<IntegrationHostRequest>().Select(r => r.Host).ToListAsync()).Should().Equal(Host(2));
        }

        // The operator queue is global.
        (await h.Operator().PendingAsync(CancellationToken.None)).Select(d => d.Host).Should().BeEquivalentTo([Host(1), Host(2)]);
    }

    [DockerFact]
    public async Task Rejected_host_is_not_reopened_by_a_new_request()
    {
        await using var h = await NewAsync();
        await h.For(TestTenantContext.New()).RequestAsync(Plugin, Host(1), CancellationToken.None);
        await h.Operator().DecideAsync(Plugin, Host(1), HostStatus.Rejected, "Phishing", CancellationToken.None);

        var again = await h.For(TestTenantContext.New()).RequestAsync(Plugin, Host(1), CancellationToken.None);

        again.Status.Should().Be(HostStatus.Rejected);
        again.Reason.Should().Be("Phishing");
        (await h.Operator().PendingAsync(CancellationToken.None)).Should().BeEmpty();
    }

    [DockerFact]
    public async Task Probe_result_is_kept_on_the_global_row_and_shown_in_every_view()
    {
        await using var h = await NewAsync();
        var tenant = TestTenantContext.New();
        await h.For(tenant).RequestAsync(Plugin, Host(1), CancellationToken.None);
        h.Clock.Now = h.Clock.Now.AddMinutes(1);

        var probe = new HostProbeResult(true, true, true, false, "The server answered (HTTP 404), but not like this plugin's server.");
        await h.Operator().RecordProbeAsync(Plugin, "HTTPS://Billing1.Example.com./x", probe, CancellationToken.None);

        var pending = (await h.Operator().PendingAsync(CancellationToken.None)).Should().ContainSingle().Subject;
        pending.Probe.Should().Be(probe);
        pending.ProbedAt.Should().Be(h.Clock.Now);
        (await h.For(tenant).MineAsync(Plugin, CancellationToken.None)).Single().Probe.Should().Be(probe);
        (await h.Operator().FindAsync(Plugin, Host(1), CancellationToken.None))!.Probe.Should().Be(probe);

        // No row for an official or never-requested host: recording is a no-op and creates none.
        await h.Operator().RecordProbeAsync(Plugin, "https://invoicing.co", probe, CancellationToken.None);
        await h.Operator().RecordProbeAsync(Plugin, Host(2), probe, CancellationToken.None);
        await h.Operator().RecordProbeAsync(Plugin, "not a url", probe, CancellationToken.None);
        (await h.HostRowsAsync()).Should().Be(1);
    }

    [DockerFact]
    public async Task Automatic_approval_only_moves_a_host_that_is_still_pending()
    {
        await using var h = await NewAsync();
        var op = h.Operator();
        foreach (var i in new[] { 1, 2, 3 })
        {
            await h.For(TestTenantContext.New()).RequestAsync(Plugin, Host(i), CancellationToken.None);
        }

        await op.DecideAsync(Plugin, Host(2), HostStatus.Revoked, "Phishing", CancellationToken.None);
        await op.DecideAsync(Plugin, Host(3), HostStatus.Rejected, "Not Invoice Ninja", CancellationToken.None);

        (await op.ApproveIfPendingAsync(Plugin, "HTTPS://Billing1.Example.com./x", "auto", CancellationToken.None)).Should().BeTrue();
        (await op.ApproveIfPendingAsync(Plugin, Host(2), "auto", CancellationToken.None)).Should().BeFalse();
        (await op.ApproveIfPendingAsync(Plugin, Host(3), "auto", CancellationToken.None)).Should().BeFalse();
        (await op.ApproveIfPendingAsync(Plugin, Host(1), "again", CancellationToken.None)).Should().BeFalse("already approved");
        (await op.ApproveIfPendingAsync(Plugin, Host(9), "auto", CancellationToken.None)).Should().BeFalse("never requested: no row is created");
        (await op.ApproveIfPendingAsync(Plugin, "https://invoicing.co", "auto", CancellationToken.None)).Should().BeFalse("official hosts are never stored");
        (await op.ApproveIfPendingAsync(Plugin, "not a url", "auto", CancellationToken.None)).Should().BeFalse();

        var approved = (await op.FindAsync(Plugin, Host(1), CancellationToken.None))!;
        approved.Status.Should().Be(HostStatus.Approved);
        approved.Reason.Should().Be("auto");
        approved.DecidedAt.Should().Be(h.Clock.Now);
        var revoked = (await op.FindAsync(Plugin, Host(2), CancellationToken.None))!;
        revoked.Status.Should().Be(HostStatus.Revoked);
        revoked.Reason.Should().Be("Phishing");
        (await op.FindAsync(Plugin, Host(3), CancellationToken.None))!.Status.Should().Be(HostStatus.Rejected);
        (await h.HostRowsAsync()).Should().Be(3);
    }

    private static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);

    [DockerFact]
    public async Task Only_one_submitter_claims_a_probe_until_its_result_and_the_cooldown_pass()
    {
        await using var h = await NewAsync();
        await h.For(TestTenantContext.New()).RequestAsync(Plugin, Host(1), CancellationToken.None);
        var op = h.Operator();

        var claims = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => h.Operator().TryClaimProbeAsync(Plugin, Host(1), Cooldown, Lease, CancellationToken.None)));

        claims.Count(c => c is not null).Should().Be(1, "one atomic claim per host, however many submit at once");
        (await op.FindAsync(Plugin, Host(1), CancellationToken.None))!.ProbeInProgress.Should().BeTrue();
        h.Clock.Now = h.Clock.Now.AddSeconds(5);
        await op.RecordProbeAsync(Plugin, Host(1), new HostProbeResult(true, true, true, false, "not it"), CancellationToken.None);
        (await op.FindAsync(Plugin, Host(1), CancellationToken.None))!.ProbeInProgress.Should().BeFalse("recording the result ends the claim");
        (await op.TryClaimProbeAsync(Plugin, Host(1), Cooldown, Lease, CancellationToken.None)).Should().BeNull("the cooldown follows the recorded probe");

        h.Clock.Now = h.Clock.Now.Add(Cooldown).AddSeconds(1);
        (await op.TryClaimProbeAsync(Plugin, Host(1), Cooldown, Lease, CancellationToken.None)).Should().NotBeNull();

        await op.DecideAsync(Plugin, Host(1), HostStatus.Rejected, null, CancellationToken.None);
        h.Clock.Now = h.Clock.Now.Add(Cooldown).AddSeconds(1);
        (await op.TryClaimProbeAsync(Plugin, Host(1), Cooldown, Lease, CancellationToken.None)).Should().BeNull("only a pending host is probed");
        (await op.TryClaimProbeAsync(Plugin, Host(9), Cooldown, Lease, CancellationToken.None)).Should().BeNull("never requested: no row");
        (await op.TryClaimProbeAsync(Plugin, "https://invoicing.co", Cooldown, Lease, CancellationToken.None)).Should().BeNull("official hosts are never probed");
    }

    [DockerFact]
    public async Task An_abandoned_probe_claim_expires_and_a_released_one_frees_the_host_at_once()
    {
        await using var h = await NewAsync();
        await h.For(TestTenantContext.New()).RequestAsync(Plugin, Host(1), CancellationToken.None);
        var op = h.Operator();
        (await op.TryClaimProbeAsync(Plugin, Host(1), Cooldown, Lease, CancellationToken.None)).Should().NotBeNull();

        // The claimer died: nobody else probes until the lease runs out.
        h.Clock.Now = h.Clock.Now.Add(Lease).AddSeconds(-1);
        (await op.TryClaimProbeAsync(Plugin, Host(1), Cooldown, Lease, CancellationToken.None)).Should().BeNull();
        h.Clock.Now = h.Clock.Now.AddSeconds(2);
        var second = await op.TryClaimProbeAsync(Plugin, Host(1), Cooldown, Lease, CancellationToken.None);
        second.Should().NotBeNull("an expired lease can be taken over");

        // A probe that failed releases its claim; releasing an older claim never clears a newer one.
        await op.ReleaseProbeAsync(Plugin, Host(1), second!.Value.AddSeconds(-30), CancellationToken.None);
        (await op.TryClaimProbeAsync(Plugin, Host(1), Cooldown, Lease, CancellationToken.None)).Should().BeNull();
        await op.ReleaseProbeAsync(Plugin, Host(1), second.Value, CancellationToken.None);
        (await op.TryClaimProbeAsync(Plugin, Host(1), Cooldown, Lease, CancellationToken.None)).Should().NotBeNull();
    }

    [DockerFact]
    public async Task Invalid_hosts_are_refused_with_a_field_error()
    {
        await using var h = await NewAsync();
        var store = h.For(TestTenantContext.New());

        foreach (var bad in new[] { "http://billing.example.com", "https://127.0.0.1", "https://invoicing.co@evil.com", "https://nas.local", "https://invoi\u200Dcing.co", "https://evil.com\uFF20invoicing.co" })
        {
            var act = () => store.RequestAsync(Plugin, bad, CancellationToken.None);
            (await act.Should().ThrowAsync<PluginValidationException>()).Which.Field.Should().Be("baseUrl");
            (await store.FindAsync(Plugin, bad, CancellationToken.None)).Should().BeNull();
        }

        var unknown = () => store.RequestAsync("nope", Host(1), CancellationToken.None);
        await unknown.Should().ThrowAsync<PluginValidationException>();
        (await h.HostRowsAsync()).Should().Be(0);
        (await h.RequestRowsAsync()).Should().Be(0);
    }
}
