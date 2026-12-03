using NetArchTest.Rules;

namespace FlowLedger.Architecture.Tests;

/// <summary>
/// ADR 0023 P2: the ledger-facing layers must stay ignorant of the tenant directory (identities, login links, tenant_ref, the
/// directory key). Only Infrastructure (and the hosts that wire it) may touch <c>FlowLedger.Infrastructure.TenantDirectory</c>.
/// </summary>
public sealed class TenantDirectoryIsolationTests
{
    private const string DirectoryNamespace = "FlowLedger.Infrastructure.TenantDirectory";

    [Fact]
    public void Domain_does_not_reference_directory_types()
    {
        var result = Types.InAssembly(typeof(FlowLedger.Domain.Aggregates.Account).Assembly)
            .Should().NotHaveDependencyOnAny(DirectoryNamespace)
            .GetResult();

        Assert.True(result.IsSuccessful, $"Domain must not reference the directory. Failing types: {string.Join(", ", result.FailingTypeNames ?? [])}");
    }

    [Fact]
    public void Application_does_not_reference_directory_types()
    {
        var result = Types.InAssembly(typeof(FlowLedger.Application.Abstractions.IDomainEventDispatcher).Assembly)
            .Should().NotHaveDependencyOnAny(DirectoryNamespace)
            .GetResult();

        Assert.True(result.IsSuccessful, $"Application must not reference the directory. Failing types: {string.Join(", ", result.FailingTypeNames ?? [])}");
    }

    [Fact]
    public void Domain_and_Application_do_not_mention_the_directory_identifiers()
    {
        // Name-level guard: the directory vocabulary must not leak into the ledger layers even without a type dependency.
        foreach (var assembly in new[] { typeof(FlowLedger.Domain.Aggregates.Account).Assembly, typeof(FlowLedger.Application.Abstractions.IDomainEventDispatcher).Assembly })
        {
            var offenders = assembly.GetTypes()
                .Where(t => t.Name.Contains("TenantRef", StringComparison.Ordinal) || t.Name.Contains("LedgerTenantIdDeriver", StringComparison.Ordinal))
                .Select(t => t.FullName)
                .ToList();
            Assert.True(offenders.Count == 0, $"{assembly.GetName().Name} declares directory-only concepts: {string.Join(", ", offenders)}");
        }
    }
}
