using FlowLedger.Infrastructure;
using FlowLedger.Infrastructure.Persistence;
using FlowLedger.SharedKernel;

namespace FlowLedger.Api;

/// <summary>
/// <c>dotnet FlowLedger.Api.dll --migrate</c>: applies pending EF Core migrations (under the shared Postgres advisory lock, after a
/// verified pre-migration snapshot, exactly like the auto-migration path) and exits 0, or non-zero on failure. Runs no web server.
/// </summary>
internal static class MigrateCommand
{
    public const string Flag = "--migrate";

    public static async Task<int> RunAsync(string[] args, Action<IServiceCollection>? configureServices = null)
    {
        var builder = Host.CreateApplicationBuilder(args);
        // ADR 0023 P3: an optional separate migration role (table owner / DDL) so the runtime role needs neither.
        if (builder.Configuration.GetConnectionString("flowledger-migrator") is { Length: > 0 } migrator)
        {
            builder.Configuration["ConnectionStrings:flowledger"] = migrator;
        }

        // ADR 0023 P5: with sharding on, --migrate applies to every shard (each under its own advisory lock). A shard may name its own
        // migration role: ConnectionStrings:flowledger-migrator-shard-<name> replaces ConnectionStrings:flowledger-shard-<name> for this run.
        foreach (var child in builder.Configuration.GetSection("ConnectionStrings").GetChildren().ToList())
        {
            if (child.Key.StartsWith(FlowLedger.Infrastructure.Sharding.ShardingSettings.MigratorPrefix, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(child.Value))
            {
                var shard = child.Key[FlowLedger.Infrastructure.Sharding.ShardingSettings.MigratorPrefix.Length..];
                builder.Configuration["ConnectionStrings:" + FlowLedger.Infrastructure.Sharding.ShardingSettings.ConnectionPrefix + shard] = child.Value;
            }
        }

        builder.Services.AddScoped<ITenantContext>(_ => UnscopedTenantContext.Instance);
        builder.Services.AddInfrastructure(builder.Configuration);
        builder.Services.AddDatabaseMigrationService();
        configureServices?.Invoke(builder.Services); // test seam only: the CLI entry point never passes one

        try
        {
            using var host = builder.Build();
            await host.StartAsync();
            await host.StopAsync();
#pragma warning disable RS0030 // CLI command: its stdout is the result the operator reads, not a log
            var shards = host.Services.GetRequiredService<FlowLedger.Infrastructure.Sharding.LedgerShards>();
            Console.WriteLine(shards.Enabled
                ? $"Migrations are up to date on {shards.Names.Count} shard(s): {string.Join(", ", shards.Names)}."
                : "Migrations are up to date.");
#pragma warning restore RS0030
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Migration failed: {ex.Message}");
            return 1;
        }
    }
}
