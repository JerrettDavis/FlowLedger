using FlowLedger.Infrastructure;
using FlowLedger.Infrastructure.Persistence;
using FlowLedger.Infrastructure.TenantDirectory;
using FlowLedger.SharedKernel;

namespace FlowLedger.Api;

/// <summary>
/// <c>dotnet FlowLedger.Api.dll --directory-populate [--dry-run]</c> (ADR 0023 P2): fills the tenant directory from the ledger's
/// existing <c>tenants</c> and <c>app_users</c>. It only reads the ledger. Idempotent and resumable; <c>--dry-run</c> writes nothing
/// (not even the directory schema) and prints what a real run would add. Requires <c>TenantProtection:Directory=true</c>; exits 0, or
/// non-zero on failure. Runs no web server.
/// </summary>
internal static class DirectoryPopulateCommand
{
    public const string Flag = "--directory-populate";
    public const string DryRunFlag = "--dry-run";

    public static async Task<int> RunAsync(string[] args)
    {
        var dryRun = args.Contains(DryRunFlag);
        var builder = Host.CreateApplicationBuilder(args);
        builder.Services.AddScoped<ITenantContext>(_ => UnscopedTenantContext.Instance);

        try
        {
            builder.Services.AddInfrastructure(builder.Configuration);
            using var host = builder.Build();
            using var scope = host.Services.CreateScope();
            var populator = scope.ServiceProvider.GetService<DirectoryPopulator>();
            if (populator is null)
            {
                Console.Error.WriteLine("The tenant directory is not enabled: set TenantProtection:Directory=true and ConnectionStrings:directory.");
                return 2;
            }

            var report = await populator.RunAsync(dryRun);
#pragma warning disable RS0030 // CLI command: its stdout is the result the operator reads, not a log
            Console.WriteLine(dryRun ? "DRY RUN (nothing was written)" : "Directory populated.");
            Console.WriteLine($"Tenants: {report.LedgerTenants} in ledger, {report.TenantsAlreadyPresent} already present, {report.TenantsCreated} {(dryRun ? "would be created" : "created")}.");
            Console.WriteLine($"Logins:  {report.LedgerLogins} in ledger, {report.LoginsAlreadyPresent} already present, {report.LoginsCreated} {(dryRun ? "would be created" : "created")}.");
            Console.WriteLine($"Tenants implied by logins without a registry row: {report.ImpliedTenantsCreated}.");
#pragma warning restore RS0030
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Directory population failed: {ex.Message}");
            return 1;
        }
    }
}
