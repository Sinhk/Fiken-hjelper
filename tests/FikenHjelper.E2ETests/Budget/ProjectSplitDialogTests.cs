using FikenHjelper.Core.Budgeting;
using FikenHjelper.Core.Text;
using FikenHjelper.E2ETests.Infrastructure;
using Microsoft.Playwright;

namespace FikenHjelper.E2ETests.Budget;

public sealed class ProjectSplitDialogTests(PlaywrightFixture fixture) : E2ETestBase(fixture)
{
    private const string Inntekt = BudgetTestData.SommerleirInntekt;
    private const string Kostnad = BudgetTestData.SommerleirKostnad;
    private static readonly long Sommerleir = FakeFikenClient.ProjectIds.Sommerleir;

    private static int Year => DateTime.Today.Year;

    /// <summary>Åpner fordelingsdialogen for Sommerleir (koblet til to poster) på fanen «Prosjekter → poster».</summary>
    private async Task<(E2EPage Page, ILocator Dialog)> OpenDialogAsync(BudgetData? data = null)
    {
        await Fixture.App.SeedBudgetsAsync(data ?? BudgetTestData.Create());
        var page = await Fixture.NewPageAsync();
        try
        {
            await page.GotoAsync("/budsjett/oppsett");
            var p = page.Page;
            await p.GetByRole(AriaRole.Tab, new() { Name = "Prosjekter → poster" }).ClickAsync();
            // Standardfilteret «Bare ukoblede» skjuler prosjekter som allerede er koblet.
            await p.GetByLabel("Bare ukoblede").UncheckAsync();
            var sommerleirRow = p.GetByRole(AriaRole.Row)
                .Filter(new() { HasText = "Sommerleir", Has = p.GetByRole(AriaRole.Button, new() { Name = "Fordel …" }) });
            await sommerleirRow.GetByRole(AriaRole.Button, new() { Name = "Fordel …" }).ClickAsync();
            var dialog = p.GetByRole(AriaRole.Dialog);
            await Assertions.Expect(dialog).ToContainTextAsync("Fordel «Sommerleir»");
            return (page, dialog);
        }
        catch
        {
            await page.DisposeAsync();
            throw;
        }
    }

    private static ILocator Share(ILocator dialog, string line) => dialog.GetByLabel($"Andel for {line}");

    private static ILocator Apply(ILocator dialog) => dialog.GetByRole(AriaRole.Button, new() { Name = "Bruk" });

    /// <summary>Klikker «Lagre» på oppsettsiden og venter på bekreftelsen.</summary>
    private static async Task ClickSaveAsync(IPage page)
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

        await ClickSaveAsync(p);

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
        await Assertions.Expect(Apply(dialog)).ToBeEnabledAsync();
        await Share(dialog, Kostnad).PressAsync("Enter");

        await Assertions.Expect(dialog).ToBeHiddenAsync();
        await Assertions.Expect(p.GetByText($"{Inntekt} 40 %, {Kostnad} 60 %")).ToBeVisibleAsync();
        await ClickSaveAsync(p);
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
        await Assertions.Expect(dialog).ToContainTextAsync("Andelene summerer til 90 %. De må bli 100 %.");
        await Share(dialog, Kostnad).PressAsync("Enter");

        // Enter er behandlet uten å lukke dialogen: en ny endring (som krever en rundtur til serveren) virker,
        // og dialogen er fortsatt åpen. Siden bak er uendret.
        await Share(dialog, Kostnad).FillAsync("60");
        await Assertions.Expect(Apply(dialog)).ToBeEnabledAsync();
        await Assertions.Expect(dialog).ToBeVisibleAsync();
        await Assertions.Expect(page.Page.GetByText("Ulagrede endringer")).ToBeHiddenAsync();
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

        // Start fra en gyldig fordeling, så en ugyldig verdi ikke bare «består» fordi en andel mangler.
        await Share(dialog, Inntekt).FillAsync("50");
        await Share(dialog, Kostnad).FillAsync("50");
        await Assertions.Expect(Apply(dialog)).ToBeEnabledAsync();

        await Share(dialog, Inntekt).FillAsync(input);

        await Assertions.Expect(dialog).ToContainTextAsync(message);

        // Avbryt: ingenting endres i siden eller i filen.
        await dialog.GetByRole(AriaRole.Button, new() { Name = "Avbryt" }).ClickAsync();
        await Assertions.Expect(dialog).ToBeHiddenAsync();
        await Assertions.Expect(p.GetByText("Ulagrede endringer")).ToBeHiddenAsync();
        var lines = (await BudgetTestData.LoadAsync(Fixture)).FindYear(Year)!.Lines;
        Assert.All(lines, l => Assert.Null(l.ProjectShares));
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("150")]
    [InlineData("-5")]
    public async Task Ugyldig_andel_hindrer_bruk_og_enter(string input)
    {
        var (page, dialog) = await OpenDialogAsync();
        await using var _ = page;
        var p = page.Page;

        await Share(dialog, Inntekt).FillAsync("50");
        await Share(dialog, Kostnad).FillAsync("50");
        await Assertions.Expect(Apply(dialog)).ToBeEnabledAsync();

        await Share(dialog, Inntekt).FillAsync(input);

        await Assertions.Expect(Apply(dialog)).ToBeDisabledAsync();
        await Share(dialog, Inntekt).PressAsync("Enter");

        // Enter er behandlet uten å lukke dialogen: en ny endring (som krever en rundtur til serveren) virker,
        // og dialogen er fortsatt åpen. Siden bak er uendret.
        await Share(dialog, Inntekt).FillAsync("50");
        await Assertions.Expect(Apply(dialog)).ToBeEnabledAsync();
        await Assertions.Expect(dialog).ToBeVisibleAsync();
        await Assertions.Expect(p.GetByText("Ulagrede endringer")).ToBeHiddenAsync();
    }

    [Fact]
    public async Task Fordel_likt_retter_opp_et_felt_med_ugyldig_tekst()
    {
        var (page, dialog) = await OpenDialogAsync();
        await using var _ = page;

        await Share(dialog, Inntekt).FillAsync("50");
        await Share(dialog, Kostnad).FillAsync("50");
        await Share(dialog, Inntekt).FillAsync("abc");
        await Assertions.Expect(Apply(dialog)).ToBeDisabledAsync();
        await Assertions.Expect(dialog.GetByText(DecimalInput.InvalidMessage)).ToBeVisibleAsync();

        await dialog.GetByRole(AriaRole.Button, new() { Name = "Fordel likt" }).ClickAsync();

        await Assertions.Expect(Share(dialog, Inntekt)).ToHaveValueAsync("50");
        await Assertions.Expect(Apply(dialog)).ToBeEnabledAsync();
        await Assertions.Expect(dialog.GetByText(DecimalInput.InvalidMessage)).ToBeHiddenAsync();
    }

    [Fact]
    public async Task Legg_til_post_filtrerer_uten_a_legge_til_for_eksplisitt_valg()
    {
        var data = BudgetTestData.Create();
        data.FindYear(Year)!.Lines.Add(new BudgetLine { Name = "Materialer", Amount = -5_000 });
        data.FindYear(Year)!.Lines.Add(new BudgetLine { Name = "Utstyr", Amount = -3_000 });

        var (page, dialog) = await OpenDialogAsync(data);
        await using var _ = page;
        var p = page.Page;

        var rows = dialog.Locator("tbody > tr");
        await Assertions.Expect(rows).ToHaveCountAsync(2);

        var picker = dialog.GetByLabel("Legg til post");
        await picker.ClickAsync();
        await picker.FillAsync("mat");

        // Å skrive i søkefeltet skal bare filtrere, ikke legge til første treff automatisk.
        var popover = p.Locator(".mud-popover-open");
        await Assertions.Expect(popover).ToContainTextAsync("Materialer");
        await Assertions.Expect(popover).Not.ToContainTextAsync(BudgetTestData.Kurs);
        await Assertions.Expect(popover).Not.ToContainTextAsync("Utstyr");
        await Assertions.Expect(rows).ToHaveCountAsync(2);

        // Eksplisitt valg legger posten til i tabellen og tømmer søkefeltet.
        await popover.GetByText("Materialer", new() { Exact = true }).ClickAsync();
        await Assertions.Expect(rows).ToHaveCountAsync(3);
        await Assertions.Expect(Share(dialog, "Materialer")).ToBeVisibleAsync();
        await Assertions.Expect(picker).ToHaveValueAsync("");

        // Den valgte posten skal ikke lenger være tilgjengelig ved nytt søk.
        await picker.ClickAsync();
        await picker.FillAsync("mat");
        await Assertions.Expect(popover).ToContainTextAsync("Ingen treff");
        await Assertions.Expect(popover).Not.ToContainTextAsync("Materialer");
        await Assertions.Expect(rows).ToHaveCountAsync(3);
        await page.AssertNoErrorsAsync();
    }
}
