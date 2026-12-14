using System.ComponentModel;
using System.Globalization;
using FikenHjelper.Core.Analysis;
using FikenHjelper.Core.Budgeting;
using FikenHjelper.Core.Fiken;
using FikenHjelper.Mcp.Services;
using ModelContextProtocol.Server;

namespace FikenHjelper.Mcp.Tools;

[McpServerToolType]
public sealed class LedgerTools(
    BudgetReportService reports,
    FikenContextService context,
    FikenLookups lookups,
    IFikenPurchasingClient purchasing,
    IFikenClient fiken,
    TimeProvider time)
{
    internal const string DebitCreditNote =
        "Fortegn i posteringer (journalEntries): positivt beløp (debitKr) er debet, negativt beløp (creditKr) er kredit. " +
        "På reskontro betyr debet på 1500:* økt kundefordring (eller tilbakebetaling) og kredit på 2400:* økt leverandørgjeld.";

    [McpServerTool(Name = "inspect_transaction", Title = "Inspiser bilag eller transaksjon", ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Slår opp ett enkeltbilag, kjøp, salg eller transaksjon i Fiken og viser alle posteringslinjer (inkludert balanse- og reskontrokonti som 1500, 2400 og 1920), betalinger, varelinjer (når saleId oppgis) og eventuell slettet/annullert-status. Oppgi nøyaktig én av transactionId, journalEntryId, purchaseId eller saleId.")]
    public Task<object> InspectTransaction(
        [Description("Transaksjons-ID i Fiken (transactionId).")] long? transactionId = null,
        [Description("Posterings-ID i Fiken (journalEntryId).")] long? journalEntryId = null,
        [Description("Kjøps-ID i Fiken (purchaseId).")] long? purchaseId = null,
        [Description("Salgs-ID i Fiken (saleId).")] long? saleId = null,
        CancellationToken ct = default) => ToolSupport.Run<object>(async () =>
    {
        var count = (transactionId.HasValue ? 1 : 0)
            + (journalEntryId.HasValue ? 1 : 0)
            + (purchaseId.HasValue ? 1 : 0)
            + (saleId.HasValue ? 1 : 0);
        if (count != 1)
        {
            throw new ArgumentException("Oppgi nøyaktig én av transactionId, journalEntryId, purchaseId og saleId.");
        }

        if ((transactionId ?? journalEntryId ?? purchaseId ?? saleId) <= 0)
        {
            throw new ArgumentException("ID-en må være et positivt tall.");
        }

        var slug = await context.GetCompanySlugAsync(ct);
        var accounts = await lookups.GetAccountsAsync(slug, FikenLookups.AllAccountsRange, ct);
        var projects = await lookups.GetProjectsAsync(slug, ct);
        var accountNames = accounts.GroupBy(a => a.Code).ToDictionary(g => g.Key, g => g.First().Name);
        var projectNames = projects.GroupBy(p => p.ProjectId).ToDictionary(g => g.Key, g => g.First().Name);

        object? source = null;
        long? resolvedTransactionId = transactionId;
        FikenJournalEntry? fallbackEntry = null;

        if (purchaseId is { } pid)
        {
            var purchase = await purchasing.GetPurchaseAsync(slug, pid, ct);
            resolvedTransactionId = purchase.TransactionId;
            source = new
            {
                type = "purchase",
                purchase.PurchaseId,
                purchase.TransactionId,
                purchase.Identifier,
                purchase.Date,
                purchase.DueDate,
                purchase.Kind,
                purchase.Paid,
                purchase.Settled,
                purchase.SettledDate,
                purchase.Deleted,
                supplier = purchase.Supplier is null
                    ? null
                    : new { purchase.Supplier.ContactId, purchase.Supplier.Name, purchase.Supplier.SupplierAccountCode },
                grossKr = purchase.GrossAmount / 100m,
                outstandingKr = ContactLedgerBuilder.CalculatePurchaseOutstandingOre(purchase) / 100m,
                payments = (purchase.Payments ?? []).Select(p => ContactLedgerBuilder.FormatPayment(p, accountNames)).ToList()
            };
        }
        else if (saleId is { } sid)
        {
            var sale = await purchasing.GetSaleAsync(slug, sid, ct);
            resolvedTransactionId = sale.TransactionId;
            var grossOre = sale.NetAmount is not null || sale.VatAmount is not null
                ? (sale.NetAmount ?? 0) + (sale.VatAmount ?? 0)
                : (sale.Lines ?? []).Sum(l => (l.NetPrice ?? 0) + (l.Vat ?? 0));

            FikenInvoice? matchedInvoice = null;
            if (string.Equals(sale.Kind, "invoice", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    matchedInvoice = await InvoiceFormatting.FindInvoiceForSaleAsync(fiken, slug, sale, ct);
                }
                catch (FikenApiException)
                {
                    // Behold salgs- og posteringsdata hvis fakturaoppslaget feiler.
                }
            }

            var saleLines = (sale.Lines ?? [])
                .Select(l => InvoiceFormatting.FormatOrderLine(l, accountNames, projectNames))
                .ToList();

            source = new
            {
                type = "sale",
                sale.SaleId,
                sale.TransactionId,
                sale.SaleNumber,
                sale.Date,
                sale.DueDate,
                sale.Kind,
                sale.Settled,
                sale.SettledDate,
                sale.WriteOff,
                sale.Deleted,
                customer = sale.Customer is null
                    ? null
                    : new { sale.Customer.ContactId, sale.Customer.Name, sale.Customer.CustomerAccountCode },
                grossKr = grossOre / 100m,
                totalPaidKr = ToolSupport.Kr(sale.TotalPaid),
                outstandingKr = ToolSupport.Kr(sale.OutstandingBalance),
                payments = (sale.SalePayments ?? []).Select(p => ContactLedgerBuilder.FormatPayment(p, accountNames)).ToList(),
                lines = saleLines.Count > 0 ? saleLines : null,
                invoice = matchedInvoice is null
                    ? null
                    : InvoiceFormatting.FormatEmbeddedInvoice(matchedInvoice, accountNames, projectNames)
            };
        }
        else if (journalEntryId is { } jeid)
        {
            fallbackEntry = await purchasing.GetJournalEntryAsync(slug, jeid, ct);
            resolvedTransactionId = fallbackEntry.TransactionId;
            source = new
            {
                type = "journalEntry",
                fallbackEntry.JournalEntryId,
                fallbackEntry.JournalEntryNumber,
                fallbackEntry.TransactionId,
                fallbackEntry.TransactionType,
                fallbackEntry.Date,
                fallbackEntry.Description,
                fallbackEntry.Deleted
            };
        }

        FikenTransaction? tx = null;
        if (resolvedTransactionId is { } txId)
        {
            tx = await purchasing.GetTransactionAsync(slug, txId, ct);
        }

        var rawEntries = tx?.Entries ?? (fallbackEntry is not null ? [fallbackEntry] : []);
        var formattedEntries = rawEntries
            .Select(e => ContactLedgerBuilder.FormatJournalEntry(e, accountNames, projectNames))
            .ToList();

        return new
        {
            source,
            transaction = tx is null
                ? null
                : new
                {
                    tx.TransactionId,
                    tx.Type,
                    tx.Description,
                    tx.CreatedDate,
                    tx.LastModifiedDate,
                    tx.Deleted
                },
            entries = formattedEntries,
            signNote = DebitCreditNote
        };
    });

    [McpServerTool(Name = "inspect_contact_ledger", Title = "Inspiser kontaktreskontro", ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Slår opp en kontakt (kunde og/eller leverandør, f.eks. en speidergruppe) og viser salg, kjøp, betalinger med betalingskonto og reskontroposteringer på 1500/2400 i valgt periode, for å kontrollere oppgjør, motregning og bankavstemming.")]
    public Task<object> InspectContactLedger(
        [Description("Kontaktens contactId i Fiken.")] long? contactId = null,
        [Description("Del av kontaktens navn (brukes hvis contactId ikke er oppgitt).")] string? contactName = null,
        [Description("År for perioden (standard inneværende år). Brukes når dateFrom/dateTo ikke oppgis.")] int? year = null,
        [Description("Startdato for perioden (ÅÅÅÅ-MM-DD).")] string? dateFrom = null,
        [Description("Sluttdato for perioden (ÅÅÅÅ-MM-DD). Maks 3 års spenn.")] string? dateTo = null,
        [Description("Vis bare åpne (ikke oppgjorte) salg og kjøp.")] bool onlyOpen = false,
        [Description("Maks antall posteringer som returneres (0-200).")] int maxEntries = 50,
        CancellationToken ct = default) => ToolSupport.Run<object>(async () =>
    {
        if (contactId is null && string.IsNullOrWhiteSpace(contactName))
        {
            throw new ArgumentException("Oppgi enten contactId eller contactName.");
        }

        if (contactId is <= 0)
        {
            throw new ArgumentException("contactId må være et positivt tall.", nameof(contactId));
        }

        var today = ToolSupport.Today(time);
        var (from, to) = ResolvePeriod(year, dateFrom, dateTo, today);
        var slug = await context.GetCompanySlugAsync(ct);

        FikenContact? contact = null;
        if (contactId is { } cid)
        {
            contact = await purchasing.GetContactAsync(slug, cid, ct);
        }
        else
        {
            var query = contactName!.Trim();
            var allContacts = await lookups.GetContactsAsync(slug, ct);
            var candidates = allContacts
                .Where(c => string.Equals(c.Name.Trim(), query, StringComparison.CurrentCultureIgnoreCase))
                .ToList();
            if (candidates.Count == 0)
            {
                candidates = allContacts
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
                    message = $"Fant ingen aktiv kontakt som matcher «{query}».",
                    contactCandidates = Array.Empty<object>()
                };
            }

            if (candidates.Count > 1)
            {
                return new
                {
                    found = false,
                    query,
                    message = "Flere mulige kontakter. Velg riktig contactId og kall inspect_contact_ledger på nytt med contactId.",
                    contactCandidates = candidates.Select(c => new
                    {
                        c.ContactId,
                        c.Name,
                        c.OrganizationNumber,
                        c.Customer,
                        c.Supplier,
                        c.CustomerAccountCode,
                        c.SupplierAccountCode
                    }).ToList()
                };
            }

            contact = candidates[0];
        }

        var entriesInPeriod = new List<FikenJournalEntry>();
        for (var y = from.Year; y <= to.Year; y++)
        {
            var yearEntries = await reports.GetJournalEntriesAsync(slug, y, refresh: false, ct);
            foreach (var entry in yearEntries)
            {
                if (DateOnly.TryParseExact(entry.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
                    && d >= from && d <= to)
                {
                    entriesInPeriod.Add(entry);
                }
            }
        }

        var sales = await purchasing.GetSalesAsync(
            slug,
            settled: onlyOpen ? false : null,
            dateFrom: from,
            contactId: contact.ContactId,
            dateTo: to,
            ct: ct);
        var purchases = await purchasing.GetPurchasesAsync(
            slug,
            contactId: contact.ContactId,
            dateFrom: from,
            dateTo: to,
            paid: onlyOpen ? false : null,
            ct: ct);
        var accounts = await lookups.GetAccountsAsync(slug, FikenLookups.AllAccountsRange, ct);
        var projects = await lookups.GetProjectsAsync(slug, ct);
        var accountNames = accounts.GroupBy(a => a.Code).ToDictionary(g => g.Key, g => g.First().Name);
        var projectNames = projects.GroupBy(p => p.ProjectId).ToDictionary(g => g.Key, g => g.First().Name);

        var report = ContactLedgerBuilder.Build(contact, sales, purchases, entriesInPeriod, accountNames, projectNames, maxEntries);

        return new
        {
            found = true,
            period = new
            {
                from = from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                to = to.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                onlyOpen
            },
            contact = new
            {
                contact.ContactId,
                contact.Name,
                contact.OrganizationNumber,
                contact.Customer,
                contact.Supplier,
                contact.CustomerAccountCode,
                contact.SupplierAccountCode
            },
            report.Summary,
            report.Sales,
            report.Purchases,
            report.TotalJournalEntries,
            report.JournalEntries,
            report.Observations,
            signNote = DebitCreditNote
        };
    });

    internal static (DateOnly From, DateOnly To) ResolvePeriod(int? year, string? dateFrom, string? dateTo, DateOnly today)
    {
        var parsedFrom = ToolSupport.ParseDate(dateFrom, nameof(dateFrom));
        var parsedTo = ToolSupport.ParseDate(dateTo, nameof(dateTo));

        DateOnly from;
        DateOnly to;
        if (parsedFrom is null && parsedTo is null)
        {
            var y = ToolSupport.ValidateYear(year ?? today.Year);
            from = new DateOnly(y, 1, 1);
            to = new DateOnly(y, 12, 31);
        }
        else
        {
            from = parsedFrom ?? new DateOnly(parsedTo!.Value.Year, 1, 1);
            to = parsedTo ?? new DateOnly(parsedFrom!.Value.Year, 12, 31);
        }

        if (from > to)
        {
            throw new ArgumentException("dateFrom kan ikke være etter dateTo.");
        }

        if (to.DayNumber - from.DayNumber > 366 * 3)
        {
            throw new ArgumentException("Datointervallet kan maksimalt være 3 år.");
        }

        for (var y = from.Year; y <= to.Year; y++)
        {
            ToolSupport.ValidateYear(y);
        }

        return (from, to);
    }
}
