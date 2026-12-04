using System.Globalization;
using System.Net;
using System.Threading.Channels;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MimeKit;

namespace FlowLedger.Identity;

/// <summary>One email ready to send. It holds a live credential (the link), so it is never logged and never outlives the queue.</summary>
internal sealed record OutgoingMail(Guid UserId, string Kind, string To, string Subject, string TextBody, string HtmlBody);

/// <summary>The wire part of sending, separated so tests never open a socket.</summary>
internal interface IAccountMailTransport
{
    Task SendAsync(OutgoingMail mail, CancellationToken ct);
}

/// <summary>MailKit over SMTP: one short-lived connection per email (volume is tiny, and a stale pooled connection is a worse failure than a reconnect).</summary>
internal sealed class MailKitAccountMailTransport(IOptions<SmtpOptions> options) : IAccountMailTransport
{
    public async Task SendAsync(OutgoingMail mail, CancellationToken ct)
    {
        var o = options.Value;
        var message = new MimeMessage();
        message.From.Add(new MailboxAddress(o.FromName, o.FromAddress!.Trim()));
        message.To.Add(MailboxAddress.Parse(mail.To));
        message.Subject = mail.Subject;
        message.Body = new BodyBuilder { TextBody = mail.TextBody, HtmlBody = mail.HtmlBody }.ToMessageBody();

        var socket = o.UsesImplicitTls ? SecureSocketOptions.SslOnConnect : o.StartTls ? SecureSocketOptions.StartTls : SecureSocketOptions.None;
        using var client = new SmtpClient { Timeout = o.TimeoutSeconds * 1000 };
        await client.ConnectAsync(o.Host!.Trim(), o.Port, socket, ct);
        if (!string.IsNullOrEmpty(o.UserName))
        {
            await client.AuthenticateAsync(o.UserName, o.Password ?? string.Empty, ct);
        }

        await client.SendAsync(new MailKit.SendRequest(message), ct);
        await client.DisconnectAsync(true, ct);
    }
}

/// <summary>The HTML and plain-text bodies of the account emails. The link is the only dynamic part, and it is HTML-encoded in the HTML body.</summary>
internal static class AccountEmailTemplates
{
    public static OutgoingMail Confirmation(Guid userId, string to, Uri link) =>
        Build(userId, "confirmation", to, "Confirm your FlowLedger email address",
            "Confirm your email address",
            "Someone (hopefully you) asked to create a FlowLedger account with this address. Open the link to confirm it and choose your password.",
            "Confirm email address", link, "If you did not ask for this, ignore this email: nothing happens until the link is opened.");

    public static OutgoingMail PasswordReset(Guid userId, string to, Uri link) =>
        Build(userId, "password reset", to, "Reset your FlowLedger password",
            "Reset your password",
            "Someone (hopefully you) asked to reset the password of the FlowLedger account for this address. Open the link to choose a new one.",
            "Choose a new password", link, "If you did not ask for this, ignore this email: your password stays as it is.");

    private static OutgoingMail Build(Guid userId, string kind, string to, string subject, string heading, string intro, string action, Uri link, string footer)
    {
        var url = link.AbsoluteUri;
        var text = string.Create(CultureInfo.InvariantCulture,
            $"{heading}\n\n{intro}\n\n{url}\n\nThe link works once and expires in 2 hours.\n{footer}\n");
        var html =
            "<!DOCTYPE html><html lang=\"en\"><body style=\"font-family:system-ui,-apple-system,Segoe UI,Roboto,sans-serif;color:#1b1f23;line-height:1.5\">" +
            $"<h2 style=\"font-size:1.25rem\">{WebUtility.HtmlEncode(heading)}</h2>" +
            $"<p>{WebUtility.HtmlEncode(intro)}</p>" +
            $"<p><a href=\"{WebUtility.HtmlEncode(url)}\" style=\"display:inline-block;padding:.6rem 1rem;background:#0b5fff;color:#fff;border-radius:8px;text-decoration:none;font-weight:600\">{WebUtility.HtmlEncode(action)}</a></p>" +
            $"<p style=\"font-size:.9rem\">Or paste this address into your browser:<br>{WebUtility.HtmlEncode(url)}</p>" +
            $"<p style=\"font-size:.9rem;color:#57606a\">The link works once and expires in 2 hours. {WebUtility.HtmlEncode(footer)}</p>" +
            "</body></html>";
        return new OutgoingMail(userId, kind, to, subject, text, html);
    }
}

/// <summary>The bounded hand-off between the request (which must never wait for SMTP) and the dispatcher.</summary>
internal sealed class AccountEmailQueue
{
    private readonly Channel<OutgoingMail> _channel;

    public AccountEmailQueue(IOptions<SmtpOptions> options) =>
        _channel = Channel.CreateBounded<OutgoingMail>(new BoundedChannelOptions(options.Value.QueueCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait, // TryWrite then reports a full queue instead of silently evicting an older email
            SingleReader = true,
            SingleWriter = false,
        });

    /// <summary>False when the queue is full.</summary>
    public bool TryEnqueue(OutgoingMail mail) => _channel.Writer.TryWrite(mail);

    public ChannelReader<OutgoingMail> Reader => _channel.Reader;
}

/// <summary>
/// Queues the email and returns at once. It never throws and never reports whether the address exists: the caller's response is identical either way,
/// and a send failure is handled (retried, then logged without the address or link) by <see cref="AccountEmailDispatcher"/>.
/// </summary>
internal sealed partial class SmtpAccountEmailSender(AccountEmailQueue queue, ILogger<SmtpAccountEmailSender> logger) : IAccountEmailSender
{
    public Task SendConfirmationAsync(Guid userId, string toEmail, Uri confirmationLink, CancellationToken ct = default) =>
        Enqueue(AccountEmailTemplates.Confirmation(userId, toEmail, confirmationLink));

    public Task SendPasswordResetAsync(Guid userId, string toEmail, Uri resetLink, CancellationToken ct = default) =>
        Enqueue(AccountEmailTemplates.PasswordReset(userId, toEmail, resetLink));

    private Task Enqueue(OutgoingMail mail)
    {
        if (!queue.TryEnqueue(mail))
        {
            LogQueueFull(logger, mail.Kind, mail.UserId);
        }

        return Task.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The account email queue is full: a {Kind} email for user {UserId} was dropped.")]
    private static partial void LogQueueFull(ILogger logger, string kind, Guid userId);
}

/// <summary>
/// Drains <see cref="AccountEmailQueue"/> in the background. A failed send is retried with a doubling delay up to <see cref="SmtpOptions.MaxAttempts"/>,
/// then dropped with a warning. Logs carry the kind, user id and exception type only: never the address, the link or any credential.
/// </summary>
internal sealed partial class AccountEmailDispatcher(
    AccountEmailQueue queue,
    IAccountMailTransport transport,
    IOptions<SmtpOptions> options,
    TimeProvider clock,
    ILogger<AccountEmailDispatcher> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var mail in queue.Reader.ReadAllAsync(stoppingToken))
            {
                await DeliverAsync(mail, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutting down: whatever is still queued is lost; account emails are re-requestable.
        }
    }

    /// <summary>Sends one email with bounded retries. Returns whether it was sent. Never throws except on cancellation.</summary>
    internal async Task<bool> DeliverAsync(OutgoingMail mail, CancellationToken ct)
    {
        var o = options.Value;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await transport.SendAsync(mail, ct);
                return true;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
#pragma warning disable CA1031 // Any transport failure (network, auth, protocol) is retried the same way; the type is logged.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                if (attempt >= o.MaxAttempts)
                {
                    LogGaveUp(logger, mail.Kind, mail.UserId, attempt, ex.GetType().Name);
                    return false;
                }

                LogRetry(logger, mail.Kind, mail.UserId, attempt, ex.GetType().Name);
                var delay = TimeSpan.FromTicks(o.RetryBaseDelay.Ticks << (attempt - 1));
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, clock, ct);
                }
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Sending a {Kind} email for user {UserId} failed (attempt {Attempt}, {ErrorType}); will retry.")]
    private static partial void LogRetry(ILogger logger, string kind, Guid userId, int attempt, string errorType);

    [LoggerMessage(Level = LogLevel.Error, Message = "Giving up on a {Kind} email for user {UserId} after {Attempt} attempts ({ErrorType}). Check Email:Smtp.")]
    private static partial void LogGaveUp(ILogger logger, string kind, Guid userId, int attempt, string errorType);
}
