using System.Net;
using System.Text;
using BalanceEmailer.Options;
using BalanceEmailer.Services;
using Microsoft.Extensions.Logging.Abstractions;
using MsOptions = Microsoft.Extensions.Options.Options;

namespace BalanceEmailer.Tests;

public sealed class SapServiceLayerClientTests
{
    [Fact]
    public async Task Session_HandlesV1AndV2Login_ReauthOn401_ODataPagination_AndLogout()
    {
        var requests = new List<string>();
        var bpCalls = 0;
        var companyCalls = 0;

        var handler = new StubHttpMessageHandler(req =>
        {
            var pathAndQuery = req.RequestUri!.PathAndQuery;
            requests.Add($"{req.Method} {pathAndQuery}");

            if (pathAndQuery.EndsWith("/Login", StringComparison.Ordinal))
            {
                return JsonResponse(HttpStatusCode.OK, """{"SessionId":"abc"}""");
            }

            if (pathAndQuery.EndsWith("/Logout", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            if (pathAndQuery.Contains("CompanyService_GetAdminInfo", StringComparison.Ordinal))
            {
                companyCalls++;
                if (companyCalls == 1)
                {
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                }

                return JsonResponse(HttpStatusCode.OK, """{"CompanyName":"Test Co","Address":"100 Main"}""");
            }

            if (pathAndQuery.StartsWith("/b1s/v1/BusinessPartners('C1')", StringComparison.Ordinal))
            {
                return JsonResponse(HttpStatusCode.OK, """{"CardCode":"C1","CardName":"One","CurrentAccountBalance":100,"CardType":"cCustomer"}""");
            }

            if (pathAndQuery.StartsWith("/b1s/v1/BusinessPartners('MISSING')", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            if (pathAndQuery.StartsWith("/b1s/v1/BusinessPartners", StringComparison.Ordinal))
            {
                bpCalls++;
                if (bpCalls == 1)
                {
                    return JsonResponse(HttpStatusCode.OK, """
                    {
                      "value": [{"CardCode":"C1","CardName":"One","CurrentAccountBalance":100}],
                      "odata.nextLink": "BusinessPartners?$skip=1"
                    }
                    """);
                }

                return JsonResponse(HttpStatusCode.OK, """
                {
                  "value": [{"CardCode":"C2","CardName":"Two","CurrentAccountBalance":200}]
                }
                """);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var client = new SapServiceLayerClient(
            MsOptions.Create(new CoreOptions { SapBaseUrl = "https://sap.local:50000" }),
            MsOptions.Create(new SapOptions { Username = "mgr", Password = "pw", UseUnifiedV2 = false }),
            NullLogger<SapServiceLayerClient>.Instance,
            _ => handler);

        await using (var session = await client.CreateSessionAsync("SBODEMO", CancellationToken.None))
        {
            var admin = await session.GetCompanyAdminInfoAsync(CancellationToken.None);
            Assert.Equal("Test Co", admin.CompanyName);

            var allPartners = new List<SapBusinessPartner>();
            await foreach (var page in session.GetBusinessPartnersAsync(1, [], CancellationToken.None))
            {
                allPartners.AddRange(page);
            }

            Assert.Equal(2, allPartners.Count);
            Assert.Equal("C1", allPartners[0].CardCode);
            Assert.Equal("C2", allPartners[1].CardCode);

            var singleBp = await session.GetBusinessPartnerAsync("C1", CancellationToken.None);
            Assert.NotNull(singleBp);
            Assert.Equal("One", singleBp.CardName);

            var missingBp = await session.GetBusinessPartnerAsync("MISSING", CancellationToken.None);
            Assert.Null(missingBp);
        }

        Assert.Contains("POST /b1s/v2/Login", requests);
        Assert.Contains("POST /b1s/v1/Login", requests);
        Assert.Equal(2, requests.Count(r => r == "POST /b1s/v2/Login")); // initial + 401 re-login
        Assert.Contains("GET /b1s/v1/BusinessPartners?$skip=1", requests);
        Assert.Contains("POST /b1s/v1/Logout", requests);
        Assert.Contains("POST /b1s/v2/Logout", requests);
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode statusCode, string json) =>
        new(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(_responder(request));
    }
}
