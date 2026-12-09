using FikenHjelper.Core.Grants;
using FikenHjelper.E2ETests.Infrastructure;
using Microsoft.Playwright;

namespace FikenHjelper.E2ETests.Grants;

/// <summary>Regresjonstester for to feil som ble rettet i Fase 7 (PR #40): andelsfeltet og prosjektvelgeren for tilskudd.</summary>
[Collection(E2ECollection.Name)]
public sealed class GrantProjectTests(PlaywrightFixture fixture) : E2ETestBase(fixture)
{
    private static readonly Guid GrantId = Guid.Parse("00000000-0000-0000-0000-0000000000a1");

    private static GrantData SeedData() => new()
    {
        Grants =
        [
            new Grant
            {
                Id = GrantId,
                Name = "Prosjekttilskudd Testfylket",
                Grantor = "Testfylket fylkeskommune",
                Kind = GrantKind.Project,
                Status = GrantStatus.Granted,
                AppliedAmount = 120_000m,
                GrantedAmount = 100_000m,
                DecisionDate = new DateOnly(DateTime.Today.Year, 3, 1)
            }
        ]
    };

    private async Task<(E2EPage Page, ILocator Dialog)> OpenPickerAsync()
    {
        PickerAssertions.AddExtraProjects(Fixture.Fiken);
        await Fixture.App.SeedGrantsAsync(SeedData());
        var page = await Fixture.NewPageAsync();
        try
        {
            await page.GotoAsync($"/tilskudd/{GrantId}");
            var p = page.Page;
            await Assertions.Expect(p.GetByRole(AriaRole.Heading, new() { Name = "Prosjekttilskudd Testfylket", Level = 1 })).ToBeVisibleAsync();
            var pick = p.GetByRole(AriaRole.Button, new() { Name = "Velg prosjekter" });
            // Knappen er avslått til Fiken-data er hentet.
            await Assertions.Expect(pick).ToBeEnabledAsync();
            await pick.ClickAsync();
            var dialog = p.GetByRole(AriaRole.Dialog);
            await Assertions.Expect(dialog).ToContainTextAsync("Prosjekter for «Prosjekttilskudd Testfylket»");
            return (page, dialog);
        }
        catch
        {
            await page.DisposeAsync();
            throw;
        }
    }

    private async Task<Grant> LoadGrantAsync() =>
        (await new JsonGrantStore(Fixture.App.DataDirectory).LoadAsync(TestContext.Current.CancellationToken)).Find(GrantId)!;

    private long ProjectId(string name) => Fixture.Fiken.Projects.Single(p => p.Name == name).ProjectId;

    [Fact]
    public async Task Andelsfeltet_vises_og_kan_redigeres_nar_prosjekt_kobles_til_tilskuddet()
    {
        var (page, dialog) = await OpenPickerAsync();
        await using var _ = page;
        var p = page.Page;

        await PickerAssertions.Project(dialog, "Sommerleir").ClickAsync();
        await dialog.GetByRole(AriaRole.Button, new() { Name = "Bruk" }).ClickAsync();
        await Assertions.Expect(dialog).ToBeHiddenAsync();

        // Før rettelsen kastet andelsfeltet InvalidCastException her (Adornment havnet i CaptureUnmatchedValues).
        var share = p.GetByLabel("Andel i prosent for Sommerleir");
        await Assertions.Expect(share).ToBeVisibleAsync();
        await Assertions.Expect(share).ToHaveValueAsync(string.Empty);
        await Assertions.Expect(share).ToHaveAttributeAsync("placeholder", "100");
        await Assertions.Expect(p.GetByText("%", new() { Exact = true })).ToBeVisibleAsync();
        await page.AssertNoErrorsAsync();

        // Punktum inn, norsk format ut: beviser rundturen til serveren og normaliseringen i feltet.
        await share.FillAsync("60.5");
        await share.PressAsync("Tab");
        await Assertions.Expect(share).ToHaveValueAsync("60,5");
        await page.AssertNoErrorsAsync();

        await p.GetByRole(AriaRole.Button, new() { Name = "Lagre" }).ClickAsync();
        await Assertions.Expect(p.GetByText("Ulagrede endringer")).ToBeHiddenAsync();

        var saved = await LoadGrantAsync();
        Assert.Equal([ProjectId("Sommerleir")], saved.ProjectIds);
        Assert.Equal(60.5m, saved.ShareOf(ProjectId("Sommerleir")));
        Assert.Equal("Testfylket fylkeskommune", saved.Grantor);
        await page.AssertNoErrorsAsync();
    }

    [Fact]
    public async Task Prosjektvelgeren_huker_av_riktig_rad_nar_et_valg_flyttes_til_valgt()
    {
        var (page, dialog) = await OpenPickerAsync();
        await using var _ = page;
        var p = page.Page;
        // Uten søk og uten avsluttede: åtte prosjektrader (de tre standardprosjektene og fem ekstra), og én filterboks.
        const int projects = 8;
        const int filters = 1;

        // Midt i listen (sortert på navn: Alfa, Beta, Delta, Epsilon, Gamma, Kretsting, Lederkurs, Sommerleir).
        await PickerAssertions.Project(dialog, "Aktivitet Delta").ClickAsync();
        await PickerAssertions.AssertCheckedAsync(dialog, filters, projects, "Aktivitet Delta");

        // Nederst i listen.
        await PickerAssertions.Project(dialog, "Sommerleir").ClickAsync();
        await PickerAssertions.AssertCheckedAsync(dialog, filters, projects, "Sommerleir", "Aktivitet Delta");

        // Fjern avhukingen på det første valget: bare Sommerleir er igjen, og den står øverst.
        await PickerAssertions.Project(dialog, "Aktivitet Delta").ClickAsync();
        await PickerAssertions.AssertCheckedAsync(dialog, filters, projects, "Sommerleir");

        // Huk av et prosjekt nær toppen. Uten @key på gruppene og radene gjenbruker Blazor DOM-elementene etter
        // posisjon når raden flyttes til «Valgt», og haken blir stående på feil prosjekt.
        // «Valgt» følger rekkefølgen prosjektene har i Fiken-listen (Sommerleir er første prosjekt).
        await PickerAssertions.Project(dialog, "Aktivitet Beta").ClickAsync();
        await PickerAssertions.AssertCheckedAsync(dialog, filters, projects, "Sommerleir", "Aktivitet Beta");

        // Et nytt valg flyttes inn blant radene som allerede står i «Valgt», som skal beholde hakene sine.
        await PickerAssertions.Project(dialog, "Aktivitet Delta").ClickAsync();
        await PickerAssertions.AssertCheckedAsync(dialog, filters, projects, "Sommerleir", "Aktivitet Beta", "Aktivitet Delta");

        await dialog.GetByRole(AriaRole.Button, new() { Name = "Bruk" }).ClickAsync();
        await Assertions.Expect(dialog).ToBeHiddenAsync();
        await Assertions.Expect(p.GetByLabel("Andel i prosent for Sommerleir")).ToBeVisibleAsync();
        await Assertions.Expect(p.GetByLabel("Andel i prosent for Aktivitet Beta")).ToBeVisibleAsync();
        await p.GetByRole(AriaRole.Button, new() { Name = "Lagre" }).ClickAsync();
        await Assertions.Expect(p.GetByText("Ulagrede endringer")).ToBeHiddenAsync();

        var saved = await LoadGrantAsync();
        Assert.Equal(
            new[] { ProjectId("Aktivitet Beta"), ProjectId("Aktivitet Delta"), ProjectId("Sommerleir") }.Order(),
            saved.ProjectIds.Order());
        await page.AssertNoErrorsAsync();
    }
}
