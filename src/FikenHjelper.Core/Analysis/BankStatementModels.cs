namespace FikenHjelper.Core.Analysis;

/// <summary>
/// Valgfri eksplisitt overstyring av kolonnenavn ved lesing av kontoutskrift (CSV eller Excel).
/// Utelatte felt gjenkjennes automatisk fra kolonneoverskriftene.
/// </summary>
public sealed record BankStatementColumnMapping(
    string? DateColumn = null,
    string? DescriptionColumn = null,
    string? AmountColumn = null,
    string? InAmountColumn = null,
    string? OutAmountColumn = null,
    string? ReferenceColumn = null,
    string? CounterpartyColumn = null,
    string? BalanceColumn = null,
    string? SheetName = null);

public sealed record BankStatementDetectedColumns(
    string DateColumn,
    string? DescriptionColumn,
    string? AmountColumn,
    string? InAmountColumn,
    string? OutAmountColumn,
    string? ReferenceColumn,
    string? CounterpartyColumn,
    string? BalanceColumn,
    int HeaderRowNumber);

public sealed record BankStatementTransaction(
    int RowNumber,
    DateOnly Date,
    long AmountOre,
    string Description,
    string? Counterparty = null,
    string? Reference = null,
    long? BalanceOre = null)
{
    public decimal AmountKr => AmountOre / 100m;
    public decimal? BalanceKr => BalanceOre.HasValue ? BalanceOre.Value / 100m : null;
}

public sealed record BankStatementParseResult(
    string FileName,
    string Format,
    string? DetectedDelimiter,
    string? DetectedEncoding,
    string? SheetName,
    string? DetectedAccountNumber,
    IReadOnlyList<string> Headers,
    BankStatementDetectedColumns DetectedColumns,
    IReadOnlyList<BankStatementTransaction> Transactions,
    DateOnly? PeriodFrom,
    DateOnly? PeriodTo,
    IReadOnlyList<string> Warnings);

public sealed record LedgerBankMovement(
    long JournalEntryId,
    long? TransactionId,
    int? JournalEntryNumber,
    DateOnly Date,
    long AmountOre,
    string? Description)
{
    public decimal AmountKr => AmountOre / 100m;
}

public sealed record MatchedBankTransaction(
    BankStatementTransaction Statement,
    LedgerBankMovement Ledger,
    int DateDifferenceDays);

public sealed record OpenItemSuggestion(
    string Kind,
    long Id,
    long? SecondaryId,
    string? DocumentNumber,
    string? ContactName,
    string? Date,
    string? DueDate,
    decimal OutstandingKr,
    string? Kid,
    string? OrderReference,
    string Confidence,
    int Score,
    IReadOnlyList<string> Reasons);

public sealed record UnmatchedBankTransaction(
    BankStatementTransaction Statement,
    IReadOnlyList<OpenItemSuggestion> Suggestions);

public sealed record BankStatementReconciliationSummary(
    int TotalStatementTransactions,
    int MatchedCount,
    int UnmatchedStatementCount,
    int UnmatchedLedgerCount,
    decimal StatementNetKr,
    decimal UnmatchedStatementInKr,
    decimal UnmatchedStatementOutKr,
    decimal UnmatchedStatementNetKr,
    decimal UnmatchedLedgerNetKr);

public sealed record BankStatementReconciliationReport(
    string AccountCode,
    DateOnly? PeriodFrom,
    DateOnly? PeriodTo,
    int DateToleranceDays,
    BankStatementReconciliationSummary Summary,
    IReadOnlyList<UnmatchedBankTransaction> UnmatchedTransactions,
    IReadOnlyList<MatchedBankTransaction> MatchedTransactions,
    IReadOnlyList<LedgerBankMovement> UnmatchedLedgerMovements,
    IReadOnlyList<string> Warnings);
