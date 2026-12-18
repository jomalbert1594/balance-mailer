# SOA Emailer Module

Automated email dispatch for termed clients with existing balances.

Sends N days before due date (`NearingDue`) or N days after due date (`Overdue`).

The pipeline uses PostgreSQL as the durable state store (`Compiled` → `Rendered` → `Sent` → `CleanedUp` / `Failed`) and in-process .NET primitives (`Channel<T>` and `PeriodicTimer`), requiring no external message broker or cache (no Kafka/Redis).

It also exposes an on-demand endpoint (`POST /api/soa/compile`) to compile a Statement of Account for a specific Business Partner (`CardCode` + `DatabaseName`) using the same `Compile Task` eligibility/cooldown rules, ignoring duplicate in-flight requests (`Compiled` / `Rendered`) with descriptive feedback while background workers handle rendering, sending, and cleanup.

## Documentation
- [Configuration](./configuration.md) — Environment variables and `appsettings.json`
- [API Endpoints](./api-endpoints.md) — CRON triggers and on-demand single-BP SOA compilation
- [SAP API Reference](./sap-api-reference.md) — Service Layer endpoints, auth, and pagination
- [Database Schema](./database-schema.md) — PostgreSQL entities
- [Architecture](./architecture.md) — Tech stack, trigger flow, and reliability notes

### Background Tasks
1. [Compile Task](./tasks/compile-task.md)
2. [Render Task](./tasks/render-task.md)
3. [Sender Task](./tasks/sender-task.md)
4. [Clean Up Task](./tasks/cleanup-task.md)
