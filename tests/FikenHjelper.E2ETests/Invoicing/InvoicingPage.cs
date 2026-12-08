using FikenHjelper.E2ETests.Infrastructure;
using Microsoft.Playwright;

namespace FikenHjelper.E2ETests.Invoicing;

/// <summary>Hjelper for /arrangement-fakturering: felt, knapper og forhåndsvisning.</summary>
internal sealed class InvoicingPage(E2EPage inner) : IAsyncDisposable
{
    public IPage Page => inner.Page;

    public static async Task<InvoicingPage> OpenAsync(PlaywrightFixture fixture)
    {
        var page = await fixture.NewPageAsync();
        try
        {
            var driver = new InvoicingPage(page);
            await driver.ReloadAsync();
            return driver;
        }
        catch
        {
            await page.DisposeAsync();
            throw;
        }
    }

    /// <summary>Åpner siden på nytt og venter til kretsen er oppe og Fiken-data er hentet.</summary>
    public async Task ReloadAsync()
    {
        await inner.GotoAsync("/arrangement-fakturering");
        // Fiken-data er hentet når prosjektvelgeren er aktiv (den er avslått mens det lastes) og bankkontoen er valgt.
        await Assertions.Expect(ProjectCombobox).ToBeEnabledAsync();
        await Assertions.Expect(Page.GetByLabel("Bankkonto")).ToHaveValueAsync("12345678903");
    }

    public ILocator ProjectCombobox => Page.GetByRole(AriaRole.Combobox, new() { Name = "Prosjekt i Fiken (valgfritt)" });

    public ILocator FetchButton => Page.GetByRole(AriaRole.Button, new() { Name = "Hent fra Min speiding" });

    public ILocator DemoButton => Page.GetByRole(AriaRole.Button, new() { Name = "Last inn demodata" });

    public ILocator CreateButton => Page.GetByRole(AriaRole.Button, new() { NameRegex = new System.Text.RegularExpressions.Regex(@"^Opprett \d+ fakturautkast i Fiken$") });

    /// <summary>Fyller inn falsk prosjekt-ID og API-nøkkel og henter deltakerne fra falsk Min speiding.</summary>
    public async Task FetchEventAsync(string projectId = "900001")
    {
        await Page.GetByLabel("Prosjekt-ID i Min speiding").FillAsync(projectId);
        await Page.GetByLabel("API-nøkkel for deltakerliste").FillAsync("falsk-nokkel");
        await Assertions.Expect(FetchButton).ToBeEnabledAsync();
        await FetchButton.ClickAsync();
        await Assertions.Expect(Page.GetByRole(AriaRole.Heading, new() { Name = "Forhåndsvisning av fakturautkast" })).ToBeVisibleAsync();
    }

    public async Task SelectProjectAsync(string optionText)
    {
        await ProjectCombobox.ClickAsync();
        await Page.GetByRole(AriaRole.Option, new() { Name = optionText, Exact = true }).ClickAsync();
        // Verdien viser valget først når serveren har behandlet det og lukket listen (og lagret valget lokalt).
        await Assertions.Expect(ProjectCombobox).ToHaveValueAsync(optionText);
    }

    /// <summary>Kortet i forhåndsvisningen for en mottaker (gruppe).</summary>
    public ILocator DraftCard(string recipient) =>
        Page.Locator("article.fh-draft-card").Filter(new() { Has = Page.GetByRole(AriaRole.Heading, new() { Name = recipient, Exact = true }) });

    /// <summary>Tallbrikken i oppsummeringen over forhåndsvisningen (f.eks. «Mangler Fiken-kunde»).</summary>
    public ILocator Kpi(string label) =>
        Page.Locator(".fh-kpi").Filter(new() { Has = Page.GetByText(label, new() { Exact = true }) });

    /// <summary>Selve verdien i en tallbrikke (uten ledeteksten).</summary>
    public ILocator KpiValue(string label) => Kpi(label).Locator(".fh-kpi-value");

    public async Task ConfirmAndCreateAsync()
    {
        await Page.GetByRole(AriaRole.Checkbox, new() { Name = "Jeg bekrefter" }).CheckAsync();
        await CreateButton.ClickAsync();
    }

    public ValueTask DisposeAsync() => inner.DisposeAsync();
}
