namespace FlowLedger.Application.Features.Setup;

/// <summary>
/// SimpleFIN Bridge: the access URL must be an https URL with credentials, then one read-only balances call proves the Bridge accepts it.
/// The URL is a credential; no message here repeats any part of it.
/// </summary>
internal sealed class SimpleFinSetupVerifier(ISimpleFinProbe probe, ISetupHost host) : ISetupVerifier
{
    public string Id => SetupRegistry.SimpleFin;

    public async Task<SetupVerifyResult> VerifyAsync(SetupVerifyContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        var accessUrl = context.Get("access-url")!;
        if (!Uri.TryCreate(accessUrl, UriKind.Absolute, out var uri) || uri.Host.Length == 0)
        {
            return new SetupVerifyResult(false, "The access URL is not a valid URL. Paste the whole access URL SimpleFIN Bridge gave you after claiming the setup token.");
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal) && !(host.IsDevelopment && string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.Ordinal)))
        {
            return new SetupVerifyResult(false, "The access URL must use https: it carries a user name and password.");
        }

        if (uri.UserInfo.IndexOf(':', StringComparison.Ordinal) < 1)
        {
            return new SetupVerifyResult(false, "The access URL has no credentials. This looks like a setup token or a bare address: claim the setup token to get the access URL.");
        }

        try
        {
            await probe.ProbeAsync(accessUrl, ct);
        }
        catch (SetupProbeException ex)
        {
            return new SetupVerifyResult(false, ex.Message);
        }

        return new SetupVerifyResult(true, "SimpleFIN Bridge accepted the access URL (one balances-only read; nothing was changed). Bridge limits daily requests, so avoid verifying repeatedly.");
    }
}

/// <summary>MX: environment, client id and API key are checked with one read-only call that lists a single user. Nothing is created.</summary>
internal sealed class MxSetupVerifier(IMxProbe probe) : ISetupVerifier
{
    public string Id => SetupRegistry.Mx;

    public async Task<SetupVerifyResult> VerifyAsync(SetupVerifyContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        var environment = string.Equals(context.Get("environment"), "production", StringComparison.OrdinalIgnoreCase) ? "production" : "sandbox";
        try
        {
            await probe.ProbeAsync(environment, context.Get("client-id")!, context.Get("api-key")!, ct);
        }
        catch (SetupProbeException ex)
        {
            return new SetupVerifyResult(false, ex.Message);
        }

        return new SetupVerifyResult(true, $"MX accepted the client id and API key in {environment} mode (one read-only call). Nothing was created. Test the connector itself on the Connectors page.");
    }
}
