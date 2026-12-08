using System.Net;
using FikenHjelper.Core.Fiken;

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
