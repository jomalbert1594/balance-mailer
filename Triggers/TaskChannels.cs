using System.Threading.Channels;

namespace BalanceEmailer.Triggers;

public interface ICompileTriggerChannel
{
    bool TryTrigger(CompileTrigger trigger);
    IAsyncEnumerable<CompileTrigger> ReadAllAsync(CancellationToken cancellationToken);
}

public interface ISendTriggerChannel
{
    bool TryTrigger(SendTrigger trigger);
    IAsyncEnumerable<SendTrigger> ReadAllAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Bounded single-item trigger channel that deduplicates overlapping CRON compile triggers.
/// </summary>
public sealed class CompileTriggerChannel : ICompileTriggerChannel
{
    private readonly Channel<CompileTrigger> _channel = Channel.CreateBounded<CompileTrigger>(
        new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false
        });

    public bool TryTrigger(CompileTrigger trigger) => _channel.Writer.TryWrite(trigger);

    public IAsyncEnumerable<CompileTrigger> ReadAllAsync(CancellationToken cancellationToken) =>
        _channel.Reader.ReadAllAsync(cancellationToken);
}

/// <summary>
/// Bounded single-item trigger channel that deduplicates overlapping CRON send triggers.
/// </summary>
public sealed class SendTriggerChannel : ISendTriggerChannel
{
    private readonly Channel<SendTrigger> _channel = Channel.CreateBounded<SendTrigger>(
        new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false
        });

    public bool TryTrigger(SendTrigger trigger) => _channel.Writer.TryWrite(trigger);

    public IAsyncEnumerable<SendTrigger> ReadAllAsync(CancellationToken cancellationToken) =>
        _channel.Reader.ReadAllAsync(cancellationToken);
}
