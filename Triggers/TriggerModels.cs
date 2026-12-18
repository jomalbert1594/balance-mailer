namespace BalanceEmailer.Triggers;

/// <summary>
/// Compilation mode requested via the CRON trigger API.
/// </summary>
public enum CompileMode
{
    NearingDue,
    Overdue,
    Both
}

/// <summary>
/// Token placed onto <see cref="ICompileTriggerChannel"/> to start a compile pass.
/// </summary>
public sealed record CompileTrigger(CompileMode Mode, DateTime RequestedAtUtc);

/// <summary>
/// Token placed onto <see cref="ISendTriggerChannel"/> to start a sender pass.
/// </summary>
public sealed record SendTrigger(DateTime RequestedAtUtc);
