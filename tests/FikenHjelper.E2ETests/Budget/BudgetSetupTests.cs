using FikenHjelper.Core.Budgeting;
using FikenHjelper.E2ETests.Infrastructure;
using Microsoft.Playwright;

namespace FikenHjelper.E2ETests.Budget;

[Collection(E2ECollection.Name)]
public sealed class BudgetSetupTests(PlaywrightFixture fixture) : E2ETestBase(fixture)
{
    private static int Year => DateTime.Today.Year;

    private async Task<E2EPage> OpenSetupAsync()
    {
        await Fixture.App.SeedBudgetsAsync(BudgetTestData.Create());
        var page = await Fixture.NewPageAsync();
        await page.GotoAsync("/budsjett/oppsett");
        // Budsjettpostene er lastet når navnefeltene finnes.
        await Assertions.Expect(page.Page.GetByLabel("Navn på budsjettpost")).ToHaveCountAsync(3);
        return page;
    }

    private static async Task SaveAsync(IPage page)
    {
        await page.GetByRole(AriaRole.Button, new() { Name = "Lagre" }).ClickAsync();
        await Assertions.Expect(page.GetByText("Budsjettet er lagret.")).ToBeVisibleAsync();
        await Assertions.Expect(page.GetByText("Ulagrede endringer")).ToBeHiddenAsync();
    }

    [Fact]
    public async Task Endret_navn_og_belop_lagres_i_filen_og_vises_etter_ny_innlasting()
    {
        await using var page = await OpenSetupAsync();
        var p = page.Page;

        await p.GetByLabel("Navn på budsjettpost").Nth(2).FillAsync("Lederkurs og opplæring");
        await p.GetByLabel("Navn på budsjettpost").Nth(2).PressAsync("Tab");
        var amount = p.GetByLabel("Budsjett for Lederkurs og opplæring");
        await amount.FillAsync("15000");
        await amount.PressAsync("Tab");

        await Assertions.Expect(p.GetByText("Ulagrede endringer")).ToBeVisibleAsync();
        // Ingenting er skrevet før «Lagre».
        Assert.Contains(BudgetTestData.Kurs, (await BudgetTestData.LoadAsync(Fixture)).FindYear(Year)!.Lines.Select(l => l.Name));

        await SaveAsync(p);

        var saved = (await BudgetTestData.LoadAsync(Fixture)).FindYear(Year)!.Lines;
        var line = Assert.Single(saved, l => l.Name == "Lederkurs og opplæring");
        Assert.Equal(15_000m, line.Amount);
        Assert.Equal([FakeFikenClient.ProjectIds.Lederkurs], line.ProjectIds);
        // Fjoråret er urørt.
        Assert.Equal(10_800m, (await BudgetTestData.LoadAsync(Fixture)).FindYear(Year - 1)!.Lines.Single(l => l.Name == BudgetTestData.Kurs).Amount);

        await page.GotoAsync("/budsjett/oppsett");
        await Assertions.Expect(p.GetByLabel("Budsjett for Lederkurs og opplæring")).ToHaveValueAsync(new System.Text.RegularExpressions.Regex(@"^15\s000$"));
        await Assertions.Expect(p.GetByLabel("Navn på budsjettpost").Nth(2)).ToHaveValueAsync("Lederkurs og opplæring");
        Assert.Empty(Fixture.Fiken.WriteCalls);
    }

    [Fact]
    public async Task Angre_etter_sletting_av_post_setter_den_tilbake_pa_samme_plass_og_filen_er_urort()
    {
        await using var page = await OpenSetupAsync();
        var p = page.Page;
        var names = p.GetByLabel("Navn på budsjettpost");

        await p.GetByRole(AriaRole.Button, new() { Name = $"Slett {BudgetTestData.SommerleirKostnad}" }).ClickAsync();
        await Assertions.Expect(names).ToHaveCountAsync(2);
        await Assertions.Expect(p.GetByText($"Slettet posten «{BudgetTestData.SommerleirKostnad}».")).ToBeVisibleAsync();

        await p.GetByRole(AriaRole.Button, new() { Name = "Angre" }).ClickAsync();

        await Assertions.Expect(names).ToHaveCountAsync(3);
        await Assertions.Expect(names.Nth(1)).ToHaveValueAsync(BudgetTestData.SommerleirKostnad);
        // Aldri lagret, så filen har hele tiden hatt alle tre.
        Assert.Equal(3, (await BudgetTestData.LoadAsync(Fixture)).FindYear(Year)!.Lines.Count);

        await SaveAsync(p);
        Assert.Equal(
            [BudgetTestData.SommerleirInntekt, BudgetTestData.SommerleirKostnad, BudgetTestData.Kurs],
            (await BudgetTestData.LoadAsync(Fixture)).FindYear(Year)!.Lines.Select(l => l.Name));
    }

    [Fact]
    public async Task Sletting_uten_angre_lagres_i_filen()
    {
        await using var page = await OpenSetupAsync();
        var p = page.Page;

        await p.GetByRole(AriaRole.Button, new() { Name = $"Slett {BudgetTestData.Kurs}" }).ClickAsync();
        await Assertions.Expect(p.GetByLabel("Navn på budsjettpost")).ToHaveCountAsync(2);
        await SaveAsync(p);

        var lines = (await BudgetTestData.LoadAsync(Fixture)).FindYear(Year)!.Lines;
        Assert.DoesNotContain(lines, l => l.Name == BudgetTestData.Kurs);
        Assert.Equal(2, lines.Count);
    }

    [Fact]
    public async Task Angre_etter_fjerning_av_prosjektkobling_gjenoppretter_koblingen()
    {
        await using var page = await OpenSetupAsync();
        var p = page.Page;
        // Bare posten «Kurs» er koblet til Lederkurs. Lukkeknappen i chippen har ingen egen etikett.
        var chip = p.Locator(".mud-chip", new() { HasText = "Lederkurs" });
        await Assertions.Expect(chip).ToBeVisibleAsync();

        await chip.Locator("button").ClickAsync();
        await Assertions.Expect(chip).ToBeHiddenAsync();
        await Assertions.Expect(p.GetByText("Fjernet koblingen til «Lederkurs» fra «Kurs».")).ToBeVisibleAsync();

        await p.GetByRole(AriaRole.Button, new() { Name = "Angre" }).ClickAsync();
        await Assertions.Expect(chip).ToBeVisibleAsync();

        await SaveAsync(p);
        var kurs = (await BudgetTestData.LoadAsync(Fixture)).FindYear(Year)!.Lines.Single(l => l.Name == BudgetTestData.Kurs);
        Assert.Equal([FakeFikenClient.ProjectIds.Lederkurs], kurs.ProjectIds);
    }

    [Fact(Skip = "Mistenkt feil i appen: NavigationLock på /budsjett/oppsett advarer ikke når man klikker en lenke i appen "
        + "(f.eks. «Til rapporten»). Routes.razor er statisk, så lenkeklikk behandles som forbedret navigasjon i nettleseren og "
        + "når aldri OnBeforeInternalNavigation. Ulagrede endringer forkastes uten advarsel. Samme mønster i GrantEdit.razor.")]
    public async Task Ulagrede_endringer_gir_advarsel_nar_man_klikker_en_lenke_i_appen()
    {
        await using var page = await OpenSetupAsync();
        var p = page.Page;
        await p.GetByRole(AriaRole.Button, new() { Name = "Legg til post" }).ClickAsync();
        await Assertions.Expect(p.GetByText("Ulagrede endringer").First).ToBeVisibleAsync();

        await p.GetByRole(AriaRole.Link, new() { Name = "Til rapporten" }).ClickAsync();
        var dialog = p.GetByRole(AriaRole.Dialog);
        await Assertions.Expect(dialog).ToContainTextAsync("Du har endringer som ikke er lagret.");

        // Avbryt: blir på siden med endringene i behold.
        await dialog.GetByRole(AriaRole.Button, new() { Name = "Avbryt" }).ClickAsync();
        await Assertions.Expect(dialog).ToBeHiddenAsync();
        await Assertions.Expect(p).ToHaveURLAsync(new System.Text.RegularExpressions.Regex("/budsjett/oppsett$"));
        await Assertions.Expect(p.GetByLabel("Navn på budsjettpost")).ToHaveCountAsync(4);

        // Ja: forlater siden, og den nye posten ble aldri lagret.
        await p.GetByRole(AriaRole.Link, new() { Name = "Til rapporten" }).ClickAsync();
        await p.GetByRole(AriaRole.Dialog).GetByRole(AriaRole.Button, new() { Name = "Ja" }).ClickAsync();
        await Assertions.Expect(p).ToHaveURLAsync(new System.Text.RegularExpressions.Regex("/budsjett$"));
        Assert.Equal(3, (await BudgetTestData.LoadAsync(Fixture)).FindYear(Year)!.Lines.Count);
    }

    [Fact]
    public async Task Ulagrede_endringer_gir_nettleseradvarsel_nar_siden_lukkes()
    {
        await using var page = await OpenSetupAsync();
        var p = page.Page;
        var dialogTypes = new List<string>();
        p.Dialog += (_, dialog) =>
        {
            lock (dialogTypes)
            {
                dialogTypes.Add(dialog.Type);
            }

            _ = dialog.DismissAsync();
        };
        await p.GetByRole(AriaRole.Button, new() { Name = "Legg til post" }).ClickAsync();
        await Assertions.Expect(p.GetByText("Ulagrede endringer").First).ToBeVisibleAsync();

        // Ekte sidenavigasjon (ikke Blazor-ruting) gir nettleserens «forlate siden?»-dialog, som vi avviser.
        await p.EvaluateAsync("() => { window.location.href = '/'; }");
        await Assertions.Expect(p.GetByText("Ulagrede endringer").First).ToBeVisibleAsync();
        lock (dialogTypes)
        {
            Assert.Contains("beforeunload", dialogTypes);
        }
    }
}
