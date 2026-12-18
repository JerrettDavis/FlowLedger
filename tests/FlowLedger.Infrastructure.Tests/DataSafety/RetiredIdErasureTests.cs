using System.Security.Cryptography;
using System.Text;
using FlowLedger.Application.Features.Users;
using FlowLedger.Infrastructure.HostStores;
using FlowLedger.Infrastructure.Storage;
using FlowLedger.Infrastructure.TenantDirectory;
using FlowLedger.Infrastructure.Tests.Helpers;
using FlowLedger.Integrations.Abstractions;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace FlowLedger.Infrastructure.Tests.DataSafety;

/// <summary>#347: a re-keyed tenant's raw archive objects keep the legacy id folder, so tenant erasure must clear it too.</summary>
[Collection("Integration")]
public sealed class RetiredIdErasureTests(IntegrationTestFixture fixture) : IAsyncLifetime, IDisposable
{
    private static readonly Guid Household = new("00000000-0000-0000-0000-000000000001");
    private static readonly byte[] Payload = Encoding.UTF8.GetBytes("""{"accounts":[]}""");
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"FlowLedger-Retired-{Guid.NewGuid():N}");

    public Task InitializeAsync() => fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private sealed class FixedRetired(Guid current, params Guid[] retired) : IRetiredLedgerIds
    {
        public Task<IReadOnlyList<Guid>> ForAsync(Guid currentLedgerTenantId, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<Guid>>(currentLedgerTenantId == current ? retired : []);
    }

    private sealed class Recorder(List<Guid> calls) : ITenantFileEraser
    {
        public Task<int> EraseTenantAsync(Guid tenantId, CancellationToken ct = default)
        {
            calls.Add(tenantId);
            return Task.FromResult(0);
        }
    }

    [DockerFact]
    public async Task Erasing_a_rekeyed_tenant_clears_the_archive_under_both_the_new_and_the_legacy_id_and_spares_others()
    {
        var storage = new LocalDiskObjectStorage(Options.Create(new ObjectStorageOptions { RootPath = _root }), NullLogger<LocalDiskObjectStorage>.Instance);
        var archive = new ObjectStorageRawPayloadArchive(storage);
        var maintenance = new RawArchiveMaintenance(storage, storage, RawArchiveSettings.Default);
        var legacy = Guid.NewGuid();
        var current = Guid.NewGuid();
        var bystander = Guid.NewGuid();

        var oldKey = await archive.ArchiveAsync("MX", "GetAccounts", Payload, new RawPayloadContext("GET", "/a", 200, legacy));
        var newKey = await archive.ArchiveAsync("MX", "GetAccounts", Payload, new RawPayloadContext("GET", "/a", 200, current));
        var otherKey = await archive.ArchiveAsync("MX", "GetAccounts", Payload, new RawPayloadContext("GET", "/a", 200, bystander));

        var erasure = new EfTenantErasure(fixture.CreateProductionStyleContext(null), Household, [maintenance], null, new FixedRetired(current, legacy));
        var result = await erasure.EraseAsync(current);

        result.FilesDeleted.Should().BeGreaterThanOrEqualTo(2);
        File.Exists(Path.Combine(_root, oldKey)).Should().BeFalse();
        File.Exists(Path.Combine(_root, newKey)).Should().BeFalse();
        File.Exists(Path.Combine(_root, otherKey)).Should().BeTrue();
    }

    [DockerFact]
    public async Task Erasure_never_widens_to_the_household_or_an_empty_id()
    {
        var calls = new List<Guid>();
        var tenant = Guid.NewGuid();
        var erasure = new EfTenantErasure(fixture.CreateProductionStyleContext(null), Household, [new Recorder(calls)], null,
            new FixedRetired(tenant, Household, Guid.Empty));

        await erasure.EraseAsync(tenant);

        calls.Should().Equal(tenant);
    }

    [DockerFact]
    public async Task The_directory_lookup_returns_the_legacy_id_only_for_a_rekeyed_tenants_derived_id()
    {
        var name = "dir_" + Guid.NewGuid().ToString("N");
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

        var deriver = new HmacLedgerTenantIdDeriver(RandomNumberGenerator.GetBytes(32));
        var rekeyed = Guid.NewGuid();
        var rekeyedLegacy = Guid.NewGuid();
        var pending = Guid.NewGuid();
        await using (var ctx = directory.Create())
        {
            ctx.Set<DirectoryTenantRecord>().AddRange(
                new DirectoryTenantRecord { TenantRef = rekeyed, LegacyTenantId = rekeyedLegacy, LedgerRekeyState = LedgerIdentity.Rekeyed, CreatedUtc = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero) },
                new DirectoryTenantRecord { TenantRef = pending, LegacyTenantId = Guid.NewGuid(), CreatedUtc = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero) });
            await ctx.SaveChangesAsync();
        }

        var lookup = new DirectoryRetiredLedgerIds(directory, deriver);
        (await lookup.ForAsync(deriver.Derive(rekeyed))).Should().Equal(rekeyedLegacy);
        (await lookup.ForAsync(deriver.Derive(pending))).Should().BeEmpty("the ledger still uses the legacy id; nothing is retired");
        (await lookup.ForAsync(Guid.NewGuid())).Should().BeEmpty();
    }
}
