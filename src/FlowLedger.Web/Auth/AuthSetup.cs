using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace FlowLedger.Web.Auth;

public static class AuthSetup
{
    /// <summary>The tenant a signed-in user owns, resolved by the API from (issuer, subject).</summary>
    public const string TenantClaim = "fl_tenant";
    public const string UserClaim = "fl_user";
    public const string IdentityClientName = "flowledger-identity";

    /// <summary>Unix seconds when the sign-in happened (#159). Stamped on first sight for cookies issued before the cap existed.</summary>
    public const string SessionStartClaim = "fl_session_start";

    /// <summary>FlowLedger's own login page (ADR 0022); the cookie handler redirects unauthenticated requests here when sign-up is on.</summary>
    public const string LoginPath = "/auth/login";

    public const string LegacyCookieName = "flowledger.auth";
    public const string HostCookieName = "__Host-flowledger.auth";

    /// <summary>Default <c>Auth:Session:AbsoluteMaxDays</c>.</summary>
    public const int DefaultSessionAbsoluteMaxDays = 30;

    /// <summary>
    /// The auth cookie name. <c>__Host-</c> makes browsers reject the cookie unless it is Secure, Path=/ and has no Domain, so a sibling
    /// subdomain cannot plant or shadow it. Development (plain http on localhost) and the explicit legacy flag keep the old name.
    /// Switching the name signs every existing session out once.
    /// </summary>
    public static string CookieName(bool isDevelopment, bool legacyName) => isDevelopment || legacyName ? LegacyCookieName : HostCookieName;

    /// <summary>
    /// Whether the session has outlived the absolute cap: true = expired, false = within it (or no cap), null = the principal carries no start stamp
    /// (a cookie issued before #159: the caller stamps it on first sight instead of signing everyone out).
    /// </summary>
    public static bool? IsPastAbsoluteLifetime(ClaimsPrincipal? principal, DateTimeOffset now, int maxDays)
    {
        if (maxDays <= 0)
        {
            return false;
        }

        if (!long.TryParse(principal?.FindFirst(SessionStartClaim)?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
        {
            return null;
        }

        return now - DateTimeOffset.FromUnixTimeSeconds(seconds) >= TimeSpan.FromDays(maxDays);
    }

    /// <summary>Cookie <c>OnValidatePrincipal</c>: absolute lifetime cap first, then the login -> tenant mapping re-check.</summary>
    public static async Task ValidateSessionAsync(CookieValidatePrincipalContext ctx, int maxDays)
    {
        var now = (ctx.HttpContext.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();
        switch (IsPastAbsoluteLifetime(ctx.Principal, now, maxDays))
        {
            case true:
                ctx.RejectPrincipal();
                await ctx.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                return;
            case null when ctx.Principal is not null:
                var stamped = ctx.Principal.Clone();
                ((ClaimsIdentity)stamped.Identity!).AddClaim(new Claim(SessionStartClaim, now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)));
                ctx.ReplacePrincipal(stamped);
                ctx.ShouldRenew = true;
                break;
        }

        // ADR 0022: a local session issued before a password reset (or change) must not survive it.
        if (!await SessionClaims.IsLocalSessionCurrentAsync(ctx.Principal, ctx.HttpContext.RequestServices))
        {
            ctx.RejectPrincipal();
            await ctx.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return;
        }

        await TenantMappingValidator.ValidateAsync(ctx);
    }

    public static OidcOptions AddFlowLedgerAuth(this WebApplicationBuilder builder)
    {
        var oidc = builder.Configuration.GetSection(OidcOptions.SectionName).Get<OidcOptions>() ?? new OidcOptions();
        // ADR 0022: FlowLedger's own sign-up (local accounts, social providers). Closed (the default) leaves everything below exactly as it was.
        oidc.LocalSignupMode = FlowLedger.ServiceDefaults.PublicSignup.Resolve(builder.Configuration);
        if (oidc.Enabled)
        {
            oidc.SignUpMode = FlowLedger.ServiceDefaults.MultiUserSettings.ResolveSignUpMode(builder.Configuration);
        }

        if (oidc.SignInEnabled)
        {
            oidc.SessionAbsoluteMaxDays = FlowLedger.ServiceDefaults.MultiUserSettings.Int(builder.Configuration, FlowLedger.ServiceDefaults.MultiUserSettings.SessionAbsoluteMaxDaysKey, DefaultSessionAbsoluteMaxDays);
            oidc.LegacyCookieName = FlowLedger.ServiceDefaults.MultiUserSettings.Flag(builder.Configuration, FlowLedger.ServiceDefaults.MultiUserSettings.SessionLegacyCookieNameKey);
        }

        builder.Services.AddCascadingAuthenticationState();
        builder.Services.AddHttpContextAccessor();

        // #316: operator-editable Privacy / Terms. Links and routes exist only when sign-up is available (closed by default).
        var legal = builder.Configuration.GetSection(LegalOptions.SectionName).Get<LegalOptions>() ?? new LegalOptions();
        builder.Services.Configure<LegalOptions>(builder.Configuration.GetSection(LegalOptions.SectionName));
        builder.Services.AddSingleton(LegalLinks.Create(FlowLedger.ServiceDefaults.MultiUserSettings.SignUpAvailable(builder.Configuration), legal));

        // Identity-resolution client: API key only (no tenant yet; that is what we are asking for).
        builder.Services.AddHttpClient(IdentityClientName, c => c.BaseAddress = new Uri("https+http://api")).AddServiceDiscovery();

        if (!oidc.SignInEnabled)
        {
            builder.Services.AddAuthentication();
            builder.Services.AddAuthorization();
            return oidc;
        }

        builder.Services.AddSingleton<IUserResolver, ApiUserResolver>();

        var auth = builder.Services.AddAuthentication(o =>
            {
                o.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
                // With FlowLedger's own sign-up on, an unauthenticated visitor lands on the FlowLedger login page (cookie LoginPath), which
                // offers the OIDC provider only on ShowOnHosts. Otherwise the default challenge is the OIDC provider, as it always was.
                o.DefaultChallengeScheme = oidc.SignupEnabled ? CookieAuthenticationDefaults.AuthenticationScheme : OpenIdConnectDefaults.AuthenticationScheme;
            })
            .AddCookie(o =>
            {
                if (oidc.SignupEnabled)
                {
                    o.LoginPath = LoginPath;
                    o.ReturnUrlParameter = "returnUrl";
                }

                // #159: __Host- (Secure, Path=/, no Domain) outside Development; Auth:Session:LegacyCookieName=true keeps the old name.
                o.Cookie.Name = CookieName(builder.Environment.IsDevelopment(), oidc.LegacyCookieName);
                o.Cookie.HttpOnly = true;
                o.Cookie.SameSite = SameSiteMode.Lax;
                o.Cookie.Path = "/";
                o.Cookie.Domain = null;
                // Secure-only outside Development (remote access must go through a TLS proxy); plain-http localhost dev still works.
                o.Cookie.SecurePolicy = builder.Environment.IsDevelopment() ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
                o.ExpireTimeSpan = TimeSpan.FromDays(14);
                o.SlidingExpiration = true;
                // #159: sliding expiry alone never ends an active session; the absolute cap (Auth:Session:AbsoluteMaxDays) does, then the
                // login -> tenant mapping is re-checked every few minutes so an unlinked/moved login loses the old tenant's data.
                o.Events.OnValidatePrincipal = ctx => ValidateSessionAsync(ctx, oidc.SessionAbsoluteMaxDays);
            });

        if (oidc.SignupEnabled)
        {
            SignupSetup.Add(builder, oidc, auth);
        }

        if (oidc.Enabled)
        {
            auth.AddOpenIdConnect(OpenIdConnectDefaults.AuthenticationScheme, o =>
            {
                o.Authority = oidc.Authority;
                o.ClientId = oidc.ClientId;
                o.ClientSecret = oidc.ClientSecret;
                o.RequireHttpsMetadata = oidc.RequireHttpsMetadata;
                o.ResponseType = OpenIdConnectResponseType.Code;
                o.UsePkce = true;
                // Code flow with PKCE needs no form_post: a query-mode callback is a top-level GET, so the Lax correlation/nonce cookies
                // always accompany it (form_post depends on SameSite=None cookies surviving the browser's tracking prevention).
                o.ResponseMode = OpenIdConnectResponseMode.Query;
                o.CorrelationCookie.SameSite = SameSiteMode.Lax;
                o.NonceCookie.SameSite = SameSiteMode.Lax;
                o.MapInboundClaims = false;
                o.GetClaimsFromUserInfoEndpoint = true;
                o.SaveTokens = false;
                o.CallbackPath = "/signin-oidc";
                o.SignedOutCallbackPath = "/signout-callback-oidc";
                o.Scope.Clear();
                o.Scope.Add("openid");
                o.Scope.Add("profile");
                o.Scope.Add("email");
                foreach (var s in oidc.Scopes)
                {
                    o.Scope.Add(s);
                }

                o.TokenValidationParameters.NameClaimType = oidc.NameClaim;
                o.Events = new OpenIdConnectEvents
                {
                    OnRedirectToIdentityProviderForSignOut = ctx =>
                    {
                        if (string.IsNullOrEmpty(ctx.ProtocolMessage.IssuerAddress))
                        {
                            ctx.Response.Redirect(SafeLocal(ctx.Properties.RedirectUri));
                            ctx.HandleResponse();
                        }

                        return Task.CompletedTask;
                    },
                    OnTokenValidated = async ctx =>
                    {
                        var principal = ctx.Principal!;
                        var sub = principal.FindFirstValue("sub") ?? principal.FindFirstValue(ClaimTypes.NameIdentifier);
                        var issuer = ctx.SecurityToken?.Issuer ?? oidc.Authority!;
                        if (string.IsNullOrEmpty(sub))
                        {
                            ctx.Fail("The identity provider returned no subject (sub) claim.");
                            return;
                        }

                        if (!oidc.IsEmailAllowed(principal.FindFirstValue("email"),
                                string.Equals(principal.FindFirstValue("email_verified"), "true", StringComparison.OrdinalIgnoreCase)))
                        {
                            ctx.Fail("This account is not on the FlowLedger invite list.");
                            return;
                        }

                        var resolver = ctx.HttpContext.RequestServices.GetRequiredService<IUserResolver>();
                        var user = await resolver.ResolveAsync(new ResolveRequest(
                            issuer,
                            sub,
                            principal.FindFirstValue("email"),
                            string.Equals(principal.FindFirstValue("email_verified"), "true", StringComparison.OrdinalIgnoreCase),
                            principal.FindFirstValue(oidc.NameClaim) ?? principal.FindFirstValue("name") ?? principal.FindFirstValue("preferred_username"),
                            // #145: an unknown login only gets a new tenant when the sign-up mode allows it (Open, or InviteOnly + allowlist hit).
                            oidc.AllowsNewTenants), ctx.HttpContext.RequestAborted);
                        if (user is null)
                        {
                            ctx.Fail("Sign-up is closed: this account is not registered and is not on the FlowLedger invite list.");
                            return;
                        }

                        SessionClaims.Add((ClaimsIdentity)principal.Identity!, user, SessionClaims.Oidc, DateTimeOffset.UtcNow);

                        // Just resolved: the first periodic mapping re-check is due one interval from now.
                        ctx.Properties!.Items[TenantMappingValidator.CheckedItem] =
                            DateTimeOffset.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
                    },
                    OnRemoteFailure = ctx =>
                    {
                        RemoteFailureLog(ctx.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("FlowLedger.Web.Auth"),
                            ctx.Failure?.Message ?? "unknown", ctx.Failure);
                        ctx.Response.Redirect("/auth/failed");
                        ctx.HandleResponse();
                        return Task.CompletedTask;
                    },
                };
            });
        }

        builder.Services.AddAuthorization(o =>
            o.FallbackPolicy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());
        return oidc;
    }

    private static readonly Action<ILogger, string, Exception?> RemoteFailureLog =
        LoggerMessage.Define<string>(LogLevel.Warning, new EventId(4101, "OidcRemoteFailure"), "OIDC sign-in failed: {Reason}");

    /// <summary>Config key that deliberately allows running WITHOUT sign-in outside Development (trusted single-user LAN only).</summary>
    public const string AllowAnonymousKey = "Auth:AllowAnonymous";

    /// <summary>
    /// Without OIDC the Web app has no sign-in at all and acts as the household tenant for whoever reaches it.
    /// That is fine for local development, but outside Development it must be an explicit choice.
    /// </summary>
    public static void EnsureSignInConfigured(OidcOptions oidc, IHostEnvironment env, IConfiguration cfg)
    {
        if (oidc.SignInEnabled || env.IsDevelopment() || cfg.GetValue(AllowAnonymousKey, false))
        {
            return;
        }

        throw new InvalidOperationException(
            $"Sign-in is not configured (Auth:Oidc:Authority / Auth:Oidc:ClientId are empty) and the environment is '{env.EnvironmentName}'. " +
            "Without OIDC anyone who can reach the Web UI sees and changes the household's data. Configure Auth__Oidc__* " +
            "(see docs/self-hosting/multi-user-auth.md) or, for a trusted single-user network only, set Auth__AllowAnonymous=true.");
    }

    /// <summary>Config key for the directory that holds the persisted ASP.NET Data Protection key ring.</summary>
    public const string DataProtectionKeyPathKey = "DataProtection:KeyPath";

    /// <summary>
    /// Persists the Data Protection key ring so session cookies and antiforgery tokens survive restarts and
    /// are shared by replicas. When OIDC sign-in is on outside Development a key path is mandatory, because an
    /// ephemeral ring silently signs every user out on each container recreate.
    /// </summary>
    public static void ConfigureDataProtection(IServiceCollection services, OidcOptions oidc, IHostEnvironment env, IConfiguration cfg)
    {
        var keyPath = cfg[DataProtectionKeyPathKey];
        if (string.IsNullOrWhiteSpace(keyPath))
        {
            if (oidc.SignInEnabled && !env.IsDevelopment())
            {
                throw new InvalidOperationException(
                    $"{DataProtectionKeyPathKey} is not set. Without a persisted key ring every restart invalidates all sessions " +
                    "and antiforgery tokens. Mount a volume and set DataProtection__KeyPath (see docs/self-hosting/production.md).");
            }

            return;
        }

        services.AddDataProtection()
            .SetApplicationName("FlowLedger.Web")
            .PersistKeysToFileSystem(new DirectoryInfo(keyPath));
    }

    public static void MapFlowLedgerAuthEndpoints(this WebApplication app)
    {
        var oidc = app.Services.GetRequiredService<OidcOptions>();
        app.MapFlowLedgerLegalEndpoints();

        if (oidc.SignupEnabled)
        {
            // ADR 0022: FlowLedger's own login page, local accounts and social providers.
            app.MapFlowLedgerSignupEndpoints(oidc);
        }
        else
        {
            app.MapGet("/auth/login", (string? returnUrl) =>
                    Results.Challenge(new AuthenticationProperties { RedirectUri = SafeLocal(returnUrl) },
                        [OpenIdConnectDefaults.AuthenticationScheme]))
                .AllowAnonymous();
        }

        // After linking a login the tenant claim in the cookie is stale: clear only the local cookie, then re-challenge
        // (the IdP session is still alive, so the user is not prompted again) to re-resolve identity -> tenant.
        app.MapGet("/auth/relogin", async (HttpContext ctx, string? returnUrl) =>
            {
                // State-changing GET: refuse requests initiated from another site (login CSRF). Browsers always send Sec-Fetch-Site.
                var site = ctx.Request.Headers["Sec-Fetch-Site"].ToString();
                if (site.Length > 0 && site is not ("same-origin" or "none"))
                {
                    return Results.StatusCode(StatusCodes.Status400BadRequest);
                }

                var target = string.IsNullOrEmpty(returnUrl) ? "/account/logins" : SafeLocal(returnUrl);
                var source = ctx.User.FindFirst(SessionClaims.LoginSourceClaim)?.Value;
                await ctx.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                if (SessionClaims.IsOidcSession(ctx.User, oidc))
                {
                    return Results.Challenge(new AuthenticationProperties { RedirectUri = target }, [OpenIdConnectDefaults.AuthenticationScheme]);
                }

                // A social session re-challenges its own provider (still signed in there, so no prompt); a local account signs in again on the login page.
                if (source is not null && SignupSetup.FindProvider(ctx.RequestServices, source) is { } provider)
                {
                    return Results.Challenge(new AuthenticationProperties { RedirectUri = target }, [provider.Scheme]);
                }

                return Results.Redirect($"{LoginPath}?returnUrl={Uri.EscapeDataString(target)}");
            })
            .RequireAuthorization();

        // #316: a login with no local password (OIDC or social) confirms a destructive account action by signing in again at its provider with
        // prompt=login, which forces a fresh authentication there. The new session starts "now", which is what SessionClaims.IsFreshSignIn checks.
        app.MapGet("/auth/reauth", async (HttpContext ctx, string? returnUrl) =>
            {
                var site = ctx.Request.Headers["Sec-Fetch-Site"].ToString();
                if (site.Length > 0 && site is not ("same-origin" or "none"))
                {
                    return Results.StatusCode(StatusCodes.Status400BadRequest);
                }

                var target = string.IsNullOrEmpty(returnUrl) ? "/account/logins" : SafeLocal(returnUrl);
                var source = ctx.User.FindFirst(SessionClaims.LoginSourceClaim)?.Value;
                await ctx.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                var props = new AuthenticationProperties { RedirectUri = target };
                props.SetParameter(OpenIdConnectParameterNames.Prompt, "login");
                if (SessionClaims.IsOidcSession(ctx.User, oidc))
                {
                    return Results.Challenge(props, [OpenIdConnectDefaults.AuthenticationScheme]);
                }

                if (source is not null && SignupSetup.FindProvider(ctx.RequestServices, source) is { } provider)
                {
                    return Results.Challenge(props, [provider.Scheme]);
                }

                return Results.Redirect($"{LoginPath}?returnUrl={Uri.EscapeDataString(target)}");
            })
            .RequireAuthorization();

        app.MapGet("/auth/failed", () => Results.Text(
                "Sign-in failed. Try again at /auth/login. If it keeps failing, check the identity provider configuration.",
                statusCode: StatusCodes.Status401Unauthorized))
            .AllowAnonymous();

        // POST only (logout is state-changing); the layout renders a form with an antiforgery token. Only an OIDC session ends at the OIDC provider:
        // a local or social session has no provider session to end there (and the provider may be unreachable for public users).
        app.MapPost("/auth/logout", (HttpContext ctx) =>
                Results.SignOut(new AuthenticationProperties { RedirectUri = "/" },
                    SessionClaims.IsOidcSession(ctx.User, oidc)
                        ? [CookieAuthenticationDefaults.AuthenticationScheme, OpenIdConnectDefaults.AuthenticationScheme]
                        : [CookieAuthenticationDefaults.AuthenticationScheme]))
            .RequireAuthorization();
    }
    internal static string SafeLocal(string? url) =>
        !string.IsNullOrEmpty(url) && url.StartsWith('/') && !url.StartsWith("//", StringComparison.Ordinal) && !url.StartsWith("/\\", StringComparison.Ordinal) && !url.Any(char.IsControl) ? url : "/";

}
