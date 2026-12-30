using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using FikenHjelper.Core.Fiken;

namespace FikenHjelper.E2ETests.Infrastructure;

/// <summary>
/// Falsk Fiken for ende-til-ende-tester. Implementerer både <see cref="IFikenClient"/> og
/// <see cref="IFikenPurchasingClient"/> (appen henter den siste via den første, se AddFikenApiClient).
/// Alle data er syntetiske og kan endres fra testene før eller under kjøring. Skrivekall lagres i
/// <see cref="CreatedInvoiceDrafts"/> m.fl. og logges i <see cref="Calls"/>, og ingenting går ut på nettet.
/// </summary>
public sealed class FakeFikenClient : IFikenClient, IFikenPurchasingClient
{
    public const string DefaultSlug = "testkrets";

    private readonly ConcurrentQueue<string> _calls = new();
    private readonly ConcurrentQueue<FikenInvoiceDraftRequest> _createdInvoiceDrafts = new();
    private readonly ConcurrentQueue<FikenCreateContactRequest> _createdCustomers = new();
    private readonly ConcurrentQueue<FikenPurchaseDraftRequest> _createdPurchaseDrafts = new();
    private readonly Lock _gate = new();
    private const long FirstId = 500_000;
    private long _nextId = FirstId;

    public FakeFikenClient()
    {
        SeedDefaults(DateTime.Today.Year);
    }

    /// <summary>Tømmer alt (data, skrivekall, kalllogg og id-teller) og legger inn standarddataene på nytt.</summary>
    public void Reset()
    {
        lock (_gate)
        {
            Companies.Clear();
            Projects.Clear();
            Accounts.Clear();
            IncomeAccounts.Clear();
            BankAccounts.Clear();
            BankBalances.Clear();
            AccountBalances.Clear();
            Customers.Clear();
            Suppliers.Clear();
            JournalEntries.Clear();
            InvoiceDrafts.Clear();
            Invoices.Clear();
            UnsettledInvoices.Clear();
            InboxDocuments.Clear();
            EhfDocuments.Clear();
            Purchases.Clear();
            Sales.Clear();
            PurchaseDrafts.Clear();
            _calls.Clear();
            _createdInvoiceDrafts.Clear();
            _createdCustomers.Clear();
            _createdPurchaseDrafts.Clear();
            Interlocked.Exchange(ref _nextId, FirstId);
            SeedDefaults(DateTime.Today.Year);
        }
    }

    private long NextId() => Interlocked.Increment(ref _nextId);

    // Konfigurerbare data. Listene kan endres fra testene, men bør settes opp før siden åpnes.
    public List<FikenCompany> Companies { get; } = [];
    public List<FikenProject> Projects { get; } = [];
    public List<FikenAccount> Accounts { get; } = [];
    public List<FikenAccount> IncomeAccounts { get; } = [];
    public List<FikenBankAccount> BankAccounts { get; } = [];
    public List<FikenBankBalance> BankBalances { get; } = [];
    public List<FikenAccountBalance> AccountBalances { get; } = [];
    public List<FikenContact> Customers { get; } = [];
    public List<FikenContact> Suppliers { get; } = [];
    public List<FikenJournalEntry> JournalEntries { get; } = [];
    public List<FikenInvoiceDraftSummary> InvoiceDrafts { get; } = [];
    public List<FikenInvoice> Invoices { get; } = [];
    public List<FikenInvoice> UnsettledInvoices { get; } = [];
    public List<FikenInboxDocument> InboxDocuments { get; } = [];
    public List<FikenEhfDocument> EhfDocuments { get; } = [];
    public List<FikenPurchase> Purchases { get; } = [];
    public List<FikenSale> Sales { get; } = [];
    public List<FikenPurchaseDraft> PurchaseDrafts { get; } = [];

    /// <summary>Navn på alle kall, i rekkefølge (f.eks. <c>GetProjectsAsync</c>).</summary>
    public IReadOnlyList<string> Calls => _calls.ToArray();

    /// <summary>Skrivekall (opprett/legg ved) som er gjort. Skal være tom i tester som bare leser.</summary>
    public IReadOnlyList<string> WriteCalls => _calls.Where(IsWriteCall).ToArray();

    public IReadOnlyList<FikenInvoiceDraftRequest> CreatedInvoiceDrafts => _createdInvoiceDrafts.ToArray();
    public IReadOnlyList<FikenCreateContactRequest> CreatedCustomers => _createdCustomers.ToArray();
    public IReadOnlyList<FikenPurchaseDraftRequest> CreatedPurchaseDrafts => _createdPurchaseDrafts.ToArray();

    public int CallCount(string method) => _calls.Count(c => c == method);

    public void ClearCalls() => _calls.Clear();

    private static bool IsWriteCall(string name) =>
        name.StartsWith("Create", StringComparison.Ordinal)
        || name.StartsWith("Attach", StringComparison.Ordinal)
        || name.StartsWith("Upload", StringComparison.Ordinal);

    /// <summary>Samme kontroll som <c>FikenClient.ValidateSlug</c>.</summary>
    private static void ValidateSlug(string companySlug)
    {
        if (string.IsNullOrWhiteSpace(companySlug))
        {
            throw new FikenApiException(HttpStatusCode.BadRequest, "Ingen Fiken-foretak valgt. Velg foretak først.");
        }
    }

    private void Record(string method) => _calls.Enqueue(method);

    private static FikenApiException NotFound(string what) =>
        new(HttpStatusCode.NotFound, $"Fant ikke {what} i Fiken.", "404 Not Found (falsk Fiken)");

    // ---------- IFikenClient ----------

    public Task<IReadOnlyList<FikenCompany>> GetCompaniesAsync(string? apiTokenOverride = null, CancellationToken ct = default)
    {
        Record(nameof(GetCompaniesAsync));
        return Task.FromResult<IReadOnlyList<FikenCompany>>(Companies.ToArray());
    }

    public Task<IReadOnlyList<FikenContact>> GetCustomersAsync(string companySlug, CancellationToken ct = default)
    {
        ValidateSlug(companySlug);
        Record(nameof(GetCustomersAsync));
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<FikenContact>>(Customers.Where(c => c.Customer && !c.Inactive).ToArray());
        }
    }

    public Task<CreatedResourceResult> CreateCustomerAsync(string companySlug, FikenCreateContactRequest request, CancellationToken ct = default)
    {
        ValidateSlug(companySlug);
        Record(nameof(CreateCustomerAsync));
        _createdCustomers.Enqueue(request);
        lock (_gate)
        {
            var id = NextId();
            var number = Customers.Select(c => c.CustomerNumber ?? 0).DefaultIfEmpty(900_000).Max() + 1;
            Customers.Add(new FikenContact(
                id, request.Name, request.Email, request.OrganizationNumber, number, $"1500:{number}",
                request.Customer, Supplier: false, Inactive: false, DaysUntilInvoicingDueDate: null, Groups: null));
            return Task.FromResult(Created(companySlug, "contacts", id));
        }
    }

    public Task<IReadOnlyList<FikenProject>> GetProjectsAsync(string companySlug, bool? completed = null, CancellationToken ct = default)
    {
        ValidateSlug(companySlug);
        Record(nameof(GetProjectsAsync));
        IReadOnlyList<FikenProject> result = Projects
            .Where(p => completed is null || p.Completed == completed)
            .ToArray();
        return Task.FromResult(result);
    }

    public Task<IReadOnlyList<FikenAccount>> GetIncomeAccountsAsync(string companySlug, CancellationToken ct = default, string? apiTokenOverride = null)
    {
        ValidateSlug(companySlug);
        Record(nameof(GetIncomeAccountsAsync));
        return Task.FromResult<IReadOnlyList<FikenAccount>>(IncomeAccounts.ToArray());
    }

    public Task<IReadOnlyList<FikenBankAccount>> GetBankAccountsAsync(string companySlug, CancellationToken ct = default, string? apiTokenOverride = null)
    {
        ValidateSlug(companySlug);
        Record(nameof(GetBankAccountsAsync));
        return Task.FromResult<IReadOnlyList<FikenBankAccount>>(BankAccounts.Where(b => !b.Inactive).ToArray());
    }

    public Task<IReadOnlyList<FikenBankBalance>> GetBankBalancesAsync(string companySlug, DateOnly? date = null, CancellationToken ct = default)
    {
        ValidateSlug(companySlug);
        Record(nameof(GetBankBalancesAsync));
        IReadOnlyList<FikenBankBalance> result = BankBalances
            .Where(b => date is null
                || !DateOnly.TryParse(b.Date, CultureInfo.InvariantCulture, out var d)
                || d <= date.Value)
            .ToArray();
        return Task.FromResult(result);
    }

    public Task<IReadOnlyList<FikenAccountBalance>> GetAccountBalancesAsync(
        string companySlug,
        DateOnly date,
        long? fromAccount = null,
        long? toAccount = null,
        CancellationToken ct = default)
    {
        ValidateSlug(companySlug);
        Record(nameof(GetAccountBalancesAsync));
        IReadOnlyList<FikenAccountBalance> result = AccountBalances
            .Where(a =>
            {
                var main = a.Code.Split(':')[0];
                if (!long.TryParse(main, CultureInfo.InvariantCulture, out var codeNum))
                {
                    return true;
                }

                if (fromAccount is { } from && codeNum < from)
                {
                    return false;
                }

                if (toAccount is { } to && codeNum > to)
                {
                    return false;
                }

                return true;
            })
            .ToArray();
        return Task.FromResult(result);
    }

    public Task<IReadOnlyList<FikenInvoiceDraftSummary>> GetInvoiceDraftsAsync(string companySlug, CancellationToken ct = default)
    {
        ValidateSlug(companySlug);
        Record(nameof(GetInvoiceDraftsAsync));
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<FikenInvoiceDraftSummary>>(InvoiceDrafts.ToArray());
        }
    }

    public Task<CreatedResourceResult> CreateInvoiceDraftAsync(string companySlug, FikenInvoiceDraftRequest request, CancellationToken ct = default)
    {
        ValidateSlug(companySlug);
        Record(nameof(CreateInvoiceDraftAsync));
        _createdInvoiceDrafts.Enqueue(request);
        lock (_gate)
        {
            var id = NextId();
            // Beløp i øre: enhetspris × antall per linje, avrundet til hele øre. Brutto legger på mva etter mvaKode.
            var net = request.Lines.Sum(l => LineOre(l.UnitPrice, l.Quantity));
            var gross = request.Lines.Sum(l => LineOre(l.UnitPrice, l.Quantity) + (long)Math.Round(LineOre(l.UnitPrice, l.Quantity) * VatRate(l.VatType), MidpointRounding.AwayFromZero));
            var customer = Customers.FirstOrDefault(c => c.ContactId == request.CustomerId);
            // Duplikatsjekken i appen bruker kunde, prosjekt og fakturatekst, så de tas med her. Merk: ProjectId her
            // speiler appens modell (FikenInvoiceDraftSummary.ProjectId, flatt «projectId»), som er bekreftet mot
            // GET /invoices/drafts i testforetaket.
            InvoiceDrafts.Add(new FikenInvoiceDraftSummary(
                id,
                request.Uuid,
                request.Type,
                request.IssueDate,
                request.DaysUntilDueDate,
                request.InvoiceText,
                request.OrderReference,
                net,
                gross,
                request.ProjectId,
                customer is null ? [] : [customer],
                YourReference: request.YourReference,
                OurReference: request.OurReference,
                Currency: request.Currency,
                BankAccountNumber: request.BankAccountNumber,
                Lines: request.Lines.Select(l => new FikenInvoiceLine(
                    Description: l.Description,
                    Comment: l.Comment,
                    Quantity: l.Quantity,
                    UnitPrice: l.UnitPrice,
                    Net: LineOre(l.UnitPrice, l.Quantity),
                    Vat: 0,
                    Gross: LineOre(l.UnitPrice, l.Quantity),
                    IncomeAccount: l.IncomeAccount,
                    VatType: l.VatType)).ToArray()));
            return Task.FromResult(Created(companySlug, "invoices/drafts", id));
        }
    }

    public Task<FikenInvoiceDraftSummary> GetInvoiceDraftAsync(string companySlug, long draftId, CancellationToken ct = default)
    {
        ValidateSlug(companySlug);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(draftId);
        Record(nameof(GetInvoiceDraftAsync));
        lock (_gate)
        {
            return Found(InvoiceDrafts.FirstOrDefault(d => d.DraftId == draftId), "fakturautkastet");
        }
    }

    public Task<IReadOnlyList<FikenJournalEntry>> GetJournalEntriesAsync(string companySlug, DateOnly from, DateOnly to, CancellationToken ct = default)
    {
        ValidateSlug(companySlug);
        Record(nameof(GetJournalEntriesAsync));
        IReadOnlyList<FikenJournalEntry> result = JournalEntries
            .Where(e => DateOnly.TryParse(e.Date, CultureInfo.InvariantCulture, out var date) && date >= from && date <= to)
            .ToArray();
        return Task.FromResult(result);
    }

    public Task<IReadOnlyList<FikenInvoice>> GetInvoicesAsync(
        string companySlug,
        long? customerId = null,
        DateOnly? issueDateFrom = null,
        DateOnly? issueDateTo = null,
        bool? settled = null,
        string? orderReference = null,
        long? invoiceNumber = null,
        CancellationToken ct = default)
    {
        ValidateSlug(companySlug);
        Record(nameof(GetInvoicesAsync));
        lock (_gate)
        {
            var unsettledIds = UnsettledInvoices.Select(i => i.InvoiceId).ToHashSet();
            IReadOnlyList<FikenInvoice> result = Invoices
                .Concat(UnsettledInvoices)
                .DistinctBy(i => i.InvoiceId)
                .Where(i => customerId is null || i.Customer?.ContactId == customerId)
                .Where(i => InRange(i.IssueDate, issueDateFrom, issueDateTo))
                .Where(i => settled is null || (i.Sale?.Settled ?? !unsettledIds.Contains(i.InvoiceId)) == settled)
                .Where(i => string.IsNullOrWhiteSpace(orderReference)
                    || string.Equals(i.OrderReference?.Trim(), orderReference.Trim(), StringComparison.Ordinal))
                .Where(i => invoiceNumber is null || i.InvoiceNumber == invoiceNumber)
                .ToArray();
            return Task.FromResult(result);
        }
    }

    public Task<FikenInvoice> GetInvoiceAsync(string companySlug, long invoiceId, CancellationToken ct = default)
    {
        ValidateSlug(companySlug);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(invoiceId);
        Record(nameof(GetInvoiceAsync));
        lock (_gate)
        {
            return Found(
                Invoices.Concat(UnsettledInvoices).FirstOrDefault(i => i.InvoiceId == invoiceId),
                "fakturaen");
        }
    }

    public Task<IReadOnlyList<FikenInvoice>> GetUnsettledInvoicesAsync(string companySlug, CancellationToken ct = default)
    {
        ValidateSlug(companySlug);
        Record(nameof(GetUnsettledInvoicesAsync));
        return Task.FromResult<IReadOnlyList<FikenInvoice>>(UnsettledInvoices.ToArray());
    }

    // ---------- IFikenPurchasingClient ----------

    public Task<IReadOnlyList<FikenInboxDocument>> GetInboxDocumentsAsync(string companySlug, string status = "unused", string? nameContains = null, CancellationToken ct = default)
    {
        ValidateSlug(companySlug);
        Record(nameof(GetInboxDocumentsAsync));
        IReadOnlyList<FikenInboxDocument> result = InboxDocuments
            .Where(d => status == "all" || (status == "used") == d.Status)
            .Where(d => string.IsNullOrWhiteSpace(nameContains) || (d.Name ?? "").Contains(nameContains, StringComparison.CurrentCultureIgnoreCase))
            .ToArray();
        return Task.FromResult(result);
    }

    public Task<FikenInboxDocument> GetInboxDocumentAsync(string companySlug, long inboxDocumentId, CancellationToken ct = default)
    {
        ValidateSlug(companySlug);
        Record(nameof(GetInboxDocumentAsync));
        return Found(InboxDocuments.FirstOrDefault(d => d.DocumentId == inboxDocumentId), "innboksdokumentet");
    }

    public Task<IReadOnlyList<FikenEhfDocument>> GetEhfDocumentsAsync(string companySlug, string? status = "unprocessed", DateOnly? issueDateFrom = null, CancellationToken ct = default)
    {
        ValidateSlug(companySlug);
        Record(nameof(GetEhfDocumentsAsync));
        if (status is not null && status is not ("unprocessed" or "used" or "processed"))
        {
            throw new ArgumentException($"Ugyldig EHF-status '{status}'.", nameof(status));
        }

        IReadOnlyList<FikenEhfDocument> result = EhfDocuments
            .Where(d => status is null || d.Status == status)
            .Where(d => issueDateFrom is null || !DateOnly.TryParse(d.IssueDate, CultureInfo.InvariantCulture, out var issued) || issued >= issueDateFrom)
            .ToArray();
        return Task.FromResult(result);
    }

    public Task<FikenEhfDocument> GetEhfDocumentAsync(string companySlug, long ehfDocumentId, CancellationToken ct = default)
    {
        ValidateSlug(companySlug);
        Record(nameof(GetEhfDocumentAsync));
        return Found(EhfDocuments.FirstOrDefault(d => d.EhfDocumentId == ehfDocumentId), "EHF-dokumentet");
    }

    public Task<IReadOnlyList<FikenPurchase>> GetPurchasesAsync(string companySlug, long? contactId = null, DateOnly? dateFrom = null, DateOnly? dateTo = null, bool? paid = null, CancellationToken ct = default)
    {
        ValidateSlug(companySlug);
        Record(nameof(GetPurchasesAsync));
        IReadOnlyList<FikenPurchase> result = Purchases
            .Where(p => contactId is null || p.Supplier?.ContactId == contactId)
            .Where(p => paid is null || p.Paid == paid)
            .Where(p => InRange(p.Date, dateFrom, dateTo))
            .ToArray();
        return Task.FromResult(result);
    }

    public Task<IReadOnlyList<FikenSale>> GetSalesAsync(string companySlug, bool? settled = null, DateOnly? dateFrom = null, long? contactId = null, DateOnly? dateTo = null, CancellationToken ct = default)
    {
        ValidateSlug(companySlug);
        Record(nameof(GetSalesAsync));
        IReadOnlyList<FikenSale> result = Sales
            .Where(s => settled is null || s.Settled == settled)
            .Where(s => contactId is null || s.Customer?.ContactId == contactId)
            .Where(s => InRange(s.Date, dateFrom, dateTo))
            .ToArray();
        return Task.FromResult(result);
    }

    public Task<FikenTransaction> GetTransactionAsync(string companySlug, long transactionId, CancellationToken ct = default)
    {
        ValidateSlug(companySlug);
        Record(nameof(GetTransactionAsync));
        var entries = JournalEntries.Where(e => e.TransactionId == transactionId).ToArray();
        return Found(
            entries.Length == 0 ? null : new FikenTransaction(transactionId, null, null, entries[0].Description, entries[0].TransactionType, entries),
            "transaksjonen");
    }

    public Task<FikenJournalEntry> GetJournalEntryAsync(string companySlug, long journalEntryId, CancellationToken ct = default)
    {
        ValidateSlug(companySlug);
        Record(nameof(GetJournalEntryAsync));
        return Found(JournalEntries.FirstOrDefault(e => e.JournalEntryId == journalEntryId), "posteringen");
    }

    public Task<FikenPurchase> GetPurchaseAsync(string companySlug, long purchaseId, CancellationToken ct = default)
    {
        ValidateSlug(companySlug);
        Record(nameof(GetPurchaseAsync));
        return Found(Purchases.FirstOrDefault(p => p.PurchaseId == purchaseId), "kjøpet");
    }

    public Task<FikenSale> GetSaleAsync(string companySlug, long saleId, CancellationToken ct = default)
    {
        ValidateSlug(companySlug);
        Record(nameof(GetSaleAsync));
        return Found(Sales.FirstOrDefault(s => s.SaleId == saleId), "salget");
    }

    public Task<IReadOnlyList<FikenPurchaseDraft>> GetPurchaseDraftsAsync(string companySlug, CancellationToken ct = default)
    {
        ValidateSlug(companySlug);
        Record(nameof(GetPurchaseDraftsAsync));
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<FikenPurchaseDraft>>(PurchaseDrafts.ToArray());
        }
    }

    public Task<CreatedResourceResult> CreatePurchaseDraftAsync(string companySlug, FikenPurchaseDraftRequest request, CancellationToken ct = default)
    {
        ValidateSlug(companySlug);
        Record(nameof(CreatePurchaseDraftAsync));
        _createdPurchaseDrafts.Enqueue(request);
        lock (_gate)
        {
            var id = NextId();
            var contact = Suppliers.FirstOrDefault(s => s.ContactId == request.ContactId);
            PurchaseDrafts.Add(new FikenPurchaseDraft(
                id, null, request.InvoiceIssueDate, request.DueDate, request.InvoiceNumber, contact, Paid: false, Attachments: [],
                request.Lines.Select(l => new FikenDraftLineResult(l.Text, l.VatType, l.Account, l.Net, l.Gross, null)).ToArray()));
            return Task.FromResult(Created(companySlug, "purchases/drafts", id));
        }
    }

    public Task<CreatedResourceResult> AttachDocumentToPurchaseDraftAsync(string companySlug, long draftId, PurchaseDocumentSource source, CancellationToken ct = default)
    {
        ValidateSlug(companySlug);
        Record(nameof(AttachDocumentToPurchaseDraftAsync));
        // Som FikenClient: ingen id, bare eventuell Location fra svaret.
        return Task.FromResult(new CreatedResourceResult(null, null));
    }

    public Task<CreatedResourceResult> UploadAttachmentToPurchaseDraftAsync(string companySlug, long draftId, FikenUploadFile file, CancellationToken ct = default)
    {
        ValidateSlug(companySlug);
        Record(nameof(UploadAttachmentToPurchaseDraftAsync));
        // Som FikenClient: ingen id, bare eventuell Location fra svaret.
        return Task.FromResult(new CreatedResourceResult(null, null));
    }

    public Task<IReadOnlyList<FikenAccount>> GetAccountsAsync(string companySlug, string range, CancellationToken ct = default)
    {
        ValidateSlug(companySlug);
        Record(nameof(GetAccountsAsync));
        var ranges = ParseRanges(range);
        IReadOnlyList<FikenAccount> result = Accounts
            .Where(a => int.TryParse(a.Code.Split(':')[0], out var code) && ranges.Any(r => code >= r.From && code <= r.To))
            .ToArray();
        return Task.FromResult(result);
    }

    public Task<IReadOnlyList<FikenContact>> GetContactsAsync(string companySlug, string? name = null, string? organizationNumber = null, CancellationToken ct = default)
    {
        ValidateSlug(companySlug);
        Record(nameof(GetContactsAsync));
        lock (_gate)
        {
            return Task.FromResult(Filter(Customers.Concat(Suppliers).DistinctBy(c => c.ContactId), name, organizationNumber));
        }
    }

    public Task<IReadOnlyList<FikenContact>> GetSuppliersAsync(string companySlug, string? name = null, string? organizationNumber = null, CancellationToken ct = default)
    {
        ValidateSlug(companySlug);
        Record(nameof(GetSuppliersAsync));
        return Task.FromResult(Filter(Suppliers.Where(c => c.Supplier), name, organizationNumber));
    }

    public Task<FikenContact> GetContactAsync(string companySlug, long contactId, CancellationToken ct = default)
    {
        ValidateSlug(companySlug);
        Record(nameof(GetContactAsync));
        lock (_gate)
        {
            return Found(Customers.Concat(Suppliers).FirstOrDefault(c => c.ContactId == contactId), "kontakten");
        }
    }

    public Task<FikenDownloadedFile> DownloadDocumentAsync(string documentUrl, long maxBytes, CancellationToken ct = default)
    {
        Record(nameof(DownloadDocumentAsync));
        return Task.FromException<FikenDownloadedFile>(NotFound("dokumentet"));
    }

    // ---------- Hjelpere ----------

    private static long LineOre(long? unitPrice, decimal quantity) =>
        (long)Math.Round((unitPrice ?? 0) * quantity, MidpointRounding.AwayFromZero);

    private static decimal VatRate(string? vatType) => vatType?.ToUpperInvariant() switch
    {
        "HIGH" => 0.25m,
        "MEDIUM" => 0.15m,
        "LOW" => 0.12m,
        "RAW_FISH" => 0.1111m,
        _ => 0m
    };

    private static Task<T> Found<T>(T? value, string what) where T : class =>
        value is null ? Task.FromException<T>(NotFound(what)) : Task.FromResult(value);

    private static CreatedResourceResult Created(string slug, string path, long id) =>
        new(id, new Uri($"https://api.fiken.no/api/v2/companies/{slug}/{path}/{id}"));

    private static bool InRange(string? date, DateOnly? from, DateOnly? to) =>
        !DateOnly.TryParse(date, CultureInfo.InvariantCulture, out var d)
        || ((from is null || d >= from) && (to is null || d <= to));

    private static IReadOnlyList<FikenContact> Filter(IEnumerable<FikenContact> source, string? name, string? organizationNumber) =>
        source
            .Where(c => !c.Inactive)
            .Where(c => string.IsNullOrWhiteSpace(name) || c.Name.Contains(name, StringComparison.CurrentCultureIgnoreCase))
            .Where(c => string.IsNullOrWhiteSpace(organizationNumber) || c.OrganizationNumber == organizationNumber)
            .ToArray();

    private static List<(int From, int To)> ParseRanges(string range) =>
        range.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(part => part.Split('-', 2))
            .Where(p => int.TryParse(p[0], out _) && (p.Length == 1 || int.TryParse(p[1], out _)))
            .Select(p => (int.Parse(p[0], CultureInfo.InvariantCulture), int.Parse(p[^1], CultureInfo.InvariantCulture)))
            .ToList();

    // ---------- Standarddata ----------

    /// <summary>Id-ene til standardprosjektene, så testene kan referere til dem.</summary>
    public static class ProjectIds
    {
        public const long Sommerleir = 100_001;
        public const long Lederkurs = 100_002;
        public const long Kretsting = 100_003;
        public const long Avsluttet = 100_004;
    }

    private void SeedDefaults(int year)
    {
        Companies.Add(new FikenCompany("Testkrets (falsk)", DefaultSlug, "999999999", "no", HasApiAccess: true, TestCompany: true));

        Projects.AddRange(
        [
            new FikenProject(ProjectIds.Sommerleir, "101", "Sommerleir", "Kretsens sommerleir", $"{year}-06-01", $"{year}-06-30", Completed: false),
            new FikenProject(ProjectIds.Lederkurs, "102", "Lederkurs", "Kurs for nye ledere", $"{year}-03-01", null, Completed: false),
            new FikenProject(ProjectIds.Kretsting, "103", "Kretsting", null, $"{year}-04-01", null, Completed: false),
            new FikenProject(ProjectIds.Avsluttet, "090", "Vinterfestival", null, $"{year - 1}-01-01", $"{year - 1}-02-28", Completed: true)
        ]);

        Accounts.AddRange(
        [
            new FikenAccount("3200", "Salgsinntekt, avgiftsfri"),
            new FikenAccount("3400", "Offentlig tilskudd"),
            new FikenAccount("3900", "Annen driftsinntekt"),
            new FikenAccount("4300", "Innkjøp av varer"),
            new FikenAccount("5000", "Lønnskostnad"),
            new FikenAccount("6300", "Leie lokale"),
            new FikenAccount("6800", "Kontorkostnad"),
            new FikenAccount("7140", "Reisekostnad"),
            new FikenAccount("7700", "Annen kostnad"),
            new FikenAccount("1920", "Bankinnskudd")
        ]);
        IncomeAccounts.AddRange(Accounts.Where(a => a.Code.StartsWith('3')));

        BankAccounts.Add(new FikenBankAccount(300_001, "Driftskonto", "1920:10001", "12345678903", "NORMAL", Inactive: false));

        string[] names = ["Kari Nordmann", "Ola Hansen", "Nina Berg", "Per Olsen", "Anne Solheim"];
        for (var i = 0; i < names.Length; i++)
        {
            var number = 900_001 + i;
            var email = names[i].ToLowerInvariant().Replace(' ', '.') + "@example.no";
            Customers.Add(new FikenContact(
                200_001 + i, names[i], email, null, number, $"1500:{number}", Customer: true, Supplier: false,
                Inactive: false, DaysUntilInvoicingDueDate: 14, Groups: null));
        }

        // Kunder for speidergruppene i FakeMinSpeidingClient (Sunndal har ingen med vilje, så den kan opprettes fra siden).
        Customers.Add(new FikenContact(
            200_101, FakeMinSpeidingClient.MoldeGroup, "kasserer.molde@example.no", null, 900_101, "1500:900101",
            Customer: true, Supplier: false, Inactive: false, DaysUntilInvoicingDueDate: 14, Groups: null));
        Customers.Add(new FikenContact(
            200_102, FakeMinSpeidingClient.AukraGroup, "kasserer.aukra@example.no", null, 900_102, "1500:900102",
            Customer: true, Supplier: false, Inactive: false, DaysUntilInvoicingDueDate: 14, Groups: null));

        Customers.Add(new FikenContact(
            200_103, FakeMinSpeidingClient.FraenaGroup, "kasserer.fraena@example.no", null, 900_103, "1500:900103",
            Customer: true, Supplier: false, Inactive: false, DaysUntilInvoicingDueDate: 14, Groups: null));

        // Debet er positivt og kredit negativt i øre. Resultatbidrag i kroner er -beløp/100 (se BudgetReportBuilder).
        foreach (var y in new[] { year, year - 1 })
        {
            var factor = y == year ? 100 : 90;
            AddEntry(y, 1, 5, "Deltakeravgift sommerleir", ("3200", -5_000_000L * factor / 100, ProjectIds.Sommerleir), ("1920", 5_000_000L * factor / 100, null));
            AddEntry(y, 2, 6, "Leie av leirplass", ("6300", 1_800_000L * factor / 100, ProjectIds.Sommerleir), ("1920", -1_800_000L * factor / 100, null));
            AddEntry(y, 3, 3, "Kursavgift lederkurs", ("3200", -2_400_000L * factor / 100, ProjectIds.Lederkurs), ("1920", 2_400_000L * factor / 100, null));
            AddEntry(y, 4, 3, "Kursleder lederkurs", ("5000", 900_000L * factor / 100, ProjectIds.Lederkurs), ("1920", -900_000L * factor / 100, null));
            AddEntry(y, 5, 4, "Tilskudd kretsting", ("3400", -1_500_000L * factor / 100, ProjectIds.Kretsting), ("1920", 1_500_000L * factor / 100, null));
            AddEntry(y, 6, 4, "Lokale kretsting", ("6300", 600_000L * factor / 100, ProjectIds.Kretsting), ("1920", -600_000L * factor / 100, null));
            // Uten prosjekt: vises som ufordelt i kontrollen.
            AddEntry(y, 7, 2, "Kontorrekvisita", ("6800", 120_000L * factor / 100, null), ("1920", -120_000L * factor / 100, null));
        }
    }

    private void AddEntry(int year, int number, int month, string description, params (string Account, long Amount, long? ProjectId)[] lines)
    {
        var id = 400_000 + (year % 100) * 100 + number;
        JournalEntries.Add(new FikenJournalEntry(
            id, id, "GeneralJournalEntry", number, description, $"{year}-{month:00}-15",
            lines.Select(l => new FikenJournalEntryLine(l.Amount, l.Account, null, l.ProjectId is { } p ? [p] : null)).ToArray()));
    }
}
