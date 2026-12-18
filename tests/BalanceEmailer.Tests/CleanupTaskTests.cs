using BalanceEmailer.Data;
using BalanceEmailer.Data.Entities;
using BalanceEmailer.Options;
using BalanceEmailer.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MsOptions = Microsoft.Extensions.Options.Options;

namespace BalanceEmailer.Tests;

public sealed class CleanupTaskTests
{
    [Fact]
    public async Task RunOnceAsync_DeletesPdfFirst_MarksCleanedUp_AndRespectsRetentionDays()
    {
        using var testDb = new SqliteTestDb();
        var tempDir = Path.Combine(Path.GetTempPath(), $"soa-cleanup-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var now = new DateTime(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc);

        try
        {
            int oldSentId, recentSentId, missingFileId;
            using (var seedScope = testDb.ScopeFactory.CreateScope())
            {
                var db = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
                var oldSent = new SoaHeader
                {
                    DatabaseName = "DB1",
                    DateIssued = now.AddDays(-5),
                    CreatedAt = now.AddDays(-5),
                    SentDate = now.AddDays(-3),
                    Status = SoaStatus.Sent
                };
                var recentSent = new SoaHeader
                {
                    DatabaseName = "DB1",
                    DateIssued = now,
                    CreatedAt = now,
                    SentDate = now,
                    Status = SoaStatus.Sent
                };
                var missingFileSent = new SoaHeader
                {
                    DatabaseName = "DB1",
                    DateIssued = now.AddDays(-4),
                    CreatedAt = now.AddDays(-4),
                    SentDate = now.AddDays(-4),
                    Status = SoaStatus.Sent
                };
                db.SoaHeaders.AddRange(oldSent, recentSent, missingFileSent);
                await db.SaveChangesAsync();
                oldSentId = oldSent.Id;
                recentSentId = recentSent.Id;
                missingFileId = missingFileSent.Id;
            }

            var oldPdf = Path.Combine(tempDir, $"{oldSentId}.pdf");
            var recentPdf = Path.Combine(tempDir, $"{recentSentId}.pdf");
            await File.WriteAllBytesAsync(oldPdf, "%PDF"u8.ToArray());
            await File.WriteAllBytesAsync(recentPdf, "%PDF"u8.ToArray());

            var task = new CleanupTask(
                testDb.ScopeFactory,
                MsOptions.Create(new CoreOptions { CleanupRetentionDays = 2 }),
                MsOptions.Create(new TaskOptions { Cleanup = new CleanupTaskOptions { BatchSize = 10 } }),
                MsOptions.Create(new DatabaseOptions { ["DB1"] = new DatabaseConfig { Directory = tempDir } }),
                new FakeTimeProvider(now),
                NullLogger<CleanupTask>.Instance);

            await task.RunOnceAsync(CancellationToken.None);

            Assert.False(File.Exists(oldPdf));
            Assert.True(File.Exists(recentPdf));

            using var verifyScope = testDb.ScopeFactory.CreateScope();
            var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();

            var hOld = await verifyDb.SoaHeaders.FirstAsync(x => x.Id == oldSentId);
            var hRecent = await verifyDb.SoaHeaders.FirstAsync(x => x.Id == recentSentId);
            var hMissing = await verifyDb.SoaHeaders.FirstAsync(x => x.Id == missingFileId);

            Assert.Equal(SoaStatus.CleanedUp, hOld.Status);
            Assert.Equal(now, hOld.DeletedDate);
            Assert.Equal(SoaStatus.Sent, hRecent.Status);
            Assert.Null(hRecent.DeletedDate);
            Assert.Equal(SoaStatus.CleanedUp, hMissing.Status);
            Assert.Equal(now, hMissing.DeletedDate);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
