# SENDER TASK
- CRON-triggered process through a protected Emailer API endpoint (`X-Api-Key` / localhost-only).
- The API endpoint writes a `SendTrigger` token to a bounded `System.Threading.Channels.Channel<SendTrigger>` (`Capacity = 1`, `BoundedChannelFullMode.DropWrite`), named `SendChannel`.
- The background worker awaits `SendChannel` via `await foreach`.

## Process
1. Wait on `SendChannel` (`await foreach`). When a trigger arrives, start a send run.
2. Loop over each database entry configured in `DatabaseOptions` to get its `Directory`, `Smtp` settings, and resolved email credentials (`EmailEnvVar` and `PasswordEnvVar`) via `IConfiguration` (or post-configured options).
3. Query PostgreSQL in batches (`TaskOptions.Sender.BatchSize`, keyset pagination `Id > lastId`, fresh `IServiceScope` per batch) for `SOAHeader` rows where `DatabaseName == db` and `Status == Rendered` (PostgreSQL is the source of truth, not directory scanning).
4. If eligible rows exist for the database, open one authenticated MailKit `SmtpClient` session using the database entry's `Smtp` settings and resolved email credentials (reconnecting on transient disconnect; respect `Smtp.DelayBetweenEmailsMs` if configured).
5. For each `SOAHeader`:
   - Verify `{Directory}/{Id}.pdf` exists on disk.
   - Build the email using `EmailTemplateOptions` (`SubjectTemplate`, `BodyTemplate`) and attach the PDF using a customer-friendly filename (e.g., `AttachmentFileNameTemplate`: `SOA_{CustomerName}_{DateIssued:yyyy-MM-dd}.pdf`).
   - Respect `Safety.DryRun` and `Safety.TestRecipientEmail` when enabled.
   - Send the email to `CustomerEmail` (or `TestRecipientEmail` when configured).
   - On success, persist in a single DB save/transaction:
     - Set `SOAHeader.Status = Sent` and `SOAHeader.SentDate = now`.
     - Update `BusinessPartnerIndex.LastSent = currentDate` for `(SOAHeader.CardCode, SOAHeader.DatabaseName)`.
   - On failure (missing PDF, invalid email, or SMTP error): increment `RetryCount` and store `LastError`; if `RetryCount >= MaxRetryCount`, set `Status = Failed` and `FailedDate = now` so the failure does not block the rest of the batch.
6. Repeat batches until no `Rendered` rows remain for the current database, close the SMTP session, and proceed to the next database.
