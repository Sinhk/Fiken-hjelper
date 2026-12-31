using System.Globalization;
using FikenHjelper.Core.Fiken;

namespace FikenHjelper.Core.Analysis;

public sealed record BankMovementSummary(
    string Date,
    int? JournalEntryNumber,
    long JournalEntryId,
    long? TransactionId,
    string? Description,
    decimal AmountKr);

public sealed record BankAccountReconciliationItem(
    long? BankAccountId,
    string Name,
    string? AccountCode,
    string? BankAccountNumber,
    string? Type,
    bool Inactive,
    decimal? BankBalanceKr,
    string? BankBalanceDate,
    string? BankBalanceSource,
    decimal? LedgerBalanceKr,
    decimal? DifferenceKr,
    string Status,
    bool? BankBalanceMatchesDate,
    string? LastReconciledDate,
    decimal? LastReconciledBalanceKr,
    BankMovementSummary? LastLedgerMovement,
    IReadOnlyList<string> Notes);

public sealed record BankReconciliationReport(
    DateOnly AsOfDate,
    IReadOnlyList<BankAccountReconciliationItem> Accounts,
    int ReconciledCount,
    int DiscrepancyCount,
    int MissingBankBalanceCount,
    int DifferentBalanceDateCount,
    decimal? TotalBankBalanceKr,
    decimal? TotalLedgerBalanceKr,
    decimal? TotalDifferenceKr,
    IReadOnlyList<string> Warnings);

/// <summary>
/// Sammenstiller bankkontoer (<c>GET /bankAccounts</c>), banksaldo (<c>GET /bankBalances</c>),
/// bokført saldo (<c>GET /accountBalances</c>) og siste bokførte bevegelse på hver konto.
/// </summary>
public static class BankReconciliationBuilder
{
    public const string StatusReconciled = "avstemt";
    public const string StatusReconciledStaleBalance = "avstemt_eldre_banksaldo";
    public const string StatusDiscrepancy = "differanse";
    /// <summary>
    /// Saldoene gjelder forskjellige datoer og kan ikke sammenlignes, siden det kan ha vært bevegelser i mellomtiden.
    /// </summary>
    public const string StatusDifferentBalanceDate = "ulik_saldodato";
    public const string StatusMissingBankBalance = "mangler_banksaldo";
    public const string StatusMissingLedgerBalance = "mangler_bokfort_saldo";

    /// <param name="journalEntriesFrom">
    /// Første dato <paramref name="journalEntries"/> dekker. Trengs for å vite at en konto uten bevegelser
    /// faktisk har stått stille siden en eldre banksaldo.
    /// </param>
    public static BankReconciliationReport Build(
        DateOnly asOfDate,
        IReadOnlyList<FikenBankAccount> bankAccounts,
        IReadOnlyList<FikenBankBalance> bankBalances,
        IReadOnlyList<FikenAccountBalance> accountBalances,
        IReadOnlyList<FikenJournalEntry> journalEntries,
        DateOnly? journalEntriesFrom = null)
    {
        ArgumentNullException.ThrowIfNull(bankAccounts);
        ArgumentNullException.ThrowIfNull(bankBalances);
        ArgumentNullException.ThrowIfNull(accountBalances);
        ArgumentNullException.ThrowIfNull(journalEntries);

        var accountBalancesByCode = accountBalances
            .Where(a => !string.IsNullOrWhiteSpace(a.Code))
            .GroupBy(a => a.Code.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var lastMovementByCode = BuildLastMovementMap(journalEntries, asOfDate);

        var usedAccountCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var usedBankBalanceRefs = new HashSet<FikenBankBalance>(ReferenceEqualityComparer.Instance);
        var items = new List<BankAccountReconciliationItem>();

        foreach (var account in bankAccounts.OrderBy(a => a.AccountCode, StringComparer.OrdinalIgnoreCase).ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase))
        {
            var code = NormalizeCode(account.AccountCode);
            if (code is not null)
            {
                usedAccountCodes.Add(code);
            }

            var matchingBankBalances = bankBalances
                .Where(b => (b.BankAccountId.HasValue && b.BankAccountId.Value == account.BankAccountId)
                    || (code is not null && string.Equals(NormalizeCode(b.BankAccountCode), code, StringComparison.OrdinalIgnoreCase)))
                .ToList();
            foreach (var b in matchingBankBalances)
            {
                usedBankBalanceRefs.Add(b);
            }

            var selectedBankBalance = SelectBestBankBalance(matchingBankBalances, asOfDate);
            var ledgerBalance = code is not null ? accountBalancesByCode.GetValueOrDefault(code) : null;
            var lastMovement = code is not null ? lastMovementByCode.GetValueOrDefault(code) : null;

            items.Add(BuildItem(
                asOfDate,
                account.BankAccountId,
                account.Name,
                code,
                account.BankAccountNumber,
                account.Type,
                account.Inactive,
                account.ReconciledDate,
                account.ReconciledBalance,
                selectedBankBalance,
                ledgerBalance,
                lastMovement,
                journalEntriesFrom,
                extraNote: null));
        }

        // Ta også med eventuelle 1920:*-kontoer fra accountBalances eller bankBalances som ikke stod i aktive bankAccounts.
        var extraCodes = accountBalancesByCode.Keys
            .Where(c => !usedAccountCodes.Contains(c)
                && IsBankSubAccount(c)
                && (accountBalancesByCode[c].Balance != 0
                    || bankBalances.Any(b => string.Equals(NormalizeCode(b.BankAccountCode), c, StringComparison.OrdinalIgnoreCase))))
            .Union(bankBalances
                .Where(b => !usedBankBalanceRefs.Contains(b))
                .Select(b => NormalizeCode(b.BankAccountCode))
                .Where(c => c is not null && !usedAccountCodes.Contains(c!))
                .Cast<string>(), StringComparer.OrdinalIgnoreCase)
            .OrderBy(c => c, StringComparer.OrdinalIgnoreCase);

        foreach (var extraCode in extraCodes)
        {
            var matchingBankBalances = bankBalances
                .Where(b => string.Equals(NormalizeCode(b.BankAccountCode), extraCode, StringComparison.OrdinalIgnoreCase))
                .ToList();
            var selectedBankBalance = SelectBestBankBalance(matchingBankBalances, asOfDate);
            var ledgerBalance = accountBalancesByCode.GetValueOrDefault(extraCode);
            var lastMovement = lastMovementByCode.GetValueOrDefault(extraCode);

            items.Add(BuildItem(
                asOfDate,
                selectedBankBalance?.BankAccountId,
                ledgerBalance?.Name ?? extraCode,
                extraCode,
                bankAccountNumber: null,
                type: null,
                inactive: true,
                reconciledDate: null,
                reconciledBalanceOre: null,
                selectedBankBalance,
                ledgerBalance,
                lastMovement,
                journalEntriesFrom,
                extraNote: "Kontoen ligger ikke blant aktive bankkontoer i Fiken (kan være avsluttet eller opprettet uten bankkonto-kobling)."));
        }

        var warnings = new List<string>();
        if (items.Count == 0)
        {
            warnings.Add("Fant ingen bankkontoer eller bankkontosaldoer i Fiken.");
        }

        var discrepancies = items.Where(i => i.Status == StatusDiscrepancy).ToList();
        if (discrepancies.Count > 0)
        {
            warnings.Add($"{discrepancies.Count} bankkonto(er) har uavstemt differanse mellom banksaldo og bokført saldo per {asOfDate:yyyy-MM-dd}.");
        }

        var differentDate = items.Where(i => i.Status == StatusDifferentBalanceDate).ToList();
        if (differentDate.Count > 0)
        {
            warnings.Add($"{differentDate.Count} bankkonto(er) har banksaldo fra en annen dato enn {asOfDate:yyyy-MM-dd} og kan ikke avstemmes per denne datoen. Velg datoen banksaldoen gjelder for.");
        }

        var missingBank = items.Where(i => i.Status == StatusMissingBankBalance).ToList();
        if (missingBank.Count > 0)
        {
            warnings.Add($"{missingBank.Count} bankkonto(er) mangler banksaldo fra Fiken (/bankBalances). Bruk reconcile_bank_statement med lokal kontoutskrift (CSV/Excel) for å avstemme.");
        }

        var itemsWithBank = items.Where(i => i.BankBalanceKr.HasValue).ToList();
        var itemsWithLedger = items.Where(i => i.LedgerBalanceKr.HasValue).ToList();
        var itemsWithDiff = items.Where(i => i.DifferenceKr.HasValue && i.Status != StatusDifferentBalanceDate).ToList();

        return new BankReconciliationReport(
            asOfDate,
            items,
            ReconciledCount: items.Count(i => i.Status is StatusReconciled or StatusReconciledStaleBalance),
            DiscrepancyCount: discrepancies.Count,
            MissingBankBalanceCount: missingBank.Count,
            DifferentBalanceDateCount: differentDate.Count,
            TotalBankBalanceKr: itemsWithBank.Count > 0 ? itemsWithBank.Sum(i => i.BankBalanceKr!.Value) : null,
            TotalLedgerBalanceKr: itemsWithLedger.Count > 0 ? itemsWithLedger.Sum(i => i.LedgerBalanceKr!.Value) : null,
            TotalDifferenceKr: itemsWithDiff.Count > 0 ? itemsWithDiff.Sum(i => i.DifferenceKr!.Value) : null,
            warnings);
    }

    private static BankAccountReconciliationItem BuildItem(
        DateOnly asOfDate,
        long? bankAccountId,
        string name,
        string? accountCode,
        string? bankAccountNumber,
        string? type,
        bool inactive,
        string? reconciledDate,
        long? reconciledBalanceOre,
        FikenBankBalance? bankBalance,
        FikenAccountBalance? ledgerBalance,
        BankMovementSummary? lastMovement,
        DateOnly? journalEntriesFrom,
        string? extraNote)
    {
        var notes = new List<string>();
        if (!string.IsNullOrWhiteSpace(extraNote))
        {
            notes.Add(extraNote);
        }

        long? bankOre = bankBalance?.Amount;
        long? ledgerOre = ledgerBalance?.Balance;
        long? diffOre = bankOre.HasValue && ledgerOre.HasValue ? bankOre.Value - ledgerOre.Value : null;

        bool? bankBalanceMatchesDate = null;
        var balancesComparable = true;
        if (bankBalance is not null && TryParseIsoDate(bankBalance.Date, out var bbDate))
        {
            bankBalanceMatchesDate = bbDate == asOfDate;

            // En eldre banksaldo kan likevel sammenlignes når ingenting er bokført etter den: da var bokført
            // saldo den samme på banksaldoens dato. Uten bevegelser må posteringene dekke hele tiden siden da.
            var noMovementSince = lastMovement is null
                ? journalEntriesFrom <= bbDate
                : TryParseIsoDate(lastMovement.Date, out var lastDate) && lastDate <= bbDate;
            balancesComparable = bbDate == asOfDate || (bbDate < asOfDate && noMovementSince);
            if (bbDate < asOfDate)
            {
                notes.Add($"Banksaldoen i Fiken er fra {bbDate:yyyy-MM-dd} (eldre enn valgt dato {asOfDate:yyyy-MM-dd}).");
            }
            else if (bbDate > asOfDate)
            {
                notes.Add($"Banksaldoen i Fiken er fra {bbDate:yyyy-MM-dd} (nyere enn valgt dato {asOfDate:yyyy-MM-dd}).");
            }
        }

        string status;
        if (!bankOre.HasValue)
        {
            status = StatusMissingBankBalance;
            notes.Add("Ingen banksaldo tilgjengelig fra Fiken for denne kontoen.");
        }
        else if (!ledgerOre.HasValue)
        {
            status = StatusMissingLedgerBalance;
            notes.Add(accountCode is null
                ? "Bankkontoen mangler regnskapskonto (accountCode) i Fiken."
                : $"Konto {accountCode} ga ingen saldo fra /accountBalances per {asOfDate:yyyy-MM-dd}.");
        }
        else if (!balancesComparable)
        {
            // Også like saldoer kan skjule en differanse når de gjelder forskjellige datoer.
            status = StatusDifferentBalanceDate;
            notes.Add(diffOre == 0
                ? $"Saldoene er like, men gjelder forskjellige datoer, så det bekrefter ikke at kontoen er avstemt. Kontroller per {bankBalance!.Date}."
                : $"Forskjellen på {diffOre!.Value / 100m:0.00} kr kan skyldes bevegelser mellom de to datoene. Kontroller per {bankBalance!.Date} for å avstemme.");
        }
        else if (diffOre == 0)
        {
            status = bankBalanceMatchesDate == false ? StatusReconciledStaleBalance : StatusReconciled;
        }
        else
        {
            var diff = diffOre!.Value;
            status = StatusDiscrepancy;
            var direction = diff > 0
                ? "banken har høyere saldo enn bokført i Fiken (kan tyde på uførete innbetalinger eller for mye bokførte utbetalinger)"
                : "Fiken har høyere bokført saldo enn banken (kan tyde på uførete utbetalinger/gebyrer eller for mye bokførte innbetalinger)";
            notes.Add($"Differanse på {diff / 100m:0.00} kr ({direction}).");
        }

        if (lastMovement is null)
        {
            notes.Add($"Ingen bokførte bevegelser funnet på {accountCode ?? "kontoen"} i hentet periode til og med {asOfDate:yyyy-MM-dd}.");
        }

        return new BankAccountReconciliationItem(
            bankAccountId,
            name,
            accountCode,
            bankAccountNumber,
            type,
            inactive,
            bankOre.HasValue ? bankOre.Value / 100m : null,
            bankBalance?.Date,
            bankBalance?.Source,
            ledgerOre.HasValue ? ledgerOre.Value / 100m : null,
            diffOre.HasValue ? diffOre.Value / 100m : null,
            status,
            bankBalanceMatchesDate,
            reconciledDate,
            reconciledBalanceOre.HasValue ? reconciledBalanceOre.Value / 100m : null,
            lastMovement,
            notes);
    }

    private static FikenBankBalance? SelectBestBankBalance(IReadOnlyList<FikenBankBalance> candidates, DateOnly asOfDate)
    {
        if (candidates.Count == 0)
        {
            return null;
        }

        var onOrBefore = candidates
            .Select(b => (Balance: b, HasDate: TryParseIsoDate(b.Date, out var d), Date: d))
            .Where(x => x.HasDate && x.Date <= asOfDate)
            .OrderByDescending(x => x.Date)
            .Select(x => x.Balance)
            .FirstOrDefault();

        if (onOrBefore is not null)
        {
            return onOrBefore;
        }

        // Ellers velg nærmeste etter asOfDate, eller første uten dato.
        return candidates
            .Select(b => (Balance: b, HasDate: TryParseIsoDate(b.Date, out var d), Date: d))
            .OrderBy(x => x.HasDate ? 0 : 1)
            .ThenBy(x => x.Date)
            .Select(x => x.Balance)
            .First();
    }

    private static Dictionary<string, BankMovementSummary> BuildLastMovementMap(
        IReadOnlyList<FikenJournalEntry> journalEntries,
        DateOnly asOfDate)
    {
        var best = new Dictionary<string, (DateOnly Date, int EntryNumber, long EntryId, BankMovementSummary Summary)>(
            StringComparer.OrdinalIgnoreCase);

        foreach (var entry in journalEntries)
        {
            if (entry.Deleted || entry.Lines is null || entry.Lines.Count == 0)
            {
                continue;
            }

            if (!TryParseIsoDate(entry.Date, out var entryDate) || entryDate > asOfDate)
            {
                continue;
            }

            var perAccount = entry.Lines
                .Where(l => !string.IsNullOrWhiteSpace(l.Account))
                .GroupBy(l => l.Account!.Trim(), StringComparer.OrdinalIgnoreCase);

            foreach (var group in perAccount)
            {
                var code = group.Key;
                var amountOre = group.Sum(l => l.Amount);
                var entryNum = entry.JournalEntryNumber ?? 0;

                if (best.TryGetValue(code, out var existing))
                {
                    if (entryDate < existing.Date)
                    {
                        continue;
                    }

                    if (entryDate == existing.Date
                        && (entryNum < existing.EntryNumber
                            || (entryNum == existing.EntryNumber && entry.JournalEntryId <= existing.EntryId)))
                    {
                        continue;
                    }
                }

                best[code] = (
                    entryDate,
                    entryNum,
                    entry.JournalEntryId,
                    new BankMovementSummary(
                        entryDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                        entry.JournalEntryNumber,
                        entry.JournalEntryId,
                        entry.TransactionId,
                        entry.Description,
                        amountOre / 100m));
            }
        }

        return best.ToDictionary(kv => kv.Key, kv => kv.Value.Summary, StringComparer.OrdinalIgnoreCase);
    }

    private static bool IsBankSubAccount(string code) =>
        code.StartsWith("1920", StringComparison.OrdinalIgnoreCase)
        || code.StartsWith("1950", StringComparison.OrdinalIgnoreCase);

    private static string? NormalizeCode(string? code) =>
        string.IsNullOrWhiteSpace(code) ? null : code.Trim();

    private static bool TryParseIsoDate(string? value, out DateOnly date) =>
        DateOnly.TryParseExact(value?.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
}
