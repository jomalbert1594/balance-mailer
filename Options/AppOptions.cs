namespace BalanceEmailer.Options;

/// <summary>
/// Core top-level application settings bound from root configuration.
/// </summary>
public sealed class CoreOptions
{
    public string SapBaseUrl { get; set; } = string.Empty;
    public int SendDaysBefore { get; set; } = 2;
    public int ResendDays { get; set; } = 7;
    public int MaxRetryCount { get; set; } = 3;
    public int CleanupRetentionDays { get; set; } = 0;
    public string TriggerApiKey { get; set; } = string.Empty;
}

/// <summary>
/// SAP Service Layer authentication and query behavior options ("Sap" section).
/// </summary>
public sealed class SapOptions
{
    public const string SectionName = "Sap";

    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public bool UseUnifiedV2 { get; set; } = false;
    public bool IgnoreSslErrors { get; set; } = false;
    public List<int> ExcludedPayTermsGrpCodes { get; set; } = [];
}

/// <summary>
/// Safety and testing overrides ("Safety" section).
/// </summary>
public sealed class SafetyOptions
{
    public const string SectionName = "Safety";

    public bool DryRun { get; set; } = false;
    public string? TestRecipientEmail { get; set; }
}

/// <summary>
/// Email subject, body, and attachment filename templates ("EmailTemplateOptions" section).
/// </summary>
public sealed class EmailTemplateOptions
{
    public const string SectionName = "EmailTemplateOptions";

    public string SubjectTemplate { get; set; } = "Statement of Account - {CompanyName} ({DateIssued:yyyy-MM-dd})";
    public string BodyTemplate { get; set; } = "Dear {CustomerName},\n\nPlease find attached your Statement of Account.\n\nTotal Due: {TotalDue:N2}\nTotal Balance: {TotalBalance:N2}";
    public string AttachmentFileNameTemplate { get; set; } = "SOA_{CustomerName}_{DateIssued:yyyy-MM-dd}.pdf";
}

/// <summary>
/// Batch size and polling interval settings for the 4 background tasks ("TaskOptions" section).
/// </summary>
public sealed class TaskOptions
{
    public const string SectionName = "TaskOptions";

    public CompileTaskOptions Compile { get; set; } = new();
    public RenderTaskOptions Render { get; set; } = new();
    public SenderTaskOptions Sender { get; set; } = new();
    public CleanupTaskOptions Cleanup { get; set; } = new();
}

public sealed class CompileTaskOptions
{
    public int BatchSize { get; set; } = 20;
    public int InvoiceBatch { get; set; } = 20;
}

public sealed class RenderTaskOptions
{
    public int BatchSize { get; set; } = 20;
    public int PollingPeriodMin { get; set; } = 60;
}

public sealed class SenderTaskOptions
{
    public int BatchSize { get; set; } = 20;
}

public sealed class CleanupTaskOptions
{
    public int BatchSize { get; set; } = 20;
    public int PollingPeriodMin { get; set; } = 60;
}

/// <summary>
/// Per-database SMTP connection and throttle settings.
/// </summary>
public sealed class DatabaseSmtpOptions
{
    public string Host { get; set; } = string.Empty;
    public int Port { get; set; } = 587;
    public bool UseSsl { get; set; } = false;
    public bool StartTls { get; set; } = true;
    public int DelayBetweenEmailsMs { get; set; } = 200;
    public string? FromDisplayName { get; set; }
    public string? ReplyTo { get; set; }
    public List<string> CcEmails { get; set; } = [];
}

/// <summary>
/// Per-database settings ("DatabaseOptions" dictionary values).
/// </summary>
public sealed class DatabaseConfig
{
    public string Database { get; set; } = string.Empty;
    public string Directory { get; set; } = string.Empty;
    public string EmailEnvVar { get; set; } = string.Empty;
    public string PasswordEnvVar { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public DatabaseSmtpOptions Smtp { get; set; } = new();
    public string SenderId { get; set; } = string.Empty;
    public string BankAccountNo { get; set; } = string.Empty;
}

/// <summary>
/// Dictionary keyed by logical database name so each database owns its directory,
/// SMTP server settings, and environment-variable-backed credentials.
/// </summary>
public sealed class DatabaseOptions : Dictionary<string, DatabaseConfig>
{
    public const string SectionName = "DatabaseOptions";

    public DatabaseOptions() : base(StringComparer.OrdinalIgnoreCase)
    {
    }
}
