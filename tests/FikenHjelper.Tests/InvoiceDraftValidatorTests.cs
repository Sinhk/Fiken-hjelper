using FikenHjelper.Core.Fiken;
using FikenHjelper.Core.Invoicing;

namespace FikenHjelper.Tests;

public sealed class InvoiceDraftValidatorTests
{
    private static readonly DateOnly Today = new(2026, 8, 20);

    private static FikenContact Customer(long id = 50, bool isCustomer = true, bool inactive = false, int? dueDays = null) =>
        new(id, "Nordfjord speidergruppe", "kasserer@example.no", "999000001", 10010, "1500:10010", isCustomer, true, inactive, dueDays, null);

    private static InvoiceDraftContext CreateContext(
        FikenContact? customer = null,
        IReadOnlyList<FikenBankAccount>? bankAccounts = null,
        IReadOnlyList<FikenProject>? projects = null,
        IReadOnlyList<FikenInvoiceDraftSummary>? existingDrafts = null,
        IReadOnlyList<FikenInvoice>? customerInvoices = null,
        string vatType = InvoiceDraftValidator.DefaultVatType,
        int defaultDueDays = 14,
        string? defaultBank = null,
        string? defaultOurRef = null) =>
        new(
            IncomeAccounts:
            [
                new FikenAccount("3907", "Deltakeravgift på vegne av gruppe"),
                new FikenAccount("3920", "Kursinntekter")
            ],
            Projects: projects ??
            [
                new FikenProject(9, "9", "Kryss og Tvers 2026", null, "2026-06-01", "2026-08-10", false),
                new FikenProject(10, "10", "Avsluttet leir", null, "2025-07-01", "2025-07-10", true)
            ],
            BankAccounts: bankAccounts ??
            [
                new FikenBankAccount(1, "Driftskonto", "1920:10001", "12345678903", "normal", false)
            ],
            ExistingDrafts: existingDrafts ?? [],
            CustomerInvoices: customerInvoices ?? [],
            Customer: customer,
            VatType: vatType,
            DefaultDaysUntilDueDate: defaultDueDays,
            DefaultBankAccountNumber: defaultBank,
            DefaultOurReference: defaultOurRef,
            Today: Today);

    private static InvoiceDraftInput ValidInput(
        long customerId = 50,
        DateOnly? issueDate = null,
        int? daysUntilDueDate = null,
        DateOnly? dueDate = null,
        string? defaultAccount = "3907",
        long? projectId = 9,
        string? bankAccount = null,
        IReadOnlyList<InvoiceDraftLineInput>? lines = null) =>
        new(
            customerId,
            issueDate,
            daysUntilDueDate,
            dueDate,
            defaultAccount,
            projectId,
            "Etterfakturering Kryss og Tvers 2026",
            "Gruppeleder",
            "Kasserer",
            "KT26-50",
            bankAccount,
            lines ??
            [
                new InvoiceDraftLineInput("Deltakeravgift leder", 2m, 700m, null, "Ola og Kari"),
                new InvoiceDraftLineInput("Ekstra materiell", 1m, 150.50m, "3920")
            ]);

    [Fact]
    public void Validate_ValidMultiLineDraft_UsesOutsideVatAndExactOre()
    {
        var result = InvoiceDraftValidator.Validate(ValidInput(), CreateContext(Customer()));

        Assert.True(result.IsValid);
        Assert.Empty(result.Errors);
        Assert.Equal(1550.50m, result.TotalKr);
        Assert.Equal(Today, result.EffectiveIssueDate);
        Assert.Equal(Today.AddDays(14), result.EffectiveDueDate);

        var req = result.Request!;
        Assert.Equal("invoice", req.Type);
        Assert.Equal("NOK", req.Currency);
        Assert.Equal("2026-08-20", req.IssueDate);
        Assert.Equal(14, req.DaysUntilDueDate);
        Assert.Equal(50, req.CustomerId);
        Assert.Equal(9, req.ProjectId);
        Assert.Equal("12345678903", req.BankAccountNumber);
        Assert.Equal(2, req.Lines.Count);
        Assert.Equal("OUTSIDE", req.Lines[0].VatType);
        Assert.Equal(70000, req.Lines[0].UnitPrice);
        Assert.Equal(2m, req.Lines[0].Quantity);
        Assert.Equal("3907", req.Lines[0].IncomeAccount);
        Assert.Equal("3920", req.Lines[1].IncomeAccount);
        Assert.Contains(result.Warnings, w => w.Contains("sluttdato", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Validate_CustomerChecks_RejectMissingInactiveAndNonCustomer()
    {
        var missing = InvoiceDraftValidator.Validate(ValidInput(), CreateContext(customer: null));
        Assert.False(missing.IsValid);
        Assert.Contains(missing.Errors, e => e.Contains("Fant ikke kunde", StringComparison.Ordinal));

        var inactive = InvoiceDraftValidator.Validate(ValidInput(), CreateContext(Customer(inactive: true)));
        Assert.False(inactive.IsValid);
        Assert.Contains(inactive.Errors, e => e.Contains("inaktiv", StringComparison.Ordinal));

        var supplierOnly = InvoiceDraftValidator.Validate(ValidInput(), CreateContext(Customer(isCustomer: false)));
        Assert.False(supplierOnly.IsValid);
        Assert.Contains(supplierOnly.Errors, e => e.Contains("ikke merket som kunde", StringComparison.Ordinal));
    }

    [Fact]
    public void Validate_DueDateAndDaysUntilDueDate_ResolvesAndRejectsInvalidCombinations()
    {
        var byDueDate = InvoiceDraftValidator.Validate(
            ValidInput(issueDate: new DateOnly(2026, 8, 1), dueDate: new DateOnly(2026, 8, 21)),
            CreateContext(Customer()));
        Assert.True(byDueDate.IsValid);
        Assert.Equal(20, byDueDate.Request!.DaysUntilDueDate);
        Assert.Equal(new DateOnly(2026, 8, 21), byDueDate.EffectiveDueDate);

        var customerDefault = InvoiceDraftValidator.Validate(
            ValidInput(),
            CreateContext(Customer(dueDays: 30)));
        Assert.True(customerDefault.IsValid);
        Assert.Equal(30, customerDefault.Request!.DaysUntilDueDate);

        var bothGiven = InvoiceDraftValidator.Validate(
            ValidInput(daysUntilDueDate: 14, dueDate: new DateOnly(2026, 9, 1)),
            CreateContext(Customer()));
        Assert.False(bothGiven.IsValid);
        Assert.Contains(bothGiven.Errors, e => e.Contains("ikke begge", StringComparison.Ordinal));

        var dueBeforeIssue = InvoiceDraftValidator.Validate(
            ValidInput(issueDate: new DateOnly(2026, 8, 15), dueDate: new DateOnly(2026, 8, 10)),
            CreateContext(Customer()));
        Assert.False(dueBeforeIssue.IsValid);
        Assert.Contains(dueBeforeIssue.Errors, e => e.Contains("før fakturadato", StringComparison.Ordinal));

        var overMax = InvoiceDraftValidator.Validate(
            ValidInput(daysUntilDueDate: 400),
            CreateContext(Customer()));
        Assert.False(overMax.IsValid);
        Assert.Contains(overMax.Errors, e => e.Contains("0 og 365", StringComparison.Ordinal));
    }

    [Fact]
    public void Validate_BankAccountResolution_IsolatesForeignDefaultAndRejectsUnknownExplicit()
    {
        var banks = new[]
        {
            new FikenBankAccount(1, "Skattetrekkskonto", "1950", "98765432100", "tax_deduction", false),
            new FikenBankAccount(2, "Test driftskonto", "1920", "11112233333", "normal", false),
            new FikenBankAccount(3, "Gammel driftskonto", "1920:2", "44445566666", "normal", true)
        };

        // Fremmed bankkonto i innstillinger brukes ikke, og brukeren får beskjed. Den eneste aktive normal-kontoen velges.
        var foreignDefault = InvoiceDraftValidator.Validate(
            ValidInput(),
            CreateContext(Customer(), bankAccounts: banks, defaultBank: "99998877777"));
        Assert.True(foreignDefault.IsValid);
        Assert.Equal("11112233333", foreignDefault.Request!.BankAccountNumber);
        Assert.Contains(foreignDefault.Warnings, w => w.Contains("Standard bankkonto 99998877777", StringComparison.Ordinal));
        Assert.DoesNotContain(foreignDefault.Warnings, w => w.Contains("flere aktive bankkontoer", StringComparison.Ordinal));

        // Standardkonto som er inaktiv i Fiken brukes heller ikke.
        var inactiveDefault = InvoiceDraftValidator.Validate(
            ValidInput(),
            CreateContext(Customer(), bankAccounts: banks, defaultBank: "4444.55.66666"));
        Assert.Equal("11112233333", inactiveDefault.Request!.BankAccountNumber);
        Assert.Contains(inactiveDefault.Warnings, w => w.Contains("Standard bankkonto", StringComparison.Ordinal));

        // Uten vanlige bankkontoer i Fiken brukes standardkontoen fra innstillingene, med advarsel.
        var noNormalBanks = InvoiceDraftValidator.Validate(
            ValidInput(),
            CreateContext(Customer(), bankAccounts: [banks[0]], defaultBank: "1234 56 78903"));
        Assert.True(noNormalBanks.IsValid);
        Assert.Equal("12345678903", noNormalBanks.Request!.BankAccountNumber);
        Assert.Contains(noNormalBanks.Warnings, w => w.Contains("ingen aktive vanlige bankkontoer", StringComparison.Ordinal));

        // Eksplisitt bankkonto med punktum/mellomrom matches mot foretakets bankkonto.
        var explicitSpaced = InvoiceDraftValidator.Validate(
            ValidInput(bankAccount: "1111 22 33333"),
            CreateContext(Customer(), bankAccounts: banks));
        Assert.True(explicitSpaced.IsValid);
        Assert.Equal("11112233333", explicitSpaced.Request!.BankAccountNumber);

        // Skattetrekkskonto kan ikke brukes som betalingskonto.
        var taxDeduction = InvoiceDraftValidator.Validate(
            ValidInput(bankAccount: "98765432100"),
            CreateContext(Customer(), bankAccounts: banks));
        Assert.False(taxDeduction.IsValid);
        Assert.Contains(taxDeduction.Errors, e => e.Contains("tax_deduction", StringComparison.Ordinal));

        // Flere aktive normal-kontoer: første velges, med advarsel.
        var twoNormal = InvoiceDraftValidator.Validate(
            ValidInput(),
            CreateContext(Customer(), bankAccounts: [banks[1], banks[2] with { Inactive = false }]));
        Assert.Equal("11112233333", twoNormal.Request!.BankAccountNumber);
        Assert.Contains(twoNormal.Warnings, w => w.Contains("flere aktive bankkontoer", StringComparison.Ordinal));

        // Ukjent eksplisitt bankkonto avvises.
        var unknownExplicit = InvoiceDraftValidator.Validate(
            ValidInput(bankAccount: "00000000000"),
            CreateContext(Customer(), bankAccounts: banks));
        Assert.False(unknownExplicit.IsValid);
        Assert.Contains(unknownExplicit.Errors, e => e.Contains("Fant ikke aktiv bankkonto", StringComparison.Ordinal));
    }

    [Fact]
    public void Validate_LinesAndAccounts_EnforcesIncomeAccountsPositiveTotalAndAllowsDiscountLine()
    {
        var expenseAccount = InvoiceDraftValidator.Validate(
            ValidInput(defaultAccount: "6800"),
            CreateContext(Customer()));
        Assert.False(expenseAccount.IsValid);
        Assert.Contains(expenseAccount.Errors, e => e.Contains("ikke en inntektskonto", StringComparison.Ordinal));

        var missingAccount = InvoiceDraftValidator.Validate(
            ValidInput(defaultAccount: null, lines: [new InvoiceDraftLineInput("Kurs", 1m, 500m, null)]),
            CreateContext(Customer()));
        Assert.False(missingAccount.IsValid);
        Assert.Contains(missingAccount.Errors, e => e.Contains("inntektskonto mangler", StringComparison.Ordinal));

        var withDiscount = InvoiceDraftValidator.Validate(
            ValidInput(lines:
            [
                new InvoiceDraftLineInput("Deltakeravgift", 2m, 700m, "3907"),
                new InvoiceDraftLineInput("Rabatt", 1m, -200m, "3907")
            ]),
            CreateContext(Customer()));
        Assert.True(withDiscount.IsValid);
        Assert.Equal(1200m, withDiscount.TotalKr);
        Assert.Contains(withDiscount.Warnings, w => w.Contains("negativ stykkpris", StringComparison.Ordinal));

        var creditNote = InvoiceDraftValidator.Validate(
            ValidInput(lines: [new InvoiceDraftLineInput("Kreditnota", 1m, -500m, "3907")]),
            CreateContext(Customer()));
        Assert.False(creditNote.IsValid);
        Assert.Contains(creditNote.Errors, e => e.Contains("Kreditnotaer støttes ikke", StringComparison.Ordinal));
    }

    [Fact]
    public void Validate_ProjectAndDuplicates_WarnsOnCompletedProjectAndExistingDraftOrInvoice()
    {
        var existingDraft = new FikenInvoiceDraftSummary(
            77, null, "invoice", "2026-08-18", 14, "Etterfakturering", "KT26-50", 155050, 155050, 9, [Customer()]);
        var existingInvoice = new FikenInvoice(
            501, 1042, "2026-08-15", "2026-08-29", 155050, 155050, "KT26-50", null, Customer(), null,
            [new FikenProjectRef(9, "9", "Kryss og Tvers 2026")]);

        var result = InvoiceDraftValidator.Validate(
            ValidInput(projectId: 10),
            CreateContext(
                Customer(),
                existingDrafts: [existingDraft],
                customerInvoices: [existingInvoice]));

        Assert.True(result.IsValid);
        Assert.Contains(result.Warnings, w => w.Contains("avsluttet", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w.Contains("utkast 77", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w.Contains("faktura 1042", StringComparison.Ordinal));
    }
}
