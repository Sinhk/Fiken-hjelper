using System.Text.RegularExpressions;
using FikenHjelper.E2ETests.Infrastructure;
using Microsoft.Playwright;

namespace FikenHjelper.E2ETests.Budget;

[Collection(E2ECollection.Name)]
public sealed class ProjectSplitDialogTests(PlaywrightFixture fixture) : E2ETestBase(fixture)
{
    private const string Inntekt = BudgetTestData.SommerleirInntekt;
    private const string Kostnad = BudgetTestData.SommerleirKostnad;
    private static readonly long Sommerleir = FakeFikenClient.ProjectIds.Sommerleir;

    private static int Year => DateTime.Today.Year;

    /// <summary>Åpner fordelingsdialogen for Sommerleir (koblet til to poster) på fanen «Prosjekter → poster».</summary>
    private async Task<(E2EPage Page, ILocator Dialog)> OpenDialogAsync()
    {
        await Fixture.App.SeedBudgetsAsync(BudgetTestData.Create());
        var page = await Fixture.NewPageAsync();
        await page.GotoAsync("/budsjett/oppsett");
        var p = page.Page;
        await p.GetByRole(AriaRole.Tab, new() { Name = "Prosjekter → poster" }).ClickAsync();
        // Standardfilteret «Bare ukoblede» skjuler prosjekter som allerede er koblet.
        await p.GetByLabel("Bare ukoblede").UncheckAsync();
        await p.GetByRole(AriaRole.Button, new() { Name = "Fordel …" }).ClickAsync();
        var dialog = p.GetByRole(AriaRole.Dialog);
        await Assertions.Expect(dialog).ToContainTextAsync("Fordel «Sommerleir»");
        return (page, dialog);
    }

    private static ILocator Share(ILocator dialog, string line) => dialog.GetByLabel($"Andel for {line}");

    private static ILocator Apply(ILocator dialog) => dialog.GetByRole(AriaRole.Button, new() { Name = "Bruk" });

    private async Task SaveAndReadAsync(IPage page)
    {
        await page.GetByRole(AriaRole.Button, new() { Name = "Lagre" }).ClickAsync();
        await Assertions.Expect(page.GetByText("Budsjettet er lagret.")).ToBeVisibleAsync();
    }

    [Theory]
    [InlineData("12.5", "87,5")]
    [InlineData("12,5", "87.5")]
    public async Task Andeler_med_punktum_og_komma_tolkes_likt_og_lagres(string first, string second)
    {
        var (page, dialog) = await OpenDialogAsync();
        await using var _ = page;
        var p = page.Page;

        await Share(dialog, Inntekt).FillAsync(first);
        await Share(dialog, Kostnad).FillAsync(second);

        await Assertions.Expect(dialog).ToContainTextAsync("100 %");
        await Assertions.Expect(Apply(dialog)).ToBeEnabledAsync();
        await Apply(dialog).ClickAsync();
        await Assertions.Expect(dialog).ToBeHiddenAsync();

        // UI: raden viser andelene, og posten er markert som ulagret.
        await Assertions.Expect(p.GetByText($"{Inntekt} 12,5 %, {Kostnad} 87,5 %")).ToBeVisibleAsync();
        await Assertions.Expect(p.GetByText("Ulagrede endringer")).ToBeVisibleAsync();

        await SaveAndReadAsync(p);

        var lines = (await BudgetTestData.LoadAsync(Fixture)).FindYear(Year)!.Lines;
        Assert.Equal(12.5m, lines.Single(l => l.Name == Inntekt).ProjectShares![Sommerleir]);
        Assert.Equal(87.5m, lines.Single(l => l.Name == Kostnad).ProjectShares![Sommerleir]);
        Assert.Null(lines.Single(l => l.Name == BudgetTestData.Kurs).ProjectShares);
    }

    [Fact]
    public async Task Enter_i_andelsfeltet_bruker_fordelingen_nar_den_gar_opp()
    {
        var (page, dialog) = await OpenDialogAsync();
        await using var _ = page;
        var p = page.Page;

        await Share(dialog, Inntekt).FillAsync("40");
        await Share(dialog, Kostnad).FillAsync("60");
        await Share(dialog, Kostnad).PressAsync("Enter");

        await Assertions.Expect(dialog).ToBeHiddenAsync();
        await Assertions.Expect(p.GetByText($"{Inntekt} 40 %, {Kostnad} 60 %")).ToBeVisibleAsync();
        await SaveAndReadAsync(p);
        var lines = (await BudgetTestData.LoadAsync(Fixture)).FindYear(Year)!.Lines;
        Assert.Equal(40m, lines.Single(l => l.Name == Inntekt).ProjectShares![Sommerleir]);
        Assert.Equal(60m, lines.Single(l => l.Name == Kostnad).ProjectShares![Sommerleir]);
    }

    [Fact]
    public async Task Enter_gjor_ingenting_nar_andelene_ikke_summerer_til_100()
    {
        var (page, dialog) = await OpenDialogAsync();
        await using var _ = page;

        await Share(dialog, Inntekt).FillAsync("40");
        await Share(dialog, Kostnad).FillAsync("50");
        await Share(dialog, Kostnad).PressAsync("Enter");

        // Dialogen blir stående, med forklaring, og «Bruk» er avslått.
        await Assertions.Expect(dialog).ToContainTextAsync("Andelene summerer til 90 %. De må bli 100 %.");
        await Assertions.Expect(Apply(dialog)).ToBeDisabledAsync();
    }

    [Theory]
    [InlineData("abc", "Skriv et tall, f.eks. 350,50. Bruk komma eller punktum som desimaltegn.")]
    [InlineData("150", "Andelen må være mellom 0 og 100 %.")]
    [InlineData("-5", "Andelen må være mellom 0 og 100 %.")]
    public async Task Ugyldig_andel_gir_norsk_feilmelding_og_lagrer_ikke(string input, string message)
    {
        var (page, dialog) = await OpenDialogAsync();
        await using var _ = page;
        var p = page.Page;

        await Share(dialog, Inntekt).FillAsync(input);
        await Share(dialog, Kostnad).FillAsync("50");

        await Assertions.Expect(dialog).ToContainTextAsync(message);
        await Assertions.Expect(Apply(dialog)).ToBeDisabledAsync();
        await Share(dialog, Kostnad).PressAsync("Enter");
        await Assertions.Expect(dialog).ToBeVisibleAsync();

        // Avbryt: ingenting endres i siden eller i filen.
        await dialog.GetByRole(AriaRole.Button, new() { Name = "Avbryt" }).ClickAsync();
        await Assertions.Expect(dialog).ToBeHiddenAsync();
        await Assertions.Expect(p.GetByText("Ulagrede endringer")).ToBeHiddenAsync();
        var lines = (await BudgetTestData.LoadAsync(Fixture)).FindYear(Year)!.Lines;
        Assert.All(lines, l => Assert.Null(l.ProjectShares));
    }
}
