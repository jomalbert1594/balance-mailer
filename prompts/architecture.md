# ARCHITECTURE
There is no need to create an n-layer architecture; keep services, EF Core `DbContext`, options, and background workers flat and direct.

## I. TECHNOLOGIES AND LIBRARIES
- ASP.NET Core Web API
- Entity Framework Core (PostgreSQL / Npgsql)
- PostgreSQL
- MailKit (SMTP email delivery)
- RDL-to-PDF rendering (or QuestPDF / direct-to-PDF as a lightweight alternative if RDL adds friction)

## II. BRIEFING
There are 4 background tasks coordinated via `SOAHeader.Status` in PostgreSQL (`Compiled` → `Rendered` → `Sent` → `CleanedUp`, or `Failed` after max retries):
1. **Compile Task**
   - Compiles `SOAHeader` (`Status = Compiled`) and `SOAItem` records per eligible Business Partner.
   - Persists data to PostgreSQL.
2. **Render Task**
   - Renders `Compiled` reports directly from RDL to PDF (with overdue highlighting).
   - Saves PDFs atomically to the database's configured directory and updates `SOAHeader.Status = Rendered`.
3. **Sender Task**
   - Sends `Rendered` PDF reports to the respective customer email addresses via SMTP.
   - Updates `SOAHeader.Status = Sent` and updates `BusinessPartnerIndex.LastSent`.
4. **Clean Up Task**
   - Deletes sent PDF attachment files from the temporary directory on disk.
   - Updates `SOAHeader.Status = CleanedUp` so those records are no longer scanned.

- These tasks should be wrapped in reusable interfaces/services.
  - NOTE: `Compile Task` supports both `NearingDue` and `Overdue` compilation modes.

## III. BEHAVIOR
- Trigger endpoints are invoked via HTTP calls from a local host CRON job.
  - Protect trigger endpoints with an `X-Api-Key` header check (validated against `TriggerApiKey` from environment variables) and/or localhost-only binding.
- **Compile Task**: waits on a bounded `System.Threading.Channels.Channel<CompileTrigger>` (`Capacity = 1`, `BoundedChannelFullMode.DropWrite`) consumed via `await foreach`. The CRON API endpoint writes a trigger token (`NearingDue`, `Overdue`, or both) to start a run.
- **Render Task**: `BackgroundService` using `PeriodicTimer` (configured via `TaskOptions.Render.PollingPeriodMin`) polling PostgreSQL for `SOAHeader` rows with `Status == Compiled`.
- **Sender Task**: waits on a bounded `Channel<SendTrigger>` (`Capacity = 1`, `BoundedChannelFullMode.DropWrite`) consumed via `await foreach`, triggered by a CRON API endpoint. Queries PostgreSQL for `Status == Rendered` (not filesystem scanning).
- **Clean Up Task**: `BackgroundService` using `PeriodicTimer` (configured via `TaskOptions.Cleanup.PollingPeriodMin`) polling PostgreSQL for `SOAHeader` rows with `Status == Sent`.

## IV. BARE-MINIMUM RELIABILITY & IMPLEMENTATION NOTES
- **DI Scoping**: `BackgroundService` instances are singletons; create a fresh `IServiceScope` (`IServiceScopeFactory.CreateScope()`) per batch to resolve scoped `DbContext` instances.
- **Transactional Compile**: Wrap inserting `SOAHeader` + `SOAItems` and upserting `BusinessPartnerIndex.LastTracked` in a single database transaction per Business Partner.
- **SMTP Session Reuse**: Reuse one authenticated MailKit `SmtpClient` session per database batch in `Sender Task` instead of re-authenticating for every email.
- **Safe Rollout**: Support `Safety.DryRun` and `Safety.TestRecipientEmail` in configuration to test the full pipeline before sending to live SAP customer emails.
