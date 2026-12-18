using BalanceEmailer.Data;
using BalanceEmailer.Data.Entities;
using BalanceEmailer.Options;
using BalanceEmailer.Services;
using BalanceEmailer.Tasks;
using BalanceEmailer.Triggers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MsOptions = Microsoft.Extensions.Options.Options;

namespace BalanceEmailer.Tests;

public sealed class SenderTaskTests
{
    [Fact]
    public async Task RunAsync_ReusesSmtpSessionPerDatabase_UpdatesSentAndLastSent_AndHandlesMissingPdf()
    {
        using var testDb = new SqliteTestDb();
        var tempDir = Path.Combine(Path.GetTempPath(), $"soa-send-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var now = new DateTime(2026, 12, 18, 10, 0, 0, DateTimeKind.Utc);
        var timeProvider = new FakeTimeProvider(now);

        try
        {
            int id1, id2, idMissing;
            using (var seedScope = testDb.ScopeFactory.CreateScope())
            {
                var db = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
                var h1 = new SoaHeader
                {
                    DatabaseName = "DB1",
                    CompanyName = "Acme",
                    CardCode = "C1",
                    CustomerName = "Client One",
                    CustomerEmail = "one@example.com",
                    DateIssued = now,
                    CreatedAt = now,
                    TotalDue = 100m,
                    TotalBalance = 150m,
                    Status = SoaStatus.Rendered
                };
                var h2 = new SoaHeader
                {
                    DatabaseName = "DB1",
                    CompanyName = "Acme",
                    CardCode = "C2",
                    CustomerName = "Client:Two",
                    CustomerEmail = "two@example.com",
                    DateIssued = now,
                    CreatedAt = now,
                    TotalDue = 200m,
                    TotalBalance = 200m,
                    Status = SoaStatus.Rendered
                };
                var h3 = new SoaHeader
                {
                    DatabaseName = "DB1",
                    CompanyName = "Acme",
                    CardCode = "C3",
                    CustomerName = "Missing Pdf",
                    CustomerEmail = "missing@example.com",
                    DateIssued = now,
                    CreatedAt = now,
                    Status = SoaStatus.Rendered
                };

                db.SoaHeaders.AddRange(h1, h2, h3);
                db.BusinessPartnerIndices.Add(new BusinessPartnerIndex
                {
                    CardCode = "C1",
                    DatabaseName = "DB1",
                    LastTracked = now.AddDays(-1)
                });
                await db.SaveChangesAsync();
                id1 = h1.Id;
                id2 = h2.Id;
                idMissing = h3.Id;
            }

            await File.WriteAllBytesAsync(Path.Combine(tempDir, $"{id1}.pdf"), "%PDF-1.4"u8.ToArray());
            await File.WriteAllBytesAsync(Path.Combine(tempDir, $"{id2}.pdf"), "%PDF-1.4"u8.ToArray());

            var fakeEmailSender = new FakeEmailSender();
            var dbOptions = new DatabaseOptions
            {
                ["DB1"] = new DatabaseConfig { Database = "SBODEMO", Directory = tempDir, Email = "noreply@acme.com" }
            };

            var task = new SenderTask(
                testDb.ScopeFactory,
                fakeEmailSender,
                MsOptions.Create(new CoreOptions { MaxRetryCount = 1 }),
                MsOptions.Create(new SafetyOptions { DryRun = false }),
                MsOptions.Create(new EmailTemplateOptions()),
                MsOptions.Create(new TaskOptions { Sender = new SenderTaskOptions { BatchSize = 10 } }),
                MsOptions.Create(dbOptions),
                timeProvider,
                NullLogger<SenderTask>.Instance);

            await task.RunAsync(new SendTrigger(now), CancellationToken.None);

            Assert.Equal(1, fakeEmailSender.OpenedSessions);
            Assert.True(fakeEmailSender.LastSession!.Disposed);
            Assert.Equal(2, fakeEmailSender.LastSession.SentMessages.Count);
            Assert.Equal("SOA_Client One_2026-12-18.pdf", fakeEmailSender.LastSession.SentMessages[0].AttachmentName);
            Assert.DoesNotContain(":", fakeEmailSender.LastSession.SentMessages[1].AttachmentName);

            using var verifyScope = testDb.ScopeFactory.CreateScope();
            var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();

            var sent1 = await verifyDb.SoaHeaders.FirstAsync(x => x.Id == id1);
            var sent2 = await verifyDb.SoaHeaders.FirstAsync(x => x.Id == id2);
            var failed3 = await verifyDb.SoaHeaders.FirstAsync(x => x.Id == idMissing);

            Assert.Equal(SoaStatus.Sent, sent1.Status);
            Assert.Equal(now, sent1.SentDate);
            Assert.Equal(SoaStatus.Sent, sent2.Status);
            Assert.Equal(SoaStatus.Failed, failed3.Status);

            var idx1 = await verifyDb.BusinessPartnerIndices.FirstAsync(x => x.CardCode == "C1" && x.DatabaseName == "DB1");
            var idx2 = await verifyDb.BusinessPartnerIndices.FirstAsync(x => x.CardCode == "C2" && x.DatabaseName == "DB1");
            Assert.Equal(now, idx1.LastSent);
            Assert.Equal(now, idx2.LastSent);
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
    public async Task RunAsync_DryRun_DoesNotSendOrMutateDatabase()
    {
        using var testDb = new SqliteTestDb();
        var tempDir = Path.Combine(Path.GetTempPath(), $"soa-dryrun-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var now = new DateTime(2026, 12, 18, 10, 0, 0, DateTimeKind.Utc);

        try
        {
            int id1;
            using (var seedScope = testDb.ScopeFactory.CreateScope())
            {
                var db = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
                var h1 = new SoaHeader
                {
                    DatabaseName = "DB1",
                    CardCode = "C1",
                    CustomerName = "Client One",
                    CustomerEmail = "one@example.com",
                    DateIssued = now,
                    CreatedAt = now,
                    Status = SoaStatus.Rendered
                };
                db.SoaHeaders.Add(h1);
                await db.SaveChangesAsync();
                id1 = h1.Id;
            }

            await File.WriteAllBytesAsync(Path.Combine(tempDir, $"{id1}.pdf"), "%PDF-1.4"u8.ToArray());

            var fakeEmailSender = new FakeEmailSender();
            var task = new SenderTask(
                testDb.ScopeFactory,
                fakeEmailSender,
                MsOptions.Create(new CoreOptions()),
                MsOptions.Create(new SafetyOptions { DryRun = true, TestRecipientEmail = "qa@example.com" }),
                MsOptions.Create(new EmailTemplateOptions()),
                MsOptions.Create(new TaskOptions()),
                MsOptions.Create(new DatabaseOptions { ["DB1"] = new DatabaseConfig { Directory = tempDir } }),
                new FakeTimeProvider(now),
                NullLogger<SenderTask>.Instance);

            await task.RunAsync(new SendTrigger(now), CancellationToken.None);

            Assert.Equal(0, fakeEmailSender.OpenedSessions);

            using var verifyScope = testDb.ScopeFactory.CreateScope();
            var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var header = await verifyDb.SoaHeaders.FirstAsync(x => x.Id == id1);
            Assert.Equal(SoaStatus.Rendered, header.Status);
            Assert.Null(header.SentDate);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private sealed class FakeEmailSender : IEmailSender
    {
        public int OpenedSessions { get; private set; }
        public FakeSmtpSession? LastSession { get; private set; }

        public Task<ISmtpSession> OpenSessionAsync(DatabaseConfig dbConfig, CancellationToken cancellationToken)
        {
            OpenedSessions++;
            LastSession = new FakeSmtpSession();
            return Task.FromResult<ISmtpSession>(LastSession);
        }
    }

    private sealed class FakeSmtpSession : ISmtpSession
    {
        public List<(string Recipient, string Subject, string AttachmentName)> SentMessages { get; } = [];
        public bool Disposed { get; private set; }

        public Task SendAsync(
            string recipientEmail,
            string recipientName,
            string subject,
            string body,
            string attachmentPath,
            string attachmentFileName,
            CancellationToken cancellationToken)
        {
            SentMessages.Add((recipientEmail, subject, attachmentFileName));
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
