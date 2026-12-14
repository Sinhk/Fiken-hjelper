using FikenHjelper.Core.Fiken;
using FikenHjelper.Core.Invoicing;
using FikenHjelper.E2ETests.Infrastructure;
using Microsoft.Playwright;

namespace FikenHjelper.E2ETests.Invoicing;

public sealed class InvoiceDraftTests(PlaywrightFixture fixture) : E2ETestBase(fixture)
{
    private const string Sommerleir = "101 – Sommerleir";
    private const string Molde = FakeMinSpeidingClient.MoldeGroup;
    private const string Aukra = FakeMinSpeidingClient.AukraGroup;
    private const string Sunndal = FakeMinSpeidingClient.SunndalGroup;
    private const string Fraena = FakeMinSpeidingClient.FraenaGroup;

    private static long TotalOre(FikenInvoiceDraftRequest request) =>
        request.Lines.Sum(l => (l.UnitPrice ?? 0) * (long)l.Quantity);

    private FikenContact CustomerNamed(string name) => Fixture.Fiken.Customers.Single(c => c.Name == name);

    /// <summary>Oppretter kunden for Sunndal via skjemaet i forhåndsvisningen.</summary>
    private static async Task CreateSunndalCustomerAsync(InvoicingPage page)
    {
        var card = page.DraftCard(Sunndal);
        await card.GetByRole(AriaRole.Button, new() { Name = "Opprett ny kunde i Fiken" }).ClickAsync();
        await card.GetByRole(AriaRole.Button, new() { Name = "Opprett kunde og koble til utkast" }).ClickAsync();
        await Assertions.Expect(card).ToContainTextAsync($"Opprettet kunden «{Sunndal}» i Fiken og koblet den til utkastet.");
    }

    [Fact]
    public async Task Utkast_opprettes_for_alle_over_0_kr_og_aldri_for_0_kr()
    {
        await using var page = await InvoicingPage.OpenAsync(Fixture);
        await page.FetchEventAsync();
        await page.SelectProjectAsync(Sommerleir);

        // Forhåndsvisningen: Fræna har kunde, men bare 0 kr, så 0 kr er det eneste som stopper utkastet.
        // Sunndal mangler kunde i Fiken.
        await Assertions.Expect(page.KpiValue("Ikke opprettet – 0 kr")).ToHaveTextAsync("1");
        await Assertions.Expect(page.DraftCard(Fraena)).ToContainTextAsync("Ikke opprettet – 0 kr");
        await Assertions.Expect(page.KpiValue("Mangler Fiken-kunde")).ToHaveTextAsync("1");
        await Assertions.Expect(page.CreateButton).ToHaveTextAsync("Opprett 2 fakturautkast i Fiken");

        await CreateSunndalCustomerAsync(page);
        var created = Assert.Single(Fixture.Fiken.CreatedCustomers);
        Assert.Equal(Sunndal, created.Name);
        Assert.True(created.Customer);
        await Assertions.Expect(page.CreateButton).ToHaveTextAsync("Opprett 3 fakturautkast i Fiken");

        await page.ConfirmAndCreateAsync();
        await Assertions.Expect(page.Page.GetByText("Opprettet 3 fakturautkast i Fiken.")).ToBeVisibleAsync();

        var drafts = Fixture.Fiken.CreatedInvoiceDrafts;
        Assert.Equal(3, drafts.Count);
        var sunndalId = CustomerNamed(Sunndal).ContactId;
        var byCustomer = drafts.ToDictionary(d => d.CustomerId);
        Assert.Equal(
            new[] { CustomerNamed(Molde).ContactId, CustomerNamed(Aukra).ContactId, sunndalId }.Order(),
            byCustomer.Keys.Order());
        Assert.Equal(90_000, TotalOre(byCustomer[CustomerNamed(Molde).ContactId]));
        Assert.Equal(25_000, TotalOre(byCustomer[CustomerNamed(Aukra).ContactId]));
        Assert.Equal(45_000, TotalOre(byCustomer[sunndalId]));
        Assert.All(drafts, d =>
        {
            Assert.Equal("invoice", d.Type);
            Assert.Equal(Fixture.Fiken.Projects.Single(p => p.Name == "Sommerleir").ProjectId, d.ProjectId);
            Assert.Equal("12345678903", d.BankAccountNumber);
            Assert.Equal("NOK", d.Currency);
            Assert.Equal("Deltakeravgift – Arrangement 900001", d.InvoiceText);
            Assert.NotEmpty(d.Lines);
            Assert.All(d.Lines, l =>
            {
                Assert.Equal("3200", l.IncomeAccount);
                Assert.Equal("OUTSIDE", l.VatType);
                Assert.Contains("Arrangement 900001", l.Comment);
            });
        });
        // Ingen utkast for Fræna (0 kr), selv om gruppen har kunde i Fiken.
        Assert.DoesNotContain(drafts, d => d.CustomerId == CustomerNamed(Fraena).ContactId);
        Assert.Equal(3, Fixture.Fiken.CallCount(nameof(FakeFikenClient.CreateInvoiceDraftAsync)));
        Assert.Equal(1, Fixture.Fiken.CallCount(nameof(FakeFikenClient.CreateCustomerAsync)));
    }

    [Fact]
    public async Task Eksisterende_utkast_oppdages_og_opprettes_ikke_pa_nytt()
    {
        var sommerleirId = Fixture.Fiken.Projects.Single(p => p.Name == "Sommerleir").ProjectId;
        var molde = CustomerNamed(Molde);
        // Utkast som allerede ligger i Fiken for Molde og samme prosjekt, før noe er opprettet fra appen.
        Fixture.Fiken.InvoiceDrafts.Add(new FikenInvoiceDraftSummary(
            DraftId: 700_001, Uuid: null, Type: "invoice", IssueDate: "2026-11-01", DaysUntilDueDate: 14,
            InvoiceText: null, OrderReference: null, Net: 90_000, Gross: 90_000, ProjectId: sommerleirId, Customers: [molde]));
        await using var page = await InvoicingPage.OpenAsync(Fixture);
        await page.FetchEventAsync();
        await page.SelectProjectAsync(Sommerleir);

        await Assertions.Expect(page.DraftCard(Molde)).ToContainTextAsync("Finnes allerede som utkast i Fiken – opprettes ikke");
        await Assertions.Expect(page.KpiValue("Finnes allerede i Fiken")).ToHaveTextAsync("1");
        // Bare Aukra er klar (Sunndal mangler kunde, Fræna er 0 kr).
        await Assertions.Expect(page.CreateButton).ToHaveTextAsync("Opprett 1 fakturautkast i Fiken");

        await page.ConfirmAndCreateAsync();
        await Assertions.Expect(page.Page.GetByText("Opprettet 1 fakturautkast i Fiken.")).ToBeVisibleAsync();

        var draft = Assert.Single(Fixture.Fiken.CreatedInvoiceDrafts);
        Assert.Equal(CustomerNamed(Aukra).ContactId, draft.CustomerId);
    }

    [Fact]
    public async Task Eksisterende_utkast_oppdages_uten_prosjekt_pa_fakturateksten()
    {
        var molde = CustomerNamed(Molde);
        // Uten valgt prosjekt sammenligner appen fakturateksten, som er «Deltakeravgift – <arrangement>» som standard.
        Fixture.Fiken.InvoiceDrafts.Add(new FikenInvoiceDraftSummary(
            DraftId: 700_002, Uuid: null, Type: "invoice", IssueDate: "2026-11-01", DaysUntilDueDate: 14,
            InvoiceText: "Deltakeravgift – Arrangement 900001", OrderReference: null, Net: 90_000, Gross: 90_000,
            ProjectId: null, Customers: [molde]));
        await using var page = await InvoicingPage.OpenAsync(Fixture);

        await page.FetchEventAsync();

        await Assertions.Expect(page.ProjectCombobox).ToHaveValueAsync(string.Empty);
        await Assertions.Expect(page.DraftCard(Molde)).ToContainTextAsync("Finnes allerede som utkast i Fiken – opprettes ikke");
        await Assertions.Expect(page.KpiValue("Finnes allerede i Fiken")).ToHaveTextAsync("1");
        await Assertions.Expect(page.CreateButton).ToHaveTextAsync("Opprett 1 fakturautkast i Fiken");
    }

    [Fact]
    public async Task Nytt_forsok_og_ny_innlasting_gir_ingen_duplikater()
    {
        await using var page = await InvoicingPage.OpenAsync(Fixture);
        await page.FetchEventAsync();
        await page.SelectProjectAsync(Sommerleir);
        await page.ConfirmAndCreateAsync();
        await Assertions.Expect(page.Page.GetByText("Opprettet 2 fakturautkast i Fiken.")).ToBeVisibleAsync();
        Assert.Equal(2, Fixture.Fiken.CreatedInvoiceDrafts.Count);

        // Siden leser utkastene på nytt etter kjøringen, så de to er nå flagget som duplikater.
        await Assertions.Expect(page.KpiValue("Finnes allerede i Fiken")).ToHaveTextAsync("2");
        await Assertions.Expect(page.DraftCard(Molde)).ToContainTextAsync("Finnes allerede som utkast i Fiken – opprettes ikke");
        await Assertions.Expect(page.CreateButton).ToHaveTextAsync("Opprett 0 fakturautkast i Fiken");

        // Nytt forsøk på å opprette: avvises i skjemaet, uten skrivekall.
        await page.CreateButton.ClickAsync();
        await Assertions.Expect(page.Page.GetByText("Ingen utkast er klare for opprettelse.")).ToBeVisibleAsync();
        Assert.Equal(2, Fixture.Fiken.CreatedInvoiceDrafts.Count);

        // Ny innlasting av siden og ny henting av deltakerne: utkastene i Fiken oppdages fortsatt.
        await page.ReloadAsync();
        await page.FetchEventAsync();
        // Prosjektvalget er gjenopprettet fra de lagrede valgene for arrangementet.
        await Assertions.Expect(page.ProjectCombobox).ToHaveValueAsync(Sommerleir);
        await Assertions.Expect(page.KpiValue("Finnes allerede i Fiken")).ToHaveTextAsync("2");
        await Assertions.Expect(page.CreateButton).ToHaveTextAsync("Opprett 0 fakturautkast i Fiken");
        Assert.Equal(2, Fixture.Fiken.CreatedInvoiceDrafts.Count);
        Assert.Equal(2, Fixture.Fiken.InvoiceDrafts.Count);
    }

    [Fact]
    public async Task Demodata_kan_ikke_opprettes_i_fiken()
    {
        await using var page = await InvoicingPage.OpenAsync(Fixture);

        await page.DemoButton.ClickAsync();
        await Assertions.Expect(page.Page.GetByRole(AriaRole.Heading, new() { Name = "Forhåndsvisning av fakturautkast" })).ToBeVisibleAsync();

        // Stab (0 kr) i demodata: grupper med bare 0 kr vises som «ikke opprettet».
        await Assertions.Expect(page.KpiValue("Ikke opprettet – 0 kr")).ToBeVisibleAsync();
        // Knappen er avslått, med begrunnelsen ved siden av, og bekreftelsen kan ikke krysses av.
        await Assertions.Expect(page.CreateButton).ToBeDisabledAsync();
        await Assertions.Expect(page.Page.Locator("#create-drafts-blocked")).ToHaveTextAsync(DraftCreationGuard.DemoDataMessage);
        await Assertions.Expect(page.Page.GetByRole(AriaRole.Checkbox, new() { Name = "Jeg bekrefter" })).ToBeDisabledAsync();

        // Knappen kan omgås ved å sende skjemaet direkte. Da stopper vakten på serveren, og ingenting skrives.
        await page.Page.Locator("form").Filter(new() { Has = page.CreateButton }).EvaluateAsync("f => f.requestSubmit()");
        await Assertions.Expect(page.Page.GetByRole(AriaRole.Alert).Filter(new() { HasText = DraftCreationGuard.DemoDataMessage })).ToBeVisibleAsync();

        Assert.Empty(Fixture.Fiken.WriteCalls);
        Assert.Empty(Fixture.Fiken.CreatedInvoiceDrafts);
        Assert.Empty(Fixture.Fiken.CreatedCustomers);
        Assert.Empty(Fixture.MinSpeidingCalls);
    }

    [Fact]
    public async Task Utkast_opprettet_med_InvoiceDraftValidator_oppdages_som_duplikat_i_web()
    {
        var sommerleirId = Fixture.Fiken.Projects.Single(p => p.Name == "Sommerleir").ProjectId;
        var molde = CustomerNamed(Molde);
        var validation = InvoiceDraftValidator.Validate(
            new InvoiceDraftInput(
                CustomerId: molde.ContactId,
                IssueDate: new DateOnly(2026, 8, 20),
                DaysUntilDueDate: 14,
                DueDate: null,
                DefaultIncomeAccount: "3200",
                ProjectId: sommerleirId,
                InvoiceText: "Etterfakturering via MCP",
                YourReference: null,
                OurReference: "Kasserer",
                OrderReference: "KT26-MOLDE",
                BankAccountNumber: null,
                Lines:
                [
                    new InvoiceDraftLineInput("Deltakeravgift leder", 2m, 450m, null, "Etterfakturert")
                ]),
            new InvoiceDraftContext(
                Fixture.Fiken.IncomeAccounts,
                Fixture.Fiken.Projects,
                Fixture.Fiken.BankAccounts,
                Fixture.Fiken.InvoiceDrafts,
                Fixture.Fiken.Invoices,
                molde,
                InvoiceDraftValidator.DefaultVatType,
                14,
                null,
                null,
                new DateOnly(2026, 8, 20)));

        Assert.True(validation.IsValid);
        var created = await Fixture.Fiken.CreateInvoiceDraftAsync(
            FakeFikenClient.DefaultSlug,
            validation.Request!,
            TestContext.Current.CancellationToken);
        var fetchedDraft = await Fixture.Fiken.GetInvoiceDraftAsync(
            FakeFikenClient.DefaultSlug,
            created.Id!.Value,
            TestContext.Current.CancellationToken);
        Assert.Single(fetchedDraft.Lines!);
        Assert.Equal("OUTSIDE", fetchedDraft.Lines![0].VatType);

        await using var page = await InvoicingPage.OpenAsync(Fixture);
        await page.FetchEventAsync();
        await page.SelectProjectAsync(Sommerleir);

        await Assertions.Expect(page.DraftCard(Molde)).ToContainTextAsync("Finnes allerede som utkast i Fiken – opprettes ikke");
        await Assertions.Expect(page.KpiValue("Finnes allerede i Fiken")).ToHaveTextAsync("1");
        await Assertions.Expect(page.CreateButton).ToHaveTextAsync("Opprett 1 fakturautkast i Fiken");
    }
}
