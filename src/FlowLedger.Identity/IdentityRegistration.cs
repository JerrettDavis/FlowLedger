using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FlowLedger.Identity;

/// <summary>Wires the identity store and local-account services. Only called when <c>Signup:Mode</c> is not Closed.</summary>
internal static class IdentityRegistration
{
    public const string ConnectionName = "identity";
    public const string LedgerConnectionName = "flowledger";

    public static SignupOptions ReadOptions(IConfiguration cfg) =>
        cfg.GetSection(SignupOptions.SectionName).Get<SignupOptions>() ?? new SignupOptions();

    /// <param name="configureDb">Test seam: replaces the Npgsql provider (for example with an in-memory database).</param>
    public static IServiceCollection AddFlowLedgerIdentity(
        this IServiceCollection services, IConfiguration cfg, IHostEnvironment env, Action<DbContextOptionsBuilder>? configureDb = null)
    {
        var signup = ReadOptions(cfg);
        // The mode comes from the shared reader so an invalid value fails the same way in every host.
        signup.Mode = FlowLedger.ServiceDefaults.PublicSignup.Resolve(cfg);
        services.AddSingleton(Microsoft.Extensions.Options.Options.Create(signup));

        if (signup.PublicBase is null && !env.IsDevelopment())
        {
            throw new InvalidOperationException(
                $"{SignupOptions.SectionName}:PublicBaseUrl is not set. Confirmation and password-reset links are built from it (never from the request Host header). " +
                "Set it to the public origin, for example https://app.example.com.");
        }

        if (configureDb is null)
        {
            var identityConnection = cfg.GetConnectionString(ConnectionName);
            if (string.IsNullOrWhiteSpace(identityConnection))
            {
                throw new InvalidOperationException(
                    $"Signup:Mode is {signup.Mode} but ConnectionStrings:{ConnectionName} is not set. Local accounts need their own database or schema, separate from the ledger (ADR 0022).");
            }

            if (string.Equals(identityConnection.Trim(), cfg.GetConnectionString(LedgerConnectionName)?.Trim(), StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"ConnectionStrings:{ConnectionName} is identical to ConnectionStrings:{LedgerConnectionName}. The identity store must be a separate database (or at least a separate role and schema), never the ledger's connection.");
            }

            configureDb = o => o.UseNpgsql(identityConnection,
                n => n.MigrationsHistoryTable(IdentityStoreDbContext.MigrationsHistoryTable, IdentityStoreDbContext.Schema));
        }

        var captchaErrors = signup.Captcha.Validate();
        if (captchaErrors.Count > 0)
        {
            throw new InvalidOperationException(string.Join(" ", captchaErrors));
        }

        signup.Captcha.ResolveSecrets();
        if (signup.Captcha.IsTurnstile)
        {
            services.AddHttpClient<ICaptchaVerifier, TurnstileCaptchaVerifier>(c =>
            {
                c.BaseAddress = new Uri("https://challenges.cloudflare.com/");
                c.Timeout = TimeSpan.FromSeconds(5);
            });
        }
        else
        {
            services.TryAddSingleton<ICaptchaVerifier, NoCaptchaVerifier>();
        }

        services.TryAddSingleton(TimeProvider.System);
        if (!ThrottleStores.IsValid(signup.Throttle.Store))
        {
            throw new InvalidOperationException(
                $"Signup:Throttle:Store '{signup.Throttle.Store}' is not supported (use '{ThrottleStores.Memory}' or '{ThrottleStores.Database}').");
        }

        if (ThrottleStores.IsDatabase(signup.Throttle.Store))
        {
            services.AddSingleton<IThrottleStore, DatabaseThrottleStore>();
        }
        else
        {
            services.AddSingleton<IThrottleStore, InMemoryThrottleStore>();
        }

        services.AddSingleton<AccountEmailThrottle>();

        var smtp = cfg.GetSection(SmtpOptions.SectionName).Get<SmtpOptions>() ?? new SmtpOptions();
        if (smtp.IsConfigured)
        {
            var smtpErrors = smtp.Validate();
            if (smtpErrors.Count > 0)
            {
                throw new InvalidOperationException("Invalid email settings: " + string.Join(" ", smtpErrors));
            }

            smtp.ResolveSecrets();
            services.AddSingleton(Microsoft.Extensions.Options.Options.Create(smtp));
            services.AddSingleton<IAccountMailTransport, MailKitAccountMailTransport>();
            if (smtp.DurableOutbox)
            {
                // Flag on: the identity database is the queue (shared by every instance, survives restarts).
                services.AddSingleton<OutboxPayloadProtector>();
                services.AddSingleton<IAccountEmailSender, DbAccountEmailSender>();
                services.AddHostedService<EmailOutboxDispatcher>();
            }
            else
            {
                services.AddSingleton<AccountEmailQueue>();
                services.AddSingleton<IAccountEmailSender, SmtpAccountEmailSender>();
                services.AddHostedService<AccountEmailDispatcher>();
            }
        }
        else
        {
            services.TryAddSingleton<IAccountEmailSender, LoggingAccountEmailSender>();
        }

        services.AddDbContext<IdentityStoreDbContext>(configureDb);

        services.AddIdentityCore<ApplicationUser>(o =>
            {
                o.User.RequireUniqueEmail = true;
                o.SignIn.RequireConfirmedEmail = false; // enforced by LocalAccountService after the password check (no unconfirmed-account oracle)
                o.Password.RequiredLength = 10; // length over composition rules (NIST 800-63B); breached passwords are rejected separately
                o.Password.RequireDigit = false;
                o.Password.RequireLowercase = false;
                o.Password.RequireUppercase = false;
                o.Password.RequireNonAlphanumeric = false;
                o.Lockout.AllowedForNewUsers = true;
                o.Lockout.MaxFailedAccessAttempts = 5;
                o.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
            })
            .AddEntityFrameworkStores<IdentityStoreDbContext>()
            .AddDefaultTokenProviders()
            .AddPasswordValidator<BreachedPasswordValidator>();

        services.Configure<IdentityPasskeyOptions>(o =>
        {
            if (signup.PublicBase is { } origin)
            {
                // The relying party is the configured public origin, never the Host header (attacker-controlled when AllowedHosts is "*").
                o.ServerDomain = origin.Host;
                o.ValidateOrigin = ctx =>
                {
                    var ok = !ctx.CrossOrigin && Uri.TryCreate(ctx.Origin, UriKind.Absolute, out var seen)
                        && string.Equals(seen.GetLeftPart(UriPartial.Authority), origin.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase);
                    return ValueTask.FromResult(ok);
                };
            }

            o.UserVerificationRequirement = "required"; // a passkey sign-in proves possession AND the user, so it stands in for password + second factor
        });

        services.Configure<DataProtectionTokenProviderOptions>(o => o.TokenLifespan = TimeSpan.FromHours(2));

        if (signup.BreachCheck)
        {
            services.AddHttpClient<IBreachedPasswordChecker, HibpBreachedPasswordChecker>(c =>
            {
                c.BaseAddress = new Uri("https://api.pwnedpasswords.com/");
                c.Timeout = TimeSpan.FromSeconds(3);
            });
        }
        else
        {
            services.TryAddSingleton<IBreachedPasswordChecker, NoBreachedPasswordChecker>();
        }

        services.AddSingleton<MfaTicketProtector>();
        services.AddScoped<LocalAccountService>();
        services.TryAddScoped<IPasskeyHandler<ApplicationUser>, PasskeyHandler<ApplicationUser>>(); // AddIdentityCore does not register it (SignInManager does, which needs cookie schemes we do not use)
        services.AddScoped<LocalPasskeyService>();
        services.AddHostedService<IdentityStartupGuard>();
        services.AddHostedService<IdentityStoreMigrationService>();
        return services;
    }
}

/// <summary>Brings the identity store to the current schema at startup (only registered when sign-up is on). A failure stops the host: sign-up must not run against a missing schema.</summary>
internal sealed partial class IdentityStoreMigrationService(IServiceScopeFactory scopes, ILogger<IdentityStoreMigrationService> logger) : IHostedService
{
    [LoggerMessage(Level = LogLevel.Information, Message = "Identity store is up to date.")]
    private static partial void LogUpToDate(ILogger logger);

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityStoreDbContext>();
        if (db.Database.IsRelational())
        {
            await db.Database.MigrateAsync(cancellationToken);
        }
        else
        {
            await db.Database.EnsureCreatedAsync(cancellationToken);
        }

        LogUpToDate(logger);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>
/// Fails startup, fail closed, when sign-up is on outside Development but only the logging email sender is registered: nobody could confirm an
/// account or reset a password, and the stub must never be the thing that "works" in production.
/// </summary>
internal sealed class IdentityStartupGuard(IAccountEmailSender sender, IHostEnvironment env) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (!env.IsDevelopment() && sender is LoggingAccountEmailSender)
        {
            throw new InvalidOperationException(
                "Signup:Mode is not Closed but no real IAccountEmailSender is registered (only the Development logging stub exists). " +
                "Register an implementation that sends mail, or set Signup:Mode=Closed.");
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
