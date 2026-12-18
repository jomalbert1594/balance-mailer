namespace BalanceEmailer.Services;

/// <summary>
/// Factory for authenticated SAP Business One Service Layer sessions per company database.
/// </summary>
public interface ISapServiceLayerClient
{
    Task<ISapSession> CreateSessionAsync(string companyDb, CancellationToken cancellationToken);
}

/// <summary>
/// Authenticated SAP Service Layer session scoped to a single company database run.
/// </summary>
public interface ISapSession : IAsyncDisposable
{
    Task<SapCompanyAdminInfo> GetCompanyAdminInfoAsync(CancellationToken cancellationToken);
    Task<SapHouseBankAccount?> GetHouseBankAccountAsync(string bankAccountNo, CancellationToken cancellationToken);
    Task<SapBank?> GetBankAsync(string bankCode, CancellationToken cancellationToken);
    Task<SapBusinessPartner?> GetBusinessPartnerAsync(string cardCode, CancellationToken cancellationToken);
    IAsyncEnumerable<IReadOnlyList<SapBusinessPartner>> GetBusinessPartnersAsync(
        int batchSize,
        IReadOnlyCollection<int> excludedPayTermsGrpCodes,
        CancellationToken cancellationToken);
    IAsyncEnumerable<IReadOnlyList<SapInvoice>> GetOpenInvoicesAsync(
        string cardCode,
        int batchSize,
        CancellationToken cancellationToken);
}
