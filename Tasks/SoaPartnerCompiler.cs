using System.Globalization;
using System.Net.Mail;
using BalanceEmailer.Data;
using BalanceEmailer.Data.Entities;
using BalanceEmailer.Options;
using BalanceEmailer.Services;
using BalanceEmailer.Triggers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BalanceEmailer.Tasks;

/// <summary>
/// Shared company and bank header fields resolved once per database (and cached for on-demand requests).
/// </summary>
public sealed record SoaCompanyBankHeader(
    string CompanyName,
    string CompanyAddress,
    string BankAccountName,
    string BankAccountNumber,
    string BankAddress,
    string BankName);

public enum SinglePartnerCompileOutcome
{
    Compiled,
    DatabaseNotFound,
    PartnerNotFound,
    AlreadyInFlight,
    CooldownActive,
    NotEligible
}

public sealed record SinglePartnerCompileResult(
    SinglePartnerCompileOutcome Outcome,
    int? SoaHeaderId,
    string DatabaseName,
    string CardCode,
    string? SoaType,
    string? Status,
    string Message,
    DateTime? LastActivityDate = null);

/// <summary>
/// Reusable per-Business-Partner SOA compiler shared by both batch <see cref="CompileTask"/>
/// and the on-demand <c>POST /api/soa/compile</c> endpoint.
/// </summary>
public interface ISoaPartnerCompiler
{
    Task<SoaCompanyBankHeader> GetOrFetchCompanyBankHeaderAsync(
        string dbKey,
        DatabaseConfig dbConfig,
        ISapSession sapSession,
        bool useCache,
        CancellationToken cancellationToken);

    Task<SinglePartnerCompileResult> CompilePartnerAsync(
        string dbKey,
        DatabaseConfig dbConfig,
        SoaCompanyBankHeader sharedHeader,
        SapBusinessPartner bp,
        ISapSession sapSession,
        CompileMode mode,
        CancellationToken cancellationToken);

    Task<SinglePartnerCompileResult> CompileOnDemandAsync(
        string databaseName,
        string cardCode,
        CompileMode mode,
        CancellationToken cancellationToken);
}

public sealed class SoaPartnerCompiler : ISoaPartnerCompiler
{
    private static readonly TimeSpan HeaderCacheTtl = TimeSpan.FromMinutes(15);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ISapServiceLayerClient _sapClient;
    private readonly IMemoryCache _memoryCache;
    private readonly IOptions<CoreOptions> _coreOptions;
    private readonly IOptions<SapOptions> _sapOptions;
    private readonly IOptions<TaskOptions> _taskOptions;
    private readonly IOptions<DatabaseOptions> _databaseOptions;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<SoaPartnerCompiler> _logger;

    public SoaPartnerCompiler(
        IServiceScopeFactory scopeFactory,
        ISapServiceLayerClient sapClient,
        IMemoryCache memoryCache,
        IOptions<CoreOptions> coreOptions,
        IOptions<SapOptions> sapOptions,
        IOptions<TaskOptions> taskOptions,
        IOptions<DatabaseOptions> databaseOptions,
        TimeProvider timeProvider,
        ILogger<SoaPartnerCompiler> logger)
    {
        _scopeFactory = scopeFactory;
        _sapClient = sapClient;
        _memoryCache = memoryCache;
        _coreOptions = coreOptions;
        _sapOptions = sapOptions;
        _taskOptions = taskOptions;
        _databaseOptions = databaseOptions;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public async Task<SoaCompanyBankHeader> GetOrFetchCompanyBankHeaderAsync(
        string dbKey,
        DatabaseConfig dbConfig,
        ISapSession sapSession,
        bool useCache,
        CancellationToken cancellationToken)
    {
        var cacheKey = $"soa:company-bank-header:{dbKey.ToUpperInvariant()}";

        if (useCache && _memoryCache.TryGetValue(cacheKey, out SoaCompanyBankHeader? cached) && cached is not null)
        {
            return cached;
        }

        var companyInfo = await sapSession.GetCompanyAdminInfoAsync(cancellationToken);
        var bankBranch = string.IsNullOrWhiteSpace(dbConfig.BankAccountNo)
            ? null
            : await sapSession.GetHouseBankAccountAsync(dbConfig.BankAccountNo, cancellationToken);

        SapBank? bank = null;
        if (!string.IsNullOrWhiteSpace(bankBranch?.BankCode))
        {
            bank = await sapSession.GetBankAsync(bankBranch.BankCode, cancellationToken);
        }

        var header = new SoaCompanyBankHeader(
            companyInfo.CompanyName,
            companyInfo.Address ?? string.Empty,
            bankBranch?.AccountName ?? string.Empty,
            bankBranch?.AccNo ?? dbConfig.BankAccountNo,
            bankBranch?.Branch ?? string.Empty,
            bank?.BankName ?? bankBranch?.BankCode ?? string.Empty);

        _memoryCache.Set(cacheKey, header, HeaderCacheTtl);
        return header;
    }

    public async Task<SinglePartnerCompileResult> CompileOnDemandAsync(
        string databaseName,
        string cardCode,
        CompileMode mode,
        CancellationToken cancellationToken)
    {
        var matchingEntry = _databaseOptions.Value
            .FirstOrDefault(kvp => string.Equals(kvp.Key, databaseName, StringComparison.OrdinalIgnoreCase));

        if (string.IsNullOrEmpty(matchingEntry.Key))
        {
            return new SinglePartnerCompileResult(
                SinglePartnerCompileOutcome.DatabaseNotFound,
                null,
                databaseName,
                cardCode,
                null,
                null,
                $"Database '{databaseName}' is not configured in DatabaseOptions.");
        }

        var dbKey = matchingEntry.Key;
        var dbConfig = matchingEntry.Value;

        var existingInFlight = await FindInFlightSoaAsync(dbKey, cardCode, cancellationToken);
        if (existingInFlight is not null)
        {
            return BuildInFlightResult(dbKey, cardCode, existingInFlight);
        }

        await using var sapSession = await _sapClient.CreateSessionAsync(dbConfig.Database, cancellationToken);

        var bp = await sapSession.GetBusinessPartnerAsync(cardCode, cancellationToken);
        if (bp is null)
        {
            return new SinglePartnerCompileResult(
                SinglePartnerCompileOutcome.PartnerNotFound,
                null,
                dbKey,
                cardCode,
                null,
                null,
                $"Business Partner '{cardCode}' was not found in SAP database '{dbConfig.Database}'.");
        }

        var sharedHeader = await GetOrFetchCompanyBankHeaderAsync(dbKey, dbConfig, sapSession, useCache: true, cancellationToken);
        return await CompilePartnerAsync(dbKey, dbConfig, sharedHeader, bp, sapSession, mode, cancellationToken);
    }

    public async Task<SinglePartnerCompileResult> CompilePartnerAsync(
        string dbKey,
        DatabaseConfig dbConfig,
        SoaCompanyBankHeader sharedHeader,
        SapBusinessPartner bp,
        ISapSession sapSession,
        CompileMode mode,
        CancellationToken cancellationToken)
    {
        var existingInFlight = await FindInFlightSoaAsync(dbKey, bp.CardCode, cancellationToken);
        if (existingInFlight is not null)
        {
            return BuildInFlightResult(dbKey, bp.CardCode, existingInFlight);
        }

        if (!string.IsNullOrWhiteSpace(bp.CardType) &&
            !string.Equals(bp.CardType, "cCustomer", StringComparison.OrdinalIgnoreCase))
        {
            return new SinglePartnerCompileResult(
                SinglePartnerCompileOutcome.NotEligible,
                null,
                dbKey,
                bp.CardCode,
                null,
                null,
                $"Business Partner '{bp.CardCode}' is not a customer (CardType: {bp.CardType}).");
        }

        if (bp.CurrentAccountBalance <= 0m)
        {
            return new SinglePartnerCompileResult(
                SinglePartnerCompileOutcome.NotEligible,
                null,
                dbKey,
                bp.CardCode,
                null,
                null,
                $"Business Partner '{bp.CardCode}' has no positive account balance.");
        }

        if (bp.PayTermsGrpCode.HasValue &&
            _sapOptions.Value.ExcludedPayTermsGrpCodes.Contains(bp.PayTermsGrpCode.Value))
        {
            return new SinglePartnerCompileResult(
                SinglePartnerCompileOutcome.NotEligible,
                null,
                dbKey,
                bp.CardCode,
                null,
                null,
                $"Business Partner '{bp.CardCode}' is not on termed payment terms (PayTermsGrpCode: {bp.PayTermsGrpCode.Value}).");
        }

        if (!IsValidEmail(bp.EmailAddress))
        {
            _logger.LogWarning(
                "Skipping Business Partner {CardCode} in {DatabaseKey}: missing or invalid email '{Email}'.",
                bp.CardCode,
                dbKey,
                bp.EmailAddress);

            return new SinglePartnerCompileResult(
                SinglePartnerCompileOutcome.NotEligible,
                null,
                dbKey,
                bp.CardCode,
                null,
                null,
                $"Business Partner '{bp.CardCode}' has a missing or invalid EmailAddress.");
        }

        var core = _coreOptions.Value;
        var utcNow = _timeProvider.GetUtcNow().UtcDateTime;
        var today = DateOnly.FromDateTime(utcNow);

        var (canProceed, lastActivityDate) = await CheckCooldownAsync(dbKey, bp.CardCode, utcNow, core.ResendDays, cancellationToken);
        if (!canProceed)
        {
            return new SinglePartnerCompileResult(
                SinglePartnerCompileOutcome.CooldownActive,
                null,
                dbKey,
                bp.CardCode,
                null,
                null,
                $"Business Partner '{bp.CardCode}' is still within the {core.ResendDays}-day resend cooldown (LastSent/LastTracked: {lastActivityDate:yyyy-MM-dd}).",
                lastActivityDate);
        }

        var invoiceBatchSize = Math.Max(1, _taskOptions.Value.Compile.InvoiceBatch);
        var openInvoices = new List<SapInvoice>();
        await foreach (var invoiceBatch in sapSession.GetOpenInvoicesAsync(bp.CardCode, invoiceBatchSize, cancellationToken))
        {
            openInvoices.AddRange(invoiceBatch);
        }

        if (openInvoices.Count == 0)
        {
            return new SinglePartnerCompileResult(
                SinglePartnerCompileOutcome.NotEligible,
                null,
                dbKey,
                bp.CardCode,
                null,
                null,
                $"Business Partner '{bp.CardCode}' has no open invoices.");
        }

        var (eligible, soaType, totalDue, totalBalance, soaItems) = BuildItemsAndEvaluateEligibility(
            openInvoices,
            today,
            core.SendDaysBefore,
            mode);

        if (!eligible || soaItems.Count == 0)
        {
            return new SinglePartnerCompileResult(
                SinglePartnerCompileOutcome.NotEligible,
                null,
                dbKey,
                bp.CardCode,
                null,
                null,
                $"Business Partner '{bp.CardCode}' has no open invoices matching {mode} eligibility (SendDaysBefore: {core.SendDaysBefore}).");
        }

        var header = new SoaHeader
        {
            DatabaseName = dbKey,
            CompanyName = sharedHeader.CompanyName,
            CompanyAddress = sharedHeader.CompanyAddress,
            BankAccountName = sharedHeader.BankAccountName,
            BankAccountNumber = sharedHeader.BankAccountNumber,
            BankAddress = sharedHeader.BankAddress,
            BankName = sharedHeader.BankName,
            DateIssued = utcNow,
            CreatedAt = utcNow,
            SoaType = soaType,
            CardCode = bp.CardCode,
            CustomerName = bp.CardName,
            CustomerAddress = bp.Address ?? string.Empty,
            CustomerContactNo = FirstNonEmpty(bp.Phone1, bp.Cellular),
            CustomerEmail = bp.EmailAddress!.Trim(),
            TotalDue = totalDue,
            TotalBalance = totalBalance,
            Status = SoaStatus.Compiled,
            RetryCount = 0,
            Items = soaItems
        };

        try
        {
            var headerId = await PersistPartnerSoaAsync(dbKey, bp.CardCode, utcNow, header, cancellationToken);
            return new SinglePartnerCompileResult(
                SinglePartnerCompileOutcome.Compiled,
                headerId,
                dbKey,
                bp.CardCode,
                soaType,
                SoaStatus.Compiled,
                "Statement of Account compiled and queued for rendering and delivery.");
        }
        catch (DbUpdateException)
        {
            var raceInFlight = await FindInFlightSoaAsync(dbKey, bp.CardCode, cancellationToken);
            if (raceInFlight is not null)
            {
                return BuildInFlightResult(dbKey, bp.CardCode, raceInFlight);
            }

            throw;
        }
    }

    private async Task<SoaHeader?> FindInFlightSoaAsync(
        string dbKey,
        string cardCode,
        CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        return await db.SoaHeaders
            .AsNoTracking()
            .Where(x => x.DatabaseName == dbKey &&
                        x.CardCode == cardCode &&
                        (x.Status == SoaStatus.Compiled || x.Status == SoaStatus.Rendered))
            .OrderByDescending(x => x.Id)
            .FirstOrDefaultAsync(cancellationToken);
    }

    private static SinglePartnerCompileResult BuildInFlightResult(
        string dbKey,
        string cardCode,
        SoaHeader existing) =>
        new(
            SinglePartnerCompileOutcome.AlreadyInFlight,
            existing.Id,
            dbKey,
            cardCode,
            existing.SoaType,
            existing.Status,
            $"A Statement of Account for Business Partner '{cardCode}' in '{dbKey}' is already queued for delivery (Status: {existing.Status}, Id: {existing.Id}).");

    private async Task<(bool CanProceed, DateTime? LastActivityDate)> CheckCooldownAsync(
        string dbKey,
        string cardCode,
        DateTime utcNow,
        int resendDays,
        CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var index = await db.BusinessPartnerIndices
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.CardCode == cardCode && x.DatabaseName == dbKey, cancellationToken);

        if (index is null)
        {
            return (true, null);
        }

        if (index.LastSent.HasValue)
        {
            return ((utcNow - index.LastSent.Value).Days > resendDays, index.LastSent.Value);
        }

        return ((utcNow - index.LastTracked).Days > resendDays, index.LastTracked);
    }

    private async Task<int> PersistPartnerSoaAsync(
        string dbKey,
        string cardCode,
        DateTime utcNow,
        SoaHeader header,
        CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        db.SoaHeaders.Add(header);

        var existingIndex = await db.BusinessPartnerIndices
            .FirstOrDefaultAsync(x => x.CardCode == cardCode && x.DatabaseName == dbKey, cancellationToken);

        if (existingIndex is null)
        {
            db.BusinessPartnerIndices.Add(new BusinessPartnerIndex
            {
                CardCode = cardCode,
                DatabaseName = dbKey,
                LastTracked = utcNow,
                LastSent = null
            });
        }
        else
        {
            existingIndex.LastTracked = utcNow;
            existingIndex.LastSent = null;
        }

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return header.Id;
    }

    private static (bool Eligible, string SoaType, decimal TotalDue, decimal TotalBalance, List<SoaItem> Items)
        BuildItemsAndEvaluateEligibility(
            List<SapInvoice> invoices,
            DateOnly today,
            int sendDaysBefore,
            CompileMode mode)
    {
        var items = new List<SoaItem>(invoices.Count);
        decimal totalDue = 0m;
        decimal totalBalance = 0m;
        bool hasOverdue = false;
        bool hasNearingDue = false;
        var nearingCutoff = today.AddDays(sendDaysBefore);

        foreach (var inv in invoices)
        {
            var balance = inv.DocTotal - inv.PaidToDate;
            if (balance <= 0m)
            {
                continue;
            }

            var deliveryDate = ParseSapDate(inv.DocDate, today);
            var dueDate = ParseSapDate(inv.DocDueDate, today);

            if (dueDate <= today)
            {
                hasOverdue = true;
                totalDue += balance;
            }
            else if (dueDate <= nearingCutoff)
            {
                hasNearingDue = true;
            }

            totalBalance += balance;

            items.Add(new SoaItem
            {
                OrderNo = inv.DocNum.ToString(CultureInfo.InvariantCulture),
                DeliveryDate = deliveryDate,
                DueDate = dueDate,
                Status = dueDate <= today ? "Overdue" : "Open",
                TotalAmount = inv.DocTotal,
                Balance = balance
            });
        }

        var eligible = mode switch
        {
            CompileMode.Overdue => hasOverdue,
            CompileMode.NearingDue => hasNearingDue,
            CompileMode.Both => hasOverdue || hasNearingDue,
            _ => false
        };

        var resolvedType = mode switch
        {
            CompileMode.Overdue => SoaType.Overdue,
            CompileMode.NearingDue => SoaType.NearingDue,
            _ => hasOverdue ? SoaType.Overdue : SoaType.NearingDue
        };

        return (eligible, resolvedType, totalDue, totalBalance, items);
    }

    private static DateOnly ParseSapDate(string? rawDate, DateOnly fallback)
    {
        if (string.IsNullOrWhiteSpace(rawDate))
        {
            return fallback;
        }

        if (DateOnly.TryParse(rawDate, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dateOnly))
        {
            return dateOnly;
        }

        if (DateTime.TryParse(rawDate, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dateTime))
        {
            return DateOnly.FromDateTime(dateTime);
        }

        return fallback;
    }

    private static bool IsValidEmail(string? email)
    {
        if (string.IsNullOrWhiteSpace(email))
        {
            return false;
        }

        return MailAddress.TryCreate(email.Trim(), out _);
    }

    private static string FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim() ?? string.Empty;
}
