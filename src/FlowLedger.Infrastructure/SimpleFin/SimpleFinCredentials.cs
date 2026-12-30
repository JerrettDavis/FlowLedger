using System.Text;

namespace FlowLedger.Infrastructure.SimpleFin;

internal static class SimpleFinCredentials
{
    // Both URLs are user-controlled, including the URL returned by the claim endpoint.
    private static bool IsBridge(Uri uri) =>
        uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort &&
        uri.IdnHost is "bridge.simplefin.org" or "beta-bridge.simplefin.org" &&
        uri.Query.Length == 0 && uri.Fragment.Length == 0;

    internal static bool IsAccessUrl(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && IsBridge(uri) &&
        uri.AbsolutePath is "/simplefin" or "/simplefin/" &&
        uri.UserInfo.Split(':', 2) is [{ Length: > 0 }, { Length: > 0 }];

    internal static async Task<string?> ResolveAsync(string input, CancellationToken ct)
    {
        input = input.Trim();
        if (input.Length is 0 or > 4096)
        {
            return null;
        }

        if (IsAccessUrl(input))
        {
            return input;
        }

        var bytes = new byte[input.Length];
        if (!Convert.TryFromBase64String(input, bytes, out var count) ||
            !Uri.TryCreate(Encoding.UTF8.GetString(bytes, 0, count), UriKind.Absolute, out var claim) ||
            !IsBridge(claim) || claim.UserInfo.Length != 0 ||
            !claim.AbsolutePath.StartsWith("/simplefin/claim/", StringComparison.Ordinal) ||
            claim.Segments.Length != 4)
        {
            return null;
        }

        // Single-use token in the path. Avoid factory request logging, redirects and retries.
        using var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            ActivityHeadersPropagator = null, // No outgoing HTTP diagnostic activity containing the single-use claim path.
        };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20), MaxResponseContentBufferSize = 4096 };
        try
        {
            using var response = await client.PostAsync(claim, null, ct).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                var access = (await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false)).Trim();
                return IsAccessUrl(access) ? access : null;
            }
        }
        catch (HttpRequestException)
        {
            // Never propagate exception details containing the claim URL.
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }

        return null;
    }
}
