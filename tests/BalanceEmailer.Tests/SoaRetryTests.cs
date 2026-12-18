using System.Net;
using System.Net.Http.Json;
using BalanceEmailer.Data;
using BalanceEmailer.Data.Entities;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace BalanceEmailer.Tests;

public sealed class SoaRetryTests
{
    [Fact]
    public async Task RetryByIdEndpoint_HandlesRenderFailure_SendFailure_MissingPdf_AndConflicts()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"soa-retry-id-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var now = new DateTime(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc);

        try
        {
            await using var factory = new RetryApiFactory("test-secret-key", tempDir);
            int renderFailId, sendFailWithPdfId, sendFailMissingPdfId, sentId, conflictFailedId;

            using (var seedScope = factory.Services.CreateScope())
            {
                var db = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();

                var renderFail = new SoaHeader
                {
                    DatabaseName = "DB_SAMPLE",
                    CardCode = "C_RENDER_FAIL",
                    DateIssued = now,
                    CreatedAt = now,
                    Status = SoaStatus.Failed,
                    RetryCount = 3,
                    LastError = "RDL failed",
                    FailedDate = now,
                    RenderDate = null
                };
                var sendFailWithPdf = new SoaHeader
                {
                    DatabaseName = "DB_SAMPLE",
                    CardCode = "C_SEND_PDF",
                    DateIssued = now,
                    CreatedAt = now,
                    Status = SoaStatus.Failed,
                    RetryCount = 3,
                    LastError = "SMTP timeout",
                    FailedDate = now,
                    RenderDate = now.AddMinutes(-10)
                };
                var sendFailMissingPdf = new SoaHeader
                {
                    DatabaseName = "DB_SAMPLE",
                    CardCode = "C_SEND_NOPDF",
                    DateIssued = now,
                    CreatedAt = now,
                    Status = SoaStatus.Failed,
                    RetryCount = 3,
                    LastError = "File missing",
                    FailedDate = now,
                    RenderDate = now.AddMinutes(-10)
                };
                var alreadySent = new SoaHeader
                {
                    DatabaseName = "DB_SAMPLE",
                    CardCode = "C_SENT",
                    DateIssued = now,
                    CreatedAt = now,
                    Status = SoaStatus.Sent,
                    SentDate = now
                };
                var activeInFlight = new SoaHeader
                {
                    DatabaseName = "DB_SAMPLE",
                    CardCode = "C_CONFLICT",
                    DateIssued = now,
                    CreatedAt = now,
                    Status = SoaStatus.Compiled
                };
                var conflictFailed = new SoaHeader
                {
                    DatabaseName = "DB_SAMPLE",
                    CardCode = "C_CONFLICT",
                    DateIssued = now.AddDays(-1),
                    CreatedAt = now.AddDays(-1),
                    Status = SoaStatus.Failed,
                    RetryCount = 3,
                    FailedDate = now.AddDays(-1)
                };

                db.SoaHeaders.AddRange(renderFail, sendFailWithPdf, sendFailMissingPdf, alreadySent, activeInFlight, conflictFailed);
                await db.SaveChangesAsync();

                renderFailId = renderFail.Id;
                sendFailWithPdfId = sendFailWithPdf.Id;
                sendFailMissingPdfId = sendFailMissingPdf.Id;
                sentId = alreadySent.Id;
                conflictFailedId = conflictFailed.Id;
            }

            await File.WriteAllBytesAsync(Path.Combine(tempDir, $"{sendFailWithPdfId}.pdf"), "%PDF-1.4"u8.ToArray());

            using var unauthClient = factory.CreateClient();
            var unauth = await unauthClient.PostAsync($"/api/soa/{renderFailId}/retry", null);
            Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);

            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add("X-Api-Key", "test-secret-key");

            // 1. Not found
            var notFound = await client.PostAsync("/api/soa/999999/retry", null);
            Assert.Equal(HttpStatusCode.NotFound, notFound.StatusCode);

            // 2. Non-failed -> 409 Conflict
            var notFailed = await client.PostAsync($"/api/soa/{sentId}/retry", null);
            Assert.Equal(HttpStatusCode.Conflict, notFailed.StatusCode);

            // 3. Conflict with existing in-flight SOA for same partner -> 409 Conflict
            var conflict = await client.PostAsync($"/api/soa/{conflictFailedId}/retry", null);
            Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);

            // 4. Render failure -> Compiled
            var r1 = await client.PostAsync($"/api/soa/{renderFailId}/retry", null);
            Assert.Equal(HttpStatusCode.Accepted, r1.StatusCode);
            var b1 = await r1.Content.ReadFromJsonAsync<SingleRetryResponse>();
            Assert.NotNull(b1);
            Assert.Equal(SoaStatus.Compiled, b1.Status);

            // 5. Send failure with existing PDF -> Rendered
            var r2 = await client.PostAsync($"/api/soa/{sendFailWithPdfId}/retry", null);
            Assert.Equal(HttpStatusCode.Accepted, r2.StatusCode);
            var b2 = await r2.Content.ReadFromJsonAsync<SingleRetryResponse>();
            Assert.NotNull(b2);
            Assert.Equal(SoaStatus.Rendered, b2.Status);

            // 6. Send failure with missing PDF -> Compiled (and RenderDate cleared)
            var r3 = await client.PostAsync($"/api/soa/{sendFailMissingPdfId}/retry", null);
            Assert.Equal(HttpStatusCode.Accepted, r3.StatusCode);
            var b3 = await r3.Content.ReadFromJsonAsync<SingleRetryResponse>();
            Assert.NotNull(b3);
            Assert.Equal(SoaStatus.Compiled, b3.Status);

            using var verifyScope = factory.Services.CreateScope();
            var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var h1 = await verifyDb.SoaHeaders.FirstAsync(x => x.Id == renderFailId);
            var h3 = await verifyDb.SoaHeaders.FirstAsync(x => x.Id == sendFailMissingPdfId);

            Assert.Equal(0, h1.RetryCount);
            Assert.Null(h1.FailedDate);
            Assert.Null(h1.LastError);
            Assert.Null(h3.RenderDate);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task RetryFailedEndpoint_SupportsEmptyBodyCronSweep_StageFilter_AndDeduplication()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"soa-retry-bulk-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var now = new DateTime(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc);

        try
        {
            await using var factory = new RetryApiFactory("test-secret-key", tempDir);
            int olderFailedSameBpId, newerFailedSameBpId, renderFailedOtherBpId, sendFailedId, blockedByInFlightId;

            using (var seedScope = factory.Services.CreateScope())
            {
                var db = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();

                var olderFailedSameBp = new SoaHeader
                {
                    DatabaseName = "DB_SAMPLE",
                    CardCode = "C_DUP",
                    DateIssued = now.AddDays(-2),
                    CreatedAt = now.AddDays(-2),
                    Status = SoaStatus.Failed,
                    RetryCount = 3,
                    FailedDate = now.AddDays(-2),
                    RenderDate = null
                };
                var newerFailedSameBp = new SoaHeader
                {
                    DatabaseName = "DB_SAMPLE",
                    CardCode = "C_DUP",
                    DateIssued = now.AddDays(-1),
                    CreatedAt = now.AddDays(-1),
                    Status = SoaStatus.Failed,
                    RetryCount = 3,
                    FailedDate = now.AddDays(-1),
                    RenderDate = null
                };
                var renderFailedOtherBp = new SoaHeader
                {
                    DatabaseName = "DB_SAMPLE",
                    CardCode = "C_RENDER",
                    DateIssued = now,
                    CreatedAt = now,
                    Status = SoaStatus.Failed,
                    RetryCount = 3,
                    FailedDate = now,
                    RenderDate = null
                };
                var sendFailed = new SoaHeader
                {
                    DatabaseName = "DB_SAMPLE",
                    CardCode = "C_SEND",
                    DateIssued = now,
                    CreatedAt = now,
                    Status = SoaStatus.Failed,
                    RetryCount = 3,
                    FailedDate = now,
                    RenderDate = now.AddMinutes(-5)
                };
                var inFlight = new SoaHeader
                {
                    DatabaseName = "DB_SAMPLE",
                    CardCode = "C_ACTIVE",
                    DateIssued = now,
                    CreatedAt = now,
                    Status = SoaStatus.Rendered
                };
                var blockedByInFlight = new SoaHeader
                {
                    DatabaseName = "DB_SAMPLE",
                    CardCode = "C_ACTIVE",
                    DateIssued = now.AddDays(-1),
                    CreatedAt = now.AddDays(-1),
                    Status = SoaStatus.Failed,
                    RetryCount = 3,
                    FailedDate = now.AddDays(-1)
                };

                db.SoaHeaders.AddRange(olderFailedSameBp, newerFailedSameBp, renderFailedOtherBp, sendFailed, inFlight, blockedByInFlight);
                await db.SaveChangesAsync();

                olderFailedSameBpId = olderFailedSameBp.Id;
                newerFailedSameBpId = newerFailedSameBp.Id;
                renderFailedOtherBpId = renderFailedOtherBp.Id;
                sendFailedId = sendFailed.Id;
                blockedByInFlightId = blockedByInFlight.Id;
            }

            await File.WriteAllBytesAsync(Path.Combine(tempDir, $"{sendFailedId}.pdf"), "%PDF-1.4"u8.ToArray());

            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add("X-Api-Key", "test-secret-key");

            // Unknown database -> 404 Not Found
            var unknownDb = await client.PostAsJsonAsync("/api/soa/retry-failed", new { databaseName = "NO_DB" });
            Assert.Equal(HttpStatusCode.NotFound, unknownDb.StatusCode);

            // Filter to Render stage only -> requeues newerFailedSameBp + renderFailedOtherBp, skips olderFailedSameBp + blockedByInFlight, leaves sendFailed untouched
            var renderOnly = await client.PostAsJsonAsync("/api/soa/retry-failed", new { databaseName = "DB_SAMPLE", stage = "Render" });
            Assert.Equal(HttpStatusCode.Accepted, renderOnly.StatusCode);
            var renderBody = await renderOnly.Content.ReadFromJsonAsync<BulkRetryResponse>();
            Assert.NotNull(renderBody);
            Assert.Equal(2, renderBody.RequeuedCount);
            Assert.Equal(2, renderBody.SkippedCount);
            Assert.Contains(newerFailedSameBpId, renderBody.RequeuedIds);
            Assert.Contains(renderFailedOtherBpId, renderBody.RequeuedIds);
            Assert.DoesNotContain(olderFailedSameBpId, renderBody.RequeuedIds);
            Assert.DoesNotContain(blockedByInFlightId, renderBody.RequeuedIds);

            // Empty body CRON call (default All) -> now picks up sendFailedId -> Rendered
            var cronSweep = await client.PostAsync("/api/soa/retry-failed", null);
            Assert.Equal(HttpStatusCode.Accepted, cronSweep.StatusCode);
            var cronBody = await cronSweep.Content.ReadFromJsonAsync<BulkRetryResponse>();
            Assert.NotNull(cronBody);
            Assert.Equal(1, cronBody.RequeuedCount);
            Assert.Equal(2, cronBody.SkippedCount); // olderFailedSameBp + blockedByInFlight
            Assert.Single(cronBody.RequeuedIds, sendFailedId);

            using var verifyScope = factory.Services.CreateScope();
            var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.Equal(SoaStatus.Rendered, (await verifyDb.SoaHeaders.FirstAsync(x => x.Id == sendFailedId)).Status);
            Assert.Equal(SoaStatus.Failed, (await verifyDb.SoaHeaders.FirstAsync(x => x.Id == olderFailedSameBpId)).Status);
            Assert.Equal(SoaStatus.Failed, (await verifyDb.SoaHeaders.FirstAsync(x => x.Id == blockedByInFlightId)).Status);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private sealed record SingleRetryResponse(int SoaHeaderId, string DatabaseName, string CardCode, string Status, string Message);
    private sealed record BulkRetryResponse(int RequeuedCount, int SkippedCount, List<int> RequeuedIds, string Message);

    private sealed class RetryApiFactory : WebApplicationFactory<Program>
    {
        private readonly string _apiKey;
        private readonly string _directory;
        private readonly SqliteConnection _sqliteConnection;

        public RetryApiFactory(string apiKey, string directory)
        {
            _apiKey = apiKey;
            _directory = directory;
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
                    ["DatabaseOptions:DB_SAMPLE:Database"] = "COMPANY_DB",
                    ["DatabaseOptions:DB_SAMPLE:Directory"] = _directory,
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
                var hostedServices = services.Where(d => d.ServiceType == typeof(IHostedService)).ToList();
                foreach (var descriptor in hostedServices)
                {
                    services.Remove(descriptor);
                }

                services.RemoveAll<DbContextOptions<AppDbContext>>();
                services.RemoveAll<AppDbContext>();
                services.AddDbContext<AppDbContext>(options => options.UseSqlite(_sqliteConnection));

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
}
