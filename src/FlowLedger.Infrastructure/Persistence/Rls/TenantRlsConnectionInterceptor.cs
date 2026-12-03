using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;

namespace FlowLedger.Infrastructure.Persistence.Rls;

/// <summary>
/// ADR 0023 P3: when EF opens a connection for a <see cref="FlowLedgerDbContext"/>, tells Postgres which tenant the context is
/// scoped to (<c>app.tenant_id</c>), or that it is the explicit unscoped scope (<c>app.unscoped = on</c>, audited by log and
/// counter). Any other context, or a context whose tenant cannot be read, gets no tenant and therefore sees zero rows: the
/// interceptor fails closed. Registered only when <c>TenantProtection:RowLevelSecurity</c> is true.
/// </summary>
internal sealed partial class TenantRlsConnectionInterceptor(ILogger<TenantRlsConnectionInterceptor>? logger = null) : DbConnectionInterceptor
{
    public override async Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        switch (eventData.Context)
        {
            case FlowLedgerDbContext { IsUnscoped: true }:
                await RlsSession.UnscopeAsync(connection, "unscoped-context", cancellationToken);
                if (logger is not null)
                {
                    LogUnscoped(logger);
                }

                break;
            case FlowLedgerDbContext ctx:
                await RlsSession.ScopeAsync(connection, SafeTenant(ctx), cancellationToken);
                break;
            default:
                await RlsSession.ScopeAsync(connection, null, cancellationToken);
                break;
        }

        await base.ConnectionOpenedAsync(connection, eventData, cancellationToken);
    }

    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
    {
        switch (eventData.Context)
        {
            case FlowLedgerDbContext { IsUnscoped: true }:
                RlsSession.Unscope(connection, "unscoped-context");
                if (logger is not null)
                {
                    LogUnscoped(logger);
                }

                break;
            case FlowLedgerDbContext ctx:
                RlsSession.Scope(connection, SafeTenant(ctx));
                break;
            default:
                RlsSession.Scope(connection, null);
                break;
        }

        base.ConnectionOpened(connection, eventData);
    }

    private static Guid? SafeTenant(FlowLedgerDbContext ctx)
    {
        try
        {
            return ctx.CurrentTenantId;
        }
        catch (Exception)
        {
            return null; // no resolvable tenant: fail closed
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Row-level security: connection opened in the explicit unscoped (all tenants) mode.")]
    private static partial void LogUnscoped(ILogger logger);
}
