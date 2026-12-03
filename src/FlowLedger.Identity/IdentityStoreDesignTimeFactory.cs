using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace FlowLedger.Identity;

/// <summary>Used only by <c>dotnet ef</c>; it never connects. Set <c>FLOWLEDGER_IDENTITY_DESIGN_CONNECTION</c> to point it at a real database.</summary>
internal sealed class IdentityStoreDesignTimeFactory : IDesignTimeDbContextFactory<IdentityStoreDbContext>
{
    public IdentityStoreDbContext CreateDbContext(string[] args)
    {
        var connection = Environment.GetEnvironmentVariable("FLOWLEDGER_IDENTITY_DESIGN_CONNECTION")
            ?? "Host=localhost;Database=flowledger_identity_design;Username=design;Password=design";
        var options = new DbContextOptionsBuilder<IdentityStoreDbContext>()
            .UseNpgsql(connection, o => o.MigrationsHistoryTable(IdentityStoreDbContext.MigrationsHistoryTable, IdentityStoreDbContext.Schema))
            .Options;
        return new IdentityStoreDbContext(options);
    }
}
