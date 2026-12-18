using BalanceEmailer.Data;
using BalanceEmailer.Data.Entities;
using BalanceEmailer.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BalanceEmailer.Tasks;

/// <summary>
/// Polls PostgreSQL for <see cref="SoaStatus.Sent"/> records, deletes PDF files on disk first,
/// and marks the database rows as <see cref="SoaStatus.CleanedUp"/>.
/// </summary>
public sealed class CleanupTask : ICleanupTask
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IOptions<CoreOptions> _coreOptions;
    private readonly IOptions<TaskOptions> _taskOptions;
    private readonly IOptions<DatabaseOptions> _databaseOptions;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<CleanupTask> _logger;

    public CleanupTask(
        IServiceScopeFactory scopeFactory,
        IOptions<CoreOptions> coreOptions,
        IOptions<TaskOptions> taskOptions,
        IOptions<DatabaseOptions> databaseOptions,
        TimeProvider timeProvider,
        ILogger<CleanupTask> logger)
    {
        _scopeFactory = scopeFactory;
        _coreOptions = coreOptions;
        _taskOptions = taskOptions;
        _databaseOptions = databaseOptions;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public async Task RunOnceAsync(CancellationToken cancellationToken)
    {
        var batchSize = Math.Max(1, _taskOptions.Value.Cleanup.BatchSize);
        var retentionDays = Math.Max(0, _coreOptions.Value.CleanupRetentionDays);
        var lastId = 0;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var utcNow = _timeProvider.GetUtcNow().UtcDateTime;
            var cutoffDate = retentionDays > 0 ? utcNow.AddDays(-retentionDays) : (DateTime?)null;

            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

            var query = db.SoaHeaders
                .Where(x => x.Status == SoaStatus.Sent && x.Id > lastId);

            if (cutoffDate.HasValue)
            {
                query = query.Where(x => x.SentDate != null && x.SentDate <= cutoffDate.Value);
            }

            var batch = await query
                .OrderBy(x => x.Id)
                .Take(batchSize)
                .ToListAsync(cancellationToken);

            if (batch.Count == 0)
            {
                break;
            }

            foreach (var header in batch)
            {
                cancellationToken.ThrowIfCancellationRequested();
                lastId = header.Id;

                if (!_databaseOptions.Value.TryGetValue(header.DatabaseName, out var dbConfig) ||
                    string.IsNullOrWhiteSpace(dbConfig.Directory))
                {
                    _logger.LogWarning(
                        "Skipping cleanup for SOAHeader {SoaId}: no Directory configured for '{DatabaseName}'.",
                        header.Id,
                        header.DatabaseName);
                    continue;
                }

                var pdfPath = Path.Combine(dbConfig.Directory, $"{header.Id}.pdf");

                try
                {
                    if (File.Exists(pdfPath))
                    {
                        File.Delete(pdfPath);
                    }
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    // File already absent on disk; safe to mark CleanedUp.
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(
                        ex,
                        "Could not delete file '{PdfPath}' for SOAHeader {SoaId}; will retry next cleanup cycle.",
                        pdfPath,
                        header.Id);
                    continue;
                }

                header.Status = SoaStatus.CleanedUp;
                header.DeletedDate = utcNow;
            }

            await db.SaveChangesAsync(cancellationToken);
        }
    }
}
