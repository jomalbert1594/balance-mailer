using BalanceEmailer.Triggers;

namespace BalanceEmailer.Tasks;

/// <summary>
/// Compiles Statement of Account headers and line items from SAP Business One into PostgreSQL.
/// </summary>
public interface ICompileTask
{
    Task RunAsync(CompileTrigger trigger, CancellationToken cancellationToken);
}

/// <summary>
/// Renders compiled SOA records into PDF files on disk.
/// </summary>
public interface IRenderTask
{
    Task RunOnceAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Sends rendered SOA PDFs via SMTP and updates resend tracking.
/// </summary>
public interface ISenderTask
{
    Task RunAsync(SendTrigger trigger, CancellationToken cancellationToken);
}

/// <summary>
/// Deletes sent PDF attachments from disk and marks headers as cleaned up.
/// </summary>
public interface ICleanupTask
{
    Task RunOnceAsync(CancellationToken cancellationToken);
}
