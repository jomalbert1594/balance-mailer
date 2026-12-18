using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using BalanceEmailer.Options;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BalanceEmailer.Services;

/// <summary>
/// SAP B1 Service Layer client supporting separate v1/v2 sessions or unified v2,
/// automatic 401 re-authentication, and OData nextLink pagination.
/// </summary>
public sealed class SapServiceLayerClient : ISapServiceLayerClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly IOptions<CoreOptions> _coreOptions;
    private readonly IOptions<SapOptions> _sapOptions;
    private readonly ILogger<SapServiceLayerClient> _logger;
    private readonly Func<CookieContainer, HttpMessageHandler>? _handlerFactory;

    public SapServiceLayerClient(
        IOptions<CoreOptions> coreOptions,
        IOptions<SapOptions> sapOptions,
        ILogger<SapServiceLayerClient> logger)
        : this(coreOptions, sapOptions, logger, null)
    {
    }

    internal SapServiceLayerClient(
        IOptions<CoreOptions> coreOptions,
        IOptions<SapOptions> sapOptions,
        ILogger<SapServiceLayerClient> logger,
        Func<CookieContainer, HttpMessageHandler>? handlerFactory)
    {
        _coreOptions = coreOptions;
        _sapOptions = sapOptions;
        _logger = logger;
        _handlerFactory = handlerFactory;
    }

    public async Task<ISapSession> CreateSessionAsync(string companyDb, CancellationToken cancellationToken)
    {
        var baseUrl = _coreOptions.Value.SapBaseUrl?.TrimEnd('/');
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            throw new InvalidOperationException("SapBaseUrl is not configured.");
        }

        var session = new SapSession(
            new Uri(baseUrl + "/", UriKind.Absolute),
            companyDb,
            _sapOptions.Value,
            _logger,
            _handlerFactory);

        await session.LoginAllAsync(cancellationToken);
        return session;
    }

    private sealed class SapSession : ISapSession
    {
        private readonly string _companyDb;
        private readonly SapOptions _sapOptions;
        private readonly ILogger _logger;
        private readonly HttpClient _v2Client;
        private readonly HttpClient _v1Client;
        private readonly string _entityPrefix;
        private bool _disposed;

        public SapSession(
            Uri baseUri,
            string companyDb,
            SapOptions sapOptions,
            ILogger logger,
            Func<CookieContainer, HttpMessageHandler>? handlerFactory)
        {
            _companyDb = companyDb;
            _sapOptions = sapOptions;
            _logger = logger;

            _v2Client = CreateClient(baseUri, sapOptions, handlerFactory);
            if (sapOptions.UseUnifiedV2)
            {
                _v1Client = _v2Client;
                _entityPrefix = "/b1s/v2";
            }
            else
            {
                _v1Client = CreateClient(baseUri, sapOptions, handlerFactory);
                _entityPrefix = "/b1s/v1";
            }
        }

        public async Task LoginAllAsync(CancellationToken cancellationToken)
        {
            await LoginClientAsync(_v2Client, "/b1s/v2/Login", cancellationToken);
            if (!ReferenceEquals(_v1Client, _v2Client))
            {
                await LoginClientAsync(_v1Client, "/b1s/v1/Login", cancellationToken);
            }
        }

        public async Task<SapCompanyAdminInfo> GetCompanyAdminInfoAsync(CancellationToken cancellationToken)
        {
            const string withSelect = "/b1s/v2/CompanyService_GetAdminInfo?$select=CompanyName,Address,PhoneNumber1,PhoneNumber2";
            const string withoutSelect = "/b1s/v2/CompanyService_GetAdminInfo";

            using var response = await SendWithReauthAsync(
                _v2Client,
                "/b1s/v2/Login",
                () => new HttpRequestMessage(HttpMethod.Post, withSelect),
                cancellationToken);

            if (response.StatusCode == HttpStatusCode.BadRequest)
            {
                _logger.LogDebug("SAP CompanyService_GetAdminInfo rejected $select; retrying without $select for {CompanyDB}.", _companyDb);
                using var fallbackResponse = await SendWithReauthAsync(
                    _v2Client,
                    "/b1s/v2/Login",
                    () => new HttpRequestMessage(HttpMethod.Post, withoutSelect),
                    cancellationToken);

                fallbackResponse.EnsureSuccessStatusCode();
                return await ReadRequiredJsonAsync<SapCompanyAdminInfo>(fallbackResponse, cancellationToken);
            }

            response.EnsureSuccessStatusCode();
            return await ReadRequiredJsonAsync<SapCompanyAdminInfo>(response, cancellationToken);
        }

        public async Task<SapHouseBankAccount?> GetHouseBankAccountAsync(string bankAccountNo, CancellationToken cancellationToken)
        {
            var escaped = EscapeODataString(bankAccountNo);
            var uri = $"{_entityPrefix}/HouseBankAccounts?$select=AccNo,Branch,AccountName,BankCode&$filter=AccNo eq '{escaped}'";
            using var response = await SendWithReauthAsync(
                _v1Client,
                $"{_entityPrefix}/Login",
                () => new HttpRequestMessage(HttpMethod.Get, uri),
                cancellationToken);

            response.EnsureSuccessStatusCode();
            var page = await response.Content.ReadFromJsonAsync<SapODataCollectionResponse<SapHouseBankAccount>>(JsonOptions, cancellationToken);
            return page?.Value.FirstOrDefault();
        }

        public async Task<SapBank?> GetBankAsync(string bankCode, CancellationToken cancellationToken)
        {
            var escaped = EscapeODataString(bankCode);
            var uri = $"{_entityPrefix}/Banks?$select=BankCode,BankName&$filter=BankCode eq '{escaped}'";
            using var response = await SendWithReauthAsync(
                _v1Client,
                $"{_entityPrefix}/Login",
                () => new HttpRequestMessage(HttpMethod.Get, uri),
                cancellationToken);

            response.EnsureSuccessStatusCode();
            var page = await response.Content.ReadFromJsonAsync<SapODataCollectionResponse<SapBank>>(JsonOptions, cancellationToken);
            return page?.Value.FirstOrDefault();
        }

        public async Task<SapBusinessPartner?> GetBusinessPartnerAsync(string cardCode, CancellationToken cancellationToken)
        {
            var escapedKey = Uri.EscapeDataString(EscapeODataString(cardCode));
            var uri = $"{_entityPrefix}/BusinessPartners('{escapedKey}')?$select=CardCode,CardName,CurrentAccountBalance,EmailAddress,Address,Phone1,Cellular,CardType,PayTermsGrpCode";
            using var response = await SendWithReauthAsync(
                _v1Client,
                $"{_entityPrefix}/Login",
                () => new HttpRequestMessage(HttpMethod.Get, uri),
                cancellationToken);

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<SapBusinessPartner>(JsonOptions, cancellationToken);
        }

        public async IAsyncEnumerable<IReadOnlyList<SapBusinessPartner>> GetBusinessPartnersAsync(
            int batchSize,
            IReadOnlyCollection<int> excludedPayTermsGrpCodes,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var filter = "CurrentAccountBalance gt 0 and CardType eq 'cCustomer'";
            if (excludedPayTermsGrpCodes.Count > 0)
            {
                var exclusions = string.Join(" and ", excludedPayTermsGrpCodes.Select(c => $"PayTermsGrpCode ne {c}"));
                filter = $"{filter} and {exclusions}";
            }

            var initialUri = $"{_entityPrefix}/BusinessPartners?$filter={Uri.EscapeDataString(filter)}&$select=CardCode,CardName,CurrentAccountBalance,EmailAddress,Address,Phone1,Cellular,CardType,PayTermsGrpCode";

            await foreach (var page in PaginateAsync<SapBusinessPartner>(initialUri, batchSize, cancellationToken))
            {
                yield return page;
            }
        }

        public async IAsyncEnumerable<IReadOnlyList<SapInvoice>> GetOpenInvoicesAsync(
            string cardCode,
            int batchSize,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var escaped = EscapeODataString(cardCode);
            var filter = $"DocumentStatus eq 'bost_Open' and CardCode eq '{escaped}'";
            var initialUri = $"{_entityPrefix}/Invoices?$filter={Uri.EscapeDataString(filter)}&$select=DocEntry,DocNum,CardCode,DocDate,DocDueDate,DocumentStatus,DocTotal,PaidToDate";

            await foreach (var page in PaginateAsync<SapInvoice>(initialUri, batchSize, cancellationToken))
            {
                yield return page;
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;

            try
            {
                await TryLogoutAsync(_v1Client, $"{_entityPrefix}/Logout");
                if (!ReferenceEquals(_v1Client, _v2Client))
                {
                    await TryLogoutAsync(_v2Client, "/b1s/v2/Logout");
                }
            }
            finally
            {
                _v1Client.Dispose();
                if (!ReferenceEquals(_v1Client, _v2Client))
                {
                    _v2Client.Dispose();
                }
            }
        }

        private async IAsyncEnumerable<IReadOnlyList<T>> PaginateAsync<T>(
            string initialUri,
            int batchSize,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            string? nextUri = initialUri;
            var pageSize = Math.Max(1, batchSize);

            while (!string.IsNullOrWhiteSpace(nextUri))
            {
                var currentUri = ResolveNextLink(nextUri);
                using var response = await SendWithReauthAsync(
                    _v1Client,
                    $"{_entityPrefix}/Login",
                    () =>
                    {
                        var req = new HttpRequestMessage(HttpMethod.Get, currentUri);
                        req.Headers.TryAddWithoutValidation("Prefer", $"odata.maxpagesize={pageSize}");
                        return req;
                    },
                    cancellationToken);

                response.EnsureSuccessStatusCode();
                var payload = await response.Content.ReadFromJsonAsync<SapODataCollectionResponse<T>>(JsonOptions, cancellationToken);
                if (payload is null)
                {
                    yield break;
                }

                if (payload.Value.Count > 0)
                {
                    yield return payload.Value;
                }

                nextUri = payload.NextLink;
            }
        }

        private string ResolveNextLink(string nextLink)
        {
            if (nextLink.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                nextLink.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                nextLink.StartsWith("/b1s/", StringComparison.OrdinalIgnoreCase))
            {
                return nextLink;
            }

            return $"{_entityPrefix}/{nextLink.TrimStart('/')}";
        }

        private async Task<HttpResponseMessage> SendWithReauthAsync(
            HttpClient client,
            string loginEndpoint,
            Func<HttpRequestMessage> requestFactory,
            CancellationToken cancellationToken)
        {
            using var firstRequest = requestFactory();
            var response = await client.SendAsync(firstRequest, cancellationToken);

            if (response.StatusCode != HttpStatusCode.Unauthorized)
            {
                return response;
            }

            response.Dispose();
            _logger.LogWarning("SAP Service Layer returned 401 for {CompanyDB}; re-authenticating and retrying once.", _companyDb);

            await LoginClientAsync(client, loginEndpoint, cancellationToken);

            using var retryRequest = requestFactory();
            return await client.SendAsync(retryRequest, cancellationToken);
        }

        private async Task LoginClientAsync(HttpClient client, string loginEndpoint, CancellationToken cancellationToken)
        {
            var body = new SapLoginRequest(_companyDb, _sapOptions.Username, _sapOptions.Password);
            using var response = await client.PostAsJsonAsync(loginEndpoint, body, JsonOptions, cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                var errorBody = await response.Content.ReadAsStringAsync(cancellationToken);
                throw new HttpRequestException(
                    $"SAP Login failed at {loginEndpoint} for database '{_companyDb}' with status {(int)response.StatusCode}: {errorBody}",
                    null,
                    response.StatusCode);
            }
        }

        private async Task TryLogoutAsync(HttpClient client, string logoutEndpoint)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                using var response = await client.PostAsync(logoutEndpoint, content: null, cts.Token);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "SAP Logout failed for {CompanyDB} at {Endpoint}.", _companyDb, logoutEndpoint);
            }
        }

        private static async Task<T> ReadRequiredJsonAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
        {
            var value = await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken);
            return value ?? throw new InvalidOperationException($"SAP Service Layer returned an empty response body for {typeof(T).Name}.");
        }

        private static string EscapeODataString(string value) => value.Replace("'", "''");

        private static HttpClient CreateClient(
            Uri baseUri,
            SapOptions sapOptions,
            Func<CookieContainer, HttpMessageHandler>? handlerFactory)
        {
            var cookies = new CookieContainer();
            HttpMessageHandler handler;
            if (handlerFactory is not null)
            {
                handler = handlerFactory(cookies);
            }
            else
            {
                var httpHandler = new HttpClientHandler
                {
                    CookieContainer = cookies,
                    UseCookies = true
                };

                if (sapOptions.IgnoreSslErrors)
                {
                    httpHandler.ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
                }

                handler = httpHandler;
            }

            return new HttpClient(handler, disposeHandler: true)
            {
                BaseAddress = baseUri,
                Timeout = TimeSpan.FromSeconds(100)
            };
        }
    }
}
