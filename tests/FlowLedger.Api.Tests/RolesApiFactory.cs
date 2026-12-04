using Microsoft.AspNetCore.Hosting;

namespace FlowLedger.Api.Tests;

/// <summary>Host with tenant roles on (<c>Tenancy:Roles:Enabled</c>, #353) and a tenant signing key, so the acting login must be vouched for too.</summary>
public sealed class RolesApiFactory : FlowLedgerApiFactory
{
    public const string SigningKey = "roles-signing-key-0123456789abcdef0123456789";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("Api:TenantSigningKey", SigningKey);
        builder.UseSetting("Tenancy:Roles:Enabled", "true");
    }
}
