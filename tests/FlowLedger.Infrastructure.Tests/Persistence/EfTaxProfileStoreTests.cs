using FlowLedger.Application.Features.Tax;
using FlowLedger.Infrastructure.Persistence.Repositories;
using FlowLedger.Infrastructure.Tests.Helpers;
using FluentAssertions;

namespace FlowLedger.Infrastructure.Tests.Persistence;

/// <summary>The saved tax profile: one row per tenant, upserted, tenant-filtered, and guarded against asking for another tenant's.</summary>
[Collection("Integration")]
public sealed class EfTaxProfileStoreTests(IntegrationTestFixture fixture) : IAsyncLifetime
{
    public async Task InitializeAsync() => await fixture.ResetAsync();
    public Task DisposeAsync() => Task.CompletedTask;

    [DockerFact]
    public async Task Profile_is_upserted_per_tenant_and_not_visible_to_others()
    {
        var a = TestTenantContext.New();
        var b = TestTenantContext.New();

        await using (var db = fixture.CreateProductionStyleContext(a))
        {
            var store = new EfTaxProfileStore(db, a);
            (await store.GetAsync(a.TenantId)).Should().BeNull();
            await store.SaveAsync(a.TenantId, new TaxProfile(FilingStatus.Single, 4m, 0, 0, null));
            await store.SaveAsync(a.TenantId, new TaxProfile(FilingStatus.HeadOfHousehold, 4.5m, 2, 1, 7_000m, 3_000m, 120_000m, 100_000m, 5_000m, 2_000m, 50m, 9_000m));
        }

        await using (var db = fixture.CreateProductionStyleContext(a))
        {
            var saved = await new EfTaxProfileStore(db, a).GetAsync(a.TenantId);
            saved.Should().Be(new TaxProfile(FilingStatus.HeadOfHousehold, 4.5m, 2, 1, 7_000m, 3_000m, 120_000m, 100_000m, 5_000m, 2_000m, 50m, 9_000m));
        }

        await using (var db = fixture.CreateProductionStyleContext(b))
        {
            (await new EfTaxProfileStore(db, b).GetAsync(b.TenantId)).Should().BeNull("tenant B must not see tenant A's profile");
        }
    }

    [DockerFact]
    public async Task Asking_for_another_tenants_profile_fails_loudly()
    {
        var a = TestTenantContext.New();
        await using var db = fixture.CreateProductionStyleContext(a);

        var act = () => new EfTaxProfileStore(db, a).GetAsync(Guid.NewGuid());

        await act.Should().ThrowAsync<InvalidOperationException>();
    }
}
