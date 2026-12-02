using System.Collections;
using System.Reflection;
using System.Text;
using FlowLedger.Infrastructure.Persistence;
using FlowLedger.Infrastructure.Tests.Helpers;
using FlowLedger.SharedKernel;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Npgsql;
using NpgsqlTypes;
using Xunit.Abstractions;

namespace FlowLedger.Infrastructure.Tests.Persistence;

/// <summary>
/// #271: an automated, data-driven cross-tenant sweep (INV-01). Nothing here is hand-listed per feature:
/// <list type="number">
/// <item>every tenant-owned table in the EF model gets one generated row per tenant (columns filled from the model's own metadata);</item>
/// <item>every tenant-owned entity type must then show exactly its own rows through a tenant-scoped context (the query filter, proven on the real database);</item>
/// <item>every store/repository in Infrastructure that implements an Application interface is built for tenant B and every method is
/// called with tenant A's real ids and text. No result may contain anything of A's, and A's rows must be byte-for-byte unchanged afterwards
/// (covers writes such as deletes and upserts addressed by a foreign id).</item>
/// </list>
/// A new entity or store is picked up automatically; a store the sweep cannot construct or call is reported, and the floor assertions fail
/// if the sweep silently stops covering a meaningful share of them.
/// </summary>
[Collection("Integration")]
[Trait("Invariant", "INV-01")]
public sealed class CrossTenantSweepTests(IntegrationTestFixture fixture, ITestOutputHelper output) : IAsyncLifetime
{
    public Task InitializeAsync() => fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    // ── seeding ──────────────────────────────────────────────────────────────

    /// <summary>Every number tenant A's rows carry is huge, so a sum or an amount that leaks into B's results is recognisable even when no id comes back.</summary>
    private const decimal ForeignAmount = 5_000.25m;

    private sealed class Seed(Guid tenant, decimal amount = 1m)
    {
        public decimal Amount { get; set; } = amount;

        public decimal Preferred { get; } = amount;

        public Guid Tenant { get; } = tenant;

        public string Marker => $"SWEEP-{Tenant:N}";

        /// <summary>Every guid written for this tenant (tenant id, primary and foreign keys), by table.</summary>
        public Dictionary<string, List<Guid>> Guids { get; } = new();

        public Dictionary<string, int> RowCounts { get; } = new();

        public List<string> Texts { get; } = [];

        public IEnumerable<Guid> AllGuids => Guids.Values.SelectMany(g => g).Distinct();
    }

    private static IEnumerable<IEntityType> TenantOwnedRoots(IModel model) =>
        model.GetEntityTypes().Where(e => !e.IsOwned() && e.BaseType is null && e.GetTableName() is not null && e.FindProperty("TenantId") is not null);

    private static async Task SeedTenantAsync(IntegrationTestFixture fixture, IModel model, Seed seed)
    {
        await using var conn = new NpgsqlConnection(fixture.ConnectionString);
        await conn.OpenAsync();
        await using (var replica = new NpgsqlCommand("SET session_replication_role = replica", conn))
        {
            await replica.ExecuteNonQueryAsync(); // generated rows need not satisfy foreign keys; the filter is what is under test
        }

        foreach (var root in TenantOwnedRoots(model).GroupBy(e => e.GetTableName()!).Select(g => g.First()))
        {
            var table = root.GetTableName()!;
            var schema = root.GetSchema();
            var id = StoreObjectIdentifier.Table(table, schema);
            seed.Amount = seed.Preferred;
            var guidsBefore = seed.Guids.ToDictionary(kv => kv.Key, kv => kv.Value.Count);
            var textsBefore = seed.Texts.Count;
          retry:
            var columns = new List<(string Name, object Value, string? ColumnType)>();
            foreach (var type in model.GetEntityTypes().Where(e => e.GetTableName() == table && e.GetSchema() == schema))
            {
                foreach (var p in type.GetProperties())
                {
                    var column = p.GetColumnName(id);
                    if (column is null || column == "xmin" || (p.ValueGenerated != ValueGenerated.Never && p.GetTypeMapping().Converter?.ProviderClrType != typeof(Guid) && p.ClrType != typeof(Guid))
                        || p.GetComputedColumnSql() is not null || columns.Any(c => c.Name == column))
                    {
                        continue;
                    }

                    var required = !p.IsNullable || p.IsPrimaryKey() || p.Name == "TenantId";
                    if (!required)
                    {
                        continue;
                    }

                    var value = p.Name == "TenantId" ? seed.Tenant : Generate(p, seed, table, column);
                    columns.Add((column, value, p.GetColumnType()));
                    if (value is Guid g)
                    {
                        (seed.Guids.TryGetValue(table, out var list) ? list : seed.Guids[table] = []).Add(g);
                    }
                    else if (value is string s && s.StartsWith(seed.Marker, StringComparison.Ordinal))
                    {
                        seed.Texts.Add(s);
                    }
                }
            }

            var sql = $"INSERT INTO \"{table}\" ({string.Join(", ", columns.Select(c => $"\"{c.Name}\""))}) VALUES ({string.Join(", ", columns.Select((_, i) => $"@p{i}"))})";
            var cmd = new NpgsqlCommand(sql, conn);
            for (var i = 0; i < columns.Count; i++)
            {
                var (_, value, columnType) = columns[i];
                var param = new NpgsqlParameter($"p{i}", value);
                if (columnType is not null && columnType.Contains("json", StringComparison.OrdinalIgnoreCase) && value is string)
                {
                    param.NpgsqlDbType = columnType.Contains("jsonb", StringComparison.OrdinalIgnoreCase) ? NpgsqlDbType.Jsonb : NpgsqlDbType.Json;
                }

                cmd.Parameters.Add(param);
            }

            try
            {
                await cmd.ExecuteNonQueryAsync();
            }
            catch (PostgresException ex) when (ex.SqlState is "23514" or "22003" && seed.Amount != 1m)
            {
                // A check constraint or a narrow numeric column rejected the distinctive figure: this table carries the plain one.
                seed.Guids.Remove(table);
                if (guidsBefore.TryGetValue(table, out var kept) && kept > 0)
                {
                    seed.Guids[table] = [];
                }

                seed.Texts.RemoveRange(textsBefore, seed.Texts.Count - textsBefore);
                seed.Amount = 1m;
                await cmd.DisposeAsync();
                goto retry;
            }
            catch (PostgresException ex)
            {
                throw new InvalidOperationException($"The sweep could not generate a row for table '{table}' ({ex.MessageText}). Teach Generate() the column type.", ex);
            }

            await cmd.DisposeAsync();
            seed.RowCounts[table] = 1;
        }
    }

    private static object Generate(IProperty p, Seed seed, string table, string column)
    {
        var model = Nullable.GetUnderlyingType(p.ClrType) ?? p.ClrType;
        var mapping = p.GetTypeMapping();
        var converter = mapping.Converter;
        if (model.IsEnum)
        {
            var first = Enum.GetValues(model).GetValue(0)!;
            return converter is null ? Convert.ChangeType(first, Enum.GetUnderlyingType(model)) : converter.ConvertToProvider(first)!;
        }

        if (converter?.ProviderClrType == typeof(string) && model != typeof(string))
        {
            // A JSON-serialised collection: an empty one that the converter can read back.
            if (typeof(IDictionary).IsAssignableFrom(model) || model.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IDictionary<,>)))
            {
                return "{}";
            }

            if (typeof(IEnumerable).IsAssignableFrom(model))
            {
                return "[]";
            }
        }

        if (column.EndsWith("_json", StringComparison.OrdinalIgnoreCase))
        {
            return "[]";
        }

        var providerRaw = converter?.ProviderClrType ?? mapping.ClrType;
        var provider = Nullable.GetUnderlyingType(providerRaw) ?? providerRaw;
        var max = p.GetMaxLength();
        return provider switch
        {
            _ when provider == typeof(Guid) => Guid.NewGuid(),
            _ when provider == typeof(string) => Text(seed, table, column, max, p.GetColumnType()),
            _ when provider == typeof(int) => 1,
            _ when provider == typeof(long) => 1L,
            _ when provider == typeof(short) => (short)1,
            _ when provider == typeof(byte) => (byte)1,
            _ when provider == typeof(decimal) => FitPrecision(seed.Amount, p.GetPrecision() ?? ParsePrecision(p.GetColumnType()).Precision, p.GetScale() ?? ParsePrecision(p.GetColumnType()).Scale),
            _ when provider == typeof(double) => (double)seed.Amount,
            _ when provider == typeof(float) => 1f,
            _ when provider == typeof(bool) => false,
            _ when provider == typeof(DateOnly) => new DateOnly(2026, 6, 15),
            _ when provider == typeof(DateTime) => new DateTime(2026, 6, 15, 12, 0, 0, DateTimeKind.Utc),
            _ when provider == typeof(DateTimeOffset) => new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero),
            _ when provider == typeof(TimeSpan) => TimeSpan.FromHours(1),
            _ when provider == typeof(byte[]) => new byte[] { 1, 2, 3 },
            _ => throw new NotSupportedException($"Sweep cannot generate a value for {table}.{column} ({provider.Name}); extend Generate()."),
        };
    }

    private static (int? Precision, int? Scale) ParsePrecision(string? columnType)
    {
        var m = System.Text.RegularExpressions.Regex.Match(columnType ?? string.Empty, @"\((\d+)\s*,\s*(\d+)\)");
        return m.Success ? (int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value)) : (null, null);
    }

    private static decimal FitPrecision(decimal value, int? precision, int? scale)
    {
        if (precision is not { } digits)
        {
            return value;
        }

        var integerDigits = Math.Max(1, digits - (scale ?? 0));
        var ceiling = (decimal)Math.Pow(10, integerDigits) - 1m;
        return Math.Min(value, ceiling);
    }

    private static string Text(Seed seed, string table, string column, int? max, string? columnType)
    {
        if (columnType is not null && columnType.Contains("json", StringComparison.OrdinalIgnoreCase))
        {
            return "[]";
        }

        if (max is { } m && m <= 3)
        {
            return "USD"; // currency-style columns: too short to carry a marker
        }

        var value = $"{seed.Marker}-{table}.{column}";
        return max is { } limit && value.Length > limit ? value[..limit] : value;
    }

    private async Task<(Seed A, Seed B, FlowLedgerDbContext Probe)> SeedTwoAsync()
    {
        var probe = fixture.CreateProductionStyleContext(null);
        var a = new Seed(Guid.NewGuid(), ForeignAmount);
        var b = new Seed(Guid.NewGuid());
        await SeedTenantAsync(fixture, probe.Model, a);
        await SeedTenantAsync(fixture, probe.Model, b);
        return (a, b, probe);
    }

    // ── (1) every tenant-owned entity type is filtered on the real database ──

    [DockerFact]
    public async Task Every_tenant_owned_entity_type_shows_a_tenant_only_its_own_rows()
    {
        var (a, b, probe) = await SeedTwoAsync();
        await using var _ = probe;
        var types = TenantOwnedRoots(probe.Model).ToList();
        types.Count.Should().BeGreaterThan(20, "the sweep must find the tenant-owned entities or it proves nothing");

        var offenders = new List<string>();
        foreach (var (seed, other) in new[] { (a, b), (b, a) })
        {
            await using var scoped = fixture.CreateProductionStyleContext(new TestTenantContext(seed.Tenant));
            await using var admin = fixture.CreateProductionStyleContext(null);
            foreach (var type in types)
            {
                var table = type.GetTableName()!;
                var seeded = seed.RowCounts.GetValueOrDefault(table);
                var visible = CountOf(scoped, type.ClrType);
                var total = CountOf(admin, type.ClrType);
                if (total < 2)
                {
                    offenders.Add($"{type.ClrType.Name}: the unscoped context sees {total} rows, so the seed did not land (sweep is blind here)");
                }
                else if (visible != seeded)
                {
                    offenders.Add($"{type.ClrType.Name} ({table}): tenant {seed.Tenant:N} sees {visible} rows but owns {seeded} (other tenant {other.Tenant:N} has {other.RowCounts.GetValueOrDefault(table)})");
                }
            }
        }

        offenders.Should().BeEmpty("a tenant must see exactly the rows it owns in every tenant-owned table");
    }

    private static int CountOf(FlowLedgerDbContext db, Type clr)
    {
        var set = typeof(DbContext).GetMethods().First(m => m.Name == "Set" && m.GetParameters().Length == 0).MakeGenericMethod(clr).Invoke(db, null)!;
        var count = typeof(Queryable).GetMethods().First(m => m.Name == nameof(Queryable.Count) && m.GetParameters().Length == 1).MakeGenericMethod(clr);
        return (int)count.Invoke(null, [set])!;
    }

    // ── (2) every store method, called by B with A's ids and text, returns and changes nothing of A's ──

    private static readonly Assembly ApplicationAssembly = typeof(FlowLedger.Application.Abstractions.ITenantDataVersion).Assembly;

    /// <summary>Stores whose methods take host-level or session state the sweep cannot fabricate; each needs a reason.</summary>
    private static readonly Dictionary<string, string> NotSwept = new(StringComparer.Ordinal)
    {
    };

    [DockerFact]
    public async Task Every_store_method_called_by_another_tenant_with_foreign_ids_returns_and_changes_nothing_of_the_first_tenants()
    {
        var (a, b, probe) = await SeedTwoAsync();
        await using var _ = probe;
        var model = probe.Model;

        var storeTypes = typeof(FlowLedgerDbContext).Assembly.GetTypes()
            .Where(t => t is { IsClass: true, IsAbstract: false, IsGenericTypeDefinition: false } && !t.IsNested)
            .Select(t => (Type: t, Interfaces: t.GetInterfaces().Where(i => i.Assembly == ApplicationAssembly).ToList()))
            .Where(x => x.Interfaces.Count > 0)
            .OrderBy(x => x.Type.Name)
            .ToList();

        var bleeds = new List<string>();
        var unconstructible = new List<string>();
        var swept = new HashSet<string>();
        var methodsCalled = 0;
        var methodsUnsupported = 0;
        var unsupported = new List<string>();
        var blind = new List<string>();
        var errors = new Dictionary<string, string>();
        var positiveControls = new HashSet<string>();

        foreach (var (type, interfaces) in storeTypes)
        {
            if (NotSwept.ContainsKey(type.Name))
            {
                continue;
            }

            var ctor = type.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .Where(c => c.GetParameters().All(p => Supplies(p.ParameterType) || p.HasDefaultValue))
                .OrderByDescending(c => c.GetParameters().Length)
                .FirstOrDefault();
            if (ctor is null)
            {
                unconstructible.Add(type.Name);
                continue;
            }

            var methods = interfaces.SelectMany(i => i.GetMethods()).Distinct()
                .ToList();
            foreach (var method in methods)
            {
                var arguments = ArgumentSets(method, a, b.Tenant).Take(14).ToList();
                if (arguments.Count == 0)
                {
                    methodsUnsupported++;
                    unsupported.Add($"{type.Name}.{method.Name}({string.Join(", ", method.GetParameters().Select(p => p.ParameterType.Name))})");
                    continue;
                }

                var before = await FingerprintAsync(model, a);
                foreach (var args in arguments)
                {
                    await using var asB = fixture.CreateProductionStyleContext(new TestTenantContext(b.Tenant));
                    var store = ctor.Invoke(ctor.GetParameters().Select(p => Build(p, asB, b)).ToArray());
                    var (result, ok, _) = await InvokeAsync(method, store, args);
                    methodsCalled++;
                    if (ok && Contains(result, a, args) is { } found)
                    {
                        bleeds.Add($"{type.Name}.{method.Name}({Describe(args)}) returned tenant A data: {found}");
                    }
                }

                var after = await FingerprintAsync(model, a);
                foreach (var table in before.Keys.Where(t => before[t] != after[t]))
                {
                    bleeds.Add($"{type.Name}.{method.Name} called as tenant B changed tenant A's rows in {table}");
                }

                // Positive control: the same call as A must be able to see A's data, otherwise "no bleed" would be vacuous.
                blind.Add($"{type.Name}.{method.Name}");
                foreach (var args in ArgumentSets(method, a, a.Tenant).Take(8))
                {
                    await using var asA = fixture.CreateProductionStyleContext(new TestTenantContext(a.Tenant));
                    var store = ctor.Invoke(ctor.GetParameters().Select(p => Build(p, asA, a)).ToArray());
                    var (result, ok, error) = await InvokeAsync(method, store, args);
                    if (error is not null)
                    {
                        errors[$"{type.Name}.{method.Name}"] = error;
                    }

                    if (ok && Contains(result, a, args) is not null)
                    {
                        positiveControls.Add($"{type.Name}.{method.Name}");
                        blind.Remove($"{type.Name}.{method.Name}");
                    }
                }
            }

            swept.Add(type.Name);
        }

        output.WriteLine($"stores swept: {swept.Count}; not constructible: [{string.Join(", ", unconstructible)}]; calls: {methodsCalled}; methods with unsupported parameters: {methodsUnsupported}; positive controls: {positiveControls.Count}");
        output.WriteLine("blind (called, but A's own call showed nothing of A's): " + string.Join("; ", blind));
        output.WriteLine("errors as A: " + string.Join("; ", blind.Where(errors.ContainsKey).Select(m => $"{m} => {errors[m]}")));
        output.WriteLine("unsupported: " + string.Join("; ", unsupported));
        output.WriteLine("positive controls: " + string.Join(", ", positiveControls.Order()));

        bleeds.Should().BeEmpty("no store method may expose or change another tenant's rows");
        swept.Count.Should().BeGreaterThanOrEqualTo(20, $"the sweep must keep covering the stores (not constructible: {string.Join(", ", unconstructible)})");
        positiveControls.Count.Should().BeGreaterThanOrEqualTo(25, "the sweep must be able to see tenant data through the stores it checks, or an empty result proves nothing");
    }

    private static bool Supplies(Type t) =>
        t == typeof(FlowLedgerDbContext) || t == typeof(ITenantContext) || t == typeof(TimeProvider);

    private static object? Build(ParameterInfo p, FlowLedgerDbContext db, Seed seed)
    {
        if (p.ParameterType == typeof(FlowLedgerDbContext))
        {
            return db;
        }

        if (p.ParameterType == typeof(ITenantContext))
        {
            return new TestTenantContext(seed.Tenant);
        }

        if (p.ParameterType == typeof(TimeProvider))
        {
            return FlowLedger.TestSupport.TestClock.Provider;
        }

        return p.HasDefaultValue ? p.DefaultValue : null;
    }

    /// <summary>Argument lists for a method built from tenant A's real values; empty when a parameter type cannot be fabricated.</summary>
    private static IEnumerable<object?[]> ArgumentSets(MethodInfo method, Seed a, Guid callerTenant)
    {
        var parameters = method.GetParameters();
        var guids = a.AllGuids.Where(g => g != a.Tenant).Concat([a.Tenant]).ToList();
        var variations = Math.Max(1, Math.Max(guids.Count, a.Texts.Count));
        for (var i = 0; i < variations; i++)
        {
            var args = new object?[parameters.Length];
            for (var k = 0; k < parameters.Length; k++)
            {
                if (parameters[k].ParameterType == typeof(Guid)
                    && parameters[k].Name is "tenantId" or "tenant" or "householdTenantId")
                {
                    // Stores that take the tenant as an argument are called both as themselves (the id is right, the keys are foreign)
                    // and naming tenant A outright (they must refuse or return nothing).
                    args[k] = i % 2 == 0 ? callerTenant : a.Tenant;
                    continue;
                }

                if (!TryArg(parameters[k].ParameterType, guids, a.Texts, i + k, out args[k]))
                {
                    yield break;
                }
            }

            yield return args;
        }
    }

    private static bool TryArg(Type t, List<Guid> guids, List<string> texts, int i, out object? value)
    {
        var u = Nullable.GetUnderlyingType(t) ?? t;
        value = null;
        if (t == typeof(CancellationToken))
        {
            value = CancellationToken.None;
        }
        else if (u == typeof(Guid))
        {
            value = guids[i % guids.Count];
        }
        else if (u == typeof(string))
        {
            value = texts.Count == 0 ? "x" : texts[i % texts.Count];
        }
        else if (u == typeof(int))
        {
            value = 50;
        }
        else if (u == typeof(long))
        {
            value = 50L;
        }
        else if (u == typeof(decimal))
        {
            value = 1m;
        }
        else if (u == typeof(bool))
        {
            value = i % 2 == 0;
        }
        else if (u == typeof(DateOnly))
        {
            value = new DateOnly(2026, 6, 15);
        }
        else if (u == typeof(DateTime))
        {
            value = new DateTime(2026, 6, 15, 12, 0, 0, DateTimeKind.Utc);
        }
        else if (u == typeof(DateTimeOffset))
        {
            value = new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);
        }
        else if (u.IsEnum)
        {
            var values = Enum.GetValues(u);
            value = values.GetValue(i % values.Length);
        }
        else if (u == typeof(Guid[]) || (t.IsGenericType && t.GetGenericArguments().SequenceEqual([typeof(Guid)])
            && (t.GetGenericTypeDefinition() == typeof(IReadOnlyCollection<>) || t.GetGenericTypeDefinition() == typeof(IEnumerable<>)
                || t.GetGenericTypeDefinition() == typeof(IReadOnlyList<>) || t.GetGenericTypeDefinition() == typeof(IReadOnlySet<>)
                || t.GetGenericTypeDefinition() == typeof(ISet<>) || t.GetGenericTypeDefinition() == typeof(HashSet<>)
                || t.GetGenericTypeDefinition() == typeof(List<>))))
        {
            var all = guids.ToArray();
            value = u == typeof(Guid[]) ? all
                : t.GetGenericTypeDefinition() == typeof(HashSet<>) || t.GetGenericTypeDefinition() == typeof(ISet<>) || t.GetGenericTypeDefinition() == typeof(IReadOnlySet<>)
                    ? new HashSet<Guid>(all)
                    : t.GetGenericTypeDefinition() == typeof(List<>) ? new List<Guid>(all) : all;
        }
        else if (t.IsGenericType && t.GetGenericArguments() is [var s] && s == typeof(string)
            && (t.GetGenericTypeDefinition() == typeof(IReadOnlyCollection<>) || t.GetGenericTypeDefinition() == typeof(IEnumerable<>) || t.GetGenericTypeDefinition() == typeof(IReadOnlyList<>)))
        {
            value = texts.ToArray();
        }
        else if (u is { IsValueType: true, IsPrimitive: false } && u.Namespace?.StartsWith("FlowLedger", StringComparison.Ordinal) == true
            && u.GetMethod("From", BindingFlags.Public | BindingFlags.Static, [typeof(Guid)]) is { } from)
        {
            value = from.Invoke(null, [guids[i % guids.Count]]); // strongly typed ids (AccountId, CategoryId, ...)
        }
        else if (TryConstruct(u, guids, texts, i, out var built))
        {
            value = built;
        }
        else
        {
            return false;
        }

        return true;
    }

    /// <summary>Builds a request/filter DTO (a record or class in a FlowLedger assembly that is not an aggregate) from tenant A's values.</summary>
    private static bool TryConstruct(Type u, List<Guid> guids, List<string> texts, int i, out object? built)
    {
        built = null;
        if (u.IsAbstract || u.IsInterface || u.IsArray || u.Namespace?.StartsWith("FlowLedger", StringComparison.Ordinal) != true
            || typeof(FlowLedger.SharedKernel.IAggregateRoot).IsAssignableFrom(u) || u.Assembly == typeof(FlowLedgerDbContext).Assembly && u.Name.EndsWith("Record", StringComparison.Ordinal))
        {
            return false;
        }

        foreach (var ctor in u.GetConstructors().OrderByDescending(c => c.GetParameters().Length))
        {
            var ps = ctor.GetParameters();
            var args = new object?[ps.Length];
            var ok = true;
            for (var k = 0; k < ps.Length && ok; k++)
            {
                if (TryArg(ps[k].ParameterType, guids, texts, i + k, out args[k]))
                {
                    continue;
                }

                if (ps[k].HasDefaultValue)
                {
                    args[k] = ps[k].DefaultValue;
                }
                else if (!ps[k].ParameterType.IsValueType)
                {
                    args[k] = null;
                }
                else
                {
                    ok = false;
                }
            }

            if (!ok)
            {
                continue;
            }

            try
            {
                built = ctor.Invoke(args);
                return true;
            }
            catch
            {
                // try the next constructor
            }
        }

        return false;
    }

    private static async Task<(object? Result, bool Ok, string? Error)> InvokeAsync(MethodInfo method, object store, object?[] args)
    {
        try
        {
            var returned = method.Invoke(store, args);
            switch (returned)
            {
                case Task task:
                    await task;
                    return (task.GetType().IsGenericType ? task.GetType().GetProperty("Result")!.GetValue(task) : null, true, null);
                case null:
                    return (null, true, null);
                default:
                    if (returned.GetType().FullName?.StartsWith("System.Threading.Tasks.ValueTask", StringComparison.Ordinal) == true)
                    {
                        var task2 = (Task)returned.GetType().GetMethod("AsTask")!.Invoke(returned, null)!;
                        await task2;
                        return (task2.GetType().IsGenericType ? task2.GetType().GetProperty("Result")!.GetValue(task2) : null, true, null);
                    }

                    return (returned, true, null);
            }
        }
        catch (Exception ex)
        {
            // A call that throws returned nothing; generated rows are not always valid input for every method. The positive-control floor
            // keeps this from hiding a systematic failure.
            var inner = ex is TargetInvocationException { InnerException: { } real } ? real : ex;
            return (null, false, $"{inner.GetType().Name}: {inner.Message.ReplaceLineEndings(" ")}");
        }
    }

    private static string Describe(object?[] args) => string.Join(", ", args.Select(a => a switch
    {
        null => "null",
        string s => $"\"{s}\"",
        IEnumerable e => "[" + e.Cast<object>().Count() + " items]",
        _ => a.ToString(),
    }));

    /// <summary>Walks a result looking for any of tenant A's guids or text that the caller did not itself pass in.</summary>
    private static string? Contains(object? result, Seed a, object?[] args)
    {
        if (result is null)
        {
            return null;
        }

        var passed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var arg in args)
        {
            foreach (var leaf in Leaves(arg))
            {
                passed.Add(leaf);
            }
        }

        var guids = a.AllGuids.Select(g => g.ToString()).Concat(a.AllGuids.Select(g => g.ToString("N"))).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var visited = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var budget = 20000;
        return Walk(result, 0);

        string? Walk(object? node, int depth)
        {
            if (node is null || depth > 7 || --budget < 0)
            {
                return null;
            }

            switch (node)
            {
                case string s:
                    return !passed.Contains(s) && s.Contains(a.Marker, StringComparison.Ordinal) ? $"text '{s}'" : null;
                case Guid g:
                    return !passed.Contains(g.ToString()) && guids.Contains(g.ToString()) ? $"guid {g}" : null;
                case decimal d:
                    return Math.Abs(d) >= ForeignAmount - 1m ? $"amount {d} (a multiple of tenant A's seeded figure)" : null;
                case double d:
                    return Math.Abs(d) >= (double)ForeignAmount - 1d ? $"amount {d}" : null;
            }

            var type = node.GetType();
            if (type.IsPrimitive || type.IsEnum || node is decimal or DateOnly or DateTime or DateTimeOffset or TimeSpan or Type)
            {
                return null;
            }

            if (!type.IsValueType && !visited.Add(node))
            {
                return null;
            }

            if (node is IDictionary dict)
            {
                foreach (DictionaryEntry e in dict)
                {
                    var hit = Walk(e.Key, depth + 1) ?? Walk(e.Value, depth + 1);
                    if (hit is not null)
                    {
                        return hit;
                    }
                }

                return null;
            }

            if (node is IEnumerable items)
            {
                foreach (var item in items)
                {
                    if (Walk(item, depth + 1) is { } hit)
                    {
                        return hit;
                    }
                }

                return null;
            }

            foreach (var prop in type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.GetIndexParameters().Length == 0 && p.CanRead))
            {
                object? value;
                try
                {
                    value = prop.GetValue(node);
                }
                catch
                {
                    continue;
                }

                if (Walk(value, depth + 1) is { } hit)
                {
                    return hit;
                }
            }

            return null;
        }
    }

    private static IEnumerable<string> Leaves(object? arg)
    {
        switch (arg)
        {
            case null:
                yield break;
            case string s:
                yield return s;
                break;
            case Guid g:
                yield return g.ToString();
                break;
            case IEnumerable e:
                foreach (var item in e)
                {
                    foreach (var leaf in Leaves(item))
                    {
                        yield return leaf;
                    }
                }

                break;
            default:
                if (arg.GetType().IsValueType && !arg.GetType().IsPrimitive && arg.GetType().Namespace?.StartsWith("FlowLedger", StringComparison.Ordinal) == true)
                {
                    foreach (var p in arg.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.GetIndexParameters().Length == 0))
                    {
                        foreach (var leaf in Leaves(p.GetValue(arg)))
                        {
                            yield return leaf;
                        }
                    }
                }

                break;
        }
    }

    /// <summary>A content hash of every tenant-owned table's rows for a tenant, to prove a call changed nothing.</summary>
    private async Task<Dictionary<string, string>> FingerprintAsync(IModel model, Seed seed)
    {
        var tables = TenantOwnedRoots(model).Select(e => e.GetTableName()!).Distinct().Order().ToList();
        var sql = new StringBuilder();
        foreach (var table in tables)
        {
            if (sql.Length > 0)
            {
                sql.Append(" UNION ALL ");
            }

            sql.Append($"SELECT '{table}', COALESCE(md5(string_agg(t::text, ',' ORDER BY t::text)), '') FROM \"{table}\" t WHERE tenant_id = @tenant");
        }

        await using var conn = new NpgsqlConnection(fixture.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql.ToString(), conn);
        cmd.Parameters.AddWithValue("tenant", seed.Tenant);
        var map = new Dictionary<string, string>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            map[reader.GetString(0)] = reader.GetString(1);
        }

        return map;
    }
}
