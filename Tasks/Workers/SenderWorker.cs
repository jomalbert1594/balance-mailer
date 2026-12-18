using BalanceEmailer.Triggers;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BalanceEmailer.Tasks.Workers;

/// <summary>
/// Awaits send triggers from <see cref="ISendTriggerChannel"/> and runs <see cref="ISenderTask"/>.
/// </summary>
public sealed class SenderWorker : BackgroundService
{
    private readonly ISendTriggerChannel _channel;
    private readonly ISenderTask _senderTask;
    private readonly ILogger<SenderWorker> _logger;

    public SenderWorker(
        ISendTriggerChannel channel,
        ISenderTask senderTask,
        ILogger<SenderWorker> logger)
    {
        _channel = channel;
        _senderTask = senderTask;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var trigger in _channel.ReadAllAsync(stoppingToken))
        {
            try
            {
                await _senderTask.RunAsync(trigger, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unhandled error in SenderWorker.");
            }
        }
    }
}
