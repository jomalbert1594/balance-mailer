using BalanceEmailer.Options;

namespace BalanceEmailer.Services;

/// <summary>
/// Opens reusable authenticated SMTP sessions per database batch.
/// </summary>
public interface IEmailSender
{
    Task<ISmtpSession> OpenSessionAsync(DatabaseConfig dbConfig, CancellationToken cancellationToken);
}

/// <summary>
/// Authenticated SMTP session reused across multiple SOA emails in a database batch.
/// </summary>
public interface ISmtpSession : IAsyncDisposable
{
    Task SendAsync(
        string recipientEmail,
        string recipientName,
        string subject,
        string body,
        string attachmentPath,
        string attachmentFileName,
        CancellationToken cancellationToken);
}
