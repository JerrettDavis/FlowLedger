using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FlowLedger.Identity;

/// <summary>Sends the transactional emails of local accounts. The shipped implementation only logs (see <see cref="LoggingAccountEmailSender"/>).</summary>
internal interface IAccountEmailSender
{
    Task SendConfirmationAsync(Guid userId, string toEmail, Uri confirmationLink, CancellationToken ct = default);

    Task SendPasswordResetAsync(Guid userId, string toEmail, Uri resetLink, CancellationToken ct = default);
}

/// <summary>
/// Development stub: instead of sending mail it writes the link to the log, so a developer can click it. The link is a live credential, therefore it is
/// logged ONLY in Development; elsewhere only a non-sensitive event (the user id) is written. Outside Development the host refuses to start with this
/// sender (see <see cref="IdentityStartupGuard"/>): register a real <see cref="IAccountEmailSender"/> before turning sign-up on.
/// </summary>
internal sealed partial class LoggingAccountEmailSender(ILogger<LoggingAccountEmailSender> logger, IHostEnvironment env) : IAccountEmailSender
{
    public Task SendConfirmationAsync(Guid userId, string toEmail, Uri confirmationLink, CancellationToken ct = default)
    {
        if (env.IsDevelopment())
        {
            LogConfirmationDev(logger, toEmail, confirmationLink);
        }
        else
        {
            LogNotSent(logger, "confirmation", userId);
        }

        return Task.CompletedTask;
    }

    public Task SendPasswordResetAsync(Guid userId, string toEmail, Uri resetLink, CancellationToken ct = default)
    {
        if (env.IsDevelopment())
        {
            LogResetDev(logger, toEmail, resetLink);
        }
        else
        {
            LogNotSent(logger, "password reset", userId);
        }

        return Task.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "[Development only, email not sent] Confirm the account for {Email}: {Link}")]
    private static partial void LogConfirmationDev(ILogger logger, string email, Uri link);

    [LoggerMessage(Level = LogLevel.Information, Message = "[Development only, email not sent] Reset the password for {Email}: {Link}")]
    private static partial void LogResetDev(ILogger logger, string email, Uri link);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A {Kind} email was requested for user {UserId} but no real IAccountEmailSender is configured; nothing was sent.")]
    private static partial void LogNotSent(ILogger logger, string kind, Guid userId);
}
