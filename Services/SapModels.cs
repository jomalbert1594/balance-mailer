using System.Text.Json.Serialization;

namespace BalanceEmailer.Services;

public sealed record SapLoginRequest(
    [property: JsonPropertyName("CompanyDB")] string CompanyDb,
    [property: JsonPropertyName("UserName")] string UserName,
    [property: JsonPropertyName("Password")] string Password);

public sealed class SapCompanyAdminInfo
{
    public string CompanyName { get; set; } = string.Empty;
    public string? Address { get; set; }
    public string? PhoneNumber1 { get; set; }
    public string? PhoneNumber2 { get; set; }
}

public sealed class SapBusinessPartner
{
    public string CardCode { get; set; } = string.Empty;
    public string CardName { get; set; } = string.Empty;
    public decimal CurrentAccountBalance { get; set; }
    public string? EmailAddress { get; set; }
    public string? Address { get; set; }
    public string? Phone1 { get; set; }
    public string? Cellular { get; set; }
    public string? CardType { get; set; }
    public int? PayTermsGrpCode { get; set; }
}

public sealed class SapInvoice
{
    public int DocEntry { get; set; }
    public int DocNum { get; set; }
    public string CardCode { get; set; } = string.Empty;
    public string? DocDate { get; set; }
    public string? DocDueDate { get; set; }
    public string DocumentStatus { get; set; } = string.Empty;
    public decimal DocTotal { get; set; }
    public decimal PaidToDate { get; set; }
}

public sealed class SapHouseBankAccount
{
    public string AccNo { get; set; } = string.Empty;
    public string? Branch { get; set; }
    public string? AccountName { get; set; }
    public string? BankCode { get; set; }
}

public sealed class SapBank
{
    public string BankCode { get; set; } = string.Empty;
    public string? BankName { get; set; }
}

/// <summary>
/// OData collection response supporting both v2 (@odata.nextLink) and v1 (odata.nextLink) formats.
/// </summary>
public sealed class SapODataCollectionResponse<T>
{
    [JsonPropertyName("value")]
    public List<T> Value { get; set; } = [];

    [JsonPropertyName("@odata.nextLink")]
    public string? NextLinkV2 { get; set; }

    [JsonPropertyName("odata.nextLink")]
    public string? NextLinkV1 { get; set; }

    [JsonIgnore]
    public string? NextLink => NextLinkV2 ?? NextLinkV1;
}
