using System.Runtime.CompilerServices;
using BalanceEmailer.Data;
using BalanceEmailer.Data.Entities;
using BalanceEmailer.Options;
using BalanceEmailer.Services;
using BalanceEmailer.Tasks;
using BalanceEmailer.Triggers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MsOptions = Microsoft.Extensions.Options.Options;

namespace BalanceEmailer.Tests;

public sealed class CompileTaskTests
{
    [Fact]
    public async Task RunAsync_CompilesEligiblePartners_RespectsCooldown_SkipsInvalidEmail_AndLogsOut()
    {
        using var testDb = new SqliteTestDb();
        var now = new DateTime(2026, 12, 18, 8, 0, 0, DateTimeKind.Utc);
        var timeProvider = new FakeTimeProvider(now);

        using (var seedScope = testDb.ScopeFactory.CreateScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.BusinessPartnerIndices.AddRange(
                new BusinessPartnerIndex
                {
                    CardCode = "C_SENT_RECENT",
                    DatabaseName = "DB1",
                    LastTracked = now.AddDays(-10),
                    LastSent = now.AddDays(-3) // <= ResendDays (7), should skip
                },
                new BusinessPartnerIndex
                {
                    CardCode = "C_TRACKED_OLD",
                    DatabaseName = "DB1",
                    LastTracked = now.AddDays(-10), // > ResendDays (7), LastSent null -> should compile
                    LastSent = null
                });
            await db.SaveChangesAsync();
        }

        var fakeSession = new FakeSapSession
        {
            CompanyInfo = new SapCompanyAdminInfo { CompanyName = "Acme Corp", Address = "123 Main St" },
            BankAccount = new SapHouseBankAccount { AccNo = "ACC-1", Branch = "Makati Branch", AccountName = "Acme Main", BankCode = "BDO" },
            Bank = new SapBank { BankCode = "BDO", BankName = "BDO Unibank" },
            Partners =
            [
                new SapBusinessPartner { CardCode = "C_INVALID", CardName = "No Email", EmailAddress = "not-an-email", CurrentAccountBalance = 100 },
                new SapBusinessPartner { CardCode = "C_SENT_RECENT", CardName = "Recent Sent", EmailAddress = "recent@example.com", CurrentAccountBalance = 100 },
                new SapBusinessPartner { CardCode = "C_NOT_DUE", CardName = "Future Due", EmailAddress = "future@example.com", CurrentAccountBalance = 100 },
                new SapBusinessPartner { CardCode = "C_TRACKED_OLD", CardName = "Eligible Overdue", EmailAddress = "due@example.com", Address = "Cust Addr", Phone1 = "09171234567", CurrentAccountBalance = 350 }
            ],
            InvoicesByPartner = new Dictionary<string, List<SapInvoice>>
            {
                ["C_NOT_DUE"] =
                [
                    new SapInvoice { DocEntry = 1, DocNum = 1001, CardCode = "C_NOT_DUE", DocDate = "2026-12-01", DocDueDate = "2026-12-28", DocTotal = 100, PaidToDate = 0 }
                ],
                ["C_TRACKED_OLD"] =
                [
                    new SapInvoice { DocEntry = 2, DocNum = 2001, CardCode = "C_TRACKED_OLD", DocDate = "2026-11-01", DocDueDate = "2026-12-10", DocTotal = 200, PaidToDate = 50 },
                    new SapInvoice { DocEntry = 3, DocNum = 2002, CardCode = "C_TRACKED_OLD", DocDate = "2026-12-10", DocDueDate = "2026-12-25", DocTotal = 200, PaidToDate = 0 }
                ]
            }
        };

        var sapClient = new FakeSapClient(fakeSession);
        var dbOptions = new DatabaseOptions
        {
            ["DB1"] = new DatabaseConfig
            {
                Database = "SBODEMO",
                Directory = Path.GetTempPath(),
                Email = "noreply@acme.com",
                BankAccountNo = "ACC-1"
            }
        };

        var task = CreateCompileTask(testDb, sapClient, new CoreOptions { SendDaysBefore = 2, ResendDays = 7 }, dbOptions, timeProvider);

        await task.RunAsync(new CompileTrigger(CompileMode.Overdue, now), CancellationToken.None);

        Assert.True(fakeSession.Disposed);

        using var verifyScope = testDb.ScopeFactory.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();

        var headers = await verifyDb.SoaHeaders.Include(x => x.Items).ToListAsync();
        var header = Assert.Single(headers);
        Assert.Equal("C_TRACKED_OLD", header.CardCode);
        Assert.Equal(SoaStatus.Compiled, header.Status);
        Assert.Equal(SoaType.Overdue, header.SoaType);
        Assert.Equal(150m, header.TotalDue);
        Assert.Equal(350m, header.TotalBalance);
        Assert.Equal("BDO Unibank", header.BankName);
        Assert.Equal(2, header.Items.Count);

        var idx = await verifyDb.BusinessPartnerIndices.FirstAsync(x => x.CardCode == "C_TRACKED_OLD" && x.DatabaseName == "DB1");
        Assert.Equal(now, idx.LastTracked);
        Assert.Null(idx.LastSent);
    }

    [Fact]
    public async Task RunAsync_NearingDueMode_MatchesSendDaysBeforeWindow()
    {
        using var testDb = new SqliteTestDb();
        var now = new DateTime(2026, 12, 18, 8, 0, 0, DateTimeKind.Utc);
        var timeProvider = new FakeTimeProvider(now);

        var fakeSession = new FakeSapSession
        {
            CompanyInfo = new SapCompanyAdminInfo { CompanyName = "Acme Corp" },
            Partners =
            [
                new SapBusinessPartner { CardCode = "C_NEAR", CardName = "Near Client", EmailAddress = "near@example.com", CurrentAccountBalance = 500 }
            ],
            InvoicesByPartner = new Dictionary<string, List<SapInvoice>>
            {
                ["C_NEAR"] =
                [
                    new SapInvoice { DocEntry = 10, DocNum = 3001, CardCode = "C_NEAR", DocDate = "2026-12-01", DocDueDate = "2026-12-20", DocTotal = 500, PaidToDate = 0 }
                ]
            }
        };

        var dbOptions = new DatabaseOptions
        {
            ["DB1"] = new DatabaseConfig { Database = "SBODEMO", Directory = Path.GetTempPath(), Email = "noreply@acme.com" }
        };

        var task = CreateCompileTask(testDb, new FakeSapClient(fakeSession), new CoreOptions { SendDaysBefore = 2, ResendDays = 7 }, dbOptions, timeProvider);

        await task.RunAsync(new CompileTrigger(CompileMode.NearingDue, now), CancellationToken.None);

        using var scope = testDb.ScopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var header = await db.SoaHeaders.SingleAsync();
        Assert.Equal(SoaType.NearingDue, header.SoaType);
        Assert.Equal(0m, header.TotalDue);
        Assert.Equal(500m, header.TotalBalance);
    }

    [Fact]
    public async Task RunAsync_SkipsPartnerWithExistingInFlightSoa_AndPartialUniqueIndexPreventsDuplicates()
    {
        using var testDb = new SqliteTestDb();
        var now = new DateTime(2026, 12, 18, 8, 0, 0, DateTimeKind.Utc);
        var timeProvider = new FakeTimeProvider(now);

        using (var seedScope = testDb.ScopeFactory.CreateScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.SoaHeaders.Add(new SoaHeader
            {
                DatabaseName = "DB1",
                CardCode = "C_INFLIGHT",
                DateIssued = now.AddDays(-1),
                CreatedAt = now.AddDays(-1),
                Status = SoaStatus.Rendered
            });
            await db.SaveChangesAsync();

            // Partial unique index rejects a second in-flight row for the same (DatabaseName, CardCode).
            db.SoaHeaders.Add(new SoaHeader
            {
                DatabaseName = "DB1",
                CardCode = "C_INFLIGHT",
                DateIssued = now,
                CreatedAt = now,
                Status = SoaStatus.Compiled
            });
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        }

        // After clearing tracker, verify a Sent row does NOT block a future Compiled row.
        using (var historyScope = testDb.ScopeFactory.CreateScope())
        {
            var db = historyScope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.SoaHeaders.Add(new SoaHeader
            {
                DatabaseName = "DB1",
                CardCode = "C_HISTORICAL",
                DateIssued = now.AddDays(-10),
                CreatedAt = now.AddDays(-10),
                Status = SoaStatus.Sent
            });
            await db.SaveChangesAsync();
        }

        var fakeSession = new FakeSapSession
        {
            CompanyInfo = new SapCompanyAdminInfo { CompanyName = "Acme Corp" },
            Partners =
            [
                new SapBusinessPartner { CardCode = "C_INFLIGHT", CardName = "InFlight", EmailAddress = "inf@example.com", CurrentAccountBalance = 100 },
                new SapBusinessPartner { CardCode = "C_HISTORICAL", CardName = "Historical", EmailAddress = "hist@example.com", CurrentAccountBalance = 100 }
            ],
            InvoicesByPartner = new Dictionary<string, List<SapInvoice>>
            {
                ["C_INFLIGHT"] =
                [
                    new SapInvoice { DocEntry = 1, DocNum = 4001, CardCode = "C_INFLIGHT", DocDate = "2026-12-01", DocDueDate = "2026-12-10", DocTotal = 100, PaidToDate = 0 }
                ],
                ["C_HISTORICAL"] =
                [
                    new SapInvoice { DocEntry = 2, DocNum = 4002, CardCode = "C_HISTORICAL", DocDate = "2026-12-01", DocDueDate = "2026-12-10", DocTotal = 100, PaidToDate = 0 }
                ]
            }
        };

        var dbOptions = new DatabaseOptions
        {
            ["DB1"] = new DatabaseConfig { Database = "SBODEMO", Directory = Path.GetTempPath(), Email = "noreply@acme.com" }
        };

        var task = CreateCompileTask(testDb, new FakeSapClient(fakeSession), new CoreOptions { SendDaysBefore = 2, ResendDays = 7 }, dbOptions, timeProvider);
        await task.RunAsync(new CompileTrigger(CompileMode.Overdue, now), CancellationToken.None);

        using var verifyScope = testDb.ScopeFactory.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(1, await verifyDb.SoaHeaders.CountAsync(x => x.CardCode == "C_INFLIGHT"));
        Assert.Equal(2, await verifyDb.SoaHeaders.CountAsync(x => x.CardCode == "C_HISTORICAL"));
    }

    private static CompileTask CreateCompileTask(
        SqliteTestDb testDb,
        ISapServiceLayerClient sapClient,
        CoreOptions coreOptions,
        DatabaseOptions dbOptions,
        TimeProvider timeProvider)
    {
        var sapOpts = MsOptions.Create(new SapOptions());
        var taskOpts = MsOptions.Create(new TaskOptions());
        var dbOpts = MsOptions.Create(dbOptions);
        var memoryCache = new MemoryCache(new MemoryCacheOptions());

        var partnerCompiler = new SoaPartnerCompiler(
            testDb.ScopeFactory,
            sapClient,
            memoryCache,
            MsOptions.Create(coreOptions),
            sapOpts,
            taskOpts,
            dbOpts,
            timeProvider,
            NullLogger<SoaPartnerCompiler>.Instance);

        return new CompileTask(
            sapClient,
            partnerCompiler,
            sapOpts,
            taskOpts,
            dbOpts,
            NullLogger<CompileTask>.Instance);
    }

    private sealed class FakeSapClient : ISapServiceLayerClient
    {
        private readonly FakeSapSession _session;
        public FakeSapClient(FakeSapSession session) => _session = session;
        public Task<ISapSession> CreateSessionAsync(string companyDb, CancellationToken cancellationToken) =>
            Task.FromResult<ISapSession>(_session);
    }

    private sealed class FakeSapSession : ISapSession
    {
        public SapCompanyAdminInfo CompanyInfo { get; init; } = new();
        public SapHouseBankAccount? BankAccount { get; init; }
        public SapBank? Bank { get; init; }
        public List<SapBusinessPartner> Partners { get; init; } = [];
        public Dictionary<string, List<SapInvoice>> InvoicesByPartner { get; init; } = [];
        public bool Disposed { get; private set; }

        public Task<SapCompanyAdminInfo> GetCompanyAdminInfoAsync(CancellationToken cancellationToken) =>
            Task.FromResult(CompanyInfo);

        public Task<SapHouseBankAccount?> GetHouseBankAccountAsync(string bankAccountNo, CancellationToken cancellationToken) =>
            Task.FromResult(BankAccount);

        public Task<SapBank?> GetBankAsync(string bankCode, CancellationToken cancellationToken) =>
            Task.FromResult(Bank);

        public Task<SapBusinessPartner?> GetBusinessPartnerAsync(string cardCode, CancellationToken cancellationToken) =>
            Task.FromResult(Partners.FirstOrDefault(p => p.CardCode == cardCode));

        public async IAsyncEnumerable<IReadOnlyList<SapBusinessPartner>> GetBusinessPartnersAsync(
            int batchSize,
            IReadOnlyCollection<int> excludedPayTermsGrpCodes,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.Yield();
            if (Partners.Count > 0)
            {
                yield return Partners;
            }
        }

        public async IAsyncEnumerable<IReadOnlyList<SapInvoice>> GetOpenInvoicesAsync(
            string cardCode,
            int batchSize,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.Yield();
            if (InvoicesByPartner.TryGetValue(cardCode, out var invoices) && invoices.Count > 0)
            {
                yield return invoices;
            }
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
