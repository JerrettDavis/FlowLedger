using FlowLedger.Application.Features.Integrations.Plugins;
using FluentAssertions;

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
        public PluginDescriptor Descriptor { get; } = descriptor;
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

    [Fact]
    public void ByProvider_matches_prefix()
    {
        var d = Descriptor("invoice-ninja", "InvoiceNinja");
        var registry = new PluginRegistry([new BasicPlugin(d)]);

        registry.ByProvider("InvoiceNinja-abc").Should().Be(d);
        registry.ByProvider("SimpleFIN-x").Should().BeNull();
    }

    [Fact]
    public void Connection_returns_null_for_plugin_without_IPluginConnection()
    {
        var plain = Descriptor("plain", "Plain");
        var conn = new ConnectedPlugin(Descriptor("conn", "Conn"));
        var registry = new PluginRegistry([new BasicPlugin(plain), conn]);

        registry.Connection("plain").Should().BeNull();
        registry.Connection("CONN").Should().BeSameAs(conn);
    }
}
