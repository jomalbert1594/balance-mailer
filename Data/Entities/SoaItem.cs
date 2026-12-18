namespace BalanceEmailer.Data.Entities;

/// <summary>
/// Individual open invoice line item associated with a <see cref="SoaHeader"/>.
/// </summary>
public sealed class SoaItem
{
    public int Id { get; set; }
    public string OrderNo { get; set; } = string.Empty;
    public DateOnly DeliveryDate { get; set; }
    public DateOnly DueDate { get; set; }
    public string Status { get; set; } = string.Empty;
    public decimal TotalAmount { get; set; }
    public decimal Balance { get; set; }
    public int SoaHeaderId { get; set; }

    public SoaHeader? Header { get; set; }
}
