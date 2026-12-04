using System.Text;
using Microsoft.Extensions.Options;

namespace FlowLedger.Web.Auth;

/// <summary>
/// <c>/legal/privacy</c> and <c>/legal/terms</c> (#316): anonymous (a visitor must be able to read them before signing up) and mapped ONLY when
/// sign-up is available, so a default install has no such routes.
/// </summary>
internal static class LegalEndpoints
{
    public static void MapFlowLedgerLegalEndpoints(this WebApplication app)
    {
        var links = app.Services.GetRequiredService<LegalLinks>();
        if (!links.Enabled)
        {
            return;
        }

        var g = app.MapGroup("/legal").AllowAnonymous();
        g.MapGet("/privacy", (IOptions<LegalOptions> o) => Html(LegalPages.Privacy(o.Value)));
        g.MapGet("/terms", (IOptions<LegalOptions> o) => Html(LegalPages.Terms(o.Value)));
    }

    private static IResult Html(string html) => Results.Content(html, "text/html", Encoding.UTF8);
}
