using BalanceEmailer.Options;
using BalanceEmailer.Services;
using BalanceEmailer.Triggers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BalanceEmailer.Tasks;

/// <summary>
/// Batch-compiles eligible termed Business Partners and open invoices from SAP Service Layer
/// into PostgreSQL by delegating per-partner rules to <see cref="ISoaPartnerCompiler"/>.
/// </summary>
public sealed class CompileTask : ICompileTask
{
    private readonly ISapServiceLayerClient _sapClient;
    private readonly ISoaPartnerCompiler _partnerCompiler;
    private readonly IOptions<SapOptions> _sapOptions;
    private readonly IOptions<TaskOptions> _taskOptions;
    private readonly IOptions<DatabaseOptions> _databaseOptions;
    private readonly ILogger<CompileTask> _logger;

    public CompileTask(
        ISapServiceLayerClient sapClient,
        ISoaPartnerCompiler partnerCompiler,
        IOptions<SapOptions> sapOptions,
        IOptions<TaskOptions> taskOptions,
        IOptions<DatabaseOptions> databaseOptions,
        ILogger<CompileTask> logger)
    {
        _sapClient = sapClient;
        _partnerCompiler = partnerCompiler;
        _sapOptions = sapOptions;
        _taskOptions = taskOptions;
        _databaseOptions = databaseOptions;
        _logger = logger;
    }

    public async Task RunAsync(CompileTrigger trigger, CancellationToken cancellationToken)
    {
        var databases = _databaseOptions.Value;
        if (databases.Count == 0)
        {
            _logger.LogWarning("CompileTask skipped: no databases configured under DatabaseOptions.");
            return;
        }

        foreach (var (dbKey, dbConfig) in databases)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                await CompileDatabaseAsync(dbKey, dbConfig, trigger.Mode, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "CompileTask failed for database {DatabaseKey} ({CompanyDb}).", dbKey, dbConfig.Database);
            }
        }
    }

    private async Task CompileDatabaseAsync(
        string dbKey,
        DatabaseConfig dbConfig,
        CompileMode mode,
        CancellationToken cancellationToken)
    {
        _logger.LogInformation("Starting CompileTask for {DatabaseKey} ({CompanyDb}), mode={Mode}.", dbKey, dbConfig.Database, mode);

        await using var sapSession = await _sapClient.CreateSessionAsync(dbConfig.Database, cancellationToken);

        var sharedHeader = await _partnerCompiler.GetOrFetchCompanyBankHeaderAsync(
            dbKey,
            dbConfig,
            sapSession,
            useCache: false,
            cancellationToken);

        var batchSize = Math.Max(1, _taskOptions.Value.Compile.BatchSize);
        var compiledCount = 0;

        await foreach (var bpBatch in sapSession.GetBusinessPartnersAsync(
            batchSize,
            _sapOptions.Value.ExcludedPayTermsGrpCodes,
            cancellationToken))
        {
            foreach (var bp in bpBatch)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var result = await _partnerCompiler.CompilePartnerAsync(
                    dbKey,
                    dbConfig,
                    sharedHeader,
                    bp,
                    sapSession,
                    mode,
                    cancellationToken);

                if (result.Outcome == SinglePartnerCompileOutcome.Compiled)
                {
                    compiledCount++;
                }
            }
        }

        _logger.LogInformation("Finished CompileTask for {DatabaseKey}: compiled {Count} SOA headers.", dbKey, compiledCount);
    }
}
