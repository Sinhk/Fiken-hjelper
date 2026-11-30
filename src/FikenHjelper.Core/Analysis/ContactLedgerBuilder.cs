using FikenHjelper.Core.Budgeting;
using FikenHjelper.Core.Fiken;

namespace FikenHjelper.Core.Analysis;

public sealed record LedgerProjectRef(long ProjectId, string? Name);

public sealed record LedgerEntryLineView(
    string? Account,
    string? AccountName,
    decimal? DebitKr,
    decimal? CreditKr,
    decimal AmountKr,
    string? VatCode,
    IReadOnlyList<LedgerProjectRef> Projects);

public sealed record LedgerPaymentView(
    long? PaymentId,
    string? Date,
    decimal AmountKr,
    string? Account,
    string? AccountName,
    decimal? FeeKr,
    string? Currency);

public sealed record LedgerJournalEntryView(
    long JournalEntryId,
    long? TransactionId,
    string? TransactionType,
    int? JournalEntryNumber,
    string? Date,
    string? Description,
    bool Deleted,
    IReadOnlyList<LedgerEntryLineView> Lines,
    IReadOnlyList<FikenAttachment> Attachments);

public sealed record ContactSaleLedgerItem(
    long SaleId,
    long? TransactionId,
    string? SaleNumber,
    string? Date,
    string? DueDate,
    string? Kind,
    decimal GrossKr,
    decimal TotalPaidKr,
    decimal OutstandingKr,
    bool Settled,
    string? SettledDate,
    bool WriteOff,
    IReadOnlyList<LedgerPaymentView> Payments);

public sealed record ContactPurchaseLedgerItem(
    long PurchaseId,
    long? TransactionId,
    string? Identifier,
    string? Date,
    string? DueDate,
    string? Kind,
    decimal GrossKr,
    decimal TotalPaidKr,
    decimal OutstandingKr,
    bool Paid,
    bool Settled,
    string? SettledDate,
    IReadOnlyList<LedgerPaymentView> Payments);

public sealed record ContactLedgerSummary(
    decimal OpenSalesKr,
    decimal OpenPurchasesKr,
    decimal NetOpenKr,
    decimal? CustomerLedgerPeriodNetKr,
    decimal? SupplierLedgerPeriodNetKr,
    decimal CombinedLedgerPeriodNetKr);

public sealed record ContactLedgerReport(
    FikenContact Contact,
    ContactLedgerSummary Summary,
    IReadOnlyList<ContactSaleLedgerItem> Sales,
    IReadOnlyList<ContactPurchaseLedgerItem> Purchases,
    int TotalJournalEntries,
    IReadOnlyList<LedgerJournalEntryView> JournalEntries,
    IReadOnlyList<string> Observations);

/// <summary>
/// Ren formatering og sammenstilling av enkeltbilag, betalinger og kontaktreskontro (1500/2400/1920)
/// for å kontrollere oppgjør og motregning.
/// </summary>
public static class ContactLedgerBuilder
{
    public static string? ResolveAccountName(string? account, IReadOnlyDictionary<string, string> accountNames)
    {
        ArgumentNullException.ThrowIfNull(accountNames);
        if (string.IsNullOrWhiteSpace(account))
        {
            return null;
        }

        var trimmed = account.Trim();
        if (accountNames.TryGetValue(trimmed, out var exact))
        {
            return exact;
        }

        var colonIndex = trimmed.IndexOf(':');
        if (colonIndex > 0 && accountNames.TryGetValue(trimmed[..colonIndex], out var mainName))
        {
            return mainName;
        }

        return null;
    }

    public static LedgerEntryLineView FormatLine(
        FikenJournalEntryLine line,
        IReadOnlyDictionary<string, string> accountNames,
        IReadOnlyDictionary<long, string> projectNames)
    {
        ArgumentNullException.ThrowIfNull(line);
        ArgumentNullException.ThrowIfNull(accountNames);
        ArgumentNullException.ThrowIfNull(projectNames);

        var projects = (line.ProjectId ?? [])
            .Select(id => new LedgerProjectRef(id, projectNames.GetValueOrDefault(id)))
            .ToList();

        return new LedgerEntryLineView(
            line.Account,
            ResolveAccountName(line.Account, accountNames),
            line.Amount > 0 ? line.Amount / 100m : null,
            line.Amount < 0 ? -line.Amount / 100m : null,
            line.Amount / 100m,
            line.VatCode,
            projects);
    }

    public static LedgerJournalEntryView FormatJournalEntry(
        FikenJournalEntry entry,
        IReadOnlyDictionary<string, string> accountNames,
        IReadOnlyDictionary<long, string> projectNames)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return new LedgerJournalEntryView(
            entry.JournalEntryId,
            entry.TransactionId,
            entry.TransactionType,
            entry.JournalEntryNumber,
            entry.Date,
            entry.Description,
            entry.Deleted,
            (entry.Lines ?? []).Select(l => FormatLine(l, accountNames, projectNames)).ToList(),
            entry.Attachments ?? []);
    }

    public static LedgerPaymentView FormatPayment(
        FikenPayment payment,
        IReadOnlyDictionary<string, string> accountNames)
    {
        ArgumentNullException.ThrowIfNull(payment);
        var amountOre = payment.AmountInNok ?? payment.Amount ?? 0;
        return new LedgerPaymentView(
            payment.PaymentId,
            payment.Date,
            amountOre / 100m,
            payment.Account,
            ResolveAccountName(payment.Account, accountNames),
            payment.Fee is { } fee ? fee / 100m : null,
            payment.Currency);
    }

    public static ContactLedgerReport Build(
        FikenContact contact,
        IReadOnlyList<FikenSale> sales,
        IReadOnlyList<FikenPurchase> purchases,
        IReadOnlyList<FikenJournalEntry> journalEntries,
        IReadOnlyDictionary<string, string> accountNames,
        IReadOnlyDictionary<long, string> projectNames,
        int maxEntries = 50)
    {
        ArgumentNullException.ThrowIfNull(contact);
        ArgumentNullException.ThrowIfNull(sales);
        ArgumentNullException.ThrowIfNull(purchases);
        ArgumentNullException.ThrowIfNull(journalEntries);
        ArgumentNullException.ThrowIfNull(accountNames);
        ArgumentNullException.ThrowIfNull(projectNames);

        var activeSales = sales.Where(s => !s.Deleted).ToList();
        var activePurchases = purchases.Where(p => !p.Deleted).ToList();

        var saleItems = activeSales
            .OrderByDescending(s => s.Date, StringComparer.Ordinal)
            .ThenByDescending(s => s.SaleId)
            .Select(s => BuildSaleItem(s, accountNames))
            .ToList();

        var purchaseItems = activePurchases
            .OrderByDescending(p => p.Date, StringComparer.Ordinal)
            .ThenByDescending(p => p.PurchaseId)
            .Select(p => BuildPurchaseItem(p, accountNames))
            .ToList();

        var knownTransactionIds = activeSales
            .Select(s => s.TransactionId)
            .Concat(activePurchases.Select(p => p.TransactionId))
            .Where(id => id.HasValue)
            .Select(id => id!.Value)
            .ToHashSet();

        var matchedEntries = journalEntries
            .Where(e =>
                (e.TransactionId is { } tid && knownTransactionIds.Contains(tid))
                || (e.Lines ?? []).Any(l => IsContactAccount(l.Account, contact)))
            .ToList();

        decimal? customerNet = string.IsNullOrWhiteSpace(contact.CustomerAccountCode) ? null : 0m;
        decimal? supplierNet = string.IsNullOrWhiteSpace(contact.SupplierAccountCode) ? null : 0m;
        foreach (var line in matchedEntries.SelectMany(e => e.Lines ?? []))
        {
            if (customerNet.HasValue && MatchesAccount(line.Account, contact.CustomerAccountCode!))
            {
                customerNet += line.Amount / 100m;
            }

            if (supplierNet.HasValue && MatchesAccount(line.Account, contact.SupplierAccountCode!))
            {
                supplierNet += line.Amount / 100m;
            }
        }

        var openSalesKr = saleItems.Where(s => !s.Settled && !s.WriteOff).Sum(s => s.OutstandingKr);
        var openPurchasesKr = purchaseItems.Where(p => !p.Settled && !p.Paid).Sum(p => p.OutstandingKr);
        var summary = new ContactLedgerSummary(
            openSalesKr,
            openPurchasesKr,
            openSalesKr - openPurchasesKr,
            customerNet,
            supplierNet,
            (customerNet ?? 0m) + (supplierNet ?? 0m));

        var limit = Math.Clamp(maxEntries, 0, 200);
        var formattedEntries = matchedEntries
            .OrderByDescending(e => e.Date, StringComparer.Ordinal)
            .ThenByDescending(e => e.JournalEntryNumber ?? 0)
            .ThenByDescending(e => e.JournalEntryId)
            .Take(limit)
            .Select(e => FormatJournalEntry(e, accountNames, projectNames))
            .ToList();

        var observations = BuildObservations(saleItems, purchaseItems, openSalesKr, openPurchasesKr);

        return new ContactLedgerReport(
            contact,
            summary,
            saleItems,
            purchaseItems,
            matchedEntries.Count,
            formattedEntries,
            observations);
    }

    private static ContactSaleLedgerItem BuildSaleItem(FikenSale sale, IReadOnlyDictionary<string, string> accountNames)
    {
        var grossOre = sale.NetAmount is not null || sale.VatAmount is not null
            ? (sale.NetAmount ?? 0) + (sale.VatAmount ?? 0)
            : (sale.Lines ?? []).Sum(l => (l.NetPrice ?? 0) + (l.Vat ?? 0));
        var payments = (sale.SalePayments ?? []).Select(p => FormatPayment(p, accountNames)).ToList();
        var paidOre = sale.TotalPaid ?? (sale.SalePayments ?? []).Sum(p => p.AmountInNok ?? p.Amount ?? 0);
        var outstandingOre = sale.Settled || sale.WriteOff
            ? 0
            : (sale.OutstandingBalance ?? Math.Max(0, grossOre - paidOre));

        return new ContactSaleLedgerItem(
            sale.SaleId,
            sale.TransactionId,
            sale.SaleNumber,
            sale.Date,
            sale.DueDate,
            sale.Kind,
            grossOre / 100m,
            paidOre / 100m,
            outstandingOre / 100m,
            sale.Settled,
            sale.SettledDate,
            sale.WriteOff,
            payments);
    }

    public static long CalculatePurchaseOutstandingOre(FikenPurchase purchase)
    {
        ArgumentNullException.ThrowIfNull(purchase);
        if (purchase.Settled || purchase.Paid)
        {
            return 0;
        }

        var paidOre = (purchase.Payments ?? []).Sum(p => p.AmountInNok ?? p.Amount ?? 0);
        return Math.Max(0, purchase.GrossAmount - paidOre);
    }

    private static ContactPurchaseLedgerItem BuildPurchaseItem(FikenPurchase purchase, IReadOnlyDictionary<string, string> accountNames)
    {
        var payments = (purchase.Payments ?? []).Select(p => FormatPayment(p, accountNames)).ToList();
        var paidOre = (purchase.Payments ?? []).Sum(p => p.AmountInNok ?? p.Amount ?? 0);
        var outstandingOre = CalculatePurchaseOutstandingOre(purchase);

        return new ContactPurchaseLedgerItem(
            purchase.PurchaseId,
            purchase.TransactionId,
            purchase.Identifier,
            purchase.Date,
            purchase.DueDate,
            purchase.Kind,
            purchase.GrossAmount / 100m,
            paidOre / 100m,
            outstandingOre / 100m,
            purchase.Paid,
            purchase.Settled,
            purchase.SettledDate,
            payments);
    }

    private static List<string> BuildObservations(
        IReadOnlyList<ContactSaleLedgerItem> sales,
        IReadOnlyList<ContactPurchaseLedgerItem> purchases,
        decimal openSalesKr,
        decimal openPurchasesKr)
    {
        var observations = new List<string>();
        if (openSalesKr > 0 && openPurchasesKr > 0)
        {
            observations.Add("Kontakten har både åpne salg og åpne kjøp i perioden (mulig motregning).");
        }

        foreach (var sale in sales)
        {
            var label = string.IsNullOrWhiteSpace(sale.SaleNumber) ? $"salg {sale.SaleId}" : $"salg {sale.SaleNumber}";
            AddPaymentObservations(observations, label, sale.Payments);
            if (!string.Equals(sale.Kind, "cash_sale", StringComparison.OrdinalIgnoreCase)
                && sale.Settled
                && !sale.WriteOff
                && sale.Payments.Count == 0
                && sale.TotalPaidKr == 0)
            {
                observations.Add($"Salg ({label}) er markert som oppgjort uten registrert betaling (manuelt oppgjort eller motregnet i Fiken).");
            }
        }

        foreach (var purchase in purchases)
        {
            var label = string.IsNullOrWhiteSpace(purchase.Identifier) ? $"kjøp {purchase.PurchaseId}" : $"kjøp {purchase.Identifier}";
            AddPaymentObservations(observations, label, purchase.Payments);
            if (!string.Equals(purchase.Kind, "cash_purchase", StringComparison.OrdinalIgnoreCase)
                && (purchase.Settled || purchase.Paid)
                && purchase.Payments.Count == 0)
            {
                observations.Add($"Kjøp ({label}) er markert som oppgjort uten registrert betaling (manuelt oppgjort eller motregnet i Fiken).");
            }
        }

        return observations;
    }

    private static void AddPaymentObservations(List<string> observations, string docLabel, IReadOnlyList<LedgerPaymentView> payments)
    {
        foreach (var payment in payments)
        {
            if (!string.IsNullOrWhiteSpace(payment.Account) && !IsBankAccount(payment.Account))
            {
                var nameSuffix = string.IsNullOrWhiteSpace(payment.AccountName) ? "" : $" ({payment.AccountName})";
                observations.Add(
                    $"Betaling på {docLabel} er ført mot konto {payment.Account}{nameSuffix} i stedet for bankkonto (1920–1959) (mulig motregning eller mellomkonto).");
            }
        }
    }

    private static bool IsBankAccount(string? account) =>
        BudgetReportBuilder.TryParseAccount(account, out var accountNumber)
        && accountNumber is >= 1920 and <= 1959;

    private static bool IsContactAccount(string? account, FikenContact contact) =>
        (!string.IsNullOrWhiteSpace(contact.CustomerAccountCode) && MatchesAccount(account, contact.CustomerAccountCode))
        || (!string.IsNullOrWhiteSpace(contact.SupplierAccountCode) && MatchesAccount(account, contact.SupplierAccountCode));

    private static bool MatchesAccount(string? account, string expected) =>
        !string.IsNullOrWhiteSpace(account)
        && string.Equals(account.Trim(), expected.Trim(), StringComparison.Ordinal);
}
