using FlowLedger.Application.Features.Integrations.Plugins;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace FlowLedger.Application.Tests.Integrations;

public sealed class PluginRegistryTests
{
    private static PluginDescriptor Descriptor(string id, string prefix) => new(
        id, id, PluginAuthKind.ApiToken, PluginCapabilities.ImportTransactions, prefix,
        "secret", ["example.com"], false);

    private sealed class BasicPlugin(PluginDescriptor descriptor) : IIntegrationPlugin
    {
        public PluginDescriptor Descriptor { get; } = descriptor;
    }

    private sealed class ConnectedPlugin(PluginDescriptor descriptor) : IPluginConnection
    {
        private PluginDescriptor Descriptor { get; } = descriptor;
        public Task<PluginStatus> StatusAsync(CancellationToken ct) =>
            Task.FromResult(new PluginStatus(Descriptor.Id, true, true, null, null, "Connected", null));
        public Task ConfigureAsync(PluginSetup setup, CancellationToken ct) => Task.CompletedTask;
        public Task<PluginTestResult> TestAsync(CancellationToken ct) =>
            Task.FromResult(new PluginTestResult(true, null, null));
        public Task DisconnectAsync(CancellationToken ct) => Task.CompletedTask;
    }

    [Fact]
    public void Find_is_case_insensitive()
    {
        var d = Descriptor("invoice-ninja", "InvoiceNinja");
        var registry = new PluginRegistry([new BasicPlugin(d)]);

        registry.Find("INVOICE-Ninja").Should().Be(d);
        registry.Find("missing").Should().BeNull();
        registry.All.Should().ContainSingle();
    }

    [Fact]
    public void Duplicate_ids_throw()
    {
        var act = () => new PluginRegistry([
            new BasicPlugin(Descriptor("a", "A")),
            new BasicPlugin(Descriptor("A", "B"))]);

        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void Duplicate_provider_prefixes_throw()
    {
        var act = () => new PluginRegistry([
            new BasicPlugin(Descriptor("a", "Same")),
            new BasicPlugin(Descriptor("b", "same"))]);

        act.Should().Throw<InvalidOperationException>();
    }

    [Theory]
    [InlineData("Books-", "Books-Archive-")]
    [InlineData("Books-Archive-", "Books-")]
    [InlineData("books-", "BOOKS-ARCHIVE-")]
    [InlineData("BOOKS-ARCHIVE-", "books-")]
    public void Overlapping_provider_prefixes_throw_in_either_registration_order(string first, string second)
    {
        // Otherwise ByProvider's answer for "Books-Archive-<id>" (and so its secret purpose on re-key) would depend on registration order.
        var act = () => new PluginRegistry([
            new BasicPlugin(Descriptor("a", first)),
            new BasicPlugin(Descriptor("b", second))]);

        act.Should().Throw<InvalidOperationException>().WithMessage("*overlap*");
    }

    [Fact]
    public void Distinct_provider_prefixes_are_accepted_and_resolve_the_same_in_any_order()
    {
        var books = Descriptor("quickbooks", "QuickBooks-");
        var ninja = Descriptor("invoice-ninja", "InvoiceNinja-");

        foreach (var registry in new[] { new PluginRegistry([new BasicPlugin(books), new BasicPlugin(ninja)]), new PluginRegistry([new BasicPlugin(ninja), new BasicPlugin(books)]) })
        {
            registry.ByProvider("QuickBooks-abc").Should().Be(books);
            registry.ByProvider("invoiceninja-abc").Should().Be(ninja);
        }
    }

    [Fact]
    public void ByProvider_matches_prefix()
    {
        var d = Descriptor("invoice-ninja", "InvoiceNinja");
        var registry = new PluginRegistry([new BasicPlugin(d)]);

        registry.ByProvider("InvoiceNinja-abc").Should().Be(d);
        registry.ByProvider("SimpleFIN-x").Should().BeNull();
    }

    private sealed class KeyedScope(Dictionary<string, IPluginConnection> connections) : IKeyedServiceProvider
    {
        public object? GetService(Type serviceType) => null;
        public object? GetKeyedService(Type serviceType, object? serviceKey) =>
            serviceType == typeof(IPluginConnection) && serviceKey is string k && connections.TryGetValue(k, out var c) ? c : null;
        public object GetRequiredKeyedService(Type serviceType, object? serviceKey) =>
            GetKeyedService(serviceType, serviceKey) ?? throw new InvalidOperationException();
    }

    [Fact]
    public void Connection_resolves_the_keyed_connection_of_the_given_scope_and_is_null_otherwise()
    {
        var plain = Descriptor("plain", "Plain");
        var conn = Descriptor("conn", "Conn");
        var registry = new PluginRegistry([new BasicPlugin(plain), new BasicPlugin(conn)]);
        var inA = new ConnectedPlugin(conn);
        var inB = new ConnectedPlugin(conn);
        var a = new KeyedScope(new() { ["conn"] = inA });
        var b = new KeyedScope(new() { ["conn"] = inB });

        registry.Connection("plain", a).Should().BeNull();
        registry.Connection("missing", a).Should().BeNull();
        registry.Connection("CONN", a).Should().BeSameAs(inA);
        registry.Connection("conn", b).Should().BeSameAs(inB, "the connection comes from the caller's scope, not the registry");
    }
}
