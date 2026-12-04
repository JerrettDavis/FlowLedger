using System.Collections.Concurrent;
using System.Globalization;
using FlowLedger.Domain.Aggregates;
using FlowLedger.Domain.ValueObjects;
using FlowLedger.Infrastructure.Persistence.Entities;
using FlowLedger.SharedKernel.Encryption;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace FlowLedger.Infrastructure.Encryption.Columns;

/// <summary>
/// One column that ADR 0023 P4 stores as an envelope (<c>e1:{dekVersion}:base64</c>) when <c>TenantProtection:ColumnEncryption</c> is on.
/// <see cref="Table"/> and <see cref="Column"/> are the database names; they are the AAD table/column, so renaming either re-keys the data.
/// </summary>
internal sealed record EncryptedColumn(Type Entity, string Property, string Table, string Column, EncryptedColumnGroups Group = EncryptedColumnGroups.Core, string KeyColumn = "id", OwnerLink? Owner = null)
{
    /// <summary>The FROM clause that yields this column's rows with their tenant: the table itself, or the owned table joined to its owner. Aliases: <c>c</c> = the table, <c>o</c> = the owner.</summary>
    public string FromSql => Owner is { } o
        ? $"\"{Table}\" c JOIN \"{o.OwnerTable}\" o ON o.\"{o.OwnerKeyColumn}\" = c.\"{o.ForeignKey}\""
        : $"\"{Table}\" c";

    /// <summary>SQL for the owning tenant of a row (an owned table has no tenant column of its own).</summary>
    public string TenantSql => Owner is null ? "c.tenant_id" : "o.tenant_id";

    /// <summary>SQL for the row id the AAD binds (<see cref="KeyColumn"/>).</summary>
    public string KeySql => $"c.\"{KeyColumn}\"";

    /// <summary>SQL for the encrypted column itself.</summary>
    public string ColumnSql => $"c.\"{Column}\"";
}

/// <summary>
/// How an owned (child) table reaches its tenant: it has no tenant column, so the tenant is the owner's. <see cref="ForeignKey"/> is the child column
/// that holds the owner key, <see cref="OwnerKeyColumn"/> the owner's key column, and <see cref="ChildKeyColumn"/> the child's own unique key (the paging and compare-and-swap key
/// of the backfill; the AAD row id is <see cref="EncryptedColumn.KeyColumn"/>, which is not unique for a split because its identity is temporary at insert and renumbered on a shard move).
/// </summary>
internal sealed record OwnerLink(Type OwnerEntity, string OwnerTable, string ForeignKey, string ChildKeyColumn, bool ChildKeyIsGuid, string OwnerKeyColumn = "id");

/// <summary>
/// Which feature flag switches a catalog column on. <see cref="Core"/> is <c>TenantProtection:ColumnEncryption</c>; <see cref="TransactionText"/> is
/// <c>TenantProtection:TransactionTextEncryption</c> (ADR 0023 P4, issue #296), which needs the core flag and the blind fingerprint on top. <see cref="OwnedText"/> is
/// <c>TenantProtection:OwnedTextEncryption</c> (issue #310): the text of owned rows that have no tenant column (split notes, valuation notes); it needs the core flag.
/// A group that is not active leaves its columns plaintext: no interceptor touches them and the query guard lets SQL use them.
/// </summary>
[Flags]
internal enum EncryptedColumnGroups
{
    None = 0,
    Core = 1,
    TransactionText = 2,
    OwnedText = 4,
    All = Core | TransactionText | OwnedText,
}

/// <summary>
/// The single list of encrypted columns (the "encrypt" rows of <c>docs/security/column-encryption-inventory.md</c>; a test keeps the two in step).
/// A column belongs here only when no SQL query filters, sorts, groups, aggregates or projects it: those reads would see ciphertext.
/// </summary>
internal static class EncryptedColumnCatalog
{
    public static IReadOnlyList<EncryptedColumn> All { get; } =
    [
        new(typeof(Account), nameof(Account.Name), "accounts", "name"),
        new(typeof(Account), nameof(Account.ExternalAccountRef), "accounts", "external_account_ref"),
        new(typeof(Asset), nameof(Asset.SerialNumber), "assets", "serial_number"),
        new(typeof(Asset), nameof(Asset.Notes), "assets", "notes"),
        new(typeof(RecurringFlow), nameof(RecurringFlow.Counterparty), "recurring_flows", "counterparty"),
        new(typeof(SheetBillRecord), nameof(SheetBillRecord.Payer), "sheet_bills", "payer"),
        new(typeof(SheetBillRecord), nameof(SheetBillRecord.Service), "sheet_bills", "service"),
        new(typeof(SheetBillRecord), nameof(SheetBillRecord.AccountRef), "sheet_bills", "account_ref"),
        new(typeof(SheetBillRecord), nameof(SheetBillRecord.MatchText), "sheet_bills", "match_text"),

        // Transaction text (issue #296): read in SQL only until TransactionRepository, EfBreakdownStore and EfTransactionAggregateStore moved it in memory.
        new(typeof(Transaction), nameof(Transaction.Description), "transactions", "description", EncryptedColumnGroups.TransactionText),
        new(typeof(Transaction), nameof(Transaction.MerchantName), "transactions", "merchant_name", EncryptedColumnGroups.TransactionText),
        new(typeof(Transaction), nameof(Transaction.Notes), "transactions", "notes", EncryptedColumnGroups.TransactionText),
        new(typeof(Transaction), nameof(Transaction.SuggestedName), "transactions", "suggested_name", EncryptedColumnGroups.TransactionText),
        new(typeof(Transaction), TransactionTagsProperty, "transactions", "tags", EncryptedColumnGroups.TransactionText),
        new(typeof(MergedTransactionRecord), nameof(MergedTransactionRecord.Snapshot), "merged_transactions", "snapshot", EncryptedColumnGroups.TransactionText, "duplicate_id"),

        // Owned rows (issue #310): no tenant column, the tenant is the owner's. A split is keyed by its transaction (its own id is temporary at insert), a valuation by its own Guid.
        new(typeof(TransactionSplit), nameof(TransactionSplit.Notes), "transaction_splits", "notes", EncryptedColumnGroups.OwnedText, "transaction_id",
            new OwnerLink(typeof(Transaction), "transactions", "transaction_id", "id", ChildKeyIsGuid: false)),
        new(typeof(AssetValuation), nameof(AssetValuation.Note), "asset_valuations", "note", EncryptedColumnGroups.OwnedText, "id",
            new OwnerLink(typeof(Asset), "assets", "asset_id", "id", ChildKeyIsGuid: true)),
    ];

    /// <summary>The comma-joined tags live in the private backing field <c>_tags</c> (the public <c>Tags</c> list is derived and not mapped).</summary>
    public const string TransactionTagsProperty = "_tags";

    /// <summary>
    /// Column length that holds an envelope of up to <paramref name="plainLength"/> characters: UTF-8 takes at most 3 bytes per UTF-16 unit,
    /// plus 12 nonce and 16 tag bytes, base64 (4/3) and the <c>e1:{version}:</c> prefix. The column is widened by this much so a sealed value always fits.
    /// </summary>
    public static int SealedLength(int plainLength) => (plainLength * 4) + 64;

    /// <summary>The catalog entries of one entity type that belong to one of the <paramref name="groups"/> (default: every group).</summary>
    public static IEnumerable<EncryptedColumn> For(Type entity, EncryptedColumnGroups groups = EncryptedColumnGroups.All) =>
        All.Where(c => c.Entity == entity && (c.Group & groups) != EncryptedColumnGroups.None);

    /// <summary>The catalog entries of the active <paramref name="groups"/>.</summary>
    public static IEnumerable<EncryptedColumn> In(EncryptedColumnGroups groups) => All.Where(c => (c.Group & groups) != EncryptedColumnGroups.None);

    public static bool IsEncrypted(Type? entity, string property, EncryptedColumnGroups groups = EncryptedColumnGroups.All) =>
        Find(entity, property, groups) is not null;

    public static EncryptedColumn? Find(Type? entity, string property, EncryptedColumnGroups groups = EncryptedColumnGroups.All) =>
        entity is null ? null : All.FirstOrDefault(c => (c.Group & groups) != EncryptedColumnGroups.None && c.Property == property && c.Entity.IsAssignableFrom(entity));
}

/// <summary>One encrypted property of an entity type, resolved against the EF model.</summary>
internal sealed record ColumnPlan(IProperty Property, string Column, EncryptedColumnGroups Group = EncryptedColumnGroups.Core);

/// <summary>The owner side of an owned encrypted table: the owner entity type, its key (the target of the foreign key) and tenant properties, and the child's foreign key property.</summary>
internal sealed record OwnerPlan(IEntityType OwnerType, IProperty OwnerKey, IProperty OwnerTenant, IProperty ForeignKey);

/// <summary>
/// How to build the <see cref="EncryptionContext"/> of one entity type's rows: owning tenant, table, and the row id (its primary key minus the tenant).
/// An owned type (<see cref="Owner"/> set) has no tenant column: its tenant is the owner's (the interceptors resolve it), and its row id is the
/// column named by the catalog entry (a split is keyed by its transaction id).
/// </summary>
internal sealed class EntityEncryptionPlan(string table, IReadOnlyList<ColumnPlan> columns, IProperty? tenant, IReadOnlyList<IProperty> keys, OwnerPlan? owner = null)
{
    public string Table { get; } = table;

    public IReadOnlyList<ColumnPlan> Columns { get; } = columns;

    /// <summary>The tenant property of an own-tenant entity; null for an owned type.</summary>
    public IProperty? Tenant { get; } = tenant;

    public IReadOnlyList<IProperty> Keys { get; } = keys;

    /// <summary>How an owned type reaches its owner (and so its tenant); null when the entity carries its own tenant.</summary>
    public OwnerPlan? Owner { get; } = owner;

    /// <summary>Context for a materialized instance (read from the object, not from the change tracker).</summary>
    public EncryptionContext ContextOf(object instance, string column) =>
        new(TenantOf(PropertyAccess.Get(Tenant ?? throw OwnedNeedsTenant(), instance)), Table, column, RowId(Keys.Select(k => PropertyAccess.Get(k, instance))));

    /// <summary>Context for a tracked entry.</summary>
    public EncryptionContext ContextOf(Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry entry, string column) =>
        new(TenantOf(entry.Property((Tenant ?? throw OwnedNeedsTenant()).Name).CurrentValue), Table, column, RowId(Keys.Select(k => RequirePermanent(entry, k))));

    /// <summary>Context of an owned row whose <paramref name="tenant"/> the caller resolved from the owner; <paramref name="keyValues"/> are the values of <see cref="Keys"/>.</summary>
    public EncryptionContext ContextOf(Guid tenant, string column, IEnumerable<object?> keyValues) => new(tenant, Table, column, RowId(keyValues));

    /// <summary>The key value of an owned tracked row (the shadow foreign key or its own client assigned id).</summary>
    public static object? KeyValueOf(Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry entry, IProperty key) => RequirePermanent(entry, key);

    private InvalidOperationException OwnedNeedsTenant() => new($"{Table} is an owned table: its tenant comes from the owner, not from the row.");

    /// <summary>Row id text: key values in key order, Guids in "D" format, joined with '|'. The backfill uses the same form.</summary>
    public static string RowId(IEnumerable<object?> keyValues) => string.Join('|', keyValues.Select(Format));

    private static object? RequirePermanent(Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry entry, IProperty key)
    {
        var p = entry.Property(key.Name);
        return p.IsTemporary
            ? throw new InvalidOperationException($"{entry.Metadata.ClrType.Name}.{key.Name} is database generated; an encrypted row needs a client-assigned key to bind its AAD.")
            : p.CurrentValue;
    }

    private static string Format(object? value) => value switch
    {
        null => string.Empty,
        Guid g => g.ToString("D"),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? string.Empty,
    };

    internal static Guid TenantOf(object? value) => value switch
    {
        Guid g => g,
        TenantId t => t.Value,
        _ => throw new InvalidOperationException("The owning tenant of an encrypted row could not be read."),
    };
}

/// <summary>Resolves (and caches) <see cref="EntityEncryptionPlan"/> per EF entity type; null for types with no encrypted column.</summary>
internal sealed class EncryptionPlans(EncryptedColumnGroups groups = EncryptedColumnGroups.All)
{
    private readonly ConcurrentDictionary<IEntityType, EntityEncryptionPlan?> _plans = new();

    /// <summary>The catalog groups these plans cover.</summary>
    public EncryptedColumnGroups Groups => groups;

    public EntityEncryptionPlan? For(IEntityType entityType) => _plans.GetOrAdd(entityType, Build);

    private EntityEncryptionPlan? Build(IEntityType entityType)
    {
        var wanted = EncryptedColumnCatalog.For(entityType.ClrType, groups).ToList();
        if (wanted.Count == 0)
        {
            return null;
        }

        var table = entityType.GetTableName() ?? throw new InvalidOperationException($"{entityType.ClrType.Name} is not mapped to a table.");
        if (wanted[0].Owner is { } link)
        {
            return BuildOwned(entityType, table, wanted, link);
        }

        var tenant = entityType.FindProperty("TenantId") ?? throw new InvalidOperationException($"{entityType.ClrType.Name} has no TenantId; it cannot hold encrypted columns.");
        var key = entityType.FindPrimaryKey() ?? throw new InvalidOperationException($"{entityType.ClrType.Name} has no primary key.");
        var keys = key.Properties.Where(p => p.Name != "TenantId").ToList();
        var columns = new List<ColumnPlan>();
        foreach (var c in wanted)
        {
            var property = entityType.FindProperty(c.Property)
                ?? throw new InvalidOperationException($"Encrypted column {c.Table}.{c.Column}: {entityType.ClrType.Name}.{c.Property} is not in the EF model.");
            var mapped = property.GetColumnName();
            if (!string.Equals(table, c.Table, StringComparison.Ordinal) || !string.Equals(mapped, c.Column, StringComparison.Ordinal) || property.ClrType != typeof(string))
            {
                throw new InvalidOperationException($"Encrypted column catalog entry {c.Table}.{c.Column} does not match the model ({table}.{mapped}, {property.ClrType.Name}).");
            }

            columns.Add(new ColumnPlan(property, c.Column, c.Group));
        }

        return new EntityEncryptionPlan(table, columns, tenant, keys);
    }

    /// <summary>An owned table has no tenant column: its row id is the catalog's key column and its tenant is the owner's. A catalog/model mismatch fails loudly.</summary>
    private static EntityEncryptionPlan BuildOwned(IEntityType entityType, string table, List<EncryptedColumn> wanted, OwnerLink link)
    {
        var ownership = entityType.FindOwnership() ?? throw new InvalidOperationException($"{entityType.ClrType.Name} is in the catalog as an owned row but is not an owned type.");
        var ownerType = ownership.PrincipalEntityType;
        if (ownerType.ClrType != link.OwnerEntity || ownerType.GetTableName() != link.OwnerTable)
        {
            throw new InvalidOperationException($"Encrypted column catalog entry {table}.{wanted[0].Column}: its owner is {ownerType.ClrType.Name} ({ownerType.GetTableName()}), not {link.OwnerEntity.Name} ({link.OwnerTable}).");
        }

        if (ownership.Properties.Count != 1 || ownership.PrincipalKey.Properties.Count != 1 || ownership.Properties[0].GetColumnName() != link.ForeignKey)
        {
            throw new InvalidOperationException($"Encrypted column catalog entry {table}.{wanted[0].Column}: the owner link must be a single column foreign key named {link.ForeignKey}.");
        }

        var tenant = ownerType.FindProperty("TenantId") ?? throw new InvalidOperationException($"{ownerType.ClrType.Name} has no TenantId; its owned rows cannot hold encrypted columns.");
        var rowKey = entityType.GetProperties().FirstOrDefault(p => p.GetColumnName() == wanted[0].KeyColumn)
            ?? throw new InvalidOperationException($"Encrypted column catalog entry {table}.{wanted[0].Column}: key column {wanted[0].KeyColumn} is not in the EF model.");
        var columns = new List<ColumnPlan>();
        foreach (var c in wanted)
        {
            var property = entityType.FindProperty(c.Property)
                ?? throw new InvalidOperationException($"Encrypted column {c.Table}.{c.Column}: {entityType.ClrType.Name}.{c.Property} is not in the EF model.");
            if (!string.Equals(table, c.Table, StringComparison.Ordinal) || property.GetColumnName() != c.Column || property.ClrType != typeof(string) || c.KeyColumn != wanted[0].KeyColumn)
            {
                throw new InvalidOperationException($"Encrypted column catalog entry {c.Table}.{c.Column} does not match the model ({table}.{property.GetColumnName()}, {property.ClrType.Name}).");
            }

            columns.Add(new ColumnPlan(property, c.Column, c.Group));
        }

        return new EntityEncryptionPlan(table, columns, null, [rowKey], new OwnerPlan(ownerType, ownership.PrincipalKey.Properties[0], tenant, ownership.Properties[0]));
    }

    /// <summary>True when <paramref name="entityType"/> owns rows of an encrypted owned table (its tenant is needed to open them).</summary>
    public bool IsOwnerOfEncrypted(IEntityType entityType) => _owners.GetOrAdd(entityType, t =>
        EncryptedColumnCatalog.In(groups).Any(c => c.Owner is { } o && o.OwnerEntity == t.ClrType));

    private readonly ConcurrentDictionary<IEntityType, bool> _owners = new();
}

/// <summary>Reads and writes mapped members on an instance the way EF does (backing field first), without a change-tracker entry.</summary>
internal static class PropertyAccess
{
    public static object? Get(IPropertyBase property, object instance)
    {
        if (property.PropertyInfo is { } p && p.GetMethod is not null)
        {
            return p.GetValue(instance);
        }

        if (property.FieldInfo is { } f)
        {
            return f.GetValue(instance);
        }

        throw new InvalidOperationException($"{property.DeclaringType.DisplayName()}.{property.Name} has no readable CLR member (shadow property).");
    }

    public static void Set(IPropertyBase property, object instance, object? value)
    {
        if (property.FieldInfo is { } f)
        {
            f.SetValue(instance, value);
        }
        else if (property.PropertyInfo is { } p && p.SetMethod is not null)
        {
            p.SetValue(instance, value);
        }
        else
        {
            throw new InvalidOperationException($"{property.DeclaringType.DisplayName()}.{property.Name} cannot be written (no backing field or setter).");
        }
    }
}
