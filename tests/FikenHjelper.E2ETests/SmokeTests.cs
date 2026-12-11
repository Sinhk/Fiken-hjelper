using FikenHjelper.Core.Budgeting;
using FikenHjelper.E2ETests.Infrastructure;
using Microsoft.Playwright;

namespace FikenHjelper.E2ETests;

[Collection(E2ECollection.Name)]
public sealed class SmokeTests(PlaywrightFixture fixture) : E2ETestBase(fixture)
{
    [Fact]
    public async Task Forsiden_laster_og_viser_tilkoblet_foretak()
    {
        await using var page = await Fixture.NewPageAsync();

        await page.GotoAsync("/");

        await Assertions.Expect(page.Page.Locator("h1")).ToContainTextAsync("Fiken-hjelper");
        // Fiken regnes som tilkoblet og testforetaket er valgt, uten innlogging.
        await Assertions.Expect(page.Page.Locator(".fh-kpi", new() { HasText = "Standard foretak" }))
            .ToContainTextAsync(FakeFikenClient.DefaultSlug);
        Assert.Empty(Fixture.Fiken.WriteCalls);
    }

    [Fact]
    public async Task Budsjett_viser_data_fra_falsk_fiken_og_er_interaktiv()
    {
        var year = DateTime.Today.Year;
        await Fixture.App.SeedBudgetsAsync(new BudgetData
        {
            Years =
            [
                new BudgetYear
                {
                    Year = year,
                    Lines =
                    [
                        new BudgetLine { Name = "Sommerleir", Amount = 30_000, ProjectIds = [FakeFikenClient.ProjectIds.Sommerleir] },
                        new BudgetLine { Name = "Lederkurs", Amount = 12_000, ProjectIds = [FakeFikenClient.ProjectIds.Lederkurs] }
                    ]
                }
            ]
        });
        await using var page = await Fixture.NewPageAsync();

        await page.GotoAsync("/budsjett");

        var table = page.Page.Locator(".budget-table");
        await Assertions.Expect(table).ToContainTextAsync("Sommerleir");
        // Sommerleir: 50 000 inntekt - 18 000 kostnad = +32 000 kr i regnskapet (se FakeFikenClient).
        // Kolonnene for nyeste år kommer først: post, budsjett, regnskap. Playwright normaliserer hardt mellomrom.
        var sommerleir = table.Locator("tbody > tr", new() { Has = page.Page.GetByRole(AriaRole.Button, new() { Name = "Sommerleir" }) });
        await Assertions.Expect(sommerleir.Locator("td").Nth(1)).ToHaveTextAsync("30 000");
        await Assertions.Expect(sommerleir.Locator("td").Nth(2)).ToHaveTextAsync("32 000");
        // Lederkurs: 24 000 - 9 000 = 15 000, så totalen i bunnen er 47 000.
        await Assertions.Expect(table.Locator("tfoot td").Nth(1)).ToHaveTextAsync("47 000");

        // Bevis på interaktivitet: å utvide en post krever en rundtur til Blazor-kretsen på serveren.
        var toggle = table.GetByRole(AriaRole.Button, new() { Name = "Sommerleir" });
        await toggle.ClickAsync();
        await Assertions.Expect(toggle).ToHaveAttributeAsync("aria-expanded", "true");
        await Assertions.Expect(table.Locator(".budget-detail")).ToContainTextAsync("Sommerleir");

        Assert.True(Fixture.Fiken.CallCount(nameof(FakeFikenClient.GetJournalEntriesAsync)) > 0);
        Assert.Empty(Fixture.Fiken.WriteCalls);
    }

    [Fact]
    public async Task Ukjent_adresse_gir_404_med_siden_Fant_ikke_siden()
    {
        await using var page = await Fixture.NewPageAsync();

        var response = await page.Page.GotoAsync(Fixture.BaseUrl + "/finnes-ikke");

        Assert.Equal(404, response?.Status);
        await Assertions.Expect(page.Page.Locator("h1")).ToContainTextAsync("Fant ikke siden");
    }

    [Fact]
    public async Task Feilsiden_er_statisk_og_menyen_navigerer_videre_til_interaktiv_side()
    {
        await using var page = await Fixture.NewPageAsync();

        var response = await page.Page.GotoAsync(Fixture.BaseUrl + "/Error");

        Assert.NotNull(response);
        Assert.DoesNotContain("\"type\":\"server\"", await response.TextAsync(), StringComparison.Ordinal);
        await Assertions.Expect(page.Page.Locator("h1")).ToContainTextAsync("Det oppstod en feil");
        await page.Page.GetByRole(AriaRole.Link, new() { Name = "Kvalitetssjekk" }).ClickAsync();
        await Assertions.Expect(page.Page).ToHaveURLAsync(new System.Text.RegularExpressions.Regex("/kvalitetssjekk$"));
        await Assertions.Expect(page.Page.Locator("h1")).ToContainTextAsync("Kvalitetssjekk");
        await page.WaitForInteractiveAsync();
    }
}
