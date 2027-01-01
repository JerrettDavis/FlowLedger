using FlowLedger.Application.Features.Integrations.Plugins;
using FlowLedger.SharedKernel;

namespace FlowLedger.Api.Endpoints;

/// <summary>Generic setup, status, test and disconnect routes shared by every plugin that has an <see cref="IPluginConnection"/>.</summary>
internal static class PluginEndpoints
{
    internal static IEndpointRouteBuilder MapPluginEndpoints(this IEndpointRouteBuilder group)
    {
        var plugins = group.MapGroup("/plugins").AddEndpointFilter(PluginErrorsAsync);

        plugins.MapGet("/", async (IPluginRegistry registry, HttpContext http, CancellationToken ct) =>
        {
            var list = new List<object>();
            foreach (var d in registry.All)
            {
                var status = registry.Connection(d.Id, http.RequestServices) is { } connection ? await connection.StatusAsync(ct) : null;
                list.Add(new
                {
                    id = d.Id,
                    displayName = d.DisplayName,
                    auth = d.Auth.ToString(),
                    capabilities = d.Capabilities.ToString(),
                    officialHosts = d.OfficialHosts,
                    requiresHostAllowlist = d.RequiresHostAllowlist,
                    enabled = status?.Enabled ?? false,
                    connected = status?.Connected ?? false,
                    state = status?.State ?? "Disabled",
                    localNetworkAllowed = status?.LocalNetworkAllowed ?? false,
                });
            }

            return Results.Ok(list);
        }).WithName("ListPlugins");

        plugins.MapGet("/{pluginId}/status", async (string pluginId, IPluginRegistry registry, HttpContext http, CancellationToken ct) =>
            registry.Connection(pluginId, http.RequestServices) is { } connection ? Results.Ok(await connection.StatusAsync(ct)) : Results.NotFound())
            .WithName("PluginStatus");

        plugins.MapPost("/{pluginId}/setup", async (string pluginId, PluginSetup setup, IPluginRegistry registry, HttpContext http, CancellationToken ct) =>
        {
            if (registry.Connection(pluginId, http.RequestServices) is not { } connection)
            {
                return Results.NotFound();
            }

            await connection.ConfigureAsync(setup, ct);
            return Results.NoContent();
        }).WithName("SetupPlugin").RequireRateLimiting("write");

        plugins.MapPost("/{pluginId}/test", async (string pluginId, IPluginRegistry registry, HttpContext http, CancellationToken ct) =>
            registry.Connection(pluginId, http.RequestServices) is { } connection ? Results.Ok(await connection.TestAsync(ct)) : Results.NotFound())
            .WithName("TestPlugin").RequireRateLimiting("write");

        plugins.MapPost("/{pluginId}/disconnect", async (string pluginId, IPluginRegistry registry, HttpContext http, CancellationToken ct) =>
        {
            if (registry.Connection(pluginId, http.RequestServices) is not { } connection)
            {
                return Results.NotFound();
            }

            await connection.DisconnectAsync(ct);
            return Results.NoContent();
        }).WithName("DisconnectPlugin").RequireRateLimiting("write");

        return group;
    }

    /// <summary>
    /// The plugin's connection when the plugin is turned on for this installation (its own <see cref="IPluginConnection.StatusAsync"/> reports
    /// <c>Enabled</c>, the same notion ListPlugins shows), otherwise null. A descriptor is registered even when its feature flag is off.
    /// </summary>
    internal static async Task<IPluginConnection?> EnabledConnectionAsync(IPluginRegistry registry, string pluginId, HttpContext http, CancellationToken ct) =>
        registry.Connection(pluginId, http.RequestServices) is { } connection && (await connection.StatusAsync(ct)).Enabled ? connection : null;

    internal static async ValueTask<object?> PluginErrorsAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        // Resolving the tenant first fails closed (401) when the request names none, even for an unknown plugin id.
        _ = context.HttpContext.RequestServices.GetService<ITenantContext>();
        try
        {
            return await next(context);
        }
        catch (PluginValidationException ex)
        {
            return Results.ValidationProblem(
                new Dictionary<string, string[]> { [ex.Field] = [ex.Message] }, detail: ex.Message, statusCode: StatusCodes.Status422UnprocessableEntity);
        }
    }
}
