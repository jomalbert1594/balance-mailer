# CONFIGURATION

## I. ENVIRONMENT VARIABLES
Use standard ASP.NET Core double-underscore (`__`) environment variable binding so secrets stay out of `appsettings.json` and avoid JSON-in-env-var escaping issues:
- **SAP Credentials**:
  - `Sap__Username=<sap-username>`
  - `Sap__Password=<sap-password>`
- **Trigger Endpoint Security**:
  - `TriggerApiKey=<shared-secret>` (validated against `X-Api-Key` header on CRON trigger endpoints)
- **Per-Database Email Credentials**:
  - `<COMPANY_EMAIL_ENV_VAR>=<company-email>`
  - `<COMPANY_PASSWORD_ENV_VAR>=<company-email-password>`
  - Each database entry in `DatabaseOptions` specifies the environment variable names (`EmailEnvVar` and `PasswordEnvVar`) rather than the credential values themselves. Resolve them via `IConfiguration` (supporting both OS environment variables and `dotnet user-secrets`) and validate on startup (`IPostConfigureOptions` + `ValidateOnStart()`).

## II. APPSETTINGS
Declare strongly typed C# options classes bound via `IOptions<T>` so all sections below are deserializable.

- **Core Settings**:
  - `SapBaseUrl`: string (e.g., `"https://sap-server:50000"`)
  - `SendDaysBefore`: int (days before due date to include `NearingDue` invoices)
  - `ResendDays`: int (cooldown days before recompiling/resending to the same Business Partner)
  - `MaxRetryCount`: int (max render/send attempts before marking `SOAHeader.Status = Failed`)
  - `CleanupRetentionDays`: int (default `0` for immediate cleanup after send, or `N` days after `SentDate`)

- **Safety Options** (`Safety`):
  ```json
  {
    "Safety": {
      "DryRun": false,
      "TestRecipientEmail": null
    }
  }
  ```

- **Email Template Options** (`EmailTemplateOptions`):
  ```json
  {
    "EmailTemplateOptions": {
      "SubjectTemplate": "Statement of Account - {CompanyName} ({DateIssued:yyyy-MM-dd})",
      "BodyTemplate": "Dear {CustomerName},\n\nPlease find attached your Statement of Account.\n\nTotal Due: {TotalDue:N2}\nTotal Balance: {TotalBalance:N2}",
      "AttachmentFileNameTemplate": "SOA_{CustomerName}_{DateIssued:yyyy-MM-dd}.pdf"
    }
  }
  ```

- **TaskOptions** (`TaskOptions`):
  - NOTE: `batchSize` means the number of records processed per iteration/page.
  ```json
  {
    "TaskOptions": {
      "Compile": {
        "BatchSize": 20,
        "InvoiceBatch": 20
      },
      "Render": {
        "BatchSize": 20,
        "PollingPeriodMin": 60
      },
      "Sender": {
        "BatchSize": 20
      },
      "Cleanup": {
        "BatchSize": 20,
        "PollingPeriodMin": 60
      }
    }
  }
  ```

- **DatabaseOptions** (`DatabaseOptions`):
  - Dictionary keyed by `<DatabaseName>` so each database owns its directory, SMTP server settings (`Smtp`), email credential variable names (`EmailEnvVar` and `PasswordEnvVar`), sender ID, and bank account in one place.
  - `Smtp` holds non-secret connection settings per database (overridable in development via `appsettings.Development.json` or `DatabaseOptions__<DatabaseName>__Smtp__*` environment variables).
  - Expose only the environment variable *names* (`EmailEnvVar` and `PasswordEnvVar`) in `appsettings.json`; never store actual email addresses or passwords in `appsettings.json`. Resolve both via `IConfiguration` and validate on startup (`IPostConfigureOptions` + `ValidateOnStart()`).
  ```json
  {
    "DatabaseOptions": {
      "<DatabaseName>": {
        "Database": "<COMPANY_DB>",
        "Directory": "path/to/the/directory",
        "EmailEnvVar": "<COMPANY_EMAIL_ENV_VAR>",
        "PasswordEnvVar": "<COMPANY_PASSWORD_ENV_VAR>",
        "Smtp": {
          "Host": "smtp.example.com",
          "Port": 587,
          "UseSsl": false,
          "StartTls": true,
          "DelayBetweenEmailsMs": 200
        },
        "SenderId": "<SMS_SENDER_ID>",
        "BankAccountNo": "<BANK_ACCOUNT_NUMBER>"
      }
    }
  }
  ```
