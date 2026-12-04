using FlowLedger.Api.Auth;
using Microsoft.Extensions.Options;

namespace FlowLedger.Api.Tenancy;

/// <summary>
/// The login (not just the tenant) behind a request (#353). The Web app names it in <c>X-Login-Id</c>. When a tenant signing key is configured the
/// header must also carry <c>X-Login-Sig</c>, a MAC over the tenant, the login, the request's <c>X-Tenant-Sig</c> (which already binds the method, path
/// and a single-use nonce) and the method and path, so the id cannot be swapped or replayed on another request. Only read when roles are enabled.
/// </summary>
internal interface IActingLogin
{
    /// <summary>The login named by this request for <paramref name="tenantId"/>, or null when absent, malformed or not properly signed.</summary>
    Guid? LoginFor(Guid tenantId);
}

internal sealed class HeaderActingLogin(IHttpContextAccessor accessor, IOptions<ApiOptions> options) : IActingLogin
{
    public const string IdHeader = "X-Login-Id";
    public const string SigHeader = "X-Login-Sig";

    public Guid? LoginFor(Guid tenantId)
    {
        var http = accessor.HttpContext;
        if (http is null || !Guid.TryParse(http.Request.Headers[IdHeader].ToString(), out var login) || login == Guid.Empty)
        {
            return null;
        }

        var key = options.Value.TenantSigningKey;
        if (string.IsNullOrEmpty(key))
        {
            return login; // no signing key: the tenant header is trusted the same way
        }

        var path = http.Request.PathBase.Add(http.Request.Path).Value ?? string.Empty;
        return TenantAssertion.VerifyLogin(key, tenantId, login, http.Request.Headers["X-Tenant-Sig"].ToString(), http.Request.Headers[SigHeader].ToString(), http.Request.Method, path)
            ? login
            : null;
    }
}
