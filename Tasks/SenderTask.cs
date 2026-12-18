using System.Net.Mail;
using BalanceEmailer.Data;
using BalanceEmailer.Data.Entities;
using BalanceEmailer.Options;
using BalanceEmailer.Services;
using BalanceEmailer.Triggers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BalanceEmailer.Tasks;

/// <summary>
/// Queries PostgreSQL for <see cref="SoaStatus.Rendered"/> records per database,
/// sends emails with a reused SMTP session, and updates <see cref="BusinessPartnerIndex.LastSent"/>.
/// </summary>
public sealed class SenderTask : ISenderTask
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IEmailSender _emailSender;
    private readonly IOptions<CoreOptions> _coreOptions;
    private readonly IOptions<SafetyOptions> _safetyOptions;
    private readonly IOptions<EmailTemplateOptions> _templateOptions;
    private readonly IOptions<TaskOptions> _taskOptions;
    private readonly IOptions<DatabaseOptions> _databaseOptions;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<SenderTask> _logger;

    public SenderTask(
        IServiceScopeFactory scopeFactory,
        IEmailSender emailSender,
        IOptions<CoreOptions> coreOptions,
        IOptions<SafetyOptions> safetyOptions,
        IOptions<EmailTemplateOptions> templateOptions,
        IOptions<TaskOptions> taskOptions,
        IOptions<DatabaseOptions> databaseOptions,
        TimeProvider timeProvider,
        ILogger<SenderTask> logger)
    {
        _scopeFactory = scopeFactory;
        _emailSender = emailSender;
        _coreOptions = coreOptions;
        _safetyOptions = safetyOptions;
        _templateOptions = templateOptions;
        _taskOptions = taskOptions;
        _databaseOptions = databaseOptions;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public async Task RunAsync(SendTrigger trigger, CancellationToken cancellationToken)
    {
        var databases = _databaseOptions.Value;
        if (databases.Count == 0)
        {
            _logger.LogWarning("SenderTask skipped: no databases configured under DatabaseOptions.");
            return;
        }

        foreach (var (dbKey, dbConfig) in databases)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                await SendDatabaseBatchAsync(dbKey, dbConfig, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "SenderTask failed for database {DatabaseKey}.", dbKey);
            }
        }
    }

    private async Task SendDatabaseBatchAsync(
        string dbKey,
        DatabaseConfig dbConfig,
        CancellationToken cancellationToken)
    {
        var batchSize = Math.Max(1, _taskOptions.Value.Sender.BatchSize);
        var maxRetries = Math.Max(1, _coreOptions.Value.MaxRetryCount);
        var safety = _safetyOptions.Value;
        var templates = _templateOptions.Value;
        var lastId = 0;

        ISmtpSession? smtpSession = null;

        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                using var scope = _scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

                var batch = await db.SoaHeaders
                    .Where(x => x.DatabaseName == dbKey && x.Status == SoaStatus.Rendered && x.Id > lastId)
                    .OrderBy(x => x.Id)
                    .Take(batchSize)
                    .ToListAsync(cancellationToken);

                if (batch.Count == 0)
                {
                    break;
                }

                if (!safety.DryRun && smtpSession is null)
                {
                    smtpSession = await _emailSender.OpenSessionAsync(dbConfig, cancellationToken);
                }

                foreach (var header in batch)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    lastId = header.Id;
                    var utcNow = _timeProvider.GetUtcNow().UtcDateTime;

                    try
                    {
                        var pdfPath = Path.Combine(dbConfig.Directory, $"{header.Id}.pdf");
                        if (!File.Exists(pdfPath))
                        {
                            throw new FileNotFoundException($"Rendered PDF file not found at '{pdfPath}'.", pdfPath);
                        }

                        var recipientEmail = !string.IsNullOrWhiteSpace(safety.TestRecipientEmail)
                            ? safety.TestRecipientEmail.Trim()
                            : header.CustomerEmail.Trim();

                        if (!MailAddress.TryCreate(recipientEmail, out _))
                        {
                            throw new InvalidOperationException($"Invalid recipient email '{recipientEmail}'.");
                        }

                        var subject = EmailTemplateFormatter.Format(templates.SubjectTemplate, header);
                        var body = EmailTemplateFormatter.Format(templates.BodyTemplate, header);
                        var attachmentName = EmailTemplateFormatter.FormatAttachmentFileName(templates.AttachmentFileNameTemplate, header);

                        if (safety.DryRun)
                        {
                            _logger.LogInformation(
                                "[DryRun] Would send SOAHeader {SoaId} to {Recipient} with attachment {AttachmentName}.",
                                header.Id,
                                recipientEmail,
                                attachmentName);
                            continue;
                        }

                        await smtpSession!.SendAsync(
                            recipientEmail,
                            header.CustomerName,
                            subject,
                            body,
                            pdfPath,
                            attachmentName,
                            cancellationToken);

                        await MarkSentInTransactionAsync(header.Id, header.CardCode, header.DatabaseName, utcNow, cancellationToken);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        await RecordFailureAsync(header.Id, ex.Message, utcNow, maxRetries, cancellationToken);
                        _logger.LogError(ex, "Failed to send SOAHeader {SoaId} for {DatabaseKey}.", header.Id, dbKey);
                    }
                }
            }
        }
        finally
        {
            if (smtpSession is not null)
            {
                await smtpSession.DisposeAsync();
            }
        }
    }

    private async Task MarkSentInTransactionAsync(
        int headerId,
        string cardCode,
        string databaseName,
        DateTime utcNow,
        CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        var header = await db.SoaHeaders.FirstAsync(x => x.Id == headerId, cancellationToken);
        header.Status = SoaStatus.Sent;
        header.SentDate = utcNow;
        header.LastError = null;

        var bpIndex = await db.BusinessPartnerIndices
            .FirstOrDefaultAsync(x => x.CardCode == cardCode && x.DatabaseName == databaseName, cancellationToken);

        if (bpIndex is null)
        {
            db.BusinessPartnerIndices.Add(new BusinessPartnerIndex
            {
                CardCode = cardCode,
                DatabaseName = databaseName,
                LastTracked = utcNow,
                LastSent = utcNow
            });
        }
        else
        {
            bpIndex.LastSent = utcNow;
        }

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private async Task RecordFailureAsync(
        int headerId,
        string errorMessage,
        DateTime utcNow,
        int maxRetries,
        CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var header = await db.SoaHeaders.FirstAsync(x => x.Id == headerId, cancellationToken);
        header.RetryCount++;
        header.LastError = errorMessage.Length <= 2000 ? errorMessage : errorMessage[..2000];
        if (header.RetryCount >= maxRetries)
        {
            header.Status = SoaStatus.Failed;
            header.FailedDate = utcNow;
        }

        await db.SaveChangesAsync(cancellationToken);
    }
}
