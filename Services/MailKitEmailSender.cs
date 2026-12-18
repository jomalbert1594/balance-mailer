using BalanceEmailer.Options;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Logging;
using MimeKit;

namespace BalanceEmailer.Services;

/// <summary>
/// MailKit-backed SMTP session factory reusing one authenticated connection per database batch,
/// using each database entry's own <see cref="DatabaseSmtpOptions"/> and resolved credentials.
/// </summary>
public sealed class MailKitEmailSender : IEmailSender
{
    private readonly ILogger<MailKitEmailSender> _logger;

    public MailKitEmailSender(ILogger<MailKitEmailSender> logger)
    {
        _logger = logger;
    }

    public async Task<ISmtpSession> OpenSessionAsync(DatabaseConfig dbConfig, CancellationToken cancellationToken)
    {
        var session = new MailKitSmtpSession(dbConfig, _logger);
        await session.EnsureConnectedAsync(cancellationToken);
        return session;
    }

    private sealed class MailKitSmtpSession : ISmtpSession
    {
        private readonly DatabaseConfig _dbConfig;
        private readonly DatabaseSmtpOptions _smtp;
        private readonly ILogger _logger;
        private readonly SmtpClient _client = new();
        private bool _disposed;

        public MailKitSmtpSession(DatabaseConfig dbConfig, ILogger logger)
        {
            _dbConfig = dbConfig;
            _smtp = dbConfig.Smtp;
            _logger = logger;
        }

        public async Task EnsureConnectedAsync(CancellationToken cancellationToken)
        {
            if (_client.IsConnected && _client.IsAuthenticated)
            {
                return;
            }

            if (_client.IsConnected)
            {
                await _client.DisconnectAsync(true, cancellationToken);
            }

            var socketOptions = _smtp.UseSsl
                ? SecureSocketOptions.SslOnConnect
                : _smtp.StartTls
                    ? SecureSocketOptions.StartTls
                    : SecureSocketOptions.Auto;

            await _client.ConnectAsync(_smtp.Host, _smtp.Port, socketOptions, cancellationToken);

            if (!string.IsNullOrWhiteSpace(_dbConfig.Email))
            {
                await _client.AuthenticateAsync(_dbConfig.Email, _dbConfig.Password, cancellationToken);
            }
        }

        public async Task SendAsync(
            string recipientEmail,
            string recipientName,
            string subject,
            string body,
            string attachmentPath,
            string attachmentFileName,
            CancellationToken cancellationToken)
        {
            using var message = await BuildMessageAsync(
                recipientEmail,
                recipientName,
                subject,
                body,
                attachmentPath,
                attachmentFileName,
                cancellationToken);

            try
            {
                await EnsureConnectedAsync(cancellationToken);
                await _client.SendAsync(message, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "SMTP send failed for {Recipient}; reconnecting and retrying once.", recipientEmail);
                if (_client.IsConnected)
                {
                    await _client.DisconnectAsync(false, cancellationToken);
                }

                await EnsureConnectedAsync(cancellationToken);
                await _client.SendAsync(message, cancellationToken);
            }

            if (_smtp.DelayBetweenEmailsMs > 0)
            {
                await Task.Delay(_smtp.DelayBetweenEmailsMs, cancellationToken);
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;

            try
            {
                if (_client.IsConnected)
                {
                    await _client.DisconnectAsync(true);
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Error disconnecting MailKit SmtpClient.");
            }
            finally
            {
                _client.Dispose();
            }
        }

        private async Task<MimeMessage> BuildMessageAsync(
            string recipientEmail,
            string recipientName,
            string subject,
            string body,
            string attachmentPath,
            string attachmentFileName,
            CancellationToken cancellationToken)
        {
            var message = new MimeMessage();
            var fromName = string.IsNullOrWhiteSpace(_smtp.FromDisplayName)
                ? _dbConfig.Email
                : _smtp.FromDisplayName;

            message.From.Add(new MailboxAddress(fromName, _dbConfig.Email));
            message.To.Add(new MailboxAddress(recipientName, recipientEmail));

            if (!string.IsNullOrWhiteSpace(_smtp.ReplyTo))
            {
                message.ReplyTo.Add(MailboxAddress.Parse(_smtp.ReplyTo));
            }

            foreach (var cc in _smtp.CcEmails.Where(x => !string.IsNullOrWhiteSpace(x)))
            {
                message.Cc.Add(MailboxAddress.Parse(cc));
            }

            message.Subject = subject;

            var builder = new BodyBuilder
            {
                TextBody = body
            };

            var pdfBytes = await File.ReadAllBytesAsync(attachmentPath, cancellationToken);
            builder.Attachments.Add(attachmentFileName, pdfBytes, new ContentType("application", "pdf"));
            message.Body = builder.ToMessageBody();

            return message;
        }
    }
}
