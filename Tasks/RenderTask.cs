using BalanceEmailer.Data;
using BalanceEmailer.Data.Entities;
using BalanceEmailer.Options;
using BalanceEmailer.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BalanceEmailer.Tasks;

/// <summary>
/// Polls PostgreSQL for <see cref="SoaStatus.Compiled"/> records and writes PDFs atomically to disk.
/// </summary>
public sealed class RenderTask : IRenderTask
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ISoaPdfRenderer _pdfRenderer;
    private readonly IOptions<CoreOptions> _coreOptions;
    private readonly IOptions<TaskOptions> _taskOptions;
    private readonly IOptions<DatabaseOptions> _databaseOptions;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<RenderTask> _logger;

    public RenderTask(
        IServiceScopeFactory scopeFactory,
        ISoaPdfRenderer pdfRenderer,
        IOptions<CoreOptions> coreOptions,
        IOptions<TaskOptions> taskOptions,
        IOptions<DatabaseOptions> databaseOptions,
        TimeProvider timeProvider,
        ILogger<RenderTask> logger)
    {
        _scopeFactory = scopeFactory;
        _pdfRenderer = pdfRenderer;
        _coreOptions = coreOptions;
        _taskOptions = taskOptions;
        _databaseOptions = databaseOptions;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public async Task RunOnceAsync(CancellationToken cancellationToken)
    {
        var batchSize = Math.Max(1, _taskOptions.Value.Render.BatchSize);
        var maxRetries = Math.Max(1, _coreOptions.Value.MaxRetryCount);
        var lastId = 0;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

            var batch = await db.SoaHeaders
                .Include(x => x.Items)
                .Where(x => x.Status == SoaStatus.Compiled && x.Id > lastId)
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
                var utcNow = _timeProvider.GetUtcNow().UtcDateTime;
                string? tmpPath = null;

                try
                {
                    if (!_databaseOptions.Value.TryGetValue(header.DatabaseName, out var dbConfig) ||
                        string.IsNullOrWhiteSpace(dbConfig.Directory))
                    {
                        throw new InvalidOperationException(
                            $"No Directory configured in DatabaseOptions for database '{header.DatabaseName}'.");
                    }

                    if(Directory.Exists(dbConfig.Directory))
                    {
                        _logger.LogInformation($"Directory: {dbConfig.Directory} is existing");
                    }
                    else
                    {
                        _logger.LogInformation($"Directory: {dbConfig.Directory} does not exist.");
                    }

                    var newDirectory = Path.Combine(dbConfig.Directory, header.DatabaseName);
                    Directory.CreateDirectory(newDirectory);
                    var finalPath = Path.Combine(dbConfig.Directory, $"{header.Id}.pdf");
                    tmpPath = $"{finalPath}.tmp";

                    var pdfBytes = _pdfRenderer.RenderPdf(header);
                    await File.WriteAllBytesAsync(tmpPath, pdfBytes, cancellationToken);
                    File.Move(tmpPath, finalPath, overwrite: true);
                    tmpPath = null;

                    header.Status = SoaStatus.Rendered;
                    header.RenderDate = utcNow;
                    header.LastError = null;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    TryDeleteTempFile(tmpPath);

                    header.RetryCount++;
                    header.LastError = TruncateError(ex.Message);
                    if (header.RetryCount >= maxRetries)
                    {
                        header.Status = SoaStatus.Failed;
                        header.FailedDate = utcNow;
                    }

                    _logger.LogError(
                        ex,
                        "Failed to render SOAHeader {SoaId} (attempt {RetryCount}/{MaxRetryCount}).",
                        header.Id,
                        header.RetryCount,
                        maxRetries);
                }
            }

            await db.SaveChangesAsync(cancellationToken);
        }
    }

    private static void TryDeleteTempFile(string? tmpPath)
    {
        if (string.IsNullOrWhiteSpace(tmpPath))
        {
            return;
        }

        try
        {
            if (File.Exists(tmpPath))
            {
                File.Delete(tmpPath);
            }
        }
        catch
        {
            // Best-effort cleanup of temp render output
        }
    }

    private static string TruncateError(string message) =>
        message.Length <= 2000 ? message : message[..2000];
}
