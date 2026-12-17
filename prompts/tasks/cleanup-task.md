# CLEAN UP TASK
- Periodic `BackgroundService` using `PeriodicTimer`, configured via `TaskOptions.Cleanup.PollingPeriodMin` in `appsettings.json`.
- Creates a fresh `IServiceScope` per batch for EF Core `DbContext`.
- Deletes sent PDF attachment files from disk (does **not** delete `SOAHeader` database rows) and updates `SOAHeader.Status = CleanedUp`.

## Process
1. Poll PostgreSQL in batches (`TaskOptions.Cleanup.BatchSize`, keyset pagination `Id > lastId`) for `SOAHeader` rows where `Status == Sent` (and `SentDate <= currentDate - CleanupRetentionDays` when `CleanupRetentionDays > 0`).
2. Resolve the PDF path `{Directory}/{Id}.pdf` using the row's `DatabaseName` in `DatabaseOptions`.
3. **Delete the PDF file on disk first** (treating `FileNotFoundException` as already deleted). Do not mark the DB record cleaned up before the file deletion succeeds.
4. Only after the file is confirmed deleted, update `SOAHeader.Status = CleanedUp` and `SOAHeader.DeletedDate = now`, and persist the batch.
5. Repeat batches until no eligible `Sent` rows remain for this polling cycle.
