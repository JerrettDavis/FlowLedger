using FlowLedger.Infrastructure.Sharding;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace FlowLedger.Infrastructure.Tests.Sharding;

/// <summary>ADR 0023 P5: the sharding switch, its startup guard and the single-database regression (no database needed).</summary>
public sealed class ShardingSettingsTests
{
    private const string Primary = "Host=db1;Port=5432;Database=flowledger;Username=app_primary;Password=x";
    private const string Directory = "Host=db1;Port=5432;Database=flowledger_directory;Username=dir;Password=x";
    private const string Two = "Host=db2;Port=5432;Database=flowledger_two;Username=app_two;Password=x";

    private static IConfiguration Config(params (string Key, string? Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value))).Build();

    private static IConfiguration On(params (string Key, string? Value)[] extra) => Config(
        [("TenantProtection:Sharding", "true"), ("TenantProtection:Directory", "true"), ("ConnectionStrings:flowledger", Primary), ("ConnectionStrings:directory", Directory), .. extra]);

    [Fact]
    public void Off_by_default_even_with_shard_strings_present_and_validation_is_a_no_op()
    {
        var config = Config(("ConnectionStrings:flowledger", Primary), ("ConnectionStrings:flowledger-shard-two", Two));

        ShardingSettings.From(config).Validate();

        using var shards = new LedgerShards(config);
        shards.Enabled.Should().BeFalse();
        shards.Names.Should().Equal("primary");
        shards.Contains("two").Should().BeFalse("with the flag off, shard strings are ignored");
        shards.PrimaryConnectionString.Should().Be(Primary);
    }

    [Fact]
    public void Sharding_needs_the_directory()
    {
        var config = Config(("TenantProtection:Sharding", "true"), ("ConnectionStrings:flowledger", Primary));
        var act = () => ShardingSettings.From(config).Validate();
        act.Should().Throw<InvalidOperationException>().WithMessage("*TenantProtection:Directory*");
    }

    [Fact]
    public void Valid_configuration_lists_primary_first_then_shards_by_name()
    {
        using var shards = new LedgerShards(On(("ConnectionStrings:flowledger-shard-zeta", Two.Replace("flowledger_two", "z").Replace("app_two", "z")), ("ConnectionStrings:flowledger-shard-two", Two)));

        shards.Enabled.Should().BeTrue();
        shards.Names.Should().Equal("primary", "two", "zeta");
        shards.ConnectionString("two").Should().Be(Two);
        shards.All.Select(s => s.Name).Should().Equal("primary", "two", "zeta");
    }

    [Fact]
    public void An_unknown_shard_name_throws_instead_of_falling_back()
    {
        using var shards = new LedgerShards(On(("ConnectionStrings:flowledger-shard-two", Two)));
        var act = () => shards.ConnectionString("ghost");
        act.Should().Throw<UnknownShardException>().WithMessage("*flowledger-shard-ghost*");
    }

    [Theory]
    [InlineData("Two")]
    [InlineData("a b")]
    [InlineData("../x")]
    [InlineData("primary")]
    [InlineData("1abc")]
    public void Unsafe_or_reserved_shard_names_are_refused(string name)
    {
        var config = On(($"ConnectionStrings:flowledger-shard-{name}", Two));
        var act = () => ShardingSettings.From(config).Validate();
        // Config keys are case-insensitive and lower-cased, so "Two" is a legal name; everything else must be refused.
        if (name == "Two")
        {
            act.Should().NotThrow();
        }
        else
        {
            act.Should().Throw<InvalidOperationException>().WithMessage("*not allowed*");
        }
    }

    [Fact]
    public void Two_shards_on_the_same_database_are_refused()
    {
        var config = On(("ConnectionStrings:flowledger-shard-two", Primary.Replace("app_primary", "other_user")));
        var act = () => ShardingSettings.From(config).Validate();
        act.Should().Throw<InvalidOperationException>().WithMessage("*same database*");
    }

    [Fact]
    public void Shards_must_not_share_a_database_user()
    {
        var config = On(("ConnectionStrings:flowledger-shard-two", Two.Replace("app_two", "app_primary")));
        var act = () => ShardingSettings.From(config).Validate();
        act.Should().Throw<InvalidOperationException>().WithMessage("*same database user*");
    }

    [Fact]
    public void A_shard_must_not_be_the_directory_store()
    {
        var config = On(("ConnectionStrings:flowledger-shard-two", Directory));
        var act = () => ShardingSettings.From(config).Validate();
        act.Should().Throw<InvalidOperationException>().WithMessage("*directory*");
    }

    [Fact]
    public void With_sharding_off_the_router_is_a_single_primary_resolver_and_the_shared_data_source()
    {
        var config = Config(("ConnectionStrings:flowledger", Primary));
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped<FlowLedger.SharedKernel.ITenantContext>(_ => FlowLedger.Infrastructure.Persistence.UnscopedTenantContext.Instance);
        services.AddInfrastructure(config);
        using var provider = services.BuildServiceProvider();

        var resolver = provider.GetRequiredService<ITenantShardResolver>();
        resolver.Should().BeOfType<SinglePrimaryShardResolver>();
        resolver.Resolve(Guid.NewGuid()).Should().Be("primary");
        provider.GetService<ShardedContexts>().Should().BeNull("nothing sharded is registered while the flag is off");
        provider.GetRequiredService<LedgerShards>().DataSource("primary").Should().BeSameAs(provider.GetRequiredService<Npgsql.NpgsqlDataSource>());
    }
}
