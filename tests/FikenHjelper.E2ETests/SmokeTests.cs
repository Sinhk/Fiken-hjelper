using FikenHjelper.Core.Budgeting;
using FikenHjelper.E2ETests.Infrastructure;
using Microsoft.Playwright;

namespace FikenHjelper.E2ETests;

[Trait("Category", "E2E")]
public sealed class SmokeTests(PlaywrightFixture fixture) : IClassFixture<PlaywrightFixture>
{
    [Fact]
    public async Task Forsiden_laster_og_viser_tilkoblet_foretak()
    {
        await using var page = await fixture.NewPageAsync();

        await page.GotoAsync("/");

        await Assertions.Expect(page.Page.Locator("h1")).ToContainTextAsync("Fiken-hjelper");
        // Fiken regnes som tilkoblet og testforetaket er valgt, uten innlogging.
        await Assertions.Expect(page.Page.Locator(".fh-kpi", new() { HasText = "Standard foretak" }))
            .ToContainTextAsync(FakeFikenClient.DefaultSlug);
        Assert.Empty(fixture.Fiken.WriteCalls);
    }

    [Fact]
    public async Task Budsjett_viser_data_fra_falsk_fiken_og_er_interaktiv()
    {
        var year = DateTime.Today.Year;
        await fixture.App.SeedBudgetsAsync(new BudgetData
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
        await using var page = await fixture.NewPageAsync();

        await page.GotoAsync("/budsjett");

        var table = page.Page.Locator(".budget-table");
        await Assertions.Expect(table).ToContainTextAsync("Sommerleir");
        // Sommerleir: 50 000 inntekt - 18 000 kostnad = 32 000 kr i regnskapet (se FakeFikenClient).
        await Assertions.Expect(table.Locator("tr", new() { HasText = "Sommerleir" }).First).ToContainTextAsync("32");

        // Bevis på interaktivitet: å utvide en post krever en rundtur til Blazor-kretsen på serveren.
        var toggle = table.GetByRole(AriaRole.Button, new() { Name = "Sommerleir" });
        await toggle.ClickAsync();
        await Assertions.Expect(toggle).ToHaveAttributeAsync("aria-expanded", "true");
        await Assertions.Expect(table.Locator(".budget-detail")).ToContainTextAsync("Sommerleir");

        Assert.True(fixture.Fiken.CallCount(nameof(FakeFikenClient.GetJournalEntriesAsync)) > 0);
        Assert.Empty(fixture.Fiken.WriteCalls);
    }
}
