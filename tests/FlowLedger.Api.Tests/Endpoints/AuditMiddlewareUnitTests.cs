using FlowLedger.Api.Middleware;
using FlowLedger.Infrastructure.HostStores;
using FlowLedger.SharedKernel;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlowLedger.Api.Tests.Endpoints;

public sealed class AuditMiddlewareUnitTests
{
    private sealed class CapturingAudit : IAuditLog
    {
        public List<AuditEvent> Events { get; } = [];

        public Task AppendAsync(AuditEvent auditEvent, CancellationToken ct = default)
        {
            Events.Add(auditEvent);
            return Task.CompletedTask;
        }
    }

    private sealed class FixedTime : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 1, 31, 23, 59, 59, TimeSpan.Zero);
    }

    private static DefaultHttpContext AuditedContext()
    {
        var context = new DefaultHttpContext();
        context.SetEndpoint(new Endpoint(null, new EndpointMetadataCollection(new EndpointNameMetadata("BackupNow")), "BackupNow"));
        context.Request.Path = "/api/data/backup-now";
        return context;
    }

    [Fact]
    public async Task A_throwing_handler_is_audited_as_500_and_the_exception_still_propagates()
    {
        var audit = new CapturingAudit();
        var middleware = new AuditMiddleware(_ => throw new InvalidOperationException("boom"), NullLogger<AuditMiddleware>.Instance);

        var act = () => middleware.InvokeAsync(AuditedContext(), audit, new FixedTime());

        await act.Should().ThrowAsync<InvalidOperationException>();
        audit.Events.Should().ContainSingle().Which.Should().Match<AuditEvent>(e => e.Action == "data.backup_now" && e.StatusCode == 500);
    }

    [Fact]
    public async Task A_failing_audit_write_never_breaks_the_request()
    {
        var middleware = new AuditMiddleware(_ => Task.CompletedTask, NullLogger<AuditMiddleware>.Instance);
        var act = () => middleware.InvokeAsync(AuditedContext(), new ThrowingAudit(), new FixedTime());
        await act.Should().NotThrowAsync();
    }

    private sealed class FixedTenant(Guid tenantId) : ITenantContext
    {
        public Guid TenantId => tenantId;

        public Guid UserId => Guid.NewGuid();
    }

    private static DefaultHttpContext ExportContext(Guid tenantId)
    {
        var context = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddSingleton<ITenantContext>(new FixedTenant(tenantId)).BuildServiceProvider(),
        };
        context.SetEndpoint(new Endpoint(null, new EndpointMetadataCollection(new EndpointNameMetadata("ExportMyData")), "ExportMyData"));
        context.Request.Path = "/api/account/export";
        return context;
    }

    [Fact]
    public async Task An_account_export_also_writes_a_tenant_less_operator_record_with_only_a_hashed_tenant_reference()
    {
        var tenantId = Guid.NewGuid();
        var audit = new CapturingAudit();
        var middleware = new AuditMiddleware(_ => Task.CompletedTask, NullLogger<AuditMiddleware>.Instance);

        await middleware.InvokeAsync(ExportContext(tenantId), audit, new FixedTime());

        audit.Events.Should().HaveCount(2);
        audit.Events.Should().ContainSingle(e => e.Action == "tenant.self_export" && e.TenantId == tenantId, "the existing per-tenant row is kept");
        var record = audit.Events.Single(e => e.Action == AuditMiddleware.OperatorExportAction);
        record.TenantId.Should().BeNull("erasure deletes audit rows by tenant id, so this one must not carry it");
        record.OccurredUtc.Should().Be(new DateTimeOffset(2026, 1, 31, 23, 59, 59, TimeSpan.Zero));
        record.Target.Should().Be($"tenantRef={AuditMiddleware.TenantRef(tenantId)} scope=own-tenant status=200");
        record.Actor.Should().NotContain(tenantId.ToString("D"));
        (record.Actor + record.Target + record.RemoteIp + record.TraceId).Should().NotContain(tenantId.ToString("D"), "the tenant id is not recoverable from the row");
    }

    [Fact]
    public async Task The_operator_record_is_written_for_a_failed_export_too_and_only_for_exports()
    {
        var tenantId = Guid.NewGuid();
        var audit = new CapturingAudit();
        var middleware = new AuditMiddleware(_ => throw new InvalidOperationException("boom"), NullLogger<AuditMiddleware>.Instance);
        await ((Func<Task>)(() => middleware.InvokeAsync(ExportContext(tenantId), audit, new FixedTime()))).Should().ThrowAsync<InvalidOperationException>();
        audit.Events.Single(e => e.Action == AuditMiddleware.OperatorExportAction).StatusCode.Should().Be(500);

        var other = new CapturingAudit();
        await new AuditMiddleware(_ => Task.CompletedTask, NullLogger<AuditMiddleware>.Instance).InvokeAsync(AuditedContext(), other, new FixedTime());
        other.Events.Should().NotContain(e => e.Action == AuditMiddleware.OperatorExportAction);
    }

    [Fact]
    public void The_tenant_reference_is_stable_distinct_per_tenant_and_not_the_id()
    {
        var a = Guid.NewGuid();
        AuditMiddleware.TenantRef(a).Should().Be(AuditMiddleware.TenantRef(a)).And.MatchRegex("^[0-9a-f]{64}$").And.NotContain(a.ToString("N"));
        AuditMiddleware.TenantRef(a).Should().NotBe(AuditMiddleware.TenantRef(Guid.NewGuid()));
    }

    private sealed class ThrowingAudit : IAuditLog
    {
        public Task AppendAsync(AuditEvent auditEvent, CancellationToken ct = default) => throw new InvalidOperationException("db down");
    }
}
