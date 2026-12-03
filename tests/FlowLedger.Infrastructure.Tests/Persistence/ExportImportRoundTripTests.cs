using FlowLedger.Domain.Aggregates;
using FlowLedger.Domain.ValueObjects;
using FlowLedger.Infrastructure.DataSafety;
using FlowLedger.Infrastructure.Persistence;
using FlowLedger.Infrastructure.Tests.Helpers;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace FlowLedger.Infrastructure.Tests.Persistence;

[Collection("Integration")]
public sealed class ExportImportRoundTripTests : IAsyncLifetime
{
    private readonly IntegrationTestFixture _fixture;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "fl-exp-" + Guid.NewGuid().ToString("N"));

    public ExportImportRoundTripTests(IntegrationTestFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync()
    {
        await _fixture.ResetAsync();
        var tenantCtx = TestTenantContext.New();
        await using var ctx = _fixture.CreateDbContext(tenantCtx);
        ctx.Accounts.Add(Account.Create(TenantId.From(tenantCtx.TenantId), "Checking", AccountType.Checking, new Money(5m, Currency.Usd), FlowLedger.TestSupport.TestClock.Provider));
        ctx.Accounts.Add(Account.Create(TenantId.From(tenantCtx.TenantId), "Savings, \"main\"\nx", AccountType.Savings, new Money(7m, Currency.Usd), FlowLedger.TestSupport.TestClock.Provider));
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

    private async Task<string> CreateEmptyDatabaseAsync(string name)
    {
        var admin = new NpgsqlConnectionStringBuilder(_fixture.ConnectionString) { Database = "postgres", Pooling = false };
        await using var conn = new NpgsqlConnection(admin.ConnectionString);
        await conn.OpenAsync();
        await using (var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{name}\" WITH (FORCE)", conn))
        {
            await drop.ExecuteNonQueryAsync();
        }

        await using (var create = new NpgsqlCommand($"CREATE DATABASE \"{name}\"", conn))
        {
            await create.ExecuteNonQueryAsync();
        }

        return new NpgsqlConnectionStringBuilder(_fixture.ConnectionString) { Database = name, Pooling = false }.ConnectionString;
    }

    [DockerFact]
    public async Task Export_then_import_into_fresh_database_restores_identical_counts()
    {
        var zip = await SnapshotImport.ExportZipAsync(_fixture.ConnectionString, _root);
        var target = await CreateEmptyDatabaseAsync("flowledger_import_test");

        await using var stream = File.OpenRead(zip);
        var result = await SnapshotImport.ImportZipAsync(target, stream, _root);

        result.Ok.Should().BeTrue(string.Join("; ", result.Problems));
        result.Tables.Single(t => t.Table == "accounts").RestoredRows.Should().Be(2);

        if (ColumnEncryptionRig.FromEnvironment() is { } rig)
        {
            // Column encryption is on suite-wide: the restored row holds an envelope, so read it back through EF with the same keys.
            var options = new DbContextOptionsBuilder<FlowLedgerDbContext>().UseNpgsql(target);
            rig.Apply(options);
            await using var restored = new FlowLedgerDbContext(options.Options, new NoOpDomainEventDispatcher(), UnscopedTenantContext.Instance);
            (await restored.Accounts.ToListAsync()).Count(a => a.Name.StartsWith("Savings", StringComparison.Ordinal) && a.Name.Contains('"', StringComparison.Ordinal) && a.Name.Contains('\n', StringComparison.Ordinal)).Should().Be(1);
            return;
        }

        await using var conn = new NpgsqlConnection(target);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT count(*) FROM accounts WHERE name LIKE 'Savings%main%'", conn);
        ((long)(await cmd.ExecuteScalarAsync())!).Should().Be(1, "quotes/commas/newlines must survive the round trip");
    }

    [DockerFact]
    public async Task Import_into_a_database_that_has_data_is_refused()
    {
        var zip = await SnapshotImport.ExportZipAsync(_fixture.ConnectionString, _root);

        await using var stream = File.OpenRead(zip);
        var result = await SnapshotImport.ImportZipAsync(_fixture.ConnectionString, stream, _root);

        result.Ok.Should().BeFalse();
        result.Problems.Should().Contain(p => p.Contains("empty database"));
    }
}
