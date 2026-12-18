using System.Text;
using BalanceEmailer.Data;
using BalanceEmailer.Data.Entities;
using BalanceEmailer.Options;
using BalanceEmailer.Services;
using BalanceEmailer.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MsOptions = Microsoft.Extensions.Options.Options;

namespace BalanceEmailer.Tests;

public sealed class RenderTaskTests
{
    [Fact]
    public async Task RunOnceAsync_RendersRealRdlcToPdfAtomically_AndMarksRendered()
    {
        using var testDb = new SqliteTestDb();
        var tempDir = Path.Combine(Path.GetTempPath(), $"soa-render-{Guid.NewGuid():N}");
        var now = new DateTime(2026, 12, 18, 9, 0, 0, DateTimeKind.Utc);
        var timeProvider = new FakeTimeProvider(now);

        try
        {
            int headerId;
            using (var seedScope = testDb.ScopeFactory.CreateScope())
            {
                var db = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
                var header = new SoaHeader
                {
                    DatabaseName = "DB1",
                    CompanyName = "Acme Trading Inc.",
                    CompanyAddress = "100 Corporate Ave",
                    BankAccountName = "Acme Collections",
                    BankAccountNumber = "1234-5678-90",
                    BankAddress = "Makati Branch",
                    BankName = "BDO Unibank",
                    DateIssued = now,
                    CreatedAt = now,
                    SoaType = SoaType.Overdue,
                    CardCode = "C001",
                    CustomerName = "Contoso Retail",
                    CustomerAddress = "50 Market St",
                    CustomerContactNo = "09170000000",
                    CustomerEmail = "ap@contoso.test",
                    TotalDue = 1000m,
                    TotalBalance = 1500m,
                    Status = SoaStatus.Compiled,
                    Items =
                    [
                        new SoaItem
                        {
                            OrderNo = "10001",
                            DeliveryDate = new DateOnly(2026, 11, 15),
                            DueDate = new DateOnly(2026, 12, 10),
                            Status = "Overdue",
                            TotalAmount = 1000m,
                            Balance = 1000m
                        },
                        new SoaItem
                        {
                            OrderNo = "10002",
                            DeliveryDate = new DateOnly(2026, 12, 12),
                            DueDate = new DateOnly(2026, 12, 28),
                            Status = "Open",
                            TotalAmount = 500m,
                            Balance = 500m
                        }
                    ]
                };
                db.SoaHeaders.Add(header);
                await db.SaveChangesAsync();
                headerId = header.Id;
            }

            var dbOptions = new DatabaseOptions
            {
                ["DB1"] = new DatabaseConfig { Database = "SBODEMO", Directory = tempDir }
            };

            var renderTask = new RenderTask(
                testDb.ScopeFactory,
                new RdlSoaPdfRenderer(),
                MsOptions.Create(new CoreOptions { MaxRetryCount = 3 }),
                MsOptions.Create(new TaskOptions { Render = new RenderTaskOptions { BatchSize = 10 } }),
                MsOptions.Create(dbOptions),
                timeProvider,
                NullLogger<RenderTask>.Instance);

            await renderTask.RunOnceAsync(CancellationToken.None);

            var pdfPath = Path.Combine(tempDir, $"{headerId}.pdf");
            Assert.True(File.Exists(pdfPath));
            Assert.False(File.Exists($"{pdfPath}.tmp"));

            var bytes = await File.ReadAllBytesAsync(pdfPath);
            var headerMagic = Encoding.ASCII.GetString(bytes.Take(5).ToArray());
            Assert.Equal("%PDF-", headerMagic);

            using var verifyScope = testDb.ScopeFactory.CreateScope();
            var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var updated = await verifyDb.SoaHeaders.FirstAsync(x => x.Id == headerId);
            Assert.Equal(SoaStatus.Rendered, updated.Status);
            Assert.Equal(now, updated.RenderDate);
            Assert.Null(updated.LastError);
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
    public async Task RunOnceAsync_MarksFailedAfterMaxRetries()
    {
        using var testDb = new SqliteTestDb();
        var tempDir = Path.Combine(Path.GetTempPath(), $"soa-render-fail-{Guid.NewGuid():N}");
        var now = new DateTime(2026, 12, 18, 9, 0, 0, DateTimeKind.Utc);
        var timeProvider = new FakeTimeProvider(now);

        try
        {
            int headerId;
            using (var seedScope = testDb.ScopeFactory.CreateScope())
            {
                var db = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
                var header = new SoaHeader
                {
                    DatabaseName = "DB1",
                    DateIssued = now,
                    CreatedAt = now,
                    Status = SoaStatus.Compiled,
                    RetryCount = 1
                };
                db.SoaHeaders.Add(header);
                await db.SaveChangesAsync();
                headerId = header.Id;
            }

            var renderTask = new RenderTask(
                testDb.ScopeFactory,
                new FailingRenderer(),
                MsOptions.Create(new CoreOptions { MaxRetryCount = 2 }),
                MsOptions.Create(new TaskOptions()),
                MsOptions.Create(new DatabaseOptions { ["DB1"] = new DatabaseConfig { Directory = tempDir } }),
                timeProvider,
                NullLogger<RenderTask>.Instance);

            await renderTask.RunOnceAsync(CancellationToken.None);

            using var verifyScope = testDb.ScopeFactory.CreateScope();
            var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var updated = await verifyDb.SoaHeaders.FirstAsync(x => x.Id == headerId);
            Assert.Equal(SoaStatus.Failed, updated.Status);
            Assert.Equal(2, updated.RetryCount);
            Assert.Equal(now, updated.FailedDate);
            Assert.Contains("boom", updated.LastError);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private sealed class FailingRenderer : ISoaPdfRenderer
    {
        public byte[] RenderPdf(SoaHeader header) => throw new InvalidOperationException("boom");
    }
}
