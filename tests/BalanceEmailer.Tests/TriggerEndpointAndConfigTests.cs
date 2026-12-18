using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using BalanceEmailer.Data;
using BalanceEmailer.Data.Entities;
using BalanceEmailer.Options;
using BalanceEmailer.Services;
using BalanceEmailer.Triggers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace BalanceEmailer.Tests;

public sealed class TriggerEndpointAndConfigTests
{
    [Fact]
    public async Task BoundedChannel_DeduplicatesOverlappingTriggers()
    {
        var compileChannel = new CompileTriggerChannel();
        var now = DateTime.UtcNow;

        Assert.True(compileChannel.TryTrigger(new CompileTrigger(CompileMode.Overdue, now)));
        Assert.False(compileChannel.TryTrigger(new CompileTrigger(CompileMode.NearingDue, now)));

        await using var enumerator = compileChannel.ReadAllAsync(CancellationToken.None).GetAsyncEnumerator();
        Assert.True(await enumerator.MoveNextAsync());
        Assert.Equal(CompileMode.Overdue, enumerator.Current.Mode);

        var sendChannel = new SendTriggerChannel();
        Assert.True(sendChannel.TryTrigger(new SendTrigger(now)));
        Assert.False(sendChannel.TryTrigger(new SendTrigger(now)));
    }

    [Fact]
    public void DatabaseOptions_ResolvesEnvVars_AndValidatesOnStart()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DatabaseOptions:DB_A:Database"] = "COMPANY_A",
                ["DatabaseOptions:DB_A:Directory"] = "out/a",
                ["DatabaseOptions:DB_A:EmailEnvVar"] = "DB_A_EMAIL",
                ["DatabaseOptions:DB_A:PasswordEnvVar"] = "DB_A_PASSWORD",
                ["DatabaseOptions:DB_A:Smtp:Host"] = "smtp.a.local",
                ["DatabaseOptions:DB_A:Smtp:Port"] = "587",
                ["DatabaseOptions:DB_A:SenderId"] = "COMP_A",
                ["DatabaseOptions:DB_A:BankAccountNo"] = "111",
                ["DB_A_EMAIL"] = "a@example.com",
                ["DB_A_PASSWORD"] = "secret-from-env"
            })
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddOptions<DatabaseOptions>()
            .Bind(config.GetSection(DatabaseOptions.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IPostConfigureOptions<DatabaseOptions>, DatabaseOptionsPostConfigure>();
        services.AddSingleton<IValidateOptions<DatabaseOptions>, DatabaseOptionsValidator>();

        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<DatabaseOptions>>().Value;

        Assert.True(options.TryGetValue("DB_A", out var dbA));
        Assert.Equal("COMPANY_A", dbA.Database);
        Assert.Equal("a@example.com", dbA.Email);
        Assert.Equal("secret-from-env", dbA.Password);
        Assert.Equal("smtp.a.local", dbA.Smtp.Host);

        // Missing resolved credentials should fail ValidateOnStart.
        var badConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DatabaseOptions:DB_A:Database"] = "COMPANY_A",
                ["DatabaseOptions:DB_A:Directory"] = "out/a",
                ["DatabaseOptions:DB_A:EmailEnvVar"] = "MISSING_EMAIL",
                ["DatabaseOptions:DB_A:PasswordEnvVar"] = "MISSING_PASSWORD",
                ["DatabaseOptions:DB_A:Smtp:Host"] = "smtp.a.local",
                ["DatabaseOptions:DB_A:Smtp:Port"] = "587"
            })
            .Build();

        var badServices = new ServiceCollection();
        badServices.AddSingleton<IConfiguration>(badConfig);
        badServices.AddOptions<DatabaseOptions>()
            .Bind(badConfig.GetSection(DatabaseOptions.SectionName))
            .ValidateOnStart();
        badServices.AddSingleton<IPostConfigureOptions<DatabaseOptions>, DatabaseOptionsPostConfigure>();
        badServices.AddSingleton<IValidateOptions<DatabaseOptions>, DatabaseOptionsValidator>();

        using var badProvider = badServices.BuildServiceProvider();
        Assert.Throws<OptionsValidationException>(() => _ = badProvider.GetRequiredService<IOptions<DatabaseOptions>>().Value);
    }

    [Fact]
    public async Task TriggerEndpoints_RequireValidApiKey_AndQueueTriggers()
    {
        await using var factory = new TestApiFactory("test-secret-key");
        using var client = factory.CreateClient();

        var health = await client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);

        var missingKey = await client.PostAsJsonAsync("/api/triggers/compile", new { soaType = "Overdue" });
        Assert.Equal(HttpStatusCode.Unauthorized, missingKey.StatusCode);

        using var wrongReq = new HttpRequestMessage(HttpMethod.Post, "/api/triggers/send");
        wrongReq.Headers.Add("X-Api-Key", "wrong-key");
        var wrongKey = await client.SendAsync(wrongReq);
        Assert.Equal(HttpStatusCode.Unauthorized, wrongKey.StatusCode);

        using var compileReq = new HttpRequestMessage(HttpMethod.Post, "/api/triggers/compile");
        compileReq.Headers.Add("X-Api-Key", "test-secret-key");
        compileReq.Content = JsonContent.Create(new { soaType = "Overdue" });
        var compileResp = await client.SendAsync(compileReq);
        Assert.Equal(HttpStatusCode.Accepted, compileResp.StatusCode);

        var compileBody = await compileResp.Content.ReadFromJsonAsync<CompileResponse>();
        Assert.NotNull(compileBody);
        Assert.True(compileBody.Queued);
        Assert.Equal("Overdue", compileBody.Mode);

        using var sendReq = new HttpRequestMessage(HttpMethod.Post, "/api/triggers/send");
        sendReq.Headers.Add("X-Api-Key", "test-secret-key");
        var sendResp = await client.SendAsync(sendReq);
        Assert.Equal(HttpStatusCode.Accepted, sendResp.StatusCode);
    }

    [Fact]
    public async Task OnDemandSoaCompileEndpoint_ReturnsExpectedStatuses_AndCachesHeaders()
    {
        var now = new DateTime(2026, 12, 18, 9, 0, 0, DateTimeKind.Utc);
        var sapClient = new StubOnDemandSapClient
        {
            CompanyInfo = new SapCompanyAdminInfo { CompanyName = "CPMI", Address = "Davao" },
            BankAccount = new SapHouseBankAccount { AccNo = "0000000000", Branch = "Matina", AccountName = "CPMI", BankCode = "BDO" },
            Bank = new SapBank { BankCode = "BDO", BankName = "BDO UNIBANK" },
            Partners =
            {
                ["C_ELIGIBLE"] = new SapBusinessPartner
                {
                    CardCode = "C_ELIGIBLE",
                    CardName = "Eligible Client",
                    CardType = "cCustomer",
                    CurrentAccountBalance = 1000m,
                    EmailAddress = "client@example.com",
                    PayTermsGrpCode = 1
                },
                ["C_ELIGIBLE_2"] = new SapBusinessPartner
                {
                    CardCode = "C_ELIGIBLE_2",
                    CardName = "Second Eligible Client",
                    CardType = "cCustomer",
                    CurrentAccountBalance = 500m,
                    EmailAddress = "client2@example.com",
                    PayTermsGrpCode = 1
                },
                ["C_COOLDOWN"] = new SapBusinessPartner
                {
                    CardCode = "C_COOLDOWN",
                    CardName = "Cooldown Client",
                    CardType = "cCustomer",
                    CurrentAccountBalance = 500m,
                    EmailAddress = "cool@example.com",
                    PayTermsGrpCode = 1
                },
                ["C_NONTERMED"] = new SapBusinessPartner
                {
                    CardCode = "C_NONTERMED",
                    CardName = "Cash Client",
                    CardType = "cCustomer",
                    CurrentAccountBalance = 500m,
                    EmailAddress = "cash@example.com",
                    PayTermsGrpCode = 99
                }
            },
            InvoicesByPartner =
            {
                ["C_ELIGIBLE"] =
                [
                    new SapInvoice { DocEntry = 1, DocNum = 5001, CardCode = "C_ELIGIBLE", DocDate = "2026-12-01", DocDueDate = "2026-12-10", DocTotal = 1000m, PaidToDate = 0m }
                ],
                ["C_ELIGIBLE_2"] =
                [
                    new SapInvoice { DocEntry = 2, DocNum = 5002, CardCode = "C_ELIGIBLE_2", DocDate = "2026-12-01", DocDueDate = "2026-12-10", DocTotal = 500m, PaidToDate = 0m }
                ]
            }
        };

        await using var factory = new TestApiFactory("test-secret-key", sapClient, new FakeTimeProvider(now));

        using (var seedScope = factory.Services.CreateScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.BusinessPartnerIndices.Add(new BusinessPartnerIndex
            {
                CardCode = "C_COOLDOWN",
                DatabaseName = "DB_SAMPLE",
                LastTracked = now.AddDays(-2),
                LastSent = now.AddDays(-1)
            });
            await db.SaveChangesAsync();
        }

        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Api-Key", "test-secret-key");

        // 1. Unknown database -> 404 Not Found
        var unknownDb = await client.PostAsJsonAsync("/api/soa/compile", new { databaseName = "NO_SUCH_DB", cardCode = "C_ELIGIBLE" });
        Assert.Equal(HttpStatusCode.NotFound, unknownDb.StatusCode);

        // 2. Unknown BP in SAP -> 404 Not Found
        var unknownBp = await client.PostAsJsonAsync("/api/soa/compile", new { databaseName = "DB_SAMPLE", cardCode = "NO_SUCH_BP" });
        Assert.Equal(HttpStatusCode.NotFound, unknownBp.StatusCode);

        // 3. Non-termed customer -> 422 Unprocessable Entity
        var ineligible = await client.PostAsJsonAsync("/api/soa/compile", new { databaseName = "DB_SAMPLE", cardCode = "C_NONTERMED" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, ineligible.StatusCode);

        // 4. Cooldown active -> 409 Conflict
        var cooldown = await client.PostAsJsonAsync("/api/soa/compile", new { databaseName = "DB_SAMPLE", cardCode = "C_COOLDOWN" });
        Assert.Equal(HttpStatusCode.Conflict, cooldown.StatusCode);

        // 5. Eligible BP -> 202 Accepted
        var created = await client.PostAsJsonAsync("/api/soa/compile", new { databaseName = "DB_SAMPLE", cardCode = "C_ELIGIBLE", soaType = "Overdue" });
        Assert.Equal(HttpStatusCode.Accepted, created.StatusCode);
        var createdBody = await created.Content.ReadFromJsonAsync<OnDemandCompileResponse>();
        Assert.NotNull(createdBody);
        Assert.Equal("Compiled", createdBody.Status);
        Assert.Equal("C_ELIGIBLE", createdBody.CardCode);

        // 6. Duplicate in-flight BP -> 409 Conflict WITHOUT hitting SAP
        var sessionsBeforeDuplicate = sapClient.SessionsCreated;
        var duplicate = await client.PostAsJsonAsync("/api/soa/compile", new { databaseName = "DB_SAMPLE", cardCode = "C_ELIGIBLE" });
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        Assert.Equal(sessionsBeforeDuplicate, sapClient.SessionsCreated);

        // 7. Second eligible BP reuses cached company/bank header (CompanyAdminInfoCalls stays 1)
        var second = await client.PostAsJsonAsync("/api/soa/compile", new { databaseName = "DB_SAMPLE", cardCode = "C_ELIGIBLE_2" });
        Assert.Equal(HttpStatusCode.Accepted, second.StatusCode);
        Assert.Equal(1, sapClient.CompanyAdminInfoCalls);
    }

    private sealed record CompileResponse(bool Queued, string Mode);
    private sealed record OnDemandCompileResponse(int SoaHeaderId, string DatabaseName, string CardCode, string SoaType, string Status, string Message);

    private sealed class TestApiFactory : WebApplicationFactory<Program>
    {
        private readonly string _apiKey;
        private readonly ISapServiceLayerClient? _sapClient;
        private readonly TimeProvider? _timeProvider;
        private readonly SqliteConnection _sqliteConnection;

        public TestApiFactory(string apiKey, ISapServiceLayerClient? sapClient = null, TimeProvider? timeProvider = null)
        {
            _apiKey = apiKey;
            _sapClient = sapClient;
            _timeProvider = timeProvider;
            _sqliteConnection = new SqliteConnection("DataSource=:memory:");
            _sqliteConnection.Open();
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.Sources.Clear();
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["TriggerApiKey"] = _apiKey,
                    ["AutoMigrate"] = "false",
                    ["SapBaseUrl"] = "https://sap.local:50000",
                    ["SendDaysBefore"] = "2",
                    ["ResendDays"] = "7",
                    ["MaxRetryCount"] = "3",
                    ["Sap:ExcludedPayTermsGrpCodes:0"] = "99",
                    ["DatabaseOptions:DB_SAMPLE:Database"] = "COMPANY_DB",
                    ["DatabaseOptions:DB_SAMPLE:Directory"] = Path.GetTempPath(),
                    ["DatabaseOptions:DB_SAMPLE:EmailEnvVar"] = "DB_SAMPLE_EMAIL",
                    ["DatabaseOptions:DB_SAMPLE:PasswordEnvVar"] = "DB_SAMPLE_PASSWORD",
                    ["DatabaseOptions:DB_SAMPLE:Smtp:Host"] = "smtp.example.com",
                    ["DatabaseOptions:DB_SAMPLE:Smtp:Port"] = "587",
                    ["DB_SAMPLE_EMAIL"] = "noreply@example.com",
                    ["DB_SAMPLE_PASSWORD"] = "secret"
                });
            });

            builder.ConfigureServices(services =>
            {
                // Disable background workers during API tests so channels and DB rows are not drained mid-assertion.
                var hostedServices = services.Where(d => d.ServiceType == typeof(IHostedService)).ToList();
                foreach (var descriptor in hostedServices)
                {
                    services.Remove(descriptor);
                }

                services.RemoveAll<DbContextOptions<AppDbContext>>();
                services.RemoveAll<AppDbContext>();
                services.AddDbContext<AppDbContext>(options => options.UseSqlite(_sqliteConnection));

                if (_sapClient is not null)
                {
                    services.RemoveAll<ISapServiceLayerClient>();
                    services.AddSingleton(_sapClient);
                }

                if (_timeProvider is not null)
                {
                    services.RemoveAll<TimeProvider>();
                    services.AddSingleton(_timeProvider);
                }

                using var sp = services.BuildServiceProvider();
                using var scope = sp.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                db.Database.EnsureCreated();
            });
        }

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            await _sqliteConnection.DisposeAsync();
        }
    }

    private sealed class StubOnDemandSapClient : ISapServiceLayerClient
    {
        public SapCompanyAdminInfo CompanyInfo { get; init; } = new();
        public SapHouseBankAccount? BankAccount { get; init; }
        public SapBank? Bank { get; init; }
        public Dictionary<string, SapBusinessPartner> Partners { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, List<SapInvoice>> InvoicesByPartner { get; } = new(StringComparer.OrdinalIgnoreCase);
        public int SessionsCreated { get; private set; }
        public int CompanyAdminInfoCalls { get; private set; }

        public Task<ISapSession> CreateSessionAsync(string companyDb, CancellationToken cancellationToken)
        {
            SessionsCreated++;
            return Task.FromResult<ISapSession>(new StubSession(this));
        }

        private sealed class StubSession : ISapSession
        {
            private readonly StubOnDemandSapClient _owner;
            public StubSession(StubOnDemandSapClient owner) => _owner = owner;

            public Task<SapCompanyAdminInfo> GetCompanyAdminInfoAsync(CancellationToken cancellationToken)
            {
                _owner.CompanyAdminInfoCalls++;
                return Task.FromResult(_owner.CompanyInfo);
            }

            public Task<SapHouseBankAccount?> GetHouseBankAccountAsync(string bankAccountNo, CancellationToken cancellationToken) =>
                Task.FromResult(_owner.BankAccount);

            public Task<SapBank?> GetBankAsync(string bankCode, CancellationToken cancellationToken) =>
                Task.FromResult(_owner.Bank);

            public Task<SapBusinessPartner?> GetBusinessPartnerAsync(string cardCode, CancellationToken cancellationToken) =>
                Task.FromResult(_owner.Partners.TryGetValue(cardCode, out var bp) ? bp : null);

            public async IAsyncEnumerable<IReadOnlyList<SapBusinessPartner>> GetBusinessPartnersAsync(
                int batchSize,
                IReadOnlyCollection<int> excludedPayTermsGrpCodes,
                [EnumeratorCancellation] CancellationToken cancellationToken)
            {
                await Task.CompletedTask;
                yield break;
            }

            public async IAsyncEnumerable<IReadOnlyList<SapInvoice>> GetOpenInvoicesAsync(
                string cardCode,
                int batchSize,
                [EnumeratorCancellation] CancellationToken cancellationToken)
            {
                await Task.Yield();
                if (_owner.InvoicesByPartner.TryGetValue(cardCode, out var list) && list.Count > 0)
                {
                    yield return list;
                }
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
