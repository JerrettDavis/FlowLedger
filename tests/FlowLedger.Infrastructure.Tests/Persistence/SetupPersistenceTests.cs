using FlowLedger.Application.Features.Setup;
using FlowLedger.Infrastructure.DataSafety;
using FlowLedger.Infrastructure.Persistence;
using FlowLedger.Infrastructure.Setup;
using FlowLedger.Infrastructure.Tests.Helpers;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace FlowLedger.Infrastructure.Tests.Persistence;

/// <summary>The setup wizard's persistence (#297): sealed secrets, the configuration source and its precedence, locking, and key rotation. No network, no real keys.</summary>
[Collection("Integration")]
public sealed class SetupPersistenceTests : IAsyncLifetime
{
    private static readonly byte[] KeyA = [.. Enumerable.Range(1, 32).Select(i => (byte)i)];
    private static readonly byte[] KeyB = [.. Enumerable.Range(101, 32).Select(i => (byte)i)];
    private static readonly DateTimeOffset Now = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
    private const string Secret = "sk_test_FAKE_not_a_real_key_0099";

    private readonly IntegrationTestFixture _fixture;

    public SetupPersistenceTests(IntegrationTestFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync() => await _fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    private EfSetupStore Store(SecretKeyRing? ring = null) => new(new HostDb(_fixture.ConnectionString), ring ?? new SecretKeyRing(KeyA), TimeProvider.System);

    private sealed class Env(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;

        public string ApplicationName { get; set; } = "test";

        public string ContentRootPath { get; set; } = ".";

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    [DockerFact]
    public async Task A_secret_is_sealed_at_rest_bound_to_its_key_and_a_plain_value_is_not()
    {
        var store = Store();

        await store.SaveValuesAsync("stripe",
        [
            new SetupValueWrite("Billing:Stripe:SecretKey", Secret, true),
            new SetupValueWrite("Billing:BasePlan:PriceId", "price_1", false),
        ], Now, default);

        await using var db = new HostDb(_fixture.ConnectionString).Create();
        var rows = db.SetupValues.ToDictionary(v => v.ConfigKey);
        rows["Billing:Stripe:SecretKey"].Value.Should().StartWith("v2:").And.NotContain(Secret);
        rows["Billing:BasePlan:PriceId"].Value.Should().Be("price_1");
        var loaded = (await store.LoadValuesAsync(default)).ToDictionary(v => v.ConfigKey);
        loaded["Billing:Stripe:SecretKey"].Value.Should().Be(Secret);

        // The envelope is bound to its configuration key: the same ciphertext under another key does not open.
        SecretBox.Open(rows["Billing:Stripe:SecretKey"].Value, new SecretKeyRing(KeyA), EfSetupStore.Aad("Billing:Stripe:WebhookSecret")).Should().BeNull();
    }

    [DockerFact]
    public async Task Saving_a_value_returns_the_step_to_in_progress_and_a_null_value_deletes()
    {
        var store = Store();
        await store.SetStateAsync(new SetupStepState("stripe", SetupStepStatus.Verified, Now, null, Now), default);

        await store.SaveValuesAsync("stripe", [new SetupValueWrite("Billing:BasePlan:PriceId", "price_1", false)], Now, default);
        var after = (await store.LoadStatesAsync(default)).Single(s => s.StepId == "stripe");
        await store.SaveValuesAsync("stripe", [new SetupValueWrite("Billing:BasePlan:PriceId", null, false)], Now, default);

        after.Status.Should().Be(SetupStepStatus.InProgress);
        after.LastVerifiedUtc.Should().BeNull();
        (await store.LoadValuesAsync(default)).Should().BeEmpty();
    }

    [DockerFact]
    public void Without_an_encryption_key_the_store_refuses_to_hold_secrets()
    {
        Store(new SecretKeyRing(null)).CanStoreSecrets.Should().BeFalse();
        Store().CanStoreSecrets.Should().BeTrue();
    }

    [DockerFact]
    public async Task Persisted_values_sit_above_appsettings_and_below_everything_that_comes_later_and_only_Api_fields_are_applied()
    {
        await Store().SaveValuesAsync("stripe",
        [
            new SetupValueWrite("Billing:BasePlan:PriceId", "price_wizard", false),
            new SetupValueWrite("Billing:Stripe:SecretKey", Secret, true),
            new SetupValueWrite("Billing:Mode", "Enabled", false),
        ], Now, default);
        await Store().SaveValuesAsync("smtp", [new SetupValueWrite("Email:Smtp:Host", "smtp.example.test", false)], Now, default);
        var dir = Directory.CreateTempSubdirectory("flowledger-setup-").FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(dir, "appsettings.json"),
                """{ "Billing": { "Mode": "Disabled", "Stripe": { "Prices": { "Base": "price_appsettings" } } } }""");
            var cm = new ConfigurationManager();
            cm.SetBasePath(dir);
            cm.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:flowledger"] = _fixture.ConnectionString,
                ["Secrets:EncryptionKey"] = Convert.ToBase64String(KeyA),
            });
            cm.AddJsonFile("appsettings.json", optional: false);
            cm.AddPersistedSetup("Development");
            cm.AddInMemoryCollection(new Dictionary<string, string?> { ["Billing:Mode"] = "Disabled" }); // the "environment"

            cm["Billing:BasePlan:PriceId"].Should().Be("price_wizard", "a wizard value outranks appsettings");
            cm["Billing:Stripe:SecretKey"].Should().Be(Secret, "a sealed secret is opened into the host's configuration");
            cm["Billing:Mode"].Should().Be("Disabled", "a later source (the environment) outranks the wizard");
            cm["Email:Smtp:Host"].Should().BeNull("Apply=Environment fields are not fed to the host");

            var host = new SetupHost(cm, new Env("Development"));
            host.EnvironmentValue("Billing:Mode").Should().Be("Disabled", "the environment locks the field");
            host.EnvironmentValue("Billing:BasePlan:PriceId").Should().BeNull("an appsettings default is not a lock");
            host.ConfigValue("Billing:BasePlan:PriceId").Should().Be("price_wizard");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [DockerFact]
    public async Task Add_on_prices_are_expanded_to_the_position_of_each_add_on_in_configuration()
    {
        await Store().SaveValuesAsync("stripe", [new SetupValueWrite(SetupRegistry.AddOnPricesKey, "pro=price_pro, max=price_max, nope=price_x", false)], Now, default);
        var cm = new ConfigurationManager();
        cm.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:flowledger"] = _fixture.ConnectionString,
            ["Billing:AddOns:0:Id"] = "plus",
            ["Billing:AddOns:1:Id"] = "pro",
            ["Billing:AddOns:2:Id"] = "max",
        });
        cm.AddPersistedSetup("Development");

        cm["Billing:AddOns:0:PriceId"].Should().BeNull();
        cm["Billing:AddOns:1:PriceId"].Should().Be("price_pro");
        cm["Billing:AddOns:2:PriceId"].Should().Be("price_max");
    }

    [DockerFact]
    public async Task The_source_never_throws_and_Setup_IgnorePersisted_skips_it()
    {
        await Store().SaveValuesAsync("stripe", [new SetupValueWrite("Billing:BasePlan:PriceId", "price_wizard", false)], Now, default);

        var broken = new ConfigurationManager();
        broken.AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:flowledger"] = "Host=127.0.0.1;Port=1;Database=nope;Timeout=1" });
        broken.AddPersistedSetup("Development");
        var ignored = new ConfigurationManager();
        ignored.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:flowledger"] = _fixture.ConnectionString,
            ["Setup:IgnorePersisted"] = "true",
        });
        ignored.AddPersistedSetup("Development");

        broken["Billing:BasePlan:PriceId"].Should().BeNull();
        ((IConfigurationRoot)broken).Providers.OfType<SetupConfigurationProvider>().Single().Loaded.Should().BeFalse();
        ignored["Billing:BasePlan:PriceId"].Should().BeNull();
    }

    [DockerFact]
    public async Task Rotating_the_key_reseals_the_wizards_secrets_and_leaves_unreadable_ones_alone()
    {
        await Store().SaveValuesAsync("stripe", [new SetupValueWrite("Billing:Stripe:SecretKey", Secret, true)], Now, default);
        var rotated = new SecretKeyRing(KeyB, [KeyA]);

        var first = await SetupSecretResealer.RunAsync(_fixture.ConnectionString, rotated, default);
        var second = await SetupSecretResealer.RunAsync(_fixture.ConnectionString, rotated, default);
        var strangers = await SetupSecretResealer.RunAsync(_fixture.ConnectionString, new SecretKeyRing(KeyB), default);

        first.Resealed.Should().Be(1);
        second.Should().Be((0, 1, 0));
        strangers.Should().Be((0, 1, 0), "a value already sealed under the current key is skipped");
        (await Store(rotated).LoadValuesAsync(default)).Single().Value.Should().Be(Secret);
    }
}
