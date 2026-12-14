using System.ComponentModel;
using System.Globalization;
using System.Net;
using System.Text;
using FikenHjelper.Core.Analysis;
using FikenHjelper.Core.Config;
using FikenHjelper.Core.Fiken;
using FikenHjelper.Core.Invoicing;
using FikenHjelper.Mcp.Safety;
using FikenHjelper.Mcp.Services;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace FikenHjelper.Mcp.Tools;

public sealed class InvoiceLineArgument
{
    [Description("Varelinjetekst / beskrivelse (maks 200 tegn).")]
    public string Description { get; set; } = string.Empty;

    [Description("Antall (standard 1).")]
    public decimal Quantity { get; set; } = 1m;

    [Description("Stykkpris i kroner (MVA-fri / OUTSIDE), maks to desimaler, f.eks. 700.00.")]
    public decimal UnitPriceKr { get; set; }

    [Description("Inntektskonto fra kontoplanen (3000-3999), f.eks. \"3907\" eller \"3920\". Kan utelates hvis felles incomeAccount oppgis på utkastet.")]
    public string? IncomeAccount { get; set; }

    [Description("Valgfri kommentar på linjen (maks 200 tegn).")]
    public string? Comment { get; set; }
}

[McpServerToolType]
public sealed class InvoiceTools(
    FikenContextService context,
    FikenLookups lookups,
    IFikenClient fiken,
    IFikenPurchasingClient purchasing,
    ILocalConfigStore configStore,
    WriteGuard writeGuard,
    PendingInvoiceDraftStore pendingDrafts,
    McpSettings mcpSettings,
    TimeProvider time)
{
    [McpServerTool(Name = "list_invoices", Title = "Salgsfakturaer", ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Lister salgsfakturaer i Fiken med varelinjer (description, quantity, stykkpris/beløp, inntektskonto, MVA-type og prosjekt). Kan filtreres på kunde, fakturadato, oppgjort-status, ordrereferanse og prosjekt.")]
    public Task<object> ListInvoices(
        [Description("Kundens contactId i Fiken.")] long? customerId = null,
        [Description("Del av kundens navn (brukes hvis customerId ikke er oppgitt).")] string? customerName = null,
        [Description("Fakturadato fra og med (ÅÅÅÅ-MM-DD).")] string? issueDateFrom = null,
        [Description("Fakturadato til og med (ÅÅÅÅ-MM-DD).")] string? issueDateTo = null,
        [Description("Filtrer på oppgjort (true = betalt, false = åpen/ubetalt).")] bool? settled = null,
        [Description("Eksakt ordrereferanse på fakturaen.")] string? orderReference = null,
        [Description("Filtrer på prosjekt-ID (projectId).")] long? projectId = null,
        [Description("Ta med varelinjer på hver faktura (standard true).")] bool includeLines = true,
        [Description("Maks antall fakturaer som returneres (1-200).")] int max = 50,
        CancellationToken ct = default) => ToolSupport.Run<object>(async () =>
    {
        if (customerId.HasValue && !string.IsNullOrWhiteSpace(customerName))
        {
            throw new ArgumentException("Oppgi enten customerId eller customerName, ikke begge.");
        }

        if (customerId is <= 0)
        {
            throw new ArgumentException("customerId må være et positivt tall.", nameof(customerId));
        }

        if (projectId is <= 0)
        {
            throw new ArgumentException("projectId må være et positivt tall.", nameof(projectId));
        }

        var from = ToolSupport.ParseDate(issueDateFrom, nameof(issueDateFrom));
        var to = ToolSupport.ParseDate(issueDateTo, nameof(issueDateTo));
        if (from.HasValue && to.HasValue && from > to)
        {
            throw new ArgumentException("issueDateFrom kan ikke være etter issueDateTo.");
        }

        var slug = await context.GetCompanySlugAsync(ct);

        long? resolvedCustomerId = customerId;
        if (!string.IsNullOrWhiteSpace(customerName))
        {
            var query = customerName.Trim();
            var allCustomers = await lookups.GetCustomersAsync(slug, ct);
            var candidates = allCustomers
                .Where(c => string.Equals(c.Name.Trim(), query, StringComparison.CurrentCultureIgnoreCase))
                .ToList();
            if (candidates.Count == 0)
            {
                candidates = allCustomers
                    .Where(c => c.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase))
                    .Take(20)
                    .ToList();
            }

            if (candidates.Count == 0)
            {
                return new
                {
                    found = false,
                    query,
                    message = $"Fant ingen aktiv kunde som matcher «{query}».",
                    customerCandidates = Array.Empty<object>()
                };
            }

            if (candidates.Count > 1)
            {
                return new
                {
                    found = false,
                    query,
                    message = "Flere mulige kunder. Velg riktig customerId og kall list_invoices på nytt med customerId.",
                    customerCandidates = candidates.Select(c => new
                    {
                        c.ContactId,
                        c.Name,
                        c.OrganizationNumber,
                        c.CustomerNumber,
                        c.CustomerAccountCode
                    }).ToList()
                };
            }

            resolvedCustomerId = candidates[0].ContactId;
        }

        var invoices = await fiken.GetInvoicesAsync(slug, resolvedCustomerId, from, to, settled, orderReference, ct: ct);
        IEnumerable<FikenInvoice> filtered = invoices;
        if (projectId is { } pid)
        {
            filtered = filtered.Where(inv => inv.Projects is not null && inv.Projects.Any(p => p.ProjectId == pid));
        }

        var ordered = filtered
            .OrderByDescending(i => i.IssueDate, StringComparer.Ordinal)
            .ThenByDescending(i => i.InvoiceNumber ?? 0)
            .ThenByDescending(i => i.InvoiceId)
            .ToList();

        var accounts = await lookups.GetAccountsAsync(slug, FikenLookups.IncomeRange, ct);
        var projects = await lookups.GetProjectsAsync(slug, ct);
        var accountNames = accounts.GroupBy(a => a.Code).ToDictionary(g => g.Key, g => g.First().Name);
        var projectNames = projects.GroupBy(p => p.ProjectId).ToDictionary(g => g.Key, g => g.First().Name);

        var limit = Math.Clamp(max, 1, 200);
        var shown = ordered
            .Take(limit)
            .Select(inv => InvoiceFormatting.FormatInvoice(inv, accountNames, projectNames, includeLines))
            .ToList();

        return new
        {
            found = true,
            total = ordered.Count,
            shown = shown.Count,
            invoices = shown
        };
    });

    [McpServerTool(Name = "get_invoice", Title = "Hent salgsfaktura", ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Henter én salgsfaktura fra Fiken med alle varelinjer (description, quantity, stykkpris/beløp, inntektskonto, MVA-type og prosjekt) og betalingsstatus. Oppgi nøyaktig én av invoiceId, invoiceNumber eller saleId.")]
    public Task<object> GetInvoice(
        [Description("Fakturaens invoiceId i Fiken.")] long? invoiceId = null,
        [Description("Fakturanummeret slik det står på fakturaen.")] long? invoiceNumber = null,
        [Description("Salgs-ID (saleId) fra Fiken.")] long? saleId = null,
        CancellationToken ct = default) => ToolSupport.Run<object>(async () =>
    {
        var count = (invoiceId.HasValue ? 1 : 0)
            + (invoiceNumber.HasValue ? 1 : 0)
            + (saleId.HasValue ? 1 : 0);
        if (count != 1)
        {
            throw new ArgumentException("Oppgi nøyaktig én av invoiceId, invoiceNumber og saleId.");
        }

        if ((invoiceId ?? invoiceNumber ?? saleId) <= 0)
        {
            throw new ArgumentException("ID-en eller fakturanummeret må være et positivt tall.");
        }

        var slug = await context.GetCompanySlugAsync(ct);
        var accounts = await lookups.GetAccountsAsync(slug, FikenLookups.IncomeRange, ct);
        var projects = await lookups.GetProjectsAsync(slug, ct);
        var accountNames = accounts.GroupBy(a => a.Code).ToDictionary(g => g.Key, g => g.First().Name);
        var projectNames = projects.GroupBy(p => p.ProjectId).ToDictionary(g => g.Key, g => g.First().Name);

        FikenInvoice? invoice = null;
        if (invoiceId is { } iid)
        {
            try
            {
                invoice = await fiken.GetInvoiceAsync(slug, iid, ct);
            }
            catch (FikenApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return new
                {
                    found = false,
                    invoiceId = iid,
                    message = $"Fant ingen salgsfaktura med invoiceId {iid}."
                };
            }
        }
        else if (invoiceNumber is { } inum)
        {
            var matches = await fiken.GetInvoicesAsync(slug, invoiceNumber: inum, ct: ct);
            invoice = matches.FirstOrDefault(i => i.InvoiceNumber == inum);
            if (invoice is null)
            {
                return new
                {
                    found = false,
                    invoiceNumber = inum,
                    message = $"Fant ingen salgsfaktura med fakturanummer {inum}."
                };
            }
        }
        else if (saleId is { } sid)
        {
            var sale = await purchasing.GetSaleAsync(slug, sid, ct);
            // Bare salg av typen «invoice» har en Fiken-faktura. Kontantsalg og eksterne fakturaer kan ellers
            // feilaktig matches mot en annen faktura med samme nummer.
            invoice = string.Equals(sale.Kind, "invoice", StringComparison.OrdinalIgnoreCase)
                ? await InvoiceFormatting.FindInvoiceForSaleAsync(fiken, slug, sale, ct)
                : null;
            if (invoice is null)
            {
                return new
                {
                    found = false,
                    saleId = sid,
                    message = $"Salg {sid} ({sale.Kind ?? "ukjent type"}) er ikke koblet til noen Fiken-faktura.",
                    sale = new
                    {
                        sale.SaleId,
                        sale.TransactionId,
                        sale.SaleNumber,
                        sale.Date,
                        sale.DueDate,
                        sale.Kind,
                        sale.Settled,
                        sale.SettledDate,
                        customer = sale.Customer is null ? null : new { sale.Customer.ContactId, sale.Customer.Name }
                    },
                    saleLines = (sale.Lines ?? [])
                        .Select(l => InvoiceFormatting.FormatOrderLine(l, accountNames, projectNames))
                        .ToList()
                };
            }
        }

        return new
        {
            found = true,
            invoice = InvoiceFormatting.FormatInvoice(invoice!, accountNames, projectNames, includeLines: true, includeSalePayments: true)
        };
    });

    [McpServerTool(Name = "list_invoice_drafts", Title = "Salgsfakturautkast", ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Lister åpne salgsfakturautkast i Fiken (ikke sendt eller bokført ennå) med varelinjer, kunde og prosjekt.")]
    public Task<object> ListInvoiceDrafts(
        [Description("Filtrer på kundens contactId.")] long? customerId = null,
        [Description("Filtrer på prosjekt-ID (projectId).")] long? projectId = null,
        [Description("Maks antall (1-200).")] int max = 50,
        CancellationToken ct = default) => ToolSupport.Run<object>(async () =>
    {
        if (customerId is <= 0)
        {
            throw new ArgumentException("customerId må være et positivt tall.", nameof(customerId));
        }

        if (projectId is <= 0)
        {
            throw new ArgumentException("projectId må være et positivt tall.", nameof(projectId));
        }

        var slug = await context.GetCompanySlugAsync(ct);
        var drafts = await fiken.GetInvoiceDraftsAsync(slug, ct);
        var accounts = await lookups.GetAccountsAsync(slug, FikenLookups.IncomeRange, ct);
        var projects = await lookups.GetProjectsAsync(slug, ct);
        var accountNames = accounts.GroupBy(a => a.Code).ToDictionary(g => g.Key, g => g.First().Name);
        var projectNames = projects.GroupBy(p => p.ProjectId).ToDictionary(g => g.Key, g => g.First().Name);

        IEnumerable<FikenInvoiceDraftSummary> filtered = drafts;
        if (customerId is { } cid)
        {
            filtered = filtered.Where(d => d.Customers is not null && d.Customers.Any(c => c.ContactId == cid));
        }

        if (projectId is { } pid)
        {
            filtered = filtered.Where(d => d.ProjectId == pid);
        }

        var ordered = filtered
            .OrderByDescending(d => d.IssueDate, StringComparer.Ordinal)
            .ThenByDescending(d => d.DraftId)
            .ToList();

        var limit = Math.Clamp(max, 1, 200);
        return new
        {
            total = ordered.Count,
            shown = Math.Min(ordered.Count, limit),
            drafts = ordered.Take(limit).Select(d =>
            {
                var dueDate = DateOnly.TryParseExact(d.IssueDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var issue)
                    && d.DaysUntilDueDate is { } days
                    ? issue.AddDays(days).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                    : null;

                return new
                {
                    d.DraftId,
                    d.Uuid,
                    d.Type,
                    d.IssueDate,
                    d.DaysUntilDueDate,
                    dueDate,
                    d.InvoiceText,
                    d.YourReference,
                    d.OurReference,
                    d.OrderReference,
                    d.Currency,
                    d.BankAccountNumber,
                    d.ProjectId,
                    project = d.ProjectId is { } p ? projectNames.GetValueOrDefault(p) : null,
                    netKr = ToolSupport.Kr(d.Net),
                    grossKr = ToolSupport.Kr(d.Gross),
                    customers = (d.Customers ?? []).Select(c => new { c.ContactId, c.Name, c.CustomerNumber }).ToList(),
                    lines = (d.Lines ?? []).Select(l => InvoiceFormatting.FormatInvoiceLine(l, accountNames, computeMissingTotals: true)).ToList()
                };
            }).ToList()
        };
    });

    [McpServerTool(Name = "preview_invoice_draft", Title = "Forhåndsvis fakturautkast", ReadOnly = true, Idempotent = false, OpenWorld = true)]
    [Description("Validerer et salgsfakturautkast og viser nøyaktig hva som vil bli opprettet (uten å skrive noe til Fiken). Bruker MVA-type OUTSIDE (utenfor MVA-loven). Gir et confirmationToken (gyldig i 15 min) når alt er gyldig. Vis oppsummeringen og advarslene til brukeren, og kall create_invoice_draft bare etter at brukeren uttrykkelig har sagt ja.")]
    public Task<object> PreviewInvoiceDraft(
        [Description("Kundens contactId i Fiken (finn med find_customers).")] long customerId,
        [Description("Varelinjer med beskrivelse, antall, stykkpris i kroner og eventuelt inntektskonto per linje.")] InvoiceLineArgument[] lines,
        [Description("Felles inntektskonto (3000-3999, f.eks. \"3907\" eller \"3920\") for linjer uten egen incomeAccount.")] string? incomeAccount = null,
        [Description("Valgfri prosjekt-ID (projectId) i Fiken.")] long? projectId = null,
        [Description("Fakturadato (ÅÅÅÅ-MM-DD). Standard er i dag.")] string? issueDate = null,
        [Description("Antall dager til forfall (0-365). Standard er kundens betalingsfrist eller innstilling.")] int? daysUntilDueDate = null,
        [Description("Eksakt forfallsdato (ÅÅÅÅ-MM-DD). Kan ikke kombineres med daysUntilDueDate.")] string? dueDate = null,
        [Description("Fakturatekst til kunden.")] string? invoiceText = null,
        [Description("Deres referanse (hos kunden).")] string? yourReference = null,
        [Description("Vår referanse.")] string? ourReference = null,
        [Description("Ordrereferanse.")] string? orderReference = null,
        [Description("Bankkontonummer for innbetaling. Utelat for å bruke foretakets aktive bankkonto.")] string? bankAccountNumber = null,
        CancellationToken ct = default) => ToolSupport.Run<object>(async () =>
    {
        var slug = await context.GetCompanySlugAsync(ct);
        var today = ToolSupport.Today(time);
        var company = await context.GetActiveCompanyAsync(ct);
        var settings = await configStore.LoadSettingsAsync(ct);

        FikenContact? customer = null;
        if (customerId > 0)
        {
            try
            {
                customer = await purchasing.GetContactAsync(slug, customerId, ct);
            }
            catch (FikenApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                customer = null;
            }
        }

        var incomeAccounts = await lookups.GetAccountsAsync(slug, FikenLookups.IncomeRange, ct);
        var projects = await lookups.GetProjectsAsync(slug, ct);
        var bankAccounts = await lookups.GetBankAccountsAsync(slug, ct);
        var existingDrafts = await fiken.GetInvoiceDraftsAsync(slug, ct);
        var customerInvoices = customer is null
            ? []
            : await fiken.GetInvoicesAsync(slug, customerId: customer.ContactId, issueDateFrom: today.AddDays(-90), ct: ct);

        var input = new InvoiceDraftInput(
            customerId,
            ToolSupport.ParseDate(issueDate, nameof(issueDate)),
            daysUntilDueDate,
            ToolSupport.ParseDate(dueDate, nameof(dueDate)),
            incomeAccount,
            projectId,
            invoiceText,
            yourReference,
            ourReference,
            orderReference,
            bankAccountNumber,
            (lines ?? []).Select(l => new InvoiceDraftLineInput(
                l.Description,
                l.Quantity,
                l.UnitPriceKr,
                l.IncomeAccount,
                l.Comment)).ToList());

        var validation = InvoiceDraftValidator.Validate(
            input,
            new InvoiceDraftContext(
                incomeAccounts,
                projects,
                bankAccounts,
                existingDrafts,
                customerInvoices,
                customer,
                mcpSettings.InvoiceVatType,
                settings.DefaultDaysUntilDueDate,
                settings.DefaultBankAccountNumber,
                settings.DefaultOurReference,
                today));

        var decision = WriteGuard.Decide(company, mcpSettings.AllowedDraftCompanies);
        var accountNames = incomeAccounts.GroupBy(a => a.Code).ToDictionary(g => g.Key, g => g.First().Name);
        var projectNames = projects.GroupBy(p => p.ProjectId).ToDictionary(g => g.Key, g => g.First().Name);

        var summaryLines = (validation.Request?.Lines ?? []).Select(l =>
        {
            var unitOre = l.UnitPrice ?? 0;
            var lineTotalOre = (long)Math.Round(unitOre * l.Quantity, 0, MidpointRounding.AwayFromZero);
            return new
            {
                l.Description,
                l.Comment,
                l.Quantity,
                unitPriceKr = unitOre / 100m,
                lineTotalKr = lineTotalOre / 100m,
                l.IncomeAccount,
                accountName = ContactLedgerBuilder.ResolveAccountName(l.IncomeAccount, accountNames),
                l.VatType
            };
        }).ToList();

        var summary = validation.Request is null
            ? null
            : BuildSummary(
                company,
                customer!,
                validation.Request,
                validation.EffectiveDueDate,
                validation.TotalKr,
                accountNames,
                projectNames,
                validation.Warnings);

        string? token = null;
        DateTimeOffset? expiresAt = null;
        if (validation.IsValid && decision.Allowed)
        {
            (token, expiresAt) = pendingDrafts.Add(slug, validation.Request!, summary!);
        }

        return new
        {
            valid = validation.IsValid,
            writeAllowed = decision.Allowed,
            writePolicy = decision.Reason,
            confirmationToken = token,
            expiresAt,
            company = new { company.Slug, company.Name, company.IsTestCompany },
            customer = customer is null ? null : new { customer.ContactId, customer.Name, customer.CustomerNumber, customer.Email },
            type = validation.Request?.Type,
            issueDate = validation.Request?.IssueDate,
            daysUntilDueDate = validation.Request?.DaysUntilDueDate,
            dueDate = validation.EffectiveDueDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            projectId = validation.Request?.ProjectId,
            projectName = validation.Request?.ProjectId is { } pid ? projectNames.GetValueOrDefault(pid) : null,
            bankAccountNumber = validation.Request?.BankAccountNumber,
            invoiceText = validation.Request?.InvoiceText,
            yourReference = validation.Request?.YourReference,
            ourReference = validation.Request?.OurReference,
            orderReference = validation.Request?.OrderReference,
            vatType = mcpSettings.InvoiceVatType,
            lines = summaryLines,
            totalKr = validation.TotalKr,
            errors = validation.Errors,
            warnings = validation.Warnings,
            summary,
            nextStep = token is not null
                ? "Vis oppsummeringen og advarslene for brukeren. Kall create_invoice_draft med confirmationToken bare etter at brukeren har sagt ja."
                : validation.IsValid
                    ? "Fakturautkastet er gyldig, men kan ikke opprettes i dette foretaket (se writePolicy)."
                    : "Rett feilene og kall preview_invoice_draft på nytt."
        };
    });

    [McpServerTool(Name = "create_invoice_draft", Title = "Opprett fakturautkast", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true)]
    [Description("Oppretter salgsfakturautkastet som ble forhåndsvist med preview_invoice_draft. Krever confirmationToken fra forhåndsvisningen og at brukeren har bekreftet. Utkastet blir IKKE sendt, fullført eller bokført.")]
    public Task<object> CreateInvoiceDraft(
        [Description("Token fra preview_invoice_draft (kan brukes én gang, gyldig i 15 min).")] string confirmationToken,
        McpServer? server = null,
        CancellationToken ct = default) => ToolSupport.Run<object>(async () =>
    {
        const string invalidToken = "Ukjent, brukt eller utløpt confirmationToken. Kall preview_invoice_draft på nytt og få ny bekreftelse fra brukeren.";
        await writeGuard.EnsureAllowedAsync(ct);
        var slug = await context.GetCompanySlugAsync(ct);
        if (!pendingDrafts.TryPeek(confirmationToken, out var preview) || preview is null)
        {
            throw new McpException(invalidToken);
        }

        if (!string.Equals(preview.CompanySlug, slug, StringComparison.OrdinalIgnoreCase))
        {
            throw new McpException("Foretaket er endret siden forhåndsvisningen. Kall preview_invoice_draft på nytt.");
        }

        // Tokenet forbrukes før bekreftelsen: avslår brukeren, kreves ny forhåndsvisning.
        if (!pendingDrafts.TryTake(confirmationToken, out var pending) || pending is null)
        {
            throw new McpException(invalidToken);
        }

        // Skrivevern + bekreftelse direkte fra brukeren (elicitation) med oppsummeringen fra forhåndsvisningen.
        await writeGuard.EnsureAllowedAndConfirmedAsync(server, $"Opprette dette salgsfakturautkastet i Fiken?\n\n{pending.Summary}", ct);

        CreatedResourceResult created;
        try
        {
            created = await fiken.CreateInvoiceDraftAsync(slug, pending.Request, ct);
        }
        catch (Exception ex) when (ex is TaskCanceledException or HttpRequestException)
        {
            throw new McpException(
                "Fiken svarte ikke på opprettelsen. Utkastet kan likevel være opprettet: sjekk list_invoice_drafts før du prøver på nytt.", ex);
        }

        return new
        {
            created = true,
            draftId = created.Id,
            pending.Summary,
            reminder = "Utkastet er IKKE sendt, fullført eller bokført. Kontroller det i Fiken (Salg → Fakturaer → Utkast) og send derfra."
        };
    });

    /// <summary>
    /// Teksten brukeren bekrefter i serverens dialog. Viser alt som sendes til Fiken.
    /// </summary>
    internal static string BuildSummary(
        ActiveCompany company,
        FikenContact customer,
        FikenInvoiceDraftRequest request,
        DateOnly? dueDate,
        decimal totalKr,
        IReadOnlyDictionary<string, string> accountNames,
        IReadOnlyDictionary<long, string> projectNames,
        IReadOnlyList<string> warnings)
    {
        var nb = CultureInfo.GetCultureInfo("nb-NO");
        var text = new StringBuilder();
        var dueText = dueDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "–";
        var projectText = request.ProjectId is { } pid
            ? $"{pid}{(projectNames.GetValueOrDefault(pid) is { } pName ? $" {pName}" : "")}"
            : "uten prosjekt";

        text.Append(CultureInfo.InvariantCulture,
            $"Salgsfakturautkast i «{company.Name ?? company.Slug}» til {customer.Name} (id {customer.ContactId}), " +
            $"fakturadato {request.IssueDate ?? "–"}, forfall {dueText} ({request.DaysUntilDueDate} dager), " +
            $"prosjekt {projectText}, bankkonto {request.BankAccountNumber ?? "–"}");

        if (!string.IsNullOrWhiteSpace(request.OrderReference))
        {
            text.Append(CultureInfo.InvariantCulture, $", ordreref. {request.OrderReference}");
        }

        if (!string.IsNullOrWhiteSpace(request.YourReference))
        {
            text.Append(CultureInfo.InvariantCulture, $", deres ref. {request.YourReference}");
        }

        if (!string.IsNullOrWhiteSpace(request.OurReference))
        {
            text.Append(CultureInfo.InvariantCulture, $", vår ref. {request.OurReference}");
        }

        text.Append('.');
        if (!string.IsNullOrWhiteSpace(request.InvoiceText))
        {
            text.Append(CultureInfo.InvariantCulture, $"\nFakturatekst: {request.InvoiceText}");
        }

        foreach (var line in request.Lines)
        {
            var account = !string.IsNullOrWhiteSpace(line.IncomeAccount) && accountNames.GetValueOrDefault(line.IncomeAccount) is { } accName
                ? $"{line.IncomeAccount} {accName}"
                : line.IncomeAccount;
            var unitOre = line.UnitPrice ?? 0;
            var lineTotalOre = (long)Math.Round(unitOre * line.Quantity, 0, MidpointRounding.AwayFromZero);
            var commentSuffix = string.IsNullOrWhiteSpace(line.Comment) ? "" : $" ({line.Comment})";
            text.Append(CultureInfo.InvariantCulture,
                $"\n- {line.Description}{commentSuffix}: {line.Quantity.ToString("0.####", nb)} × {(unitOre / 100m).ToString("N2", nb)} kr = {(lineTotalOre / 100m).ToString("N2", nb)} kr (konto {account}, MVA {line.VatType})");
        }

        text.Append(CultureInfo.InvariantCulture, $"\nTotalt {totalKr.ToString("N2", nb)} kr. Bare fakturautkast – sendes og bokføres IKKE.");
        if (warnings.Count > 0)
        {
            text.Append("\nAdvarsler: ").Append(string.Join(" | ", warnings));
        }

        return text.ToString();
    }
}
