using FikenHjelper.Core.Budgeting;
using FikenHjelper.E2ETests.Infrastructure;
using Microsoft.Playwright;

namespace FikenHjelper.E2ETests.Budget;

/// <summary>Regresjonstest for prosjektvelgeren på budsjettposter (Fase 7, PR #40): avhukingen skal følge riktig prosjekt.</summary>
[Collection(E2ECollection.Name)]
public sealed class BudgetProjectPickerTests(PlaywrightFixture fixture) : E2ETestBase(fixture)
{
    private static int Year => DateTime.Today.Year;

    private long ProjectId(string name) => Fixture.Fiken.Projects.Single(p => p.Name == name).ProjectId;

    [Fact]
    public async Task Prosjektvelgeren_huker_av_riktig_rad_nar_et_valg_flyttes_til_valgt_og_lagres_pa_posten()
    {
        PickerAssertions.AddExtraProjects(Fixture.Fiken);
        await Fixture.App.SeedBudgetsAsync(new BudgetData
        {
            Years = [new BudgetYear { Year = Year, Lines = [new BudgetLine { Name = "Arrangementer", Amount = 20_000 }] }]
        });
        await using var page = await Fixture.NewPageAsync();
        var p = page.Page;
        await page.GotoAsync("/budsjett/oppsett");
        var pick = p.GetByRole(AriaRole.Button, new() { Name = "Velg prosjekter for Arrangementer" });
        // Knappen er avslått til prosjektene er hentet fra Fiken.
        await Assertions.Expect(pick).ToBeEnabledAsync();
        await pick.ClickAsync();
        var dialog = p.GetByRole(AriaRole.Dialog);
        await Assertions.Expect(dialog).ToContainTextAsync("Prosjekter for «Arrangementer»");
        // Standard: ingen avsluttede og ingen koblet andre steder. To filterbokser og åtte prosjektrader.
        const int projects = 8;
        const int filters = 2;

        await PickerAssertions.Project(dialog, "Aktivitet Delta").ClickAsync();
        await PickerAssertions.AssertCheckedAsync(dialog, filters, projects, "Aktivitet Delta");

        await PickerAssertions.Project(dialog, "Sommerleir").ClickAsync();
        await PickerAssertions.AssertCheckedAsync(dialog, filters, projects, "Aktivitet Delta", "Sommerleir");

        await PickerAssertions.Project(dialog, "Aktivitet Delta").ClickAsync();
        await PickerAssertions.AssertCheckedAsync(dialog, filters, projects, "Sommerleir");

        await PickerAssertions.Project(dialog, "Aktivitet Beta").ClickAsync();
        await PickerAssertions.AssertCheckedAsync(dialog, filters, projects, "Aktivitet Beta", "Sommerleir");

        await dialog.GetByRole(AriaRole.Button, new() { Name = "Bruk" }).ClickAsync();
        await Assertions.Expect(dialog).ToBeHiddenAsync();
        await Assertions.Expect(p.GetByText("Ulagrede endringer")).ToBeVisibleAsync();
        await p.GetByRole(AriaRole.Button, new() { Name = "Lagre" }).ClickAsync();
        await Assertions.Expect(p.GetByText("Budsjettet er lagret.")).ToBeVisibleAsync();

        var saved = (await new JsonBudgetStore(Fixture.App.DataDirectory).LoadAsync(TestContext.Current.CancellationToken)).FindYear(Year)!.Lines.Single();
        Assert.Equal(
            new[] { ProjectId("Aktivitet Beta"), ProjectId("Sommerleir") }.Order(),
            saved.ProjectIds.Order());
        await page.AssertNoErrorsAsync();
    }
}
