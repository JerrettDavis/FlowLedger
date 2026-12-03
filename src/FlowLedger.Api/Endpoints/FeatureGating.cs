using System.Reflection;
using FlowLedger.Application.Features.Billing;

namespace FlowLedger.Api.Endpoints;

/// <summary>
/// Entitlement gating for endpoint groups (ADR 0024). <c>group.RequireFeatureOf(typeof(TaxEndpoints))</c> reads the
/// <see cref="RequiresFeatureAttribute"/> on the endpoint class, so the declaration the architecture test checks is the very one enforced at
/// runtime. While <c>Billing:Mode</c> is Disabled (the default) no filter is added at all: the group behaves exactly as if ungated.
/// </summary>
internal static class FeatureGating
{
    internal static RouteGroupBuilder RequireFeatureOf(this RouteGroupBuilder group, Type endpoints)
    {
        var attribute = endpoints.GetCustomAttribute<RequiresFeatureAttribute>()
            ?? throw new InvalidOperationException($"{endpoints.Name} is mapped with RequireFeatureOf but carries no [RequiresFeature].");
        var key = FeatureKey.TryFrom(attribute.FeatureKey, out var parsed) && FeatureCatalogue.Find(parsed) is not null
            ? parsed
            : throw new InvalidOperationException($"{endpoints.Name}: [RequiresFeature(\"{attribute.FeatureKey}\")] is not a key in the feature catalogue.");

        group.WithMetadata(attribute);
        group.AddEndpointFilterFactory((factory, next) =>
        {
            var entitlements = factory.ApplicationServices.GetRequiredService<IEntitlementService>();
            if (!entitlements.Enabled)
            {
                return next;   // Billing:Mode=Disabled: all features on, nothing to check per request
            }

            return async invocation =>
            {
                if (entitlements.Allows(key, entitlements.AppReleaseTrain))
                {
                    return await next(invocation);
                }

                return Results.Problem(
                    title: "Feature not included in your plan",
                    detail: $"The '{key.Value}' feature is not part of your current plan or covered release.",
                    statusCode: StatusCodes.Status403Forbidden,
                    extensions: new Dictionary<string, object?> { ["featureKey"] = key.Value });
            };
        });
        return group;
    }
}
