using System.Text.RegularExpressions;
using FikenHjelper.Core.Grants;
using FikenHjelper.E2ETests.Infrastructure;
using Microsoft.Playwright;

namespace FikenHjelper.E2ETests.Grants;

[Collection(E2ECollection.Name)]
public sealed class GrantEditTests(PlaywrightFixture fixture) : E2ETestBase(fixture)
{
    private static readonly Guid GrantId = Guid.Parse("00000000-0000-0000-0000-0000000900aa");

    private async Task SeedAsync() =>
        await Fixture.App.SeedGrantsAsync(new GrantData
        {
            Grants =
            [
                new Grant
                {
                    Id = GrantId,
                    Name = "Testtilskudd",
                    Grantor = "Eksempelkommune",
                    Kind = GrantKind.Operating,
                    Status = GrantStatus.Granted,
                    GrantedAmount = 10_000m
                }
            ]
        });

    /// <summary>Åpner oversikten og går til tilskuddet via lenken, så nettleserhistorikken har en side å gå tilbake til.</summary>
    private async Task<E2EPage> OpenGrantFromOverviewAsync()
    {
        await SeedAsync();
        var page = await Fixture.NewPageAsync();
        try
        {
            await page.GotoAsync("/tilskudd");
            await page.Page.GetByRole(AriaRole.Link, new() { Name = "Testtilskudd" }).ClickAsync();
            await Assertions.Expect(page.Page).ToHaveURLAsync(new Regex("/tilskudd/" + GrantId + "$"));
            await Assertions.Expect(page.Page.GetByLabel("Navn", new() { Exact = true })).ToHaveValueAsync("Testtilskudd");
            return page;
        }
        catch
        {
            await page.DisposeAsync();
            throw;
        }
    }

    private static async Task MakeDirtyAsync(IPage p)
    {
        await p.GetByLabel("Navn", new() { Exact = true }).FillAsync("Endret navn");
        await p.GetByLabel("Navn", new() { Exact = true }).PressAsync("Tab");
        await Assertions.Expect(p.GetByText("Ulagrede endringer").First).ToBeVisibleAsync();
    }

    [Fact]
    public async Task Ulagrede_endringer_gir_advarsel_nar_man_klikker_en_lenke_i_appen()
    {
        await using var page = await OpenGrantFromOverviewAsync();
        var p = page.Page;
        await MakeDirtyAsync(p);

        await p.GetByRole(AriaRole.Link, new() { Name = "Til oversikten" }).ClickAsync();
        var dialog = p.GetByRole(AriaRole.Dialog);
        await Assertions.Expect(dialog).ToContainTextAsync("Du har endringer som ikke er lagret.");

        await dialog.GetByRole(AriaRole.Button, new() { Name = "Avbryt" }).ClickAsync();
        await Assertions.Expect(dialog).ToBeHiddenAsync();
        await Assertions.Expect(p).ToHaveURLAsync(new Regex("/tilskudd/" + GrantId + "$"));
        await Assertions.Expect(p.GetByLabel("Navn", new() { Exact = true })).ToHaveValueAsync("Endret navn");

        await p.GetByRole(AriaRole.Link, new() { Name = "Til oversikten" }).ClickAsync();
        await p.GetByRole(AriaRole.Dialog).GetByRole(AriaRole.Button, new() { Name = "Ja" }).ClickAsync();
        await Assertions.Expect(p).ToHaveURLAsync(new Regex("/tilskudd$"));
        Assert.Equal("Testtilskudd", Assert.Single((await new JsonGrantStore(Fixture.App.DataDirectory).LoadAsync(TestContext.Current.CancellationToken)).Grants).Name);
    }

    [Fact]
    public async Task Ulagrede_endringer_gir_advarsel_nar_man_klikker_en_lenke_i_menyen()
    {
        await using var page = await OpenGrantFromOverviewAsync();
        var p = page.Page;
        await MakeDirtyAsync(p);

        await p.GetByRole(AriaRole.Link, new() { Name = "Kvalitetssjekk" }).ClickAsync();

        await Assertions.Expect(p.GetByRole(AriaRole.Dialog)).ToContainTextAsync("Du har endringer som ikke er lagret.");
        await Assertions.Expect(p).ToHaveURLAsync(new Regex("/tilskudd/" + GrantId + "$"));
    }

    [Fact]
    public async Task Ulagrede_endringer_gir_advarsel_nar_man_trykker_tilbake_i_nettleseren()
    {
        await using var page = await OpenGrantFromOverviewAsync();
        var p = page.Page;
        await MakeDirtyAsync(p);

        await p.GoBackAsync();

        var dialog = p.GetByRole(AriaRole.Dialog);
        await Assertions.Expect(dialog).ToContainTextAsync("Du har endringer som ikke er lagret.");
        await dialog.GetByRole(AriaRole.Button, new() { Name = "Avbryt" }).ClickAsync();
        await Assertions.Expect(p).ToHaveURLAsync(new Regex("/tilskudd/" + GrantId + "$"));
        await Assertions.Expect(p.GetByLabel("Navn", new() { Exact = true })).ToHaveValueAsync("Endret navn");

        await p.GoBackAsync();
        await p.GetByRole(AriaRole.Dialog).GetByRole(AriaRole.Button, new() { Name = "Ja" }).ClickAsync();
        await Assertions.Expect(p).ToHaveURLAsync(new Regex("/tilskudd$"));
    }

    [Fact]
    public async Task Lenke_uten_ulagrede_endringer_navigerer_uten_advarsel()
    {
        await using var page = await OpenGrantFromOverviewAsync();
        var p = page.Page;

        await p.GetByRole(AriaRole.Link, new() { Name = "Til oversikten" }).ClickAsync();

        await Assertions.Expect(p).ToHaveURLAsync(new Regex("/tilskudd$"));
        await Assertions.Expect(p.GetByRole(AriaRole.Dialog)).ToHaveCountAsync(0);
    }

    [Fact]
    public async Task Excel_eksport_gir_filnedlasting_og_ikke_ruting_i_appen()
    {
        await using var page = await OpenGrantFromOverviewAsync();
        var p = page.Page;

        var download = await p.RunAndWaitForDownloadAsync(
            () => p.GetByRole(AriaRole.Link, new() { Name = "Last ned Excel" }).ClickAsync());

        Assert.EndsWith(".xlsx", download.SuggestedFilename, StringComparison.OrdinalIgnoreCase);
        await Assertions.Expect(p).ToHaveURLAsync(new Regex("/tilskudd/" + GrantId + "$"));
    }
}
