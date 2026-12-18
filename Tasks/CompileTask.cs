using System.Globalization;
using System.Net.Mail;
using BalanceEmailer.Data;
using BalanceEmailer.Data.Entities;
using BalanceEmailer.Options;
using BalanceEmailer.Services;
using BalanceEmailer.Triggers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BalanceEmailer.Tasks;

/// <summary>
/// Fetches eligible termed Business Partners and open invoices from SAP Service Layer
/// and stores compiled SOA statements in PostgreSQL.
/// </summary>
public sealed class CompileTask : ICompileTask
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ISapServiceLayerClient _sapClient;
    private readonly IOptions<CoreOptions> _coreOptions;
    private readonly IOptions<SapOptions> _sapOptions;
    private readonly IOptions<TaskOptions> _taskOptions;
    private readonly IOptions<DatabaseOptions> _databaseOptions;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<CompileTask> _logger;

    public CompileTask(
        IServiceScopeFactory scopeFactory,
        ISapServiceLayerClient sapClient,
        IOptions<CoreOptions> coreOptions,
        IOptions<SapOptions> sapOptions,
        IOptions<TaskOptions> taskOptions,
        IOptions<DatabaseOptions> databaseOptions,
        TimeProvider timeProvider,
        ILogger<CompileTask> logger)
    {
        _scopeFactory = scopeFactory;
        _sapClient = sapClient;
        _coreOptions = coreOptions;
        _sapOptions = sapOptions;
        _taskOptions = taskOptions;
        _databaseOptions = databaseOptions;
        _timeProvider = timeProvider;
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

        var companyInfo = await sapSession.GetCompanyAdminInfoAsync(cancellationToken);
        var bankBranch = string.IsNullOrWhiteSpace(dbConfig.BankAccountNo)
            ? null
            : await sapSession.GetHouseBankAccountAsync(dbConfig.BankAccountNo, cancellationToken);

        SapBank? bank = null;
        if (!string.IsNullOrWhiteSpace(bankBranch?.BankCode))
        {
            bank = await sapSession.GetBankAsync(bankBranch.BankCode, cancellationToken);
        }

        var compileOptions = _taskOptions.Value.Compile;
        var core = _coreOptions.Value;
        var compiledCount = 0;

        await foreach (var bpBatch in sapSession.GetBusinessPartnersAsync(
            compileOptions.BatchSize,
            _sapOptions.Value.ExcludedPayTermsGrpCodes,
            cancellationToken))
        {
            foreach (var bp in bpBatch)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (!IsValidEmail(bp.EmailAddress))
                {
                    _logger.LogWarning(
                        "Skipping Business Partner {CardCode} in {DatabaseKey}: missing or invalid email '{Email}'.",
                        bp.CardCode,
                        dbKey,
                        bp.EmailAddress);
                    continue;
                }

                var utcNow = _timeProvider.GetUtcNow().UtcDateTime;
                var today = DateOnly.FromDateTime(utcNow);

                if (!await ShouldCompilePartnerAsync(dbKey, bp.CardCode, utcNow, core.ResendDays, cancellationToken))
                {
                    continue;
                }

                var openInvoices = new List<SapInvoice>();
                await foreach (var invoiceBatch in sapSession.GetOpenInvoicesAsync(bp.CardCode, compileOptions.InvoiceBatch, cancellationToken))
                {
                    openInvoices.AddRange(invoiceBatch);
                }

                if (openInvoices.Count == 0)
                {
                    continue;
                }

                var (eligible, soaType, totalDue, totalBalance, soaItems) = BuildItemsAndEvaluateEligibility(
                    openInvoices,
                    today,
                    core.SendDaysBefore,
                    mode);

                if (!eligible || soaItems.Count == 0)
                {
                    continue;
                }

                var header = new SoaHeader
                {
                    DatabaseName = dbKey,
                    CompanyName = companyInfo.CompanyName,
                    CompanyAddress = companyInfo.Address ?? string.Empty,
                    BankAccountName = bankBranch?.AccountName ?? string.Empty,
                    BankAccountNumber = bankBranch?.AccNo ?? dbConfig.BankAccountNo,
                    BankAddress = bankBranch?.Branch ?? string.Empty,
                    BankName = bank?.BankName ?? bankBranch?.BankCode ?? string.Empty,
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

                await PersistPartnerSoaAsync(dbKey, bp.CardCode, utcNow, header, cancellationToken);
                compiledCount++;
            }
        }

        _logger.LogInformation("Finished CompileTask for {DatabaseKey}: compiled {Count} SOA headers.", dbKey, compiledCount);
    }

    private async Task<bool> ShouldCompilePartnerAsync(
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
            return true;
        }

        if (index.LastSent.HasValue)
        {
            return (utcNow - index.LastSent.Value).Days > resendDays;
        }

        return (utcNow - index.LastTracked).Days > resendDays;
    }

    private async Task PersistPartnerSoaAsync(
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
