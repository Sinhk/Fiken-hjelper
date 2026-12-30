using System.Globalization;
using System.Text;
using FikenHjelper.Core.Fiken;
using Raffinert.FuzzySharp;

namespace FikenHjelper.Core.Analysis;

/// <summary>
/// Sammenligner banktransaksjoner fra en lokal kontoutskrift mot bokførte posteringer på en
/// valgt bankkonto (1920:*) i Fiken, finner uførete transaksjoner og foreslår match mot åpne
/// kundefakturaer, salg og kjøp. Ren lesing/analyse – skriver aldri til Fiken.
/// </summary>
public static class BankStatementReconciler
{
    public const int DefaultDateToleranceDays = 5;
    public const int MaxDateToleranceDays = 14;
    private static readonly CultureInfo Nb = CultureInfo.GetCultureInfo("nb-NO");

    public static BankStatementReconciliationReport Reconcile(
        BankStatementParseResult statement,
        string accountCode,
        IReadOnlyList<FikenJournalEntry> journalEntries,
        IReadOnlyList<FikenInvoice> unsettledInvoices,
        IReadOnlyList<FikenSale> unsettledSales,
        IReadOnlyList<FikenPurchase> unpaidPurchases,
        int dateToleranceDays = DefaultDateToleranceDays,
        int maxSuggestionsPerTransaction = 3)
    {
        ArgumentNullException.ThrowIfNull(statement);
        ArgumentException.ThrowIfNullOrWhiteSpace(accountCode);
        ArgumentNullException.ThrowIfNull(journalEntries);
        ArgumentNullException.ThrowIfNull(unsettledInvoices);
        ArgumentNullException.ThrowIfNull(unsettledSales);
        ArgumentNullException.ThrowIfNull(unpaidPurchases);

        var tolerance = Math.Clamp(dateToleranceDays, 0, MaxDateToleranceDays);
        var normalizedAccountCode = accountCode.Trim();
        var ledgerMovements = ExtractLedgerMovements(journalEntries, normalizedAccountCode);

        // 1-til-1 matching på eksakt beløp i øre + dato innen toleranse, sortert etter minste datoavstand og best tekstlikhet.
        var pairs = new List<(int StatementIndex, int LedgerIndex, int DateDiff, int TextScore)>();
        for (var si = 0; si < statement.Transactions.Count; si++)
        {
            var tx = statement.Transactions[si];
            for (var li = 0; li < ledgerMovements.Count; li++)
            {
                var lm = ledgerMovements[li];
                if (tx.AmountOre != lm.AmountOre)
                {
                    continue;
                }

                var dateDiff = Math.Abs(tx.Date.DayNumber - lm.Date.DayNumber);
                if (dateDiff > tolerance)
                {
                    continue;
                }

                var textScore = ComputeTextSimilarity(tx, lm.Description);
                pairs.Add((si, li, dateDiff, textScore));
            }
        }

        pairs.Sort((a, b) =>
        {
            var c = a.DateDiff.CompareTo(b.DateDiff);
            if (c != 0)
            {
                return c;
            }

            c = b.TextScore.CompareTo(a.TextScore);
            if (c != 0)
            {
                return c;
            }

            c = a.StatementIndex.CompareTo(b.StatementIndex);
            return c != 0 ? c : a.LedgerIndex.CompareTo(b.LedgerIndex);
        });

        var matchedStatementIndices = new HashSet<int>();
        var matchedLedgerIndices = new HashSet<int>();
        var matched = new List<MatchedBankTransaction>();

        foreach (var (si, li, dateDiff, _) in pairs)
        {
            if (matchedStatementIndices.Contains(si) || matchedLedgerIndices.Contains(li))
            {
                continue;
            }

            matchedStatementIndices.Add(si);
            matchedLedgerIndices.Add(li);
            matched.Add(new MatchedBankTransaction(statement.Transactions[si], ledgerMovements[li], dateDiff));
        }

        matched.Sort((a, b) => a.Statement.Date.CompareTo(b.Statement.Date) is var c && c != 0
            ? c
            : a.Statement.RowNumber.CompareTo(b.Statement.RowNumber));

        var openCandidates = BuildOpenCandidates(unsettledInvoices, unsettledSales, unpaidPurchases);

        var unmatched = new List<UnmatchedBankTransaction>();
        for (var si = 0; si < statement.Transactions.Count; si++)
        {
            if (matchedStatementIndices.Contains(si))
            {
                continue;
            }

            var tx = statement.Transactions[si];
            var suggestions = SuggestOpenItems(tx, openCandidates, maxSuggestionsPerTransaction);
            unmatched.Add(new UnmatchedBankTransaction(tx, suggestions));
        }

        unmatched.Sort((a, b) => a.Statement.Date.CompareTo(b.Statement.Date) is var c && c != 0
            ? c
            : a.Statement.RowNumber.CompareTo(b.Statement.RowNumber));

        // Bokførte bevegelser på bankkontoen innen kontoutskriftens datointervall som ikke matchet noen banklinje.
        var unmatchedLedger = new List<LedgerBankMovement>();
        if (statement.PeriodFrom is { } from && statement.PeriodTo is { } to)
        {
            for (var li = 0; li < ledgerMovements.Count; li++)
            {
                if (matchedLedgerIndices.Contains(li))
                {
                    continue;
                }

                var lm = ledgerMovements[li];
                if (lm.Date >= from && lm.Date <= to)
                {
                    unmatchedLedger.Add(lm);
                }
            }
        }

        unmatchedLedger.Sort((a, b) => a.Date.CompareTo(b.Date) is var c && c != 0
            ? c
            : a.JournalEntryId.CompareTo(b.JournalEntryId));

        var warnings = new List<string>(statement.Warnings);
        if (unmatched.Count > 0)
        {
            warnings.Add($"Fant {unmatched.Count} banktransaksjon(er) som ikke er bokført på {normalizedAccountCode} innen ±{tolerance} dager.");
        }

        if (unmatchedLedger.Count > 0)
        {
            warnings.Add($"Fant {unmatchedLedger.Count} bokført(e) bevegelse(r) på {normalizedAccountCode} i perioden som ikke matchet kontoutskriften.");
        }

        var summary = new BankStatementReconciliationSummary(
            TotalStatementTransactions: statement.Transactions.Count,
            MatchedCount: matched.Count,
            UnmatchedStatementCount: unmatched.Count,
            UnmatchedLedgerCount: unmatchedLedger.Count,
            StatementNetKr: statement.Transactions.Sum(t => t.AmountOre) / 100m,
            UnmatchedStatementInKr: unmatched.Where(u => u.Statement.AmountOre > 0).Sum(u => u.Statement.AmountOre) / 100m,
            UnmatchedStatementOutKr: unmatched.Where(u => u.Statement.AmountOre < 0).Sum(u => u.Statement.AmountOre) / 100m,
            UnmatchedStatementNetKr: unmatched.Sum(u => u.Statement.AmountOre) / 100m,
            UnmatchedLedgerNetKr: unmatchedLedger.Sum(l => l.AmountOre) / 100m);

        return new BankStatementReconciliationReport(
            normalizedAccountCode,
            statement.PeriodFrom,
            statement.PeriodTo,
            tolerance,
            summary,
            unmatched,
            matched,
            unmatchedLedger,
            warnings);
    }

    private static List<LedgerBankMovement> ExtractLedgerMovements(
        IReadOnlyList<FikenJournalEntry> journalEntries,
        string accountCode)
    {
        var movements = new List<LedgerBankMovement>();
        foreach (var entry in journalEntries)
        {
            if (entry.Deleted || entry.Lines is null || entry.Lines.Count == 0)
            {
                continue;
            }

            if (!DateOnly.TryParseExact(entry.Date?.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            {
                continue;
            }

            foreach (var line in entry.Lines)
            {
                if (string.IsNullOrWhiteSpace(line.Account)
                    || !string.Equals(line.Account.Trim(), accountCode, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (line.Amount == 0)
                {
                    continue;
                }

                movements.Add(new LedgerBankMovement(
                    entry.JournalEntryId,
                    entry.TransactionId,
                    entry.JournalEntryNumber,
                    date,
                    line.Amount,
                    entry.Description));
            }
        }

        return movements;
    }

    private sealed record OpenCandidate(
        string Kind,
        bool IsIncoming,
        long Id,
        long? SecondaryId,
        string? DocumentNumber,
        string? ContactName,
        string? Date,
        string? DueDate,
        long OutstandingOre,
        string? Kid,
        string? OrderReference,
        string? ExtraText);

    private static List<OpenCandidate> BuildOpenCandidates(
        IReadOnlyList<FikenInvoice> unsettledInvoices,
        IReadOnlyList<FikenSale> unsettledSales,
        IReadOnlyList<FikenPurchase> unpaidPurchases)
    {
        var candidates = new List<OpenCandidate>();
        var coveredSaleIds = new HashSet<long>();

        foreach (var inv in unsettledInvoices)
        {
            if (inv.Sale is { Deleted: true } || inv.Sale is { Settled: true } || inv.Sale is { WriteOff: true })
            {
                continue;
            }

            var outstandingOre = inv.Sale?.OutstandingBalance ?? inv.GrossInNok ?? inv.Gross ?? 0;
            if (outstandingOre <= 0)
            {
                continue;
            }

            if (inv.Sale is { SaleId: > 0 } sale)
            {
                coveredSaleIds.Add(sale.SaleId);
            }

            candidates.Add(new OpenCandidate(
                Kind: "salgsfaktura",
                IsIncoming: true,
                Id: inv.InvoiceId,
                SecondaryId: inv.Sale?.SaleId,
                DocumentNumber: inv.InvoiceNumber?.ToString(CultureInfo.InvariantCulture),
                ContactName: inv.Customer?.Name,
                Date: inv.IssueDate,
                DueDate: inv.DueDate,
                OutstandingOre: outstandingOre,
                Kid: inv.Kid ?? inv.Sale?.Kid,
                OrderReference: inv.OrderReference,
                ExtraText: inv.InvoiceText));
        }

        foreach (var sale in unsettledSales)
        {
            if (sale.Deleted || sale.Settled || sale.WriteOff || coveredSaleIds.Contains(sale.SaleId))
            {
                continue;
            }

            var grossOre = sale.NetAmount is not null || sale.VatAmount is not null
                ? (sale.NetAmount ?? 0) + (sale.VatAmount ?? 0)
                : (sale.Lines ?? []).Sum(l => (l.NetPrice ?? 0) + (l.Vat ?? 0));
            var paidOre = sale.TotalPaid ?? (sale.SalePayments ?? []).Sum(p => p.AmountInNok ?? p.Amount ?? 0);
            var outstandingOre = sale.OutstandingBalance ?? Math.Max(0, grossOre - paidOre);
            if (outstandingOre <= 0)
            {
                continue;
            }

            candidates.Add(new OpenCandidate(
                Kind: "salg",
                IsIncoming: true,
                Id: sale.SaleId,
                SecondaryId: sale.TransactionId,
                DocumentNumber: sale.SaleNumber,
                ContactName: sale.Customer?.Name,
                Date: sale.Date,
                DueDate: sale.DueDate,
                OutstandingOre: outstandingOre,
                Kid: sale.Kid,
                OrderReference: null,
                ExtraText: string.Join(' ', (sale.Lines ?? []).Select(l => l.Description).Where(d => !string.IsNullOrWhiteSpace(d)))));
        }

        foreach (var purchase in unpaidPurchases)
        {
            if (purchase.Deleted || purchase.Paid || purchase.Settled)
            {
                continue;
            }

            var outstandingOre = ContactLedgerBuilder.CalculatePurchaseOutstandingOre(purchase);
            if (outstandingOre <= 0)
            {
                continue;
            }

            candidates.Add(new OpenCandidate(
                Kind: "kjop",
                IsIncoming: false,
                Id: purchase.PurchaseId,
                SecondaryId: purchase.TransactionId,
                DocumentNumber: purchase.Identifier,
                ContactName: purchase.Supplier?.Name,
                Date: purchase.Date,
                DueDate: purchase.DueDate,
                OutstandingOre: outstandingOre,
                Kid: null,
                OrderReference: null,
                ExtraText: string.Join(' ', (purchase.Lines ?? []).Select(l => l.Description).Where(d => !string.IsNullOrWhiteSpace(d)))));
        }

        return candidates;
    }

    private static List<OpenItemSuggestion> SuggestOpenItems(
        BankStatementTransaction tx,
        IReadOnlyList<OpenCandidate> candidates,
        int maxSuggestions)
    {
        if (maxSuggestions <= 0 || candidates.Count == 0)
        {
            return [];
        }

        var isIncoming = tx.AmountOre > 0;
        var absOre = Math.Abs(tx.AmountOre);
        var combinedRaw = $"{tx.Description} {tx.Counterparty} {tx.Reference}";
        var combinedNorm = NormalizeText(combinedRaw);
        var txDigitTokens = ExtractDigitTokens(combinedRaw);

        var scored = new List<OpenItemSuggestion>();

        foreach (var cand in candidates)
        {
            if (cand.IsIncoming != isIncoming)
            {
                continue;
            }

            var score = 0;
            var reasons = new List<string>();
            var hasStrongIdentifier = false;

            var exactAmount = absOre == cand.OutstandingOre;
            if (exactAmount)
            {
                score += 50;
                reasons.Add($"Eksakt beløp ({cand.OutstandingOre / 100m:0.00} kr)");
            }

            if (!string.IsNullOrWhiteSpace(cand.Kid))
            {
                var kidDigits = DigitsOnly(cand.Kid);
                if (kidDigits.Length >= 4 && txDigitTokens.Any(t => t == kidDigits || t.Contains(kidDigits, StringComparison.Ordinal)))
                {
                    score += 65;
                    hasStrongIdentifier = true;
                    reasons.Add($"KID {cand.Kid.Trim()} funnet i transaksjonstekst/referanse");
                }
            }

            if (!string.IsNullOrWhiteSpace(cand.DocumentNumber))
            {
                var docNum = cand.DocumentNumber.Trim();
                if (ContainsIdentifier(combinedRaw, docNum))
                {
                    score += 45;
                    hasStrongIdentifier = true;
                    reasons.Add($"Bilags-/fakturanummer {docNum} funnet i tekst");
                }
            }

            if (!string.IsNullOrWhiteSpace(cand.OrderReference))
            {
                var orderRef = cand.OrderReference.Trim();
                if (ContainsIdentifier(combinedRaw, orderRef))
                {
                    score += 35;
                    hasStrongIdentifier = true;
                    reasons.Add($"Ordrereferanse «{orderRef}» funnet i tekst");
                }
            }

            if (!string.IsNullOrWhiteSpace(cand.ContactName))
            {
                var nameScore = ComputeNameMatchScore(combinedNorm, cand.ContactName);
                if (nameScore >= 85)
                {
                    score += 30;
                    reasons.Add($"Navnet «{cand.ContactName}» matcher transaksjonsteksten");
                }
                else if (nameScore >= 72)
                {
                    score += 18;
                    reasons.Add($"Delvis navnetreff mot «{cand.ContactName}»");
                }
            }

            if (!exactAmount && hasStrongIdentifier && absOre < cand.OutstandingOre)
            {
                reasons.Add($"Mulig delbetaling ({absOre / 100m:0.00} av {cand.OutstandingOre / 100m:0.00} kr)");
            }

            // Hvis bare navnet traff uten beløpstreff og uten KID/fakturanr, krev at beløpet er <= utestående (mulig delbetaling)
            // eller veldig nært (innen 2 % / gebyr), og ikke gi støyforslag på tilfeldige beløp.
            if (!exactAmount && !hasStrongIdentifier)
            {
                if (score < 30)
                {
                    continue;
                }

                if (absOre < cand.OutstandingOre)
                {
                    reasons.Add($"Mulig delbetaling ({absOre / 100m:0.00} av {cand.OutstandingOre / 100m:0.00} kr)");
                }
                else if (Math.Abs(absOre - cand.OutstandingOre) > Math.Max(5000, cand.OutstandingOre / 20))
                {
                    continue;
                }
            }

            // Liten tidsbonus hvis betalingsdato er nær forfall/utstedelsesdato (innen 60 dager etter utstedelse).
            if (DateOnly.TryParseExact(cand.Date?.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var docDate))
            {
                var daysAfter = tx.Date.DayNumber - docDate.DayNumber;
                if (daysAfter is >= -5 and <= 90)
                {
                    score += 5;
                }
            }

            if (score < 30)
            {
                continue;
            }

            var confidence = score >= 80
                ? "høy"
                : score >= 50
                    ? "middels"
                    : "lav";

            scored.Add(new OpenItemSuggestion(
                cand.Kind,
                cand.Id,
                cand.SecondaryId,
                cand.DocumentNumber,
                cand.ContactName,
                cand.Date,
                cand.DueDate,
                cand.OutstandingOre / 100m,
                cand.Kid,
                cand.OrderReference,
                confidence,
                score,
                reasons));
        }

        return scored
            .OrderByDescending(s => s.Score)
            .ThenBy(s => s.DueDate, StringComparer.Ordinal)
            .ThenBy(s => s.Id)
            .Take(maxSuggestions)
            .ToList();
    }

    private static int ComputeTextSimilarity(BankStatementTransaction tx, string? ledgerDescription)
    {
        if (string.IsNullOrWhiteSpace(ledgerDescription))
        {
            return 0;
        }

        var left = NormalizeText($"{tx.Description} {tx.Counterparty} {tx.Reference}");
        var right = NormalizeText(ledgerDescription);
        if (left.Length == 0 || right.Length == 0)
        {
            return 0;
        }

        return (int)Math.Round(Math.Max(Fuzz.TokenSetRatio(left, right), Fuzz.PartialRatio(left, right)));
    }

    private static int ComputeNameMatchScore(string normalizedTxText, string contactName)
    {
        var normName = NormalizeText(contactName);
        if (normName.Length < 3 || normalizedTxText.Length == 0)
        {
            return 0;
        }

        if (normalizedTxText.Contains(normName, StringComparison.Ordinal))
        {
            return 100;
        }

        // Unngå å matche bare generiske ord som «speidergruppe» eller «as» alene.
        var significantTokens = normName
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(t => t.Length >= 4 && !GenericOrgWords.Contains(t))
            .ToList();
        if (significantTokens.Count > 0 && significantTokens.All(t => normalizedTxText.Contains(t, StringComparison.Ordinal)))
        {
            return 90;
        }

        if (normName.Length >= 5)
        {
            var partial = Fuzz.PartialRatio(normName, normalizedTxText);
            var tokenSet = Fuzz.TokenSetRatio(normName, normalizedTxText);
            return (int)Math.Round(Math.Min(partial, tokenSet));
        }

        return 0;
    }

    private static readonly HashSet<string> GenericOrgWords = new(StringComparer.Ordinal)
    {
        "speidergruppe", "krets", "norges", "speiderforbund", "kommune", "fylkeskommune", "stiftelse", "forening"
    };

    private static bool ContainsIdentifier(string rawText, string identifier)
    {
        if (string.IsNullOrWhiteSpace(rawText) || string.IsNullOrWhiteSpace(identifier))
        {
            return false;
        }

        var trimmed = identifier.Trim();
        if (trimmed.Length < 3)
        {
            return false;
        }

        var index = rawText.IndexOf(trimmed, StringComparison.OrdinalIgnoreCase);
        while (index >= 0)
        {
            var beforeOk = index == 0 || !char.IsLetterOrDigit(rawText[index - 1]);
            var afterIndex = index + trimmed.Length;
            var afterOk = afterIndex >= rawText.Length || !char.IsLetterOrDigit(rawText[afterIndex]);
            if (beforeOk && afterOk)
            {
                return true;
            }

            index = rawText.IndexOf(trimmed, index + 1, StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    private static string DigitsOnly(string input)
    {
        var sb = new StringBuilder(input.Length);
        foreach (var ch in input)
        {
            if (char.IsAsciiDigit(ch))
            {
                sb.Append(ch);
            }
        }

        return sb.ToString();
    }

    private static List<string> ExtractDigitTokens(string text)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        foreach (var ch in text)
        {
            if (char.IsAsciiDigit(ch))
            {
                current.Append(ch);
            }
            else if (current.Length > 0)
            {
                if (current.Length >= 4)
                {
                    tokens.Add(current.ToString());
                }

                current.Clear();
            }
        }

        if (current.Length >= 4)
        {
            tokens.Add(current.ToString());
        }

        return tokens;
    }

    private static string NormalizeText(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(text.Length);
        var prevSpace = true;
        foreach (var ch in text.ToLower(Nb))
        {
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(ch);
                prevSpace = false;
            }
            else if (!prevSpace)
            {
                sb.Append(' ');
                prevSpace = true;
            }
        }

        return sb.ToString().Trim();
    }
}
