using System.Globalization;
using FikenHjelper.Core.Analysis;
using FikenHjelper.Core.Fiken;

namespace FikenHjelper.Mcp.Tools;

internal static class InvoiceFormatting
{
    public static object FormatInvoiceLine(
        FikenInvoiceLine line,
        IReadOnlyDictionary<string, string> accountNames,
        bool computeMissingTotals = false)
    {
        var netOre = line.NetInNok ?? line.Net;
        var vatOre = line.VatInNok ?? line.Vat;
        var grossOre = line.GrossInNok ?? line.Gross;

        if (computeMissingTotals
            && netOre is null
            && grossOre is null
            && line.UnitPrice is { } unitOre
            && line.Quantity is { } qty)
        {
            var discountFactor = line.Discount is { } disc ? 1m - (disc / 100m) : 1m;
            var computedNet = (long)Math.Round(unitOre * qty * discountFactor, 0, MidpointRounding.AwayFromZero);
            netOre = computedNet;
            grossOre = computedNet + (vatOre ?? 0);
        }

        return new
        {
            line.Description,
            line.Comment,
            line.Quantity,
            unitPriceKr = ToolSupport.Kr(line.UnitPrice),
            line.Discount,
            netKr = ToolSupport.Kr(netOre),
            vatKr = ToolSupport.Kr(vatOre),
            grossKr = ToolSupport.Kr(grossOre),
            line.IncomeAccount,
            accountName = ContactLedgerBuilder.ResolveAccountName(line.IncomeAccount, accountNames),
            line.VatType,
            line.VatInPercent,
            line.ProductId,
            line.ProductName
        };
    }

    public static object FormatOrderLine(
        FikenOrderLine line,
        IReadOnlyDictionary<string, string> accountNames,
        IReadOnlyDictionary<long, string> projectNames)
    {
        var grossOre = line.NetPrice is not null || line.Vat is not null
            ? (line.NetPrice ?? 0) + (line.Vat ?? 0)
            : (long?)null;

        return new
        {
            line.LineId,
            line.Description,
            netKr = ToolSupport.Kr(line.NetPrice),
            vatKr = ToolSupport.Kr(line.Vat),
            grossKr = ToolSupport.Kr(grossOre),
            line.Account,
            accountName = ContactLedgerBuilder.ResolveAccountName(line.Account, accountNames),
            line.VatType,
            line.ProjectId,
            projectName = line.ProjectId is { } pid ? projectNames.GetValueOrDefault(pid) : null
        };
    }

    public static object FormatInvoice(
        FikenInvoice inv,
        IReadOnlyDictionary<string, string> accountNames,
        IReadOnlyDictionary<long, string> projectNames,
        bool includeLines,
        bool includeSalePayments = false)
    {
        var netOre = inv.NetInNok ?? inv.Net;
        var vatOre = inv.VatInNok ?? inv.Vat;
        var grossOre = inv.GrossInNok ?? inv.Gross;

        return new
        {
            inv.InvoiceId,
            inv.InvoiceNumber,
            inv.IssueDate,
            inv.DueDate,
            inv.Currency,
            netKr = ToolSupport.Kr(netOre),
            vatKr = ToolSupport.Kr(vatOre),
            grossKr = ToolSupport.Kr(grossOre),
            inv.InvoiceText,
            inv.YourReference,
            inv.OurReference,
            inv.OrderReference,
            inv.Kid,
            inv.BankAccountNumber,
            customer = inv.Customer is null
                ? null
                : new
                {
                    inv.Customer.ContactId,
                    inv.Customer.Name,
                    inv.Customer.CustomerNumber,
                    inv.Customer.CustomerAccountCode
                },
            projects = FormatProjects(inv.Projects, projectNames),
            sale = inv.Sale is null
                ? null
                : new
                {
                    inv.Sale.SaleId,
                    inv.Sale.TransactionId,
                    inv.Sale.SaleNumber,
                    inv.Sale.Settled,
                    inv.Sale.SettledDate,
                    totalPaidKr = ToolSupport.Kr(inv.Sale.TotalPaid),
                    outstandingKr = ToolSupport.Kr(inv.Sale.OutstandingBalance),
                    payments = includeSalePayments
                        ? (inv.Sale.SalePayments ?? []).Select(p => ContactLedgerBuilder.FormatPayment(p, accountNames)).ToList()
                        : null
                },
            lines = includeLines
                ? (inv.Lines ?? []).Select(l => FormatInvoiceLine(l, accountNames)).ToList()
                : null
        };
    }

    public static object FormatEmbeddedInvoice(
        FikenInvoice inv,
        IReadOnlyDictionary<string, string> accountNames,
        IReadOnlyDictionary<long, string> projectNames)
    {
        return new
        {
            inv.InvoiceId,
            inv.InvoiceNumber,
            inv.IssueDate,
            inv.DueDate,
            inv.InvoiceText,
            inv.YourReference,
            inv.OurReference,
            inv.OrderReference,
            inv.Kid,
            inv.BankAccountNumber,
            projects = FormatProjects(inv.Projects, projectNames),
            lines = (inv.Lines ?? []).Select(l => FormatInvoiceLine(l, accountNames)).ToList()
        };
    }

    public static async Task<FikenInvoice?> FindInvoiceForSaleAsync(
        IFikenClient fiken,
        string slug,
        FikenSale sale,
        CancellationToken ct)
    {
        DateOnly? dateFilter = DateOnly.TryParseExact(
            sale.Date,
            "yyyy-MM-dd",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out var parsedDate)
            ? parsedDate
            : null;

        var customerId = sale.Customer?.ContactId;
        var candidates = await fiken.GetInvoicesAsync(
            slug,
            customerId: customerId,
            issueDateFrom: dateFilter,
            issueDateTo: dateFilter,
            ct: ct);

        var matched = MatchInvoiceToSale(candidates, sale);
        if (matched is null && dateFilter.HasValue)
        {
            candidates = await fiken.GetInvoicesAsync(slug, customerId: customerId, ct: ct);
            matched = MatchInvoiceToSale(candidates, sale);
        }

        return matched;
    }

    public static FikenInvoice? MatchInvoiceToSale(IReadOnlyList<FikenInvoice> invoices, FikenSale sale)
    {
        var bySaleId = invoices.FirstOrDefault(i => i.Sale?.SaleId == sale.SaleId);
        if (bySaleId is not null)
        {
            return bySaleId;
        }

        if (!string.IsNullOrWhiteSpace(sale.Kid))
        {
            var kid = sale.Kid.Trim();
            var byKid = invoices
                .Where(i => string.Equals(i.Kid?.Trim(), kid, StringComparison.Ordinal))
                .ToList();
            if (byKid.Count == 1)
            {
                return byKid[0];
            }
        }

        if (long.TryParse(sale.SaleNumber?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var invoiceNumber))
        {
            var byNumber = invoices
                .Where(i => i.InvoiceNumber == invoiceNumber)
                .ToList();
            if (byNumber.Count == 1)
            {
                return byNumber[0];
            }
        }

        return null;
    }

    private static List<object> FormatProjects(
        IReadOnlyList<FikenProjectRef>? projects,
        IReadOnlyDictionary<long, string> projectNames) =>
        (projects ?? [])
            .Select(p => (object)new
            {
                p.ProjectId,
                p.Number,
                name = p.Name ?? projectNames.GetValueOrDefault(p.ProjectId)
            })
            .ToList();
}
