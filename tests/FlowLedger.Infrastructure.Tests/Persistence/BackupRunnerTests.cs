using FlowLedger.Domain.Aggregates;
using FlowLedger.Domain.ValueObjects;
using FlowLedger.Infrastructure.DataSafety;
using FlowLedger.Infrastructure.Tests.Helpers;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlowLedger.Infrastructure.Tests.Persistence;

[Collection("Integration")]
public sealed class BackupRunnerTests : IAsyncLifetime
{
    private readonly IntegrationTestFixture _fixture;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "fl-bk-" + Guid.NewGuid().ToString("N"));

    public BackupRunnerTests(IntegrationTestFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync()
    {
        await _fixture.ResetAsync();
        var tenantCtx = TestTenantContext.New();
        await using var ctx = _fixture.CreateDbContext(tenantCtx);
        ctx.Accounts.Add(Account.Create(TenantId.From(tenantCtx.TenantId), "Checking", AccountType.Checking, new Money(5m, Currency.Usd), FlowLedger.TestSupport.TestClock.Provider));
        ctx.Accounts.Add(Account.Create(TenantId.From(tenantCtx.TenantId), "Savings, \"main\"", AccountType.Savings, new Money(7m, Currency.Usd), FlowLedger.TestSupport.TestClock.Provider));
        await ctx.SaveChangesAsync();
    }

    public Task DisposeAsync()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }

        return Task.CompletedTask;
    }

    private BackupRunner Runner(string? resticRepo = null, string restic = "restic")
    {
        var settings = new BackupSettings(_root, null, resticRepo, null, restic, 30, true);
        return new BackupRunner(_fixture.ConnectionString, settings, new BackupRunStore(_fixture.ConnectionString), NullLogger.Instance);
    }

    [DockerFact]
    public async Task Backup_creates_verified_snapshot_and_passes_restore_drill()
    {
        var result = await Runner().RunAsync();

        result.Ok.Should().BeTrue(result.Error);
        result.DrillOk.Should().BeTrue();
        result.OffsiteOk.Should().BeNull("no off-site repository is configured");
        result.OffsiteDetail.Should().Contain("No off-site");
        (await DatabaseSnapshotService.VerifyAsync(result.SnapshotDir!)).Ok.Should().BeTrue();

        var recent = await new BackupRunStore(_fixture.ConnectionString).RecentAsync(5);
        recent.Should().NotBeEmpty();
        recent[0].Ok.Should().BeTrue();
    }

    [DockerFact]
    public async Task The_drill_result_is_stored_with_the_run_including_live_counts_and_the_raw_archive_check()
    {
        var objects = Path.Combine(_root, "objects");
        var raw = Path.Combine(objects, "raw", "2026", "11");
        Directory.CreateDirectory(raw);
        var body = "{\"hello\":\"world\"}";
        var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(body)))[..16];
        await File.WriteAllTextAsync(Path.Combine(raw, $"mx-accounts-{hash}.json"), body);
        var settings = new BackupSettings(_root, objects, null, null, "restic", 30, true);

        var result = await new BackupRunner(_fixture.ConnectionString, settings, new BackupRunStore(_fixture.ConnectionString), NullLogger.Instance).RunAsync();

        result.Ok.Should().BeTrue(result.Error);
        var stored = (await new BackupRunStore(_fixture.ConnectionString).RecentAsync(1)).Single().Drill;
        stored.Should().NotBeNull();
        stored!.RawArchiveChecked.Should().BeTrue();
        stored.RawObjectsVerified.Should().Be(1);
        stored.Problems.Should().BeEmpty();
        var accounts = stored.Tables.Single(t => t.Table == "accounts");
        accounts.ExpectedRows.Should().Be(2);
        accounts.RestoredRows.Should().Be(2);
        accounts.LiveRows.Should().Be(2, "the live database still holds both accounts");
        accounts.Ok.Should().BeTrue();
    }

    [DockerFact]
    public async Task A_run_without_a_raw_archive_records_that_it_was_not_checked()
    {
        await Runner().RunAsync();

        var drill = (await new BackupRunStore(_fixture.ConnectionString).RecentAsync(1)).Single().Drill;
        drill.Should().NotBeNull();
        drill!.RawArchiveChecked.Should().BeFalse();
        drill.RawObjectsVerified.Should().Be(0);
    }

    [DockerFact]
    public async Task Failing_offsite_marks_the_run_failed_and_is_recorded()
    {
        var result = await Runner(resticRepo: "/nonexistent/repo", restic: "definitely-not-restic-xyz").RunAsync();

        result.Ok.Should().BeFalse();
        result.OffsiteOk.Should().BeFalse();
        result.Error.Should().Contain("Off-site backup failed");

        var recent = await new BackupRunStore(_fixture.ConnectionString).RecentAsync(1);
        recent[0].Ok.Should().BeFalse();
    }

    [DockerFact]
    public async Task Drill_restores_every_table_with_matching_counts_and_cleans_up()
    {
        var (dir, manifest) = await new DatabaseSnapshotService(_fixture.ConnectionString).CreateAsync(_root, "drill-test");

        var drill = await SnapshotRestoreDrill.RunAsync(_fixture.ConnectionString, dir, "flowledger_drill_test");

        drill.Ok.Should().BeTrue(string.Join("; ", drill.Problems));
        drill.Tables.Single(t => t.Table == "accounts").RestoredRows.Should().Be(2);
        drill.Tables.Should().OnlyContain(t => t.Ok);
        drill.Tables.Should().OnlyContain(t => t.LiveRows != null, "the drill compares each restored table with the live database");
        drill.Tables.Single(t => t.Table == "accounts").LiveRows.Should().Be(2);
        manifest.Tables.Count.Should().BeGreaterThan(5);
    }

    [DockerFact]
    public async Task Drill_refuses_a_tampered_snapshot()
    {
        var (dir, _) = await new DatabaseSnapshotService(_fixture.ConnectionString).CreateAsync(_root, "drill-test");
        await File.AppendAllTextAsync(Path.Combine(dir, "accounts.csv"), "garbage\n");

        var drill = await SnapshotRestoreDrill.RunAsync(_fixture.ConnectionString, dir, "flowledger_drill_test");

        drill.Ok.Should().BeFalse();
    }

    [Fact]
    public void Drill_connection_falls_back_to_the_live_connection_when_unset()
    {
        SnapshotRestoreDrill.DrillConnection("Host=live", null).Should().Be("Host=live");
        SnapshotRestoreDrill.DrillConnection("Host=live", "  ").Should().Be("Host=live");
        SnapshotRestoreDrill.DrillConnection("Host=live;Port=5432", "Host=live;Port=5432;Username=drill").Should().Be("Host=live;Port=5432;Username=drill");
    }

    [Theory]
    [InlineData("Host=live;Port=5432", "Host=other;Port=5432")]
    [InlineData("Host=live;Port=5432", "Host=live;Port=5433")]
    public void Drill_connection_on_a_different_server_is_refused(string live, string drill)
    {
        var act = () => SnapshotRestoreDrill.DrillConnection(live, drill);

        act.Should().Throw<InvalidOperationException>().WithMessage("*same PostgreSQL server*");
    }

    [Fact]
    public void Shard_drill_connections_are_read_by_shard_name()
    {
        var config = new Microsoft.Extensions.Configuration.ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:flowledger-drill"] = "Host=drill",
            ["ConnectionStrings:flowledger-drill-shard-two"] = "Host=drill2",
            ["ConnectionStrings:flowledger-drill-directory"] = "Host=drilldir",
            ["ConnectionStrings:flowledger-shard-two"] = "Host=shard2",
        }).Build();

        var shards = FlowLedger.Infrastructure.Persistence.Rls.RowLevelSecurityOptions.ShardDrillConnections(config);

        shards.Should().ContainSingle().Which.Should().Be(new KeyValuePair<string, string>("two", "Host=drill2"));
    }

    [DockerFact]
    public async Task Drill_creates_and_loads_the_scratch_database_with_the_drill_connection_not_the_live_one()
    {
        var (dir, _) = await new DatabaseSnapshotService(_fixture.ConnectionString).CreateAsync(_root, "drill-test");
        var unusableLive = new Npgsql.NpgsqlConnectionStringBuilder(_fixture.ConnectionString) { Username = "no_such_role", Password = "x" }.ConnectionString;

        var drill = await SnapshotRestoreDrill.RunAsync(unusableLive, dir, "flowledger_drill_320", drillConnectionString: _fixture.ConnectionString);

        drill.Ok.Should().BeTrue(string.Join("; ", drill.Problems));
        drill.Tables.Should().OnlyContain(t => t.Ok && t.LiveRows == null, "live counts use the live connection, which is informational and never fails the drill");
    }
}
