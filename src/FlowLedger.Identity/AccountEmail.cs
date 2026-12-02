using Microsoft.Extensions.Logging;

namespace FlowLedger.Identity;

/// <summary>Sends the transactional emails of local accounts. The shipped implementation only logs (see <see cref="LoggingAccountEmailSender"/>).</summary>
internal interface IAccountEmailSender
{
    Task SendConfirmationAsync(string toEmail, Uri confirmationLink, CancellationToken ct = default);

    Task SendPasswordResetAsync(string toEmail, Uri resetLink, CancellationToken ct = default);
}

/// <summary>
/// Stub sender: writes the link to the log instead of sending mail. Fine for development and CI; for a real public sign-up replace it by registering
/// another <see cref="IAccountEmailSender"/>. Note the link is a live credential, so anyone who can read the logs can confirm or reset accounts.
/// </summary>
internal sealed partial class LoggingAccountEmailSender(ILogger<LoggingAccountEmailSender> logger) : IAccountEmailSender
{
    public Task SendConfirmationAsync(string toEmail, Uri confirmationLink, CancellationToken ct = default)
    {
        LogConfirmation(logger, toEmail, confirmationLink);
        return Task.CompletedTask;
    }

    public Task SendPasswordResetAsync(string toEmail, Uri resetLink, CancellationToken ct = default)
    {
        LogReset(logger, toEmail, resetLink);
        return Task.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "[email not sent: logging sender] Confirm the account for {Email}: {Link}")]
    private static partial void LogConfirmation(ILogger logger, string email, Uri link);

    [LoggerMessage(Level = LogLevel.Information, Message = "[email not sent: logging sender] Reset the password for {Email}: {Link}")]
    private static partial void LogReset(ILogger logger, string email, Uri link);
}
