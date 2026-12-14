using System.ComponentModel;
using System.Globalization;
using FikenHjelper.Core.Config;
using FikenHjelper.Core.Fiken;
using FikenHjelper.Mcp.Safety;
using FikenHjelper.Mcp.Services;
using ModelContextProtocol.Server;

namespace FikenHjelper.Mcp.Tools;

[McpServerToolType]
public sealed class ContextTools(
    FikenContextService context,
    FikenLookups lookups,
    IFikenPurchasingClient purchasing,
    ILocalConfigStore configStore,
    McpSettings mcpSettings)
{
    [McpServerTool(Name = "get_fiken_context", Title = "Fiken-foretak og status", ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Viser hvilket Fiken-foretak serveren bruker, om det er et testforetak, om kjøps- og salgsfakturautkast kan opprettes, og MVA-typene som brukes på utkast. Kall dette først i en ny samtale.")]
    public Task<object> GetFikenContext(CancellationToken ct) => ToolSupport.Run<object>(async () =>
    {
        var company = await context.GetActiveCompanyAsync(ct);
        var decision = WriteGuard.Decide(company, mcpSettings.AllowedDraftCompanies);
        var settings = await configStore.LoadSettingsAsync(ct);
        return new
        {
            company = new { company.Slug, company.Name, company.IsTestCompany, foundInFiken = company.Found },
            auth = settings.HasFikenOAuthTokens ? "OAuth2" : "API-nøkkel",
            companyOverriddenForMcp = !string.IsNullOrWhiteSpace(mcpSettings.CompanySlug),
            purchaseDraftsAllowed = decision.Allowed,
            invoiceDraftsAllowed = decision.Allowed,
            writePolicy = decision.Reason,
            purchaseVatType = mcpSettings.PurchaseVatType,
            invoiceVatType = mcpSettings.InvoiceVatType,
            localFileUploadDirectories = mcpSettings.ParsedAllowedUploadDirectories.Count > 0
                ? mcpSettings.ParsedAllowedUploadDirectories
                : null,
            notes = new[]
            {
                "Verktøyene oppretter aldri bokførte, betalte eller sendte bilag/fakturaer, bare kjøps- og salgsfakturautkast som må kontrolleres og fullføres i Fiken.",
                "Budsjett- og regnskapstall: inntekt positiv, kostnad negativ (samme regel som budsjettrapporten i Fase 3, verifisert mot ekte Fiken-data)."
            }
        };
    });

    [McpServerTool(Name = "list_projects", Title = "Prosjekter i Fiken", ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Lister prosjekter i Fiken (id, nummer, navn, datoer). Som standard bare aktive prosjekter.")]
    public Task<object> ListProjects(
        [Description("Ta med avsluttede prosjekter.")] bool includeCompleted = false,
        CancellationToken ct = default) => ToolSupport.Run<object>(async () =>
    {
        var slug = await context.GetCompanySlugAsync(ct);
        var projects = await lookups.GetProjectsAsync(slug, ct);
        return projects
            .Where(p => includeCompleted || !p.Completed)
            .OrderBy(p => p.Number, StringComparer.Ordinal)
            .ThenBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(p => new { p.ProjectId, p.Number, p.Name, p.StartDate, p.EndDate, p.Completed })
            .ToList();
    });

    [McpServerTool(Name = "list_accounts", Title = "Kontoplan", ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Lister kontoer fra kontoplanen i Fiken. Standard er kostnadskontoer (4000-7999).")]
    public Task<object> ListAccounts(
        [Description("Kontointervall, f.eks. \"4000-7999\" eller \"3000-3999, 6800\".")] string range = FikenLookups.ExpenseRange,
        CancellationToken ct = default) => ToolSupport.Run<object>(async () =>
    {
        var slug = await context.GetCompanySlugAsync(ct);
        var accounts = await lookups.GetAccountsAsync(slug, range, ct);
        return accounts.Select(a => new { a.Code, a.Name }).ToList();
    });

    [McpServerTool(Name = "find_suppliers", Title = "Finn leverandør", ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Søker etter leverandører (kontakter merket som leverandør) på navn eller organisasjonsnummer.")]
    public Task<object> FindSuppliers(
        [Description("Del av navnet eller organisasjonsnummeret (9 siffer).")] string nameOrOrgNumber,
        CancellationToken ct = default) => ToolSupport.Run<object>(async () =>
    {
        var slug = await context.GetCompanySlugAsync(ct);
        var query = (nameOrOrgNumber ?? string.Empty).Trim();
        if (query.Length < 2)
        {
            throw new ArgumentException("Oppgi minst to tegn.");
        }

        var digits = new string(query.Where(char.IsDigit).ToArray());
        var suppliers = digits.Length == 9
            ? await purchasing.GetSuppliersAsync(slug, organizationNumber: digits, ct: ct)
            : (await lookups.GetSuppliersAsync(slug, ct))
                .Where(s => s.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase))
                .ToList();

        return suppliers
            .Take(25)
            .Select(s => new { s.ContactId, s.Name, s.OrganizationNumber, s.Email })
            .ToList();
    });

    [McpServerTool(Name = "find_customers", Title = "Finn kunde", ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Søker etter aktive kunder (kontakter merket som kunde) på navn, kundenummer eller organisasjonsnummer.")]
    public Task<object> FindCustomers(
        [Description("Del av navnet, kundenummeret eller organisasjonsnummeret (9 siffer).")] string query,
        CancellationToken ct = default) => ToolSupport.Run<object>(async () =>
    {
        var slug = await context.GetCompanySlugAsync(ct);
        var trimmed = (query ?? string.Empty).Trim();
        if (trimmed.Length < 2)
        {
            throw new ArgumentException("Oppgi minst to tegn.");
        }

        var customers = await lookups.GetCustomersAsync(slug, ct);
        var digits = new string(trimmed.Where(char.IsDigit).ToArray());
        var isCustomerNumber = int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var customerNumber);

        IEnumerable<FikenContact> matches;
        if (digits.Length == 9)
        {
            matches = customers.Where(c =>
                string.Equals(new string((c.OrganizationNumber ?? string.Empty).Where(char.IsDigit).ToArray()), digits, StringComparison.Ordinal));
        }
        else
        {
            matches = customers.Where(c =>
                c.Name.Contains(trimmed, StringComparison.CurrentCultureIgnoreCase)
                || (isCustomerNumber && c.CustomerNumber == customerNumber));
        }

        return matches
            .OrderByDescending(c => string.Equals(c.Name.Trim(), trimmed, StringComparison.CurrentCultureIgnoreCase))
            .ThenBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase)
            .Take(25)
            .Select(c => new
            {
                c.ContactId,
                c.Name,
                c.OrganizationNumber,
                c.Email,
                c.CustomerNumber,
                c.DaysUntilInvoicingDueDate
            })
            .ToList();
    });
}
