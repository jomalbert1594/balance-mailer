using BalanceEmailer.Data;
using BalanceEmailer.Data.Entities;
using BalanceEmailer.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BalanceEmailer.Tasks;

public enum RetryStage
{
    All,
    Render,
    Send
}

public enum SingleRetryOutcome
{
    Requeued,
    NotFound,
    NotFailed,
    ConflictInFlight
}

public sealed record SingleRetryResult(
    SingleRetryOutcome Outcome,
    int SoaHeaderId,
    string? DatabaseName,
    string? CardCode,
    string? Status,
    int? ConflictingSoaHeaderId,
    string Message);

public sealed record BulkRetryResult(
    int RequeuedCount,
    int SkippedCount,
    List<int> RequeuedIds,
    string Message);

/// <summary>
/// Re-queues <see cref="SoaStatus.Failed"/> statements back into the render or send stage
/// without requiring SAP recompilation.
/// </summary>
public interface ISoaRetryService
{
    Task<SingleRetryResult> RetryByIdAsync(int id, CancellationToken cancellationToken);
    Task<BulkRetryResult> RetryFailedAsync(string? databaseName, RetryStage stage, CancellationToken cancellationToken);
}

public sealed class SoaRetryService : ISoaRetryService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IOptions<DatabaseOptions> _databaseOptions;
    private readonly ILogger<SoaRetryService> _logger;

    public SoaRetryService(
        IServiceScopeFactory scopeFactory,
        IOptions<DatabaseOptions> databaseOptions,
        ILogger<SoaRetryService> logger)
    {
        _scopeFactory = scopeFactory;
        _databaseOptions = databaseOptions;
        _logger = logger;
    }

    public async Task<SingleRetryResult> RetryByIdAsync(int id, CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var header = await db.SoaHeaders.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (header is null)
        {
            return new SingleRetryResult(
                SingleRetryOutcome.NotFound,
                id,
                null,
                null,
                null,
                null,
                $"SOAHeader {id} was not found.");
        }

        if (!string.Equals(header.Status, SoaStatus.Failed, StringComparison.Ordinal))
        {
            return new SingleRetryResult(
                SingleRetryOutcome.NotFailed,
                header.Id,
                header.DatabaseName,
                header.CardCode,
                header.Status,
                null,
                $"SOAHeader {header.Id} is in status '{header.Status}', not '{SoaStatus.Failed}'.");
        }

        var existingInFlight = await db.SoaHeaders
            .AsNoTracking()
            .Where(x => x.Id != header.Id &&
                        x.DatabaseName == header.DatabaseName &&
                        x.CardCode == header.CardCode &&
                        (x.Status == SoaStatus.Compiled || x.Status == SoaStatus.Rendered))
            .OrderByDescending(x => x.Id)
            .FirstOrDefaultAsync(cancellationToken);

        if (existingInFlight is not null)
        {
            return new SingleRetryResult(
                SingleRetryOutcome.ConflictInFlight,
                header.Id,
                header.DatabaseName,
                header.CardCode,
                existingInFlight.Status,
                existingInFlight.Id,
                $"Business Partner '{header.CardCode}' in '{header.DatabaseName}' already has an in-flight SOAHeader (Id: {existingInFlight.Id}, Status: {existingInFlight.Status}).");
        }

        ResetHeaderForRetry(header);

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            var raceInFlight = await db.SoaHeaders
                .AsNoTracking()
                .Where(x => x.Id != header.Id &&
                            x.DatabaseName == header.DatabaseName &&
                            x.CardCode == header.CardCode &&
                            (x.Status == SoaStatus.Compiled || x.Status == SoaStatus.Rendered))
                .OrderByDescending(x => x.Id)
                .FirstOrDefaultAsync(cancellationToken);

            if (raceInFlight is not null)
            {
                return new SingleRetryResult(
                    SingleRetryOutcome.ConflictInFlight,
                    header.Id,
                    header.DatabaseName,
                    header.CardCode,
                    raceInFlight.Status,
                    raceInFlight.Id,
                    $"Business Partner '{header.CardCode}' in '{header.DatabaseName}' already has an in-flight SOAHeader (Id: {raceInFlight.Id}, Status: {raceInFlight.Status}).");
            }

            throw;
        }

        _logger.LogInformation(
            "Re-queued SOAHeader {SoaId} ({DatabaseName}/{CardCode}) to Status '{Status}'.",
            header.Id,
            header.DatabaseName,
            header.CardCode,
            header.Status);

        return new SingleRetryResult(
            SingleRetryOutcome.Requeued,
            header.Id,
            header.DatabaseName,
            header.CardCode,
            header.Status,
            null,
            $"SOAHeader {header.Id} re-queued with status '{header.Status}'.");
    }

    public async Task<BulkRetryResult> RetryFailedAsync(
        string? databaseName,
        RetryStage stage,
        CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        string? canonicalDbKey = null;
        if (!string.IsNullOrWhiteSpace(databaseName))
        {
            var match = _databaseOptions.Value
                .FirstOrDefault(kvp => string.Equals(kvp.Key, databaseName.Trim(), StringComparison.OrdinalIgnoreCase));
            canonicalDbKey = string.IsNullOrEmpty(match.Key) ? databaseName.Trim() : match.Key;
        }

        var query = db.SoaHeaders
            .Where(x => x.Status == SoaStatus.Failed);

        if (!string.IsNullOrEmpty(canonicalDbKey))
        {
            query = query.Where(x => x.DatabaseName == canonicalDbKey);
        }

        query = stage switch
        {
            RetryStage.Render => query.Where(x => x.RenderDate == null),
            RetryStage.Send => query.Where(x => x.RenderDate != null),
            _ => query
        };

        var failedHeaders = await query
            .OrderByDescending(x => x.Id)
            .ToListAsync(cancellationToken);

        if (failedHeaders.Count == 0)
        {
            return new BulkRetryResult(0, 0, [], "No failed SOA records matched the retry criteria.");
        }

        var inFlightQuery = db.SoaHeaders
            .AsNoTracking()
            .Where(x => x.Status == SoaStatus.Compiled || x.Status == SoaStatus.Rendered);

        if (!string.IsNullOrEmpty(canonicalDbKey))
        {
            inFlightQuery = inFlightQuery.Where(x => x.DatabaseName == canonicalDbKey);
        }

        var activePartners = await inFlightQuery
            .Select(x => new { x.DatabaseName, x.CardCode })
            .ToListAsync(cancellationToken);

        var inFlightSet = new HashSet<(string DatabaseName, string CardCode)>(PartnerKeyComparer.Instance);
        foreach (var active in activePartners)
        {
            inFlightSet.Add((active.DatabaseName, active.CardCode));
        }

        var requeuedIds = new List<int>();
        var skippedCount = 0;

        foreach (var header in failedHeaders)
        {
            var key = (header.DatabaseName, header.CardCode);
            if (!inFlightSet.Add(key))
            {
                skippedCount++;
                continue;
            }

            ResetHeaderForRetry(header);
            requeuedIds.Add(header.Id);
        }

        if (requeuedIds.Count > 0)
        {
            await db.SaveChangesAsync(cancellationToken);
        }

        _logger.LogInformation(
            "Bulk retry completed (Database={Database}, Stage={Stage}): Requeued={RequeuedCount}, Skipped={SkippedCount}.",
            canonicalDbKey ?? "ALL",
            stage,
            requeuedIds.Count,
            skippedCount);

        return new BulkRetryResult(
            requeuedIds.Count,
            skippedCount,
            requeuedIds,
            $"Re-queued {requeuedIds.Count} failed SOA record(s); skipped {skippedCount}.");
    }

    private void ResetHeaderForRetry(SoaHeader header)
    {
        var targetStatus = ResolveTargetStatus(header);
        if (targetStatus == SoaStatus.Compiled)
        {
            header.RenderDate = null;
        }

        header.Status = targetStatus;
        header.RetryCount = 0;
        header.FailedDate = null;
        header.LastError = null;
    }

    private string ResolveTargetStatus(SoaHeader header)
    {
        if (header.RenderDate is null)
        {
            return SoaStatus.Compiled;
        }

        if (_databaseOptions.Value.TryGetValue(header.DatabaseName, out var dbConfig) &&
            !string.IsNullOrWhiteSpace(dbConfig.Directory))
        {
            var pdfPath = Path.Combine(dbConfig.Directory, $"{header.Id}.pdf");
            if (File.Exists(pdfPath))
            {
                return SoaStatus.Rendered;
            }
        }

        return SoaStatus.Compiled;
    }

    private sealed class PartnerKeyComparer : IEqualityComparer<(string DatabaseName, string CardCode)>
    {
        public static readonly PartnerKeyComparer Instance = new();

        public bool Equals((string DatabaseName, string CardCode) x, (string DatabaseName, string CardCode) y) =>
            string.Equals(x.DatabaseName, y.DatabaseName, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(x.CardCode, y.CardCode, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string DatabaseName, string CardCode) obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.DatabaseName),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.CardCode));
    }
}
