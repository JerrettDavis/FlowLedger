using FlowLedger.Application.Features.Billing;
using FlowLedger.Application.Features.Users;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlowLedger.Application.Tests.Features.Users;

/// <summary>#316: the request, restore and purge rules, without a database.</summary>
public sealed class AccountDeletionHandlerTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid Household = Guid.NewGuid();

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class Store : IAccountDeletionStore
    {
        public Dictionary<Guid, AccountDeletionStatus> Pending { get; } = [];

        public HashSet<Guid> Purged { get; } = [];

        public Task<AccountDeletionStatus> GetAsync(Guid tenantId, CancellationToken ct = default) =>
            Task.FromResult(Pending.GetValueOrDefault(tenantId) ?? new AccountDeletionStatus(false, null, null));

        public Task<AccountDeletionStatus?> RequestAsync(Guid tenantId, DateTimeOffset requestedUtc, DateTimeOffset purgeAfterUtc, CancellationToken ct = default)
        {
            var status = new AccountDeletionStatus(true, requestedUtc, purgeAfterUtc);
            Pending[tenantId] = status;
            return Task.FromResult<AccountDeletionStatus?>(status);
        }

        public Task<bool> CancelAsync(Guid tenantId, CancellationToken ct = default) => Task.FromResult(Pending.Remove(tenantId));

        public Task<bool> IsLockedAsync(Guid tenantId, CancellationToken ct = default) => Task.FromResult(Pending.ContainsKey(tenantId));

        public Task<IReadOnlySet<Guid>> ListLockedAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlySet<Guid>>(Pending.Keys.ToHashSet());

        public Task<IReadOnlyList<Guid>> ListDueAsync(DateTimeOffset nowUtc, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<Guid>>([.. Pending.Where(p => p.Value.PurgeAfterUtc <= nowUtc && !Purged.Contains(p.Key)).Select(p => p.Key)]);

        public Task MarkPurgedAsync(Guid tenantId, DateTimeOffset purgedUtc, CancellationToken ct = default)
        {
            Purged.Add(tenantId);
            return Task.CompletedTask;
        }
    }

    private sealed class Revocation : ITenantProviderRevocation
    {
        public int Calls { get; private set; }

        public Task<IReadOnlyList<ProviderRevocationResult>> RevokeAllAsync(Guid tenantId, CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult<IReadOnlyList<ProviderRevocationResult>>([new ProviderRevocationResult("simplefin", ProviderRevocationStatus.Revoked)]);
        }
    }

    private sealed class Billing(bool fail = false) : ITenantBillingCancellation
    {
        public int Calls { get; private set; }

        public Task<int> CancelAllAsync(Guid tenantId, CancellationToken ct = default)
        {
            Calls++;
            return fail ? throw new BillingProviderException("processor down") : Task.FromResult(2);
        }
    }

    private sealed class Erasure : ITenantErasure
    {
        public string? RefusalFor(Guid tenantId) => tenantId == Household ? "The household tenant cannot be erased." : null;

        public Task<TenantErasureResult> EraseAsync(Guid tenantId, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class Purger(Func<Guid, bool>? fails = null) : IAccountPurger
    {
        public List<Guid> Purged { get; } = [];

        public Task<AccountPurgeResult> PurgeAsync(Guid tenantId, CancellationToken ct = default)
        {
            if (fails?.Invoke(tenantId) == true)
            {
                throw new InvalidOperationException("boom");
            }

            Purged.Add(tenantId);
            return Task.FromResult(new AccountPurgeResult(tenantId, true, 1, 5, 0));
        }
    }

    private static RequestAccountDeletionHandler Handler(Store store, Billing billing, Revocation revocation, int graceDays = 30) =>
        new(store, revocation, billing, new Erasure(), new AccountLifecycleOptions(true, graceDays), new FixedClock(Now));

    [Fact]
    public async Task A_wrong_phrase_changes_nothing()
    {
        var store = new Store();
        var billing = new Billing();
        var revocation = new Revocation();

        var outcome = await Handler(store, billing, revocation).HandleAsync(Guid.NewGuid(), "delete");

        outcome.ConfirmationMismatch.Should().BeTrue();
        store.Pending.Should().BeEmpty();
        billing.Calls.Should().Be(0);
        revocation.Calls.Should().Be(0);
    }

    [Fact]
    public async Task The_household_tenant_is_refused_before_any_side_effect()
    {
        var store = new Store();
        var billing = new Billing();
        var revocation = new Revocation();

        var outcome = await Handler(store, billing, revocation).HandleAsync(Household, DeleteMyDataHandler.ConfirmationPhrase);

        outcome.Done.Should().BeFalse();
        outcome.Refusal.Should().Contain("household");
        store.Pending.Should().BeEmpty();
        billing.Calls.Should().Be(0);
        revocation.Calls.Should().Be(0);
    }

    [Fact]
    public async Task A_request_cancels_billing_revokes_providers_and_starts_the_grace_period()
    {
        var tenant = Guid.NewGuid();
        var store = new Store();
        var billing = new Billing();
        var revocation = new Revocation();

        var outcome = await Handler(store, billing, revocation, graceDays: 14).HandleAsync(tenant, "  DELETE MY DATA ");

        outcome.Done.Should().BeTrue();
        outcome.SubscriptionsCancelled.Should().Be(2);
        outcome.Providers.Should().ContainSingle(p => p.Connector == "simplefin");
        outcome.Status!.PurgeAfterUtc.Should().Be(Now.AddDays(14));
        (await store.IsLockedAsync(tenant)).Should().BeTrue();
    }

    [Fact]
    public async Task A_billing_failure_aborts_before_any_state_change_so_the_request_can_be_repeated()
    {
        var tenant = Guid.NewGuid();
        var store = new Store();
        var revocation = new Revocation();

        var act = async () => await Handler(store, new Billing(fail: true), revocation).HandleAsync(tenant, DeleteMyDataHandler.ConfirmationPhrase);

        await act.Should().ThrowAsync<BillingProviderException>();
        store.Pending.Should().BeEmpty("the account must not be scheduled while the subscription may still be billing");
        revocation.Calls.Should().Be(0);
    }

    [Fact]
    public async Task A_second_request_keeps_the_original_dates_and_does_not_touch_billing_again()
    {
        var tenant = Guid.NewGuid();
        var store = new Store();
        var billing = new Billing();
        var handler = Handler(store, billing, new Revocation());
        await handler.HandleAsync(tenant, DeleteMyDataHandler.ConfirmationPhrase);

        var again = await handler.HandleAsync(tenant, DeleteMyDataHandler.ConfirmationPhrase);

        again.Done.Should().BeTrue();
        billing.Calls.Should().Be(1);
    }

    [Fact]
    public async Task Restore_unlocks_a_pending_account_and_is_a_no_op_otherwise()
    {
        var tenant = Guid.NewGuid();
        var store = new Store();
        await Handler(store, new Billing(), new Revocation()).HandleAsync(tenant, DeleteMyDataHandler.ConfirmationPhrase);
        var restore = new CancelAccountDeletionHandler(store);

        (await restore.HandleAsync(tenant)).Should().BeTrue();
        (await store.IsLockedAsync(tenant)).Should().BeFalse();
        (await restore.HandleAsync(tenant)).Should().BeFalse();
    }

    [Fact]
    public async Task The_purge_takes_only_due_tenants_and_marks_a_tenant_purged_only_after_it_succeeded()
    {
        var due = Guid.NewGuid();
        var notYet = Guid.NewGuid();
        var broken = Guid.NewGuid();
        var store = new Store();
        store.Pending[due] = new AccountDeletionStatus(true, Now.AddDays(-31), Now.AddDays(-1));
        store.Pending[broken] = new AccountDeletionStatus(true, Now.AddDays(-31), Now.AddDays(-1));
        store.Pending[notYet] = new AccountDeletionStatus(true, Now, Now.AddDays(30));
        var purger = new Purger(t => t == broken);

        var pass = await new PurgeDueAccountsHandler(store, purger, new FixedClock(Now), NullLogger<PurgeDueAccountsHandler>.Instance).HandleAsync();

        pass.Purged.Select(p => p.TenantId).Should().Equal(due);
        pass.Failed.Should().Equal(broken);
        store.Purged.Should().Equal(due);
        purger.Purged.Should().NotContain(notYet);
    }
}
