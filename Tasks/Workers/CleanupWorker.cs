using BalanceEmailer.Options;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BalanceEmailer.Tasks.Workers;

/// <summary>
/// Periodically triggers <see cref="ICleanupTask"/> on a <see cref="PeriodicTimer"/>.
/// </summary>
public sealed class CleanupWorker : BackgroundService
{
    private readonly ICleanupTask _cleanupTask;
    private readonly IOptions<TaskOptions> _taskOptions;
    private readonly ILogger<CleanupWorker> _logger;

    public CleanupWorker(
        ICleanupTask cleanupTask,
        IOptions<TaskOptions> taskOptions,
        ILogger<CleanupWorker> logger)
    {
        _cleanupTask = cleanupTask;
        _taskOptions = taskOptions;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var periodMinutes = Math.Max(1, _taskOptions.Value.Cleanup.PollingPeriodMin);
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(periodMinutes));

        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await _cleanupTask.RunOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unhandled error in CleanupWorker.");
            }
        }
    }
}
