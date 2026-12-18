using System.Net;
using System.Net.Http.Json;
using BalanceEmailer.Options;
using BalanceEmailer.Triggers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace BalanceEmailer.Tests;

public sealed class TriggerEndpointAndConfigTests
{
    [Fact]
    public async Task BoundedChannel_DeduplicatesOverlappingTriggers()
    {
        var compileChannel = new CompileTriggerChannel();
        var now = DateTime.UtcNow;

        Assert.True(compileChannel.TryTrigger(new CompileTrigger(CompileMode.Overdue, now)));
        Assert.False(compileChannel.TryTrigger(new CompileTrigger(CompileMode.NearingDue, now)));

        await using var enumerator = compileChannel.ReadAllAsync(CancellationToken.None).GetAsyncEnumerator();
        Assert.True(await enumerator.MoveNextAsync());
        Assert.Equal(CompileMode.Overdue, enumerator.Current.Mode);

        var sendChannel = new SendTriggerChannel();
        Assert.True(sendChannel.TryTrigger(new SendTrigger(now)));
        Assert.False(sendChannel.TryTrigger(new SendTrigger(now)));
    }

    [Fact]
    public void DatabaseOptions_BindsPasswordFromEnvironmentStyleKey()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DatabaseOptions:DB_A:Database"] = "COMPANY_A",
                ["DatabaseOptions:DB_A:Directory"] = "out/a",
                ["DatabaseOptions:DB_A:Email"] = "a@example.com",
                ["DatabaseOptions:DB_A:Password"] = "",
                ["DatabaseOptions:DB_A:SenderId"] = "COMP_A",
                ["DatabaseOptions:DB_A:BankAccountNo"] = "111"
            })
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DatabaseOptions:DB_A:Password"] = "secret-from-env"
            })
            .Build();

        var services = new ServiceCollection();
        services.Configure<DatabaseOptions>(config.GetSection(DatabaseOptions.SectionName));
        using var provider = services.BuildServiceProvider();

        var options = provider.GetRequiredService<IOptions<DatabaseOptions>>().Value;
        Assert.True(options.TryGetValue("DB_A", out var dbA));
        Assert.Equal("COMPANY_A", dbA.Database);
        Assert.Equal("secret-from-env", dbA.Password);
        Assert.Equal("COMP_A", dbA.SenderId);
        Assert.Equal("111", dbA.BankAccountNo);
    }

    [Fact]
    public async Task TriggerEndpoints_RequireValidApiKey_AndQueueTriggers()
    {
        await using var factory = new TestApiFactory("test-secret-key");
        using var client = factory.CreateClient();

        var health = await client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);

        var missingKey = await client.PostAsync("/api/triggers/compile?mode=Overdue", null);
        Assert.Equal(HttpStatusCode.Unauthorized, missingKey.StatusCode);

        using var wrongReq = new HttpRequestMessage(HttpMethod.Post, "/api/triggers/send");
        wrongReq.Headers.Add("X-Api-Key", "wrong-key");
        var wrongKey = await client.SendAsync(wrongReq);
        Assert.Equal(HttpStatusCode.Unauthorized, wrongKey.StatusCode);

        using var compileReq = new HttpRequestMessage(HttpMethod.Post, "/api/triggers/compile?mode=Overdue");
        compileReq.Headers.Add("X-Api-Key", "test-secret-key");
        var compileResp = await client.SendAsync(compileReq);
        Assert.Equal(HttpStatusCode.Accepted, compileResp.StatusCode);

        var compileBody = await compileResp.Content.ReadFromJsonAsync<CompileResponse>();
        Assert.NotNull(compileBody);
        Assert.True(compileBody.Queued);
        Assert.Equal("Overdue", compileBody.Mode);

        using var sendReq = new HttpRequestMessage(HttpMethod.Post, "/api/triggers/send");
        sendReq.Headers.Add("X-Api-Key", "test-secret-key");
        var sendResp = await client.SendAsync(sendReq);
        Assert.Equal(HttpStatusCode.Accepted, sendResp.StatusCode);
    }

    private sealed record CompileResponse(bool Queued, string Mode);

    private sealed class TestApiFactory : WebApplicationFactory<Program>
    {
        private readonly string _apiKey;
        public TestApiFactory(string apiKey) => _apiKey = apiKey;

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("TriggerApiKey", _apiKey);
            builder.UseSetting("AutoMigrate", "false");
            builder.ConfigureServices(services =>
            {
                // Disable background workers during API filter tests so channels are not drained mid-assertion.
                var hostedServices = services.Where(d => d.ServiceType == typeof(IHostedService)).ToList();
                foreach (var descriptor in hostedServices)
                {
                    services.Remove(descriptor);
                }
            });
        }
    }
}
