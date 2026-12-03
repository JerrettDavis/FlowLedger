using System.Text.RegularExpressions;
using FlowLedger.Domain.Aggregates;
using FlowLedger.Infrastructure.Encryption.Columns;
using FlowLedger.Infrastructure.Persistence;
using FlowLedger.Infrastructure.Persistence.Entities;
using FlowLedger.Infrastructure.Tests.Helpers;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace FlowLedger.Infrastructure.Tests.Encryption;

/// <summary>
/// ADR 0023 P4 build gates that need no database: the catalog matches the EF model, the committed inventory classifies every free-text
/// column and agrees with the catalog, and the query guard rejects every way of reading an encrypted column in SQL.
/// </summary>
public sealed class ColumnEncryptionModelTests
{
    private static readonly Regex Row = new(@"^\|\s*`?(?<col>[a-z_]+\.[a-z_]+)`?\s*\|\s*(?<decision>[a-z+\-]+)\s*\|", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly string[] Decisions = ["encrypt", "encrypt-later", "blind-index-later", "plaintext", "sealed-already"];

    private static FlowLedgerDbContext NewContext(ColumnEncryptionRig? rig = null)
    {
        var builder = new DbContextOptionsBuilder<FlowLedgerDbContext>().UseNpgsql("Host=localhost;Database=model_only;Username=x;Password=x");
        rig?.Apply(builder);
        return new FlowLedgerDbContext(builder.Options, new NoOpDomainEventDispatcher(), UnscopedTenantContext.Instance);
    }

    private static string InventoryPath()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "docs", "security", "column-encryption-inventory.md")))
        {
            dir = dir.Parent;
        }

        return dir is null ? throw new FileNotFoundException("docs/security/column-encryption-inventory.md was not found above the test binaries.") : Path.Combine(dir.FullName, "docs", "security", "column-encryption-inventory.md");
    }

    private static Dictionary<string, string> Inventory()
    {
        var rows = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in File.ReadAllLines(InventoryPath()))
        {
            if (Row.Match(line) is { Success: true } m)
            {
                rows[m.Groups["col"].Value] = m.Groups["decision"].Value;
            }
        }

        return rows;
    }

    /// <summary>Every string column of a tenant-owned table (owned types count through their owner), as <c>table.column</c>.</summary>
    private static List<string> TenantStringColumns(IModel model)
    {
        var columns = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var entity in model.GetEntityTypes())
        {
            var root = entity.FindOwnership()?.PrincipalEntityType ?? entity;
            if (root.FindProperty("TenantId") is null)
            {
                continue; // host-wide table: no tenant column (listed separately in the inventory)
            }

            var table = entity.GetTableName();
            foreach (var p in entity.GetProperties().Where(p => p.ClrType == typeof(string)))
            {
                var column = p.GetColumnName();
                if (table is not null && column is not null)
                {
                    columns.Add($"{table}.{column}");
                }
            }
        }

        return [.. columns];
    }

    [Fact]
    public void Catalog_resolves_against_the_ef_model_and_every_owner_is_tenant_scoped()
    {
        using var db = NewContext();
        var plans = new EncryptionPlans();
        foreach (var type in EncryptedColumnCatalog.All.Select(c => c.Entity).Distinct())
        {
            var entity = db.Model.FindEntityType(type);
            entity.Should().NotBeNull($"{type.Name} is in the encrypted catalog");
            plans.For(entity!).Should().NotBeNull();
            entity!.GetDeclaredQueryFilters().Should().NotBeEmpty($"{type.Name} must be tenant filtered to hold encrypted columns");
            entity.FindPrimaryKey()!.Properties.Where(p => p.Name != "TenantId").Should().ContainSingle($"{type.Name} needs one client-assigned row key");
        }
    }

    [Fact]
    public void Every_string_column_of_a_tenant_table_is_classified_in_the_inventory()
    {
        using var db = NewContext();
        var inventory = Inventory();
        var missing = TenantStringColumns(db.Model).Where(c => !inventory.ContainsKey(c)).ToList();
        missing.Should().BeEmpty("docs/security/column-encryption-inventory.md must classify every free-text column (encrypt, encrypt-later, blind-index-later, plaintext or sealed-already)");

        var unknown = inventory.Where(kv => !Decisions.Contains(kv.Value)).Select(kv => kv.Key + "=" + kv.Value).ToList();
        unknown.Should().BeEmpty();

        var real = TenantStringColumns(db.Model).ToHashSet(StringComparer.Ordinal);
        inventory.Keys.Where(k => !real.Contains(k)).Should().BeEmpty("the inventory lists a column that is not in the model");
    }

    [Fact]
    public void Inventory_encrypt_rows_are_exactly_the_catalog()
    {
        var fromDoc = Inventory().Where(kv => kv.Value == "encrypt").Select(kv => kv.Key).OrderBy(x => x, StringComparer.Ordinal).ToList();
        var fromCode = EncryptedColumnCatalog.All.Select(c => $"{c.Table}.{c.Column}").OrderBy(x => x, StringComparer.Ordinal).ToList();
        fromDoc.Should().Equal(fromCode);
    }

    [Fact]
    public void Sealed_length_holds_a_worst_case_envelope()
    {
        var rig = new ColumnEncryptionRig(allowLegacyPlaintext: false);
        var ctx = new FlowLedger.SharedKernel.Encryption.EncryptionContext(Guid.NewGuid(), "t", "c", "r");
        foreach (var n in new[] { 1, 7, 100, 200, 4000 })
        {
            var worst = new string('€', n); // 3 UTF-8 bytes per UTF-16 unit
            rig.Cipher.Encrypt(worst, ctx).Length.Should().BeLessThanOrEqualTo(EncryptedColumnCatalog.SealedLength(n));
        }
    }

    [Fact]
    public void Model_columns_are_wide_enough_for_the_widened_plaintext_limits()
    {
        using var db = NewContext();
        var limits = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["accounts.name"] = 200,
            ["accounts.external_account_ref"] = 500,
            ["assets.serial_number"] = 200,
            ["assets.notes"] = 4000,
            ["recurring_flows.counterparty"] = 300,
            ["sheet_bills.payer"] = 100,
            ["sheet_bills.service"] = 300,
            ["sheet_bills.account_ref"] = 300,
            ["sheet_bills.match_text"] = 300,
        };
        EncryptedColumnCatalog.All.Select(c => $"{c.Table}.{c.Column}").Should().BeEquivalentTo(limits.Keys, "a new encrypted column needs its plaintext limit listed here");
        foreach (var c in EncryptedColumnCatalog.All)
        {
            var property = db.Model.FindEntityType(c.Entity)!.FindProperty(c.Property)!;
            property.GetMaxLength().Should().BeGreaterThanOrEqualTo(EncryptedColumnCatalog.SealedLength(limits[$"{c.Table}.{c.Column}"]));
        }
    }

    // ── query guard ───────────────────────────────────────────────────────────

    [Fact]
    public void Guard_allows_queries_that_never_look_at_the_content()
    {
        using var db = NewContext(new ColumnEncryptionRig(allowLegacyPlaintext: true));
        db.Accounts.Where(a => a.IsActive).Select(a => a.Id).ToQueryString().Should().NotBeEmpty();
        db.Accounts.OrderBy(a => a.CreatedAt).ToQueryString().Should().NotBeEmpty();
        db.Assets.Where(a => a.Notes != null).ToQueryString().Should().NotBeEmpty("a null check does not read the content");
        db.Assets.Where(a => a.Notes == null && a.IsActive).ToQueryString().Should().NotBeEmpty();
        db.Accounts.Where(a => a.Institution == "x").ToQueryString().Should().NotBeEmpty("institution is a plaintext column");
    }

    [Fact]
    public void Guard_rejects_filter_sort_group_contains_aggregate_and_projection_of_an_encrypted_column()
    {
        using var db = NewContext(new ColumnEncryptionRig(allowLegacyPlaintext: true));
        var wanted = new List<string> { "a" };
        var queries = new Dictionary<string, Func<string>>
        {
            ["where equals"] = () => db.Accounts.Where(a => a.Name == "x").ToQueryString(),
            ["where contains"] = () => db.Accounts.Where(a => a.Name.Contains('x')).ToQueryString(),
            ["where in list"] = () => db.Accounts.Where(a => wanted.Contains(a.Name)).ToQueryString(),
            ["order by"] = () => db.Accounts.OrderBy(a => a.Name).ToQueryString(),
            ["order by descending then by"] = () => db.Assets.OrderBy(a => a.Id).ThenByDescending(a => a.SerialNumber).ToQueryString(),
            ["group by"] = () => db.RecurringFlows.GroupBy(f => f.Counterparty).Select(g => new { g.Key, N = g.Count() }).ToQueryString(),
            ["distinct projection"] = () => db.Accounts.Select(a => a.Name).Distinct().ToQueryString(),
            ["scalar projection"] = () => db.Assets.Select(a => a.Notes).ToQueryString(),
            ["anonymous projection"] = () => db.Accounts.Select(a => new { a.Id, a.Name }).ToQueryString(),
            ["max aggregate"] = () => db.Accounts.GroupBy(a => a.IsActive).Select(g => g.Max(a => a.Name)).ToQueryString(),
            ["ef.property"] = () => db.Accounts.Where(a => EF.Property<string>(a, "Name") == "x").ToQueryString(),
            ["sheet bill match"] = () => db.SheetBills.Where(b => b.MatchText == "x").ToQueryString(),
            ["any with predicate"] = () => db.Accounts.Where(a => db.Assets.Any(s => s.Notes == a.Name)).ToQueryString(),
        };

        foreach (var (name, run) in queries)
        {
            var act = () => run();
            act.Should().Throw<InvalidOperationException>($"{name} must be rejected").WithMessage("*is encrypted*");
        }
    }

    [Fact]
    public void Guard_is_not_installed_when_the_flag_is_off()
    {
        using var db = NewContext();
        db.Accounts.Where(a => a.Name == "x").ToQueryString().Should().Contain("name");
    }

    [Fact]
    public void Account_and_sheet_bill_names_are_typed_as_expected_by_the_guard()
    {
        // Guard relies on declaring types: a derived or renamed entity must still match the catalog.
        EncryptedColumnCatalog.IsEncrypted(typeof(Account), nameof(Account.Name)).Should().BeTrue();
        EncryptedColumnCatalog.IsEncrypted(typeof(SheetBillRecord), nameof(SheetBillRecord.Name)).Should().BeFalse("sheet bill name is a plaintext label");
        EncryptedColumnCatalog.IsEncrypted(null, "Name").Should().BeFalse();
    }
}
