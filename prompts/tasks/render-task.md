# RENDER TASK
- Periodic `BackgroundService` using `PeriodicTimer`, configured via `TaskOptions.Render.PollingPeriodMin` in `appsettings.json`.
- Creates a fresh `IServiceScope` per batch for EF Core `DbContext`.

## Process
1. Poll PostgreSQL in batches (`TaskOptions.Render.BatchSize`) for `SOAHeader` rows with `Status == Compiled` (eager-loading `SOAItems`), ordered by `Id` using keyset pagination (`Id > lastId`).
2. Render each `SOAHeader` and its `SOAItems` directly from the RDL report definition to PDF (or via QuestPDF / direct-to-PDF without intermediate Excel generation).
   - Make the text red in the `DueDate` column when `DueDate <= DateIssued` (`DateIssued >= DueDate`).
3. Write the PDF atomically to the `Directory` configured for the row's `DatabaseName` in `DatabaseOptions`:
   - Write to `{Id}.pdf.tmp`, then rename/move to `{Id}.pdf`.
4. Update `SOAHeader`: set `Status = Rendered` and `RenderDate = now`, and persist the update.
5. On rendering error: increment `RetryCount` and store `LastError`. If `RetryCount >= MaxRetryCount`, set `Status = Failed` and `FailedDate = now`, then continue to the next record.
6. Repeat batches until no `Compiled` `SOAHeader` rows remain for this polling cycle.
