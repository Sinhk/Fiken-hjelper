using System.Net;
using FikenHjelper.Core.Config;
using FikenHjelper.Core.Fiken;
using FikenHjelper.Mcp;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace FikenHjelper.Tests;

public sealed class FikenCompanyGuardTests
{
    private const string TestSlug = "testforetak-900001";

    private static HttpClient CreateClient(string? allowed, List<string> forwarded)
    {
        var inner = new StubHttpHandler((req, _) =>
        {
            forwarded.Add(req.RequestUri!.PathAndQuery);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });
        var guard = new FikenCompanyGuardHandler(new FikenCompanyAllowList(allowed)) { InnerHandler = inner };
        return new HttpClient(guard) { BaseAddress = new Uri(FikenClient.DefaultBaseAddress) };
    }

    [Fact]
    public async Task AllowedCompany_IsForwarded()
    {
        var forwarded = new List<string>();
        using var client = CreateClient($" {TestSlug} , annet-foretak", forwarded);

        using var res = await client.GetAsync($"companies/{TestSlug}/contacts", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Single(forwarded);
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("POST")]
    [InlineData("DELETE")]
    public async Task OtherCompany_IsBlockedBeforeSending(string method)
    {
        var forwarded = new List<string>();
        using var client = CreateClient(TestSlug, forwarded);

        using var req = new HttpRequestMessage(new HttpMethod(method), "companies/ekte-foretak/invoices/drafts");
        var ex = await Assert.ThrowsAsync<FikenApiException>(() => client.SendAsync(req, TestContext.Current.CancellationToken));

        Assert.Equal(HttpStatusCode.Forbidden, ex.StatusCode);
        Assert.Contains("ekte-foretak", ex.UserMessage);
        Assert.Empty(forwarded);
    }

    [Fact]
    public async Task CompanyList_IsAlwaysAllowed()
    {
        var forwarded = new List<string>();
        using var client = CreateClient(TestSlug, forwarded);

        using var res = await client.GetAsync("companies?page=0", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Single(forwarded);
    }

    [Fact]
    public async Task EmptyAllowList_DoesNotRestrict()
    {
        var forwarded = new List<string>();
        using var client = CreateClient("  ", forwarded);

        using var res = await client.GetAsync("companies/hvilket-som-helst/contacts", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.False(new FikenCompanyAllowList(null).IsRestricted);
    }
}

public sealed class FikenCompanyGuardRegistrationTests
{
    private const string Allowed = "testforetak-900001";
    private const string Blocked = "ekte-foretak";

    private static StubHttpHandler CreateStub(List<string> forwarded) => new((req, _) =>
    {
        forwarded.Add(req.RequestUri!.AbsolutePath);
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("[]", System.Text.Encoding.UTF8, "application/json")
        });
    });

    private static async Task AssertGuardedAsync(IFikenClient client, List<string> forwarded)
    {
        var ct = TestContext.Current.CancellationToken;

        await client.GetProjectsAsync(Allowed, ct: ct);
        Assert.Single(forwarded);

        var ex = await Assert.ThrowsAsync<FikenApiException>(() => client.GetProjectsAsync(Blocked, ct: ct));
        Assert.Equal(HttpStatusCode.Forbidden, ex.StatusCode);
        Assert.Single(forwarded);
    }

    [Fact]
    public async Task WebRegistration_BlocksOtherCompanies()
    {
        var forwarded = new List<string>();
        var services = new ServiceCollection();
        var dataDir = Path.Combine(Path.GetTempPath(), "fh-guard-" + Guid.NewGuid().ToString("N"));
        services.AddSingleton<ILocalConfigStore>(new LocalConfigStore(new AppSettingsDefaults(FikenApiToken: "test-token"), dataDir));
        services.AddSingleton(new FikenCompanyAllowList(Allowed));
        services.AddFikenApiClient().ConfigurePrimaryHttpMessageHandler(() => CreateStub(forwarded));

        await using var sp = services.BuildServiceProvider();
        await AssertGuardedAsync(sp.GetRequiredService<IFikenClient>(), forwarded);
    }

    [Fact]
    public async Task McpRegistration_ReadsAllowListFromConfiguration()
    {
        var forwarded = new List<string>();
        var dataDir = Path.Combine(Path.GetTempPath(), "fh-guard-" + Guid.NewGuid().ToString("N"));
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Fiken:ApiToken"] = "test-token",
                ["Fiken:AllowedCompanySlugs"] = Allowed,
                ["FikenHjelper:DataDirectory"] = dataDir
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddFikenHjelperMcp(configuration);
        services.AddHttpClient<FikenClient>().ConfigurePrimaryHttpMessageHandler(() => CreateStub(forwarded));

        await using var sp = services.BuildServiceProvider();
        await AssertGuardedAsync(sp.GetRequiredService<IFikenClient>(), forwarded);
    }
}
