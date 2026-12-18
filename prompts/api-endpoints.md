# API ENDPOINTS

All Emailer API endpoints are protected with an `X-Api-Key` header check (validated against `TriggerApiKey` from environment variables) and/or localhost-only binding. Unauthorized requests return `401 Unauthorized`.

## Endpoints

### 1. Trigger Batch Compile (`POST /api/triggers/compile`)
Invoked by a host CRON job to enqueue a batch compilation run across all configured databases in `DatabaseOptions`.
- **Request Body**:
  ```json
  {
    "soaType": "NearingDue | Overdue | Both"
  }
  ```
- **Behavior**: Writes a `CompileTrigger` token to `CompileChannel` (`Capacity = 1`, `BoundedChannelFullMode.DropWrite`).
- **Responses**:
  - `202 Accepted`: Trigger enqueued (or deduplicated by `CompileChannel`).

### 2. Trigger Sender (`POST /api/triggers/send`)
Invoked by a host CRON job to dispatch all `Rendered` SOAs to customer email addresses.
- **Behavior**: Writes a `SendTrigger` token to `SendChannel` (`Capacity = 1`, `BoundedChannelFullMode.DropWrite`).
- **Responses**:
  - `202 Accepted`: Trigger enqueued (or deduplicated by `SendChannel`).

### 3. On-Demand Single Business Partner Compile (`POST /api/soa/compile`)
Compiles an SOA for a single Business Partner on demand, delegating PDF rendering, SMTP delivery, and file cleanup to the normal background pipeline (`Render Task` → `Sender Task` → `Clean Up Task`).
- **Request Body**:
  ```json
  {
    "databaseName": "<DatabaseName>",
    "cardCode": "<CardCode>",
    "soaType": "NearingDue | Overdue | Both"
  }
  ```
  - `soaType` is optional and defaults to `"Both"`.
- **Behavior**:
  1. Validate that `databaseName` exists in `DatabaseOptions`.
  2. Check PostgreSQL for an existing in-flight `SOAHeader` (`DatabaseName == databaseName && CardCode == cardCode && Status IN ('Compiled', 'Rendered')`). If one exists, return `409 Conflict` immediately without querying SAP.
  3. Call the shared single-BP compilation service from [Compile Task](./tasks/compile-task.md), enforcing all `Compile Task` rules (`SendDaysBefore`, `ResendDays`, termed-customer `PayTermsGrpCode` filtering, valid `EmailAddress`, and open invoice eligibility).
  4. Cache company and bank header details per `databaseName` in `IMemoryCache` (short TTL, no Redis needed) to avoid redundant SAP Service Layer calls on repeated requests.
  5. Persist `SOAHeader` (`Status = Compiled`), `SOAItems`, and `BusinessPartnerIndex` in a single transaction, guarded at the database level by the partial unique index on `("DatabaseName", "CardCode") WHERE "Status" IN ('Compiled', 'Rendered')`.
- **Responses**:
  - `202 Accepted`: Compiled and queued for rendering/sending.
    ```json
    {
      "soaHeaderId": 123,
      "databaseName": "<DatabaseName>",
      "cardCode": "<CardCode>",
      "soaType": "Overdue",
      "status": "Compiled",
      "message": "Statement of Account compiled and queued for rendering and delivery."
    }
    ```
  - `409 Conflict` *(already in-flight)*: Returned when an existing `SOAHeader` for `(databaseName, cardCode)` has `Status` in `('Compiled', 'Rendered')` (or if the partial unique index catches a concurrent insert):
    ```json
    {
      "soaHeaderId": 123,
      "status": "Compiled",
      "message": "A Statement of Account for Business Partner '<CardCode>' in '<DatabaseName>' is already queued for delivery (Status: Compiled, Id: 123)."
    }
    ```
  - `409 Conflict` *(cooldown active)*: Returned when `(currentDate - LastSentOrTracked).Days <= ResendDays`:
    ```json
    {
      "message": "Business Partner '<CardCode>' is still within the <ResendDays>-day resend cooldown (LastSent/LastTracked: 2026-12-15)."
    }
    ```
  - `422 Unprocessable Entity` *(not eligible)*: Returned when skipped by `Compile Task` rules (no open invoices matching `SendDaysBefore` / overdue criteria, missing/invalid `EmailAddress`, or non-termed customer).
  - `404 Not Found`: Returned when `databaseName` is not configured in `DatabaseOptions` or `cardCode` does not exist in SAP.
