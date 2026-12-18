using BalanceEmailer.Options;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BalanceEmailer.Tasks.Workers;

/// <summary>
/// Periodically triggers <see cref="IRenderTask"/> on a <see cref="PeriodicTimer"/>.
/// </summary>
public sealed class RenderWorker : BackgroundService
{
    private readonly IRenderTask _renderTask;
    private readonly IOptions<TaskOptions> _taskOptions;
    private readonly ILogger<RenderWorker> _logger;

    public RenderWorker(
        IRenderTask renderTask,
        IOptions<TaskOptions> taskOptions,
        ILogger<RenderWorker> logger)
    {
        _renderTask = renderTask;
        _taskOptions = taskOptions;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var periodMinutes = Math.Max(1, _taskOptions.Value.Render.PollingPeriodMin);
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(periodMinutes));

        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await _renderTask.RunOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unhandled error in RenderWorker.");
            }
        }
    }
}
