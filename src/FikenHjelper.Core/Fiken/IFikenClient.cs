namespace FikenHjelper.Core.Fiken;

public interface IFikenClient
{
    Task<IReadOnlyList<FikenCompany>> GetCompaniesAsync(
        string? apiTokenOverride = null,
        CancellationToken ct = default);

    Task<IReadOnlyList<FikenContact>> GetCustomersAsync(
        string companySlug,
        CancellationToken ct = default);

    Task<CreatedResourceResult> CreateCustomerAsync(
        string companySlug,
        FikenCreateContactRequest request,
        CancellationToken ct = default);

    Task<IReadOnlyList<FikenProject>> GetProjectsAsync(
        string companySlug,
        bool? completed = null,
        CancellationToken ct = default);

    Task<IReadOnlyList<FikenAccount>> GetIncomeAccountsAsync(
        string companySlug,
        CancellationToken ct = default,
        string? apiTokenOverride = null);

    Task<IReadOnlyList<FikenBankAccount>> GetBankAccountsAsync(
        string companySlug,
        CancellationToken ct = default,
        string? apiTokenOverride = null);

    /// <summary>Henter banksaldoer fra <c>GET /bankBalances</c>, eventuelt per en bestemt dato.</summary>
    Task<IReadOnlyList<FikenBankBalance>> GetBankBalancesAsync(
        string companySlug,
        DateOnly? date = null,
        CancellationToken ct = default);

    /// <summary>Henter bokførte kontosaldoer per dato fra <c>GET /accountBalances</c>, eventuelt avgrenset til kontointervall.</summary>
    Task<IReadOnlyList<FikenAccountBalance>> GetAccountBalancesAsync(
        string companySlug,
        DateOnly date,
        long? fromAccount = null,
        long? toAccount = null,
        CancellationToken ct = default);

    Task<IReadOnlyList<FikenInvoiceDraftSummary>> GetInvoiceDraftsAsync(
        string companySlug,
        CancellationToken ct = default);

    Task<FikenInvoiceDraftSummary> GetInvoiceDraftAsync(
        string companySlug,
        long draftId,
        CancellationToken ct = default);

    Task<CreatedResourceResult> CreateInvoiceDraftAsync(
        string companySlug,
        FikenInvoiceDraftRequest request,
        CancellationToken ct = default);

    /// <summary>Henter alle posteringer (journal entries) med dato i [from, to], inkludert linjer med konto og prosjekt.</summary>
    Task<IReadOnlyList<FikenJournalEntry>> GetJournalEntriesAsync(
        string companySlug,
        DateOnly from,
        DateOnly to,
        CancellationToken ct = default);

    /// <summary>Henter kundefakturaer med valgfrie filtre (<c>GET /invoices</c>), bl.a. fakturanummer.</summary>
    Task<IReadOnlyList<FikenInvoice>> GetInvoicesAsync(
        string companySlug,
        long? customerId = null,
        DateOnly? issueDateFrom = null,
        DateOnly? issueDateTo = null,
        bool? settled = null,
        string? orderReference = null,
        long? invoiceNumber = null,
        CancellationToken ct = default);

    /// <summary>Henter én kundefaktura med alle varelinjer (<c>GET /invoices/{invoiceId}</c>).</summary>
    Task<FikenInvoice> GetInvoiceAsync(
        string companySlug,
        long invoiceId,
        CancellationToken ct = default);

    /// <summary>Henter kundefakturaer som ikke er fullt betalt (<c>GET /invoices?settled=false</c>).</summary>
    Task<IReadOnlyList<FikenInvoice>> GetUnsettledInvoicesAsync(
        string companySlug,
        CancellationToken ct = default);
}
