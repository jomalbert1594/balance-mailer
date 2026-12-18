using BalanceEmailer.Triggers;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BalanceEmailer.Tasks.Workers;

/// <summary>
/// Awaits compile triggers from <see cref="ICompileTriggerChannel"/> and runs <see cref="ICompileTask"/>.
/// </summary>
public sealed class CompileWorker : BackgroundService
{
    private readonly ICompileTriggerChannel _channel;
    private readonly ICompileTask _compileTask;
    private readonly ILogger<CompileWorker> _logger;

    public CompileWorker(
        ICompileTriggerChannel channel,
        ICompileTask compileTask,
        ILogger<CompileWorker> logger)
    {
        _channel = channel;
        _compileTask = compileTask;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var trigger in _channel.ReadAllAsync(stoppingToken))
        {
            try
            {
                await _compileTask.RunAsync(trigger, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unhandled error in CompileWorker for trigger {Mode}.", trigger.Mode);
            }
        }
    }
}
