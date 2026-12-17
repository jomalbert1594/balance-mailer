# COMPILE TASK
- CRON-triggered process through a protected Emailer API endpoint (`X-Api-Key` / localhost-only).
- The API endpoint writes a `CompileTrigger` token (specifying `NearingDue`, `Overdue`, or both) to a bounded `System.Threading.Channels.Channel<CompileTrigger>` (`Capacity = 1`, `BoundedChannelFullMode.DropWrite`), named `CompileChannel`.
- The background worker awaits `CompileChannel` via `await foreach` (zero CPU usage when idle; automatically deduplicates overlapping triggers).
  - One token executes one compilation run across configured databases.
- **Reusability**: Encapsulate the per-Business-Partner compilation logic (steps 6–10, including checking for existing in-flight `SOAHeader` rows with `Status IN ('Compiled', 'Rendered')`) in a reusable service method shared between this batch task and the on-demand endpoint in [API Endpoints](../api-endpoints.md).

## Process
1. Iterate over each database entry configured in `DatabaseOptions`.
2. Login to SAP Service Layer (`v2` for company details and `v1` for entities, or unified `v2` if supported by your SAP SL version) and fetch company details (`CompanyService_GetAdminInfo`).
3. Using the database's configured `BankAccountNo`, fetch bank branch details (`HouseBankAccounts`, selecting `BankCode`), then fetch the bank name (`Banks`).
4. Keep the company and bank details in memory as shared header fields for this database run.
5. Paginate `BusinessPartners` (`CurrentAccountBalance gt 0 and CardType eq 'cCustomer'`, termed clients only) in batches using `TaskOptions.Compile.BatchSize` (`Prefer: odata.maxpagesize` and `@odata.nextLink`).
6. For each `BusinessPartner`:
   - Check PostgreSQL for an existing in-flight `SOAHeader` (`DatabaseName == db && CardCode == cardCode && Status IN ('Compiled', 'Rendered')`); if found, skip so no duplicate SOA is queued for rendering/sending.
   - Validate `EmailAddress` (skip and log a warning if missing or invalid so `Render Task` does not generate unsendable PDFs).
   - Look up `BusinessPartnerIndex` by `(CardCode, DatabaseName)`:
     - If existing and `LastSent` is not null: proceed only if `(currentDate - LastSent).Days > ResendDays`.
     - If existing and `LastSent` is null: proceed only if `(currentDate - LastTracked).Days > ResendDays`.
     - If not existing: proceed.
7. Fetch open `Invoices` (`DocumentStatus eq 'bost_Open' and CardCode eq '<CardCode>'`) in batches using `TaskOptions.Compile.InvoiceBatch`.
8. Evaluate due-date eligibility using `SendDaysBefore` from `appsettings.json`:
   - `Overdue` mode: at least one open invoice has `DocDueDate <= currentDate`.
   - `NearingDue` mode: at least one open invoice has `DocDueDate <= currentDate.AddDays(SendDaysBefore)` (and is not yet overdue, or per mode rules).
   - If no open invoice matches the trigger mode, skip this `BusinessPartner`.
9. Compile each open invoice into a `SOAItem`, calculate `TotalDue` (sum of balances where `DueDate <= currentDate`) and `TotalBalance` (sum of all open invoice balances), and construct `SOAHeader` (`CardCode`, `SoaType`, `Status = Compiled`, `CreatedAt = now`).
10. Inside a fresh `IServiceScope` and a **single database transaction per Business Partner**:
    - Insert `SOAHeader` and its `SOAItems`.
    - Upsert `BusinessPartnerIndex`: set `LastTracked = currentDate` and clear `LastSent = null` (or insert a new row with `LastSent = null`).
11. Repeat steps 5–10 until no `BusinessPartners` pages remain, then call SAP `POST /Logout` before moving to the next database.
