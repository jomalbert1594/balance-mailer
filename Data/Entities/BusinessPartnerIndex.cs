namespace BalanceEmailer.Data.Entities;

/// <summary>
/// Tracks compile and email cooldown timestamps per Business Partner and database.
/// </summary>
public sealed class BusinessPartnerIndex
{
    public string CardCode { get; set; } = string.Empty;
    public string DatabaseName { get; set; } = string.Empty;
    public DateTime LastTracked { get; set; }
    public DateTime? LastSent { get; set; }
}
