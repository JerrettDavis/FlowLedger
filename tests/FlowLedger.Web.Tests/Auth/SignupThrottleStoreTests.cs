using FlowLedger.Identity;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace FlowLedger.Web.Tests.Auth;

/// <summary>The shared (database) account email throttle of #313: several instances count against one limit; the default store is unchanged.</summary>
public sealed class SignupThrottleStoreTests
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    /// <summary>One "instance": its own service provider, throttle and store, over a shared database.</summary>
    private sealed class Node : IAsyncDisposable
    {
        private readonly ServiceProvider _provider;

        public Node(string database, ManualClock clock, int perAddress, int perIp)
        {
            var services = new ServiceCollection();
            services.AddDbContext<IdentityStoreDbContext>(o => o.UseInMemoryDatabase(database));
            _provider = services.BuildServiceProvider();
            var store = new DatabaseThrottleStore(_provider.GetRequiredService<IServiceScopeFactory>(), clock, NullLogger<DatabaseThrottleStore>.Instance);
            Throttle = new AccountEmailThrottle(
                Options.Create(new SignupOptions { Throttle = new EmailThrottleOptions { PerAddressPerHour = perAddress, PerIpAddressPerHour = perIp, Store = "Database" } }),
                store, NullLogger<AccountEmailThrottle>.Instance);
        }

        public AccountEmailThrottle Throttle { get; }

        public ValueTask DisposeAsync() => _provider.DisposeAsync();
    }

    [Fact]
    public async Task Two_instances_on_one_database_share_the_address_limit()
    {
        var clock = new ManualClock(Start);
        var db = Guid.NewGuid().ToString("N");
        await using var a = new Node(db, clock, perAddress: 3, perIp: 0);
        await using var b = new Node(db, clock, perAddress: 3, perIp: 0);

        (await a.Throttle.TryAcquireAsync("x@example.com", "1.1.1.1")).Should().BeTrue();
        (await b.Throttle.TryAcquireAsync("X@example.com", "2.2.2.2")).Should().BeTrue();
        (await a.Throttle.TryAcquireAsync("x@example.com", "3.3.3.3")).Should().BeTrue();
        (await b.Throttle.TryAcquireAsync("x@example.com", "4.4.4.4")).Should().BeFalse("the budget is shared: three sends happened across both instances");
        (await a.Throttle.TryAcquireAsync("x@example.com", "5.5.5.5")).Should().BeFalse();
        (await b.Throttle.TryAcquireAsync("other@example.com", "1.1.1.1")).Should().BeTrue("another address has its own budget");
    }

    [Fact]
    public async Task Shared_window_slides_and_a_refusal_counts_nothing()
    {
        var clock = new ManualClock(Start);
        var db = Guid.NewGuid().ToString("N");
        await using var a = new Node(db, clock, perAddress: 5, perIp: 1);
        await using var b = new Node(db, clock, perAddress: 5, perIp: 1);

        (await a.Throttle.TryAcquireAsync("x@example.com", "1.1.1.1")).Should().BeTrue();
        (await b.Throttle.TryAcquireAsync("x@example.com", "1.1.1.1")).Should().BeFalse("the pair limit is shared too");
        (await b.Throttle.TryAcquireAsync("x@example.com", "2.2.2.2")).Should().BeTrue("the refusal above used no address slot");

        clock.Advance(AccountEmailThrottle.Window);
        (await b.Throttle.TryAcquireAsync("x@example.com", "1.1.1.1")).Should().BeTrue("the first hit left the window");
    }

    [Fact]
    public async Task Expired_rows_are_swept_and_only_hashes_are_stored()
    {
        var clock = new ManualClock(Start);
        var db = Guid.NewGuid().ToString("N");
        await using var a = new Node(db, clock, perAddress: 5, perIp: 3);

        (await a.Throttle.TryAcquireAsync("secret@example.com", "10.0.0.1")).Should().BeTrue();
        clock.Advance(AccountEmailThrottle.Window + TimeSpan.FromMinutes(10));
        (await a.Throttle.TryAcquireAsync("later@example.com", "10.0.0.2")).Should().BeTrue();

        var options = new DbContextOptionsBuilder<IdentityStoreDbContext>().UseInMemoryDatabase(db).Options;
        await using var ctx = new IdentityStoreDbContext(options);
        var rows = await ctx.ThrottleHits.ToListAsync();
        rows.Should().HaveCount(2, "the two expired rows were removed and the two new ones recorded");
        rows.Should().OnlyContain(r => r.At > Start.AddHours(1));
        rows.Should().OnlyContain(r => !r.Key.Contains('@') && !r.Key.Contains("10.0.0"));
    }

    [Fact]
    public async Task A_database_failure_fails_closed()
    {
        var services = new ServiceCollection();
        services.AddDbContext<IdentityStoreDbContext>(o => o.UseNpgsql("Host=127.0.0.1;Port=1;Database=x;Username=x;Password=x;Timeout=1"));
        await using var provider = services.BuildServiceProvider();
        var store = new DatabaseThrottleStore(provider.GetRequiredService<IServiceScopeFactory>(), new ManualClock(Start), NullLogger<DatabaseThrottleStore>.Instance);

        (await store.TryAcquireAsync([new ThrottleBudget("a:x", 5)], TimeSpan.FromHours(1))).Should().BeFalse();
    }

    [Theory]
    [InlineData(null, typeof(InMemoryThrottleStore))]
    [InlineData("Memory", typeof(InMemoryThrottleStore))]
    [InlineData("Database", typeof(DatabaseThrottleStore))]
    [InlineData("database", typeof(DatabaseThrottleStore))]
    public void The_store_follows_configuration_and_defaults_to_memory(string? value, Type expected)
    {
        var services = Register(value);
        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<IThrottleStore>().Should().BeOfType(expected);
    }

    [Fact]
    public void An_unknown_store_fails_startup_with_a_clear_message()
    {
        var act = () => Register("Redis");
        act.Should().Throw<InvalidOperationException>().WithMessage("*Signup:Throttle:Store 'Redis'*Memory*Database*");
    }

    private static ServiceCollection Register(string? store)
    {
        var values = new Dictionary<string, string?> { ["Signup:Mode"] = "Open", ["Signup:BreachCheck"] = "false" };
        if (store is not null)
        {
            values["Signup:Throttle:Store"] = store;
        }

        var cfg = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddFlowLedgerIdentity(cfg, new TestEnvironment(), o => o.UseInMemoryDatabase(Guid.NewGuid().ToString("N")));
        return services;
    }

    private sealed class TestEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;

        public string ApplicationName { get; set; } = "test";

        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;

        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = new Microsoft.Extensions.FileProviders.NullFileProvider();
    }
}

