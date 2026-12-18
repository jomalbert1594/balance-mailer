namespace BalanceEmailer.Data.Entities;

/// <summary>
/// Canonical lifecycle statuses for <see cref="SoaHeader"/>.
/// </summary>
public static class SoaStatus
{
    public const string Compiled = "Compiled";
    public const string Rendered = "Rendered";
    public const string Sent = "Sent";
    public const string CleanedUp = "CleanedUp";
    public const string Failed = "Failed";
}

/// <summary>
/// Compilation classification for <see cref="SoaHeader.SoaType"/>.
/// </summary>
public static class SoaType
{
    public const string NearingDue = "NearingDue";
    public const string Overdue = "Overdue";
}

/// <summary>
/// Statement of Account header persisted in PostgreSQL and driving the 4-stage pipeline.
/// </summary>
public sealed class SoaHeader
{
    public int Id { get; set; }
    public string DatabaseName { get; set; } = string.Empty;
    public string CompanyName { get; set; } = string.Empty;
    public string CompanyAddress { get; set; } = string.Empty;
    public string BankAccountName { get; set; } = string.Empty;
    public string BankAccountNumber { get; set; } = string.Empty;
    public string BankAddress { get; set; } = string.Empty;
    public string BankName { get; set; } = string.Empty;
    public DateTime DateIssued { get; set; }
    public DateTime CreatedAt { get; set; }
    public string SoaType { get; set; } = Entities.SoaType.Overdue;
    public string CardCode { get; set; } = string.Empty;
    public string CustomerName { get; set; } = string.Empty;
    public string CustomerAddress { get; set; } = string.Empty;
    public string CustomerContactNo { get; set; } = string.Empty;
    public string CustomerEmail { get; set; } = string.Empty;
    public decimal TotalDue { get; set; }
    public decimal TotalBalance { get; set; }
    public string Status { get; set; } = SoaStatus.Compiled;
    public int RetryCount { get; set; }
    public string? LastError { get; set; }
    public DateTime? RenderDate { get; set; }
    public DateTime? SentDate { get; set; }
    public DateTime? FailedDate { get; set; }
    public DateTime? DeletedDate { get; set; }

    public List<SoaItem> Items { get; set; } = [];
}
