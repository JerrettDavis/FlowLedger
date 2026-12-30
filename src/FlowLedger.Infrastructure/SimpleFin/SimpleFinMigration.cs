using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace FlowLedger.Infrastructure.SimpleFin;

/// <summary>After schema migration and the data environment guard, adopt the household URL without calling the Bridge.</summary>
internal sealed class SimpleFinMigration(IServiceScopeFactory scopes, IConfiguration configuration) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(configuration["SimpleFin:AccessUrl"]))
        {
            return;
        }

        await using var scope = scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<SimpleFinBridgeStore>();
        if (store.Enabled)
        {
            await store.ReadAsync(cancellationToken);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
