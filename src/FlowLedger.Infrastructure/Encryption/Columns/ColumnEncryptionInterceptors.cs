using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using FlowLedger.SharedKernel.Encryption;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace FlowLedger.Infrastructure.Encryption.Columns;

/// <summary>
/// ADR 0023 P4 write side. A value converter cannot see the row, and the AAD binds tenant + table + column + row id, so the encryption
/// happens here instead: just before EF builds the commands, every Added/Modified encrypted property of a tracked entity is swapped for
/// its envelope; once the save finishes (or fails) the plaintext is put back on the entity and in its original-values snapshot, so
/// callers and later change detection only ever see plaintext and a load-then-save with no edit issues no UPDATE.
/// </summary>
internal sealed class ColumnEncryptionSaveInterceptor(IEnvelopeCipher cipher, EncryptionPlans plans, bool sealWrites = true, EncryptedColumnGroups? sealGroups = null) : SaveChangesInterceptor
{
    private readonly EncryptedColumnGroups _sealed = sealWrites ? sealGroups ?? plans.Groups : EncryptedColumnGroups.None;

    private sealed record Swap(EntityEntry Entry, string Property, string Plain);

    /// <summary>The cipher, for stores that must seal a column themselves because they write it with raw SQL (the merge snapshot).</summary>
    public IEnvelopeCipher Cipher => cipher;

    /// <summary>False in rollback mode (<c>ColumnEncryptionWrite=false</c>): new and edited rows are stored as plaintext.</summary>
    public bool SealWrites => sealWrites;

    /// <summary>Whether new and edited rows are sealed for a group (a group can be switched to read-only on its own, for example the transaction text while its rollback runs).</summary>
    public bool Seals(EncryptedColumnGroups group) => (_sealed & group) != EncryptedColumnGroups.None;

    /// <summary>The catalog groups this interceptor seals.</summary>
    public EncryptedColumnGroups Groups => plans.Groups;

    private readonly ConditionalWeakTable<DbContext, List<Swap>> _swaps = new();

    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        Seal(eventData.Context);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Seal(eventData.Context);
        return ValueTask.FromResult(result);
    }

    public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        Restore(eventData.Context, saved: true);
        return result;
    }

    public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        Restore(eventData.Context, saved: true);
        return ValueTask.FromResult(result);
    }

    public override void SaveChangesFailed(DbContextErrorEventData eventData) => Restore(eventData.Context, saved: false);

    public override Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        Restore(eventData.Context, saved: false);
        return Task.CompletedTask;
    }

    public override void SaveChangesCanceled(DbContextEventData eventData) => Restore(eventData.Context, saved: false);

    public override Task SaveChangesCanceledAsync(DbContextEventData eventData, CancellationToken cancellationToken = default)
    {
        Restore(eventData.Context, saved: false);
        return Task.CompletedTask;
    }

    private void Seal(DbContext? context)
    {
        if (context is null)
        {
            return;
        }

        // An execution-strategy retry (or a failure path that skipped the hook) re-enters here still holding swapped values: put the plaintext back first.
        Restore(context, saved: false);
        if (_sealed == EncryptedColumnGroups.None)
        {
            return; // rollback mode (ColumnEncryptionWrite=false): reads still open envelopes, new and edited rows store plaintext
        }

        var swaps = new List<Swap>();
        foreach (var entry in context.ChangeTracker.Entries().ToList())
        {
            if (entry.State is not (EntityState.Added or EntityState.Modified) || plans.For(entry.Metadata) is not { } plan)
            {
                continue;
            }

            foreach (var column in plan.Columns.Where(c => (c.Group & _sealed) != EncryptedColumnGroups.None))
            {
                var property = entry.Property(column.Property.Name);
                if (entry.State == EntityState.Modified && !property.IsModified)
                {
                    continue; // unchanged columns are not part of the UPDATE, so a legacy-plaintext value stays as it is until its row is rewritten
                }

                if (property.CurrentValue is not string plain)
                {
                    continue;
                }

                var where = plan.ContextOf(entry, column.Column);
                plain = Unwrapped(plain, where);
                property.CurrentValue = cipher.Encrypt(plain, where);
                swaps.Add(new Swap(entry, column.Property.Name, plain));
            }
        }

        if (swaps.Count > 0)
        {
            _swaps.AddOrUpdate(context, swaps);
        }
    }

    /// <summary>Defence in depth: if something copied a stored envelope into the entity (bypassing materialization), save the text it holds, never the envelope sealed a second time.</summary>
    private string Unwrapped(string value, EncryptionContext context)
    {
        if (!cipher.IsEnvelope(value))
        {
            return value;
        }

        try
        {
            return cipher.Decrypt(value, context);
        }
        catch (EnvelopeDecryptionException)
        {
            return value; // genuinely user text that merely starts like an envelope
        }
    }

    private void Restore(DbContext? context, bool saved)
    {
        if (context is null || !_swaps.TryGetValue(context, out var swaps))
        {
            return;
        }

        _swaps.Remove(context);

        // Assigning the plaintext back marks the property (and so the entry) Modified, because EF's original value is still the envelope. The state to
        // judge by is the one before the first assignment: an entry that the save left Unchanged must end Unchanged again, or every saved row would
        // sit in the tracker as Modified and be rewritten by the next save (and the sync's "detach what is committed" step would skip it).
        var settled = saved ? swaps.Select(s => s.Entry).Where(e => e.State == EntityState.Unchanged).ToHashSet() : [];
        foreach (var swap in swaps)
        {
            if (swap.Entry.State == EntityState.Detached)
            {
                continue; // a failed save may have detached it; nothing is tracking the entity any more
            }

            var property = swap.Entry.Property(swap.Property);
            property.CurrentValue = swap.Plain;
            if (settled.Contains(swap.Entry))
            {
                property.OriginalValue = swap.Plain;
                property.IsModified = false;
            }
        }

        foreach (var entry in settled)
        {
            if (entry.State == EntityState.Modified)
            {
                entry.State = EntityState.Unchanged; // every restored property equals its original again, so nothing is lost
            }
        }
    }
}

/// <summary>
/// ADR 0023 P4 read side: right after EF has populated an entity it opens the encrypted columns under that row's own tenant, table,
/// column and key. The entity (and EF's snapshot of it) then holds plaintext. A value that is not an envelope is accepted as legacy
/// plaintext only while <paramref name="allowLegacyPlaintext"/> is on (the backfill window); an envelope that does not authenticate,
/// for example one moved to another tenant or row, throws <see cref="EnvelopeDecryptionException"/> and never yields data.
/// </summary>
internal sealed class ColumnDecryptionMaterializationInterceptor(IEnvelopeCipher cipher, EncryptionPlans plans, bool allowLegacyPlaintext) : IMaterializationInterceptor
{
    /// <summary>Whether a value that is not an envelope is read as legacy plaintext (the backfill window).</summary>
    public bool AllowLegacyPlaintext => allowLegacyPlaintext;

    public object InitializedInstance(MaterializationInterceptionData materializationData, object instance)
    {
        if (plans.For(materializationData.EntityType) is not { } plan)
        {
            return instance;
        }

        foreach (var column in plan.Columns)
        {
            if (PropertyAccess.Get(column.Property, instance) is not string stored)
            {
                continue;
            }

            if (stored.Length == 0)
            {
                continue; // never an envelope: a blanked value (retention clears merge snapshots) or an empty text; nothing to open
            }

            if (allowLegacyPlaintext && !cipher.IsEnvelope(stored))
            {
                continue;
            }

            PropertyAccess.Set(column.Property, instance, cipher.Decrypt(stored, plan.ContextOf(instance, column.Column)));
        }

        return instance;
    }
}

/// <summary>
/// ADR 0023 P4 query guard. An encrypted column holds ciphertext in SQL, so a filter, sort, group, aggregate, join key or projection of
/// it would silently compare or return envelopes. This fails the query before translation instead. A null check (<c>x.Col == null</c>) is
/// allowed: it does not look at the content. Reading the entity and using the value in memory is the supported route.
/// </summary>
internal sealed class EncryptedColumnQueryGuard(EncryptedColumnGroups groups = EncryptedColumnGroups.All) : IQueryExpressionInterceptor
{
    public Expression QueryCompilationStarting(Expression queryExpression, QueryExpressionEventData eventData)
    {
        new Visitor(groups).Visit(queryExpression);
        return queryExpression;
    }

    private sealed class Visitor(EncryptedColumnGroups groups) : ExpressionVisitor
    {
        protected override Expression VisitBinary(BinaryExpression node)
        {
            if (node.NodeType is ExpressionType.Equal or ExpressionType.NotEqual)
            {
                if (IsEncryptedAccess(node.Left) && IsNullConstant(node.Right))
                {
                    return node;
                }

                if (IsEncryptedAccess(node.Right) && IsNullConstant(node.Left))
                {
                    return node;
                }
            }

            return base.VisitBinary(node);
        }

        protected override Expression VisitMember(MemberExpression node)
        {
            if (node.Member is PropertyInfo or FieldInfo && EncryptedColumnCatalog.Find(node.Expression?.Type, node.Member.Name, groups) is { } column)
            {
                throw Reject(column);
            }

            return base.VisitMember(node);
        }

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            // StoredText.Of(column) is the one sanctioned way to name an encrypted column in a query: it carries the stored envelope to the client
            // (a projection), where the caller opens it with the row's own context. It cannot filter, sort or group usefully (that would compare ciphertext).
            if (node.Method.DeclaringType == typeof(StoredText))
            {
                return node;
            }

            // EF.Property<T>(entity, "Name")
            if (node.Method.DeclaringType == typeof(EF) && node.Method.Name == nameof(EF.Property) && node.Arguments is [var entity, ConstantExpression { Value: string name }]
                && EncryptedColumnCatalog.Find(entity.Type, name, groups) is { } column)
            {
                throw Reject(column);
            }

            return base.VisitMethodCall(node);
        }

        private bool IsEncryptedAccess(Expression e) => e switch
        {
            MemberExpression m when m.Member is PropertyInfo or FieldInfo => EncryptedColumnCatalog.IsEncrypted(m.Expression?.Type, m.Member.Name, groups),
            MethodCallExpression { Method.Name: nameof(EF.Property), Arguments: [var entity, ConstantExpression { Value: string name }] } call
                when call.Method.DeclaringType == typeof(EF) => EncryptedColumnCatalog.IsEncrypted(entity.Type, name, groups),
            UnaryExpression { NodeType: ExpressionType.Convert } u => IsEncryptedAccess(u.Operand),
            _ => false,
        };

        private static bool IsNullConstant(Expression e) => e switch
        {
            ConstantExpression { Value: null } => true,
            UnaryExpression { NodeType: ExpressionType.Convert, Operand: var inner } => IsNullConstant(inner),
            _ => false,
        };

        private static InvalidOperationException Reject(EncryptedColumn column) =>
            new($"Column {column.Table}.{column.Column} is encrypted (ADR 0023 P4) and cannot be used in a query expression (filter, sort, group, aggregate or projection). "
                + "Load the entity and use the value in memory, or leave the column out of the encrypted catalog.");
    }
}

/// <summary>The three interceptors of column encryption, built together so they share one plan cache.</summary>
internal sealed class ColumnEncryptionInterceptors
{
    public ColumnEncryptionInterceptors(IEnvelopeCipher cipher, bool allowLegacyPlaintext, bool sealWrites = true, EncryptedColumnGroups groups = EncryptedColumnGroups.Core, EncryptedColumnGroups? sealGroups = null)
    {
        Groups = groups;
        var plans = new EncryptionPlans(groups);
        Save = new ColumnEncryptionSaveInterceptor(cipher, plans, sealWrites, sealGroups);
        Materialize = new ColumnDecryptionMaterializationInterceptor(cipher, plans, allowLegacyPlaintext);
        Guard = new EncryptedColumnQueryGuard(groups);
    }

    /// <summary>The catalog groups these interceptors protect (a column of another group stays plaintext and stays queryable).</summary>
    public EncryptedColumnGroups Groups { get; }

    public ColumnEncryptionSaveInterceptor Save { get; }

    public ColumnDecryptionMaterializationInterceptor Materialize { get; }

    public EncryptedColumnQueryGuard Guard { get; }

    public IInterceptor[] All => [Save, Materialize, Guard];
}
