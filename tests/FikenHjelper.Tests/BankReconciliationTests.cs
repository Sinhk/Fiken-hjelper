using System.Text;
using System.Text.Json;
using ClosedXML.Excel;
using FikenHjelper.Core.Analysis;
using FikenHjelper.Core.Budgeting;
using FikenHjelper.Core.Config;
using FikenHjelper.Core.Fiken;
using FikenHjelper.Mcp;
using FikenHjelper.Mcp.Safety;
using FikenHjelper.Mcp.Services;
using FikenHjelper.Mcp.Tools;
using ModelContextProtocol;

namespace FikenHjelper.Tests;

public sealed class BankReconciliationTests : IDisposable
{
    private readonly FakeFikenApi _api = new();
    private readonly ManualTimeProvider _time = new(new DateTimeOffset(2026, 6, 15, 10, 0, 0, TimeSpan.Zero));
    private readonly string _statementDir = Path.Combine(Path.GetTempPath(), "fh-bank-stmt-" + Guid.NewGuid().ToString("N"));

    public BankReconciliationTests()
    {
        Directory.CreateDirectory(_statementDir);
    }

    private BankTools CreateTools(string? allowedUploadDirectories = null)
    {
        var store = _api.CreateStore();
        var client = _api.CreateClient(store);
        var cache = new FikenDataCache(_time);
        var context = new FikenContextService(store, client, cache);
        var reports = new BudgetReportService(client, new JsonBudgetStore(_api.DataDirectory), store, cache);
        var settings = new McpSettings { AllowedUploadDirectories = allowedUploadDirectories };
        var guard = new LocalBankStatementGuard(settings, store);
        return new BankTools(reports, context, new FikenLookups(client, client, cache), client, client, guard, _time);
    }

    private static JsonElement ToJson(object value) =>
        JsonSerializer.SerializeToElement(value, ToolSupport.JsonOptions);

    // ---------- Del 1: BankReconciliationBuilder ----------

    [Fact]
    public void Builder_ClassifiesReconciledDiscrepancyMissingAndStaleBalancesAndFindsLastMovement()
    {
        var asOf = new DateOnly(2026, 6, 30);
        var bankAccounts = new[]
        {
            new FikenBankAccount(1, "Driftskonto", "1920:10001", "90001234567", "normal", false, ReconciledBalance: 100000, ReconciledDate: "2026-05-31"),
            new FikenBankAccount(2, "Arrangementkonto", "1920:10002", "90001234568", "normal", false),
            new FikenBankAccount(3, "Sparekonto", "1920:10003", "90001234569", "normal", false),
            new FikenBankAccount(4, "Leirkonto", "1920:10004", "90001234570", "normal", false)
        };

        var bankBalances = new[]
        {
            new FikenBankBalance("BANK", 1, "1920:10001", "2026-06-30", 150000),
            new FikenBankBalance("BANK", 2, "1920:10002", "2026-06-30", 275000),
            new FikenBankBalance("MANUAL", 4, "1920:10004", "2026-05-31", 50000)
        };

        var accountBalances = new[]
        {
            new FikenAccountBalance("1920:10001", "Driftskonto", 150000),
            new FikenAccountBalance("1920:10002", "Arrangementkonto", 250000),
            new FikenAccountBalance("1920:10003", "Sparekonto", 800000),
            new FikenAccountBalance("1920:10004", "Leirkonto", 50000),
            new FikenAccountBalance("1920:10099", "Gammel konto", 12500)
        };

        var journalEntries = new[]
        {
            new FikenJournalEntry(10, 100, "Salg", 5, "Innbetaling vår", "2026-06-10",
            [
                new FikenJournalEntryLine(50000, "1920:10001", null, null),
                new FikenJournalEntryLine(-50000, "1500:10001", null, null)
            ]),
            new FikenJournalEntry(11, 101, "Kjøp", 6, "Siste før månedsslutt", "2026-06-28",
            [
                new FikenJournalEntryLine(-20000, "1920:10001", null, null),
                new FikenJournalEntryLine(20000, "2400:20001", null, null)
            ]),
            new FikenJournalEntry(12, 102, "Kjøp", 7, "Slettet bilag skal ignoreres", "2026-06-29",
            [
                new FikenJournalEntryLine(-99900, "1920:10001", null, null)
            ], Deleted: true),
            new FikenJournalEntry(13, 103, "Salg", 8, "Etter valgt dato skal ignoreres", "2026-07-02",
            [
                new FikenJournalEntryLine(10000, "1920:10001", null, null)
            ])
        };

        var report = BankReconciliationBuilder.Build(asOf, bankAccounts, bankBalances, accountBalances, journalEntries, new DateOnly(2026, 1, 1));

        Assert.Equal(5, report.Accounts.Count);
        Assert.Equal(2, report.ReconciledCount); // 1920:10001 + 1920:10004 (eldre banksaldo)
        Assert.Equal(1, report.DiscrepancyCount); // 1920:10002
        Assert.Equal(2, report.MissingBankBalanceCount); // 1920:10003 + 1920:10099

        var drift = report.Accounts.Single(a => a.AccountCode == "1920:10001");
        Assert.Equal(BankReconciliationBuilder.StatusReconciled, drift.Status);
        Assert.Equal(0m, drift.DifferenceKr);
        Assert.Equal(true, drift.BankBalanceMatchesDate);
        Assert.Equal("2026-05-31", drift.LastReconciledDate);
        Assert.Equal(1000m, drift.LastReconciledBalanceKr);
        Assert.NotNull(drift.LastLedgerMovement);
        Assert.Equal("2026-06-28", drift.LastLedgerMovement!.Date);
        Assert.Equal(-200m, drift.LastLedgerMovement.AmountKr);
        Assert.Equal(11, drift.LastLedgerMovement.JournalEntryId);

        var arr = report.Accounts.Single(a => a.AccountCode == "1920:10002");
        Assert.Equal(BankReconciliationBuilder.StatusDiscrepancy, arr.Status);
        Assert.Equal(250m, arr.DifferenceKr);

        var spare = report.Accounts.Single(a => a.AccountCode == "1920:10003");
        Assert.Equal(BankReconciliationBuilder.StatusMissingBankBalance, spare.Status);
        Assert.Null(spare.BankBalanceKr);
        Assert.Equal(8000m, spare.LedgerBalanceKr);

        var leir = report.Accounts.Single(a => a.AccountCode == "1920:10004");
        Assert.Equal(BankReconciliationBuilder.StatusReconciledStaleBalance, leir.Status);
        Assert.Equal(false, leir.BankBalanceMatchesDate);

        var extra = report.Accounts.Single(a => a.AccountCode == "1920:10099");
        Assert.True(extra.Inactive);
        Assert.Equal(125m, extra.LedgerBalanceKr);

        Assert.Equal(250m, report.TotalDifferenceKr);
    }

    [Fact]
    public async Task GetBankReconciliation_ToolResolvesMonthAndFetchesPreviousYearWhenNoMovementInCurrentYear()
    {
        var ct = TestContext.Current.CancellationToken;
        _api.Get("companies/test-as/bankAccounts", """
            [{"bankAccountId":1,"name":"Driftskonto","accountCode":"1920:10001","bankAccountNumber":"90001234567","type":"normal","inactive":false}]
            """)
            .Get("companies/test-as/bankBalances", """
            [{"source":"BANK","bankAccountId":1,"bankAccountCode":"1920:10001","date":"2026-01-31","amount":500000}]
            """)
            .Get("companies/test-as/accountBalances", """
            [{"code":"1920:10001","name":"Driftskonto","balance":480000}]
            """)
            .On(HttpMethod.Get, "companies/test-as/journalEntries", (req, _) =>
            {
                var q = req.RequestUri!.Query;
                if (q.Contains("dateGe=2025-01-01"))
                {
                    return FakeFikenApi.Json("""
                        [{"journalEntryId":55,"transactionId":550,"journalEntryNumber":90,"description":"Desemberoverføring","date":"2025-12-20","lines":[{"amount":480000,"account":"1920:10001"}]}]
                        """);
                }

                return FakeFikenApi.Json("[]");
            });

        var tools = CreateTools();
        var json = ToJson(await tools.GetBankReconciliation(month: "2026-01", ct: ct));

        Assert.Equal("2026-01-31", json.GetProperty("asOfDate").GetString());
        Assert.Equal("2026-01", json.GetProperty("month").GetString());
        Assert.Equal(1, json.GetProperty("summary").GetProperty("discrepancyCount").GetInt32());
        Assert.Equal(200m, json.GetProperty("summary").GetProperty("totalDifferenceKr").GetDecimal());

        var account = json.GetProperty("accounts")[0];
        Assert.Equal("differanse", account.GetProperty("status").GetString());
        Assert.Equal("2025-12-20", account.GetProperty("lastLedgerMovement").GetProperty("date").GetString());

        Assert.All(_api.Calls, c => Assert.Equal(HttpMethod.Get, c.Method));
        Assert.Contains(_api.Calls, c => c.PathAndQuery.Contains("/bankBalances?date=2026-01-31"));
        Assert.Contains(_api.Calls, c => c.PathAndQuery.Contains("/accountBalances?date=2026-01-31&fromAccount=1900&toAccount=1999"));
    }

    [Fact]
    public async Task GetBankReconciliation_RejectsBothDateAndMonthOrInvalidMonth()
    {
        var tools = CreateTools();
        await Assert.ThrowsAsync<McpException>(() =>
            tools.GetBankReconciliation(date: "2026-06-15", month: "2026-06", ct: TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<McpException>(() =>
            tools.GetBankReconciliation(month: "2026-13", ct: TestContext.Current.CancellationToken));
    }

    // ---------- Del 2: BankStatementReader ----------

    [Fact]
    public void Reader_ReadsNorwegianBankCsvWithMetadataRowsSeparateInOutAndWindows1252()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var csv = """
            Kontoutskrift;Romsdal og Nordmøre testkrets
            Kontonummer;9000.12.34567

            Bokført dato;Forklaring;Motpart;Referanse;Inn;Ut;Saldo
            10.05.2026;Deltakeravgift leir;Fjordby speidergruppe;9000012345;1 400,00;;51 400,00
            12.05.2026;Faktura matvarer;Dagligvare AS;F-7788;;-325,50;51 074,50
            14.05.2026;Utbetaling refusjon;Kari Testesen;;;450,00;50 624,50
            Sum;;;;1 400,00;775,50;
            """;

        var bytes = Encoding.GetEncoding(1252).GetBytes(csv);
        using var stream = new MemoryStream(bytes);
        var parsed = BankStatementReader.ReadCsv(stream, "kontoutskrift_mai.csv");

        Assert.Equal("csv", parsed.Format);
        Assert.Equal(";", parsed.DetectedDelimiter);
        Assert.Equal("Windows-1252", parsed.DetectedEncoding);
        Assert.Equal("90001234567", parsed.DetectedAccountNumber);
        Assert.Equal(3, parsed.Transactions.Count);
        Assert.Equal(new DateOnly(2026, 5, 10), parsed.PeriodFrom);
        Assert.Equal(new DateOnly(2026, 5, 14), parsed.PeriodTo);

        Assert.Equal(140000, parsed.Transactions[0].AmountOre);
        Assert.Equal("Fjordby speidergruppe", parsed.Transactions[0].Counterparty);
        Assert.Equal("9000012345", parsed.Transactions[0].Reference);
        Assert.Equal(5140000, parsed.Transactions[0].BalanceOre);

        // Både -325,50 og positivt 450,00 i Ut-kolonnen skal tolkes som negative utbetalinger.
        Assert.Equal(-32550, parsed.Transactions[1].AmountOre);
        Assert.Equal(-45000, parsed.Transactions[2].AmountOre);
        Assert.Empty(parsed.Warnings);
    }

    [Fact]
    public void Reader_SupportsExplicitColumnMappingAndReportsHeadersWhenUnknown()
    {
        var csv = """
            BokfDag,Tekstfelt,KrBelop
            2026-06-01,Innbetaling kurs,700.00
            2026-06-02,Bankgebyr,-15.50
            """;

        using (var s1 = new MemoryStream(Encoding.UTF8.GetBytes(csv)))
        {
            var ex = Assert.Throws<InvalidDataException>(() => BankStatementReader.ReadCsv(s1, "ukjent.csv"));
            Assert.Contains("BokfDag", ex.Message);
            Assert.Contains("KrBelop", ex.Message);
        }

        using var s2 = new MemoryStream(Encoding.UTF8.GetBytes(csv));
        var parsed = BankStatementReader.ReadCsv(s2, "ukjent.csv", new BankStatementColumnMapping(
            DateColumn: "BokfDag",
            DescriptionColumn: "Tekstfelt",
            AmountColumn: "KrBelop"));

        Assert.Equal(2, parsed.Transactions.Count);
        Assert.Equal(70000, parsed.Transactions[0].AmountOre);
        Assert.Equal(-1550, parsed.Transactions[1].AmountOre);
    }

    [Fact]
    public void Reader_ReadsExcelXlsxWithNativeDatesNumbersAndSelectedSheet()
    {
        using var wb = new XLWorkbook();
        wb.AddWorksheet("Forside").Cell(1, 1).Value = "Oversikt";
        var ws = wb.AddWorksheet("Transaksjoner");
        ws.Cell(1, 1).Value = "Konto: 9000 12 34567";
        ws.Cell(2, 1).Value = "Dato";
        ws.Cell(2, 2).Value = "Beskrivelse";
        ws.Cell(2, 3).Value = "Beløp";
        ws.Cell(3, 1).Value = new DateTime(2026, 6, 3);
        ws.Cell(3, 2).Value = "Betaling faktura 1042";
        ws.Cell(3, 3).Value = 1250.50;
        ws.Cell(4, 1).Value = "05.06.2026";
        ws.Cell(4, 2).Value = "Utbetaling hall-leie";
        ws.Cell(4, 3).Value = -3000.00;

        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        ms.Position = 0;

        var parsed = BankStatementReader.ReadXlsx(ms, "romsdalsbanken.xlsx", new BankStatementColumnMapping(SheetName: "Transaksjoner"));

        Assert.Equal("xlsx", parsed.Format);
        Assert.Equal("Transaksjoner", parsed.SheetName);
        Assert.Equal("90001234567", parsed.DetectedAccountNumber);
        Assert.Equal(2, parsed.Transactions.Count);
        Assert.Equal(new DateOnly(2026, 6, 3), parsed.Transactions[0].Date);
        Assert.Equal(125050, parsed.Transactions[0].AmountOre);
        Assert.Equal(new DateOnly(2026, 6, 5), parsed.Transactions[1].Date);
        Assert.Equal(-300000, parsed.Transactions[1].AmountOre);
    }

    // ---------- Del 2: BankStatementReconciler ----------

    [Fact]
    public void Reconciler_MatchesOneToOneRespectsToleranceFindsUnmatchedLedgerAndSuggestsOpenItems()
    {
        var statement = new BankStatementParseResult(
            "mai.csv", "csv", ";", "UTF-8", null, "90001234567",
            ["Dato", "Beskrivelse", "Beløp"],
            new BankStatementDetectedColumns("Dato", "Beskrivelse", "Beløp", null, null, null, null, null, 1),
            [
                // 1) Bokført på eksakt dato (samme beløp som #2)
                new BankStatementTransaction(2, new DateOnly(2026, 5, 5), 45000, "Innbetaling Ola Testesen"),
                // 2) Samme beløp 450 kr, men IKKE bokført – 1-til-1 skal ikke gjenbruke bilag #1!
                new BankStatementTransaction(3, new DateOnly(2026, 5, 5), 45000, "Innbetaling Kari Testesen KID 900010420"),
                // 3) Bokført 3 dager etter bankdato (innenfor toleranse 5)
                new BankStatementTransaction(4, new DateOnly(2026, 5, 8), -120000, "Utbetaling Hytteutleie AS"),
                // 4) Uført utbetaling som matcher åpent kjøp på beløp + leverandør + bilagsnr
                new BankStatementTransaction(5, new DateOnly(2026, 5, 12), -85000, "Betaling fak INV-9091 Turutstyr AS"),
                // 5) Uført innbetaling som matcher åpent annet salg (ikke fakturasalg)
                new BankStatementTransaction(6, new DateOnly(2026, 5, 15), 25000, "Kiosk inntekt Kystleir")
            ],
            new DateOnly(2026, 5, 5),
            new DateOnly(2026, 5, 15),
            []);

        var journalEntries = new[]
        {
            new FikenJournalEntry(1, 100, "Salg", 10, "Innbetaling Ola Testesen", "2026-05-05",
            [
                new FikenJournalEntryLine(45000, "1920:10001", null, null),
                new FikenJournalEntryLine(-45000, "1500:10001", null, null)
            ]),
            new FikenJournalEntry(2, 101, "Kjøp", 11, "Betaling Hytteutleie AS", "2026-05-11",
            [
                new FikenJournalEntryLine(-120000, "1920:10001", null, null),
                new FikenJournalEntryLine(120000, "2400:20001", null, null)
            ]),
            // Bokført på 1920:10001 i perioden, men finnes ikke i banken (f.eks. ført på feil konto / dobbeltføring)
            new FikenJournalEntry(3, 102, "Fri", 12, "Dobbeltføring som mangler i bank", "2026-05-14",
            [
                new FikenJournalEntryLine(-33300, "1920:10001", null, null)
            ]),
            // Annen bankkonto (1920:10002) skal ignoreres
            new FikenJournalEntry(4, 103, "Salg", 13, "Annen konto", "2026-05-05",
            [
                new FikenJournalEntryLine(45000, "1920:10002", null, null)
            ])
        };

        var customerKari = new FikenContact(10, "Kari Testesen", "kari@example.no", null, 10010, "1500:10010", true, false, false, 14, null);
        var openInvoiceSale = new FikenSale(200, "1042", "2026-05-01", "2026-05-15", "invoice", 45000, 0, false, 45000, customerKari, false, Kid: "900010420");
        var unsettledInvoices = new[]
        {
            new FikenInvoice(300, 1042, "2026-05-01", "2026-05-15", 45000, 45000, "LEIR-2026", "900010420", customerKari, openInvoiceSale, null)
        };

        var customerKiosk = new FikenContact(11, "Kystleir Kiosk", null, null, 10011, "1500:10011", true, false, false, 14, null);
        var unsettledSales = new[]
        {
            openInvoiceSale, // Samme SaleId som fakturaen – skal ikke bli duplikatforslag!
            new FikenSale(201, "S-55", "2026-05-14", "2026-05-20", "external_invoice", 25000, 0, false, 25000, customerKiosk, false)
        };

        var supplierTur = new FikenContact(20, "Turutstyr AS", null, "999000111", null, null, false, true, false, null, null);
        var unpaidPurchases = new[]
        {
            new FikenPurchase(400, 4000, "INV-9091", "2026-05-01", "2026-05-15", "supplier", false,
                [new FikenOrderLine(1, "Teltplugger", 85000, 0, "6800", "NONE", null)],
                supplierTur, "NOK", [], null, false, false)
        };

        var report = BankStatementReconciler.Reconcile(
            statement,
            "1920:10001",
            journalEntries,
            unsettledInvoices,
            unsettledSales,
            unpaidPurchases,
            dateToleranceDays: 5);

        Assert.Equal(5, report.Summary.TotalStatementTransactions);
        Assert.Equal(2, report.Summary.MatchedCount);
        Assert.Equal(3, report.Summary.UnmatchedStatementCount);
        Assert.Equal(1, report.Summary.UnmatchedLedgerCount);

        // Rad 2 (Ola) skal ha matchet bilag 1 (beste tekstlikhet), så rad 3 (Kari) er uført!
        Assert.Contains(report.MatchedTransactions, m => m.Statement.RowNumber == 2 && m.Ledger.JournalEntryId == 1);
        Assert.Contains(report.MatchedTransactions, m => m.Statement.RowNumber == 4 && m.Ledger.JournalEntryId == 2 && m.DateDifferenceDays == 3);

        // Uført innbetaling #3 skal foreslå salgsfaktura 1042 med høy tillit, og IKKE duplisere saleId 200.
        var kariTx = report.UnmatchedTransactions.Single(u => u.Statement.RowNumber == 3);
        var kariTop = Assert.Single(kariTx.Suggestions);
        Assert.Equal("salgsfaktura", kariTop.Kind);
        Assert.Equal(300, kariTop.Id);
        Assert.Equal("høy", kariTop.Confidence);
        Assert.Contains(kariTop.Reasons, r => r.Contains("KID 900010420"));

        // Uført utbetaling #5 skal foreslå kjøp 400 med høy tillit.
        var turTx = report.UnmatchedTransactions.Single(u => u.Statement.RowNumber == 5);
        var turTop = Assert.Single(turTx.Suggestions);
        Assert.Equal("kjop", turTop.Kind);
        Assert.Equal(400, turTop.Id);
        Assert.Equal("høy", turTop.Confidence);

        // Uført innbetaling #6 skal foreslå salg 201.
        var kioskTx = report.UnmatchedTransactions.Single(u => u.Statement.RowNumber == 6);
        Assert.Contains(kioskTx.Suggestions, s => s.Kind == "salg" && s.Id == 201);

        // Bokført bevegelse #3 som ikke var i banken skal rapporteres.
        var missingInBank = Assert.Single(report.UnmatchedLedgerMovements);
        Assert.Equal(3, missingInBank.JournalEntryId);
        Assert.Equal(-333m, missingInBank.AmountKr);
    }

    // ---------- Del 2: LocalBankStatementGuard ----------

    [Fact]
    public void StatementGuard_AcceptsCsvAndXlsxAndBlocksUnsafeOrSpoofedFiles()
    {
        var store = _api.CreateStore();
        var guard = new LocalBankStatementGuard(new McpSettings(), store);

        var csvPath = Path.Combine(_statementDir, "bank.csv");
        File.WriteAllText(csvPath, "Dato;Beskrivelse;Beløp\n2026-05-01;Test;100,00\n", Encoding.UTF8);
        Assert.True(guard.TryRead(csvPath, out var csvFile, out var csvError), csvError);
        Assert.Equal("text/csv", csvFile!.ContentType);

        var xlsxPath = Path.Combine(_statementDir, "bank.xlsx");
        using (var wb = new XLWorkbook())
        {
            wb.AddWorksheet("Ark1").Cell(1, 1).Value = "Dato";
            wb.SaveAs(xlsxPath);
        }

        Assert.True(guard.TryRead(xlsxPath, out var xlsxFile, out var xlsxError), xlsxError);
        Assert.Equal("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", xlsxFile!.ContentType);

        // Relative path og UNC avvises
        Assert.False(guard.TryRead("bank.csv", out _, out var relErr));
        Assert.Contains("fullstendig", relErr);
        Assert.False(guard.TryRead(@"\\server\share\bank.csv", out _, out var uncErr));
        Assert.Contains("UNC", uncErr);

        // Datamappen avvises
        Directory.CreateDirectory(_api.DataDirectory);
        var inDataDir = Path.Combine(_api.DataDirectory, "bank.csv");
        File.WriteAllText(inDataDir, "Dato;Beløp\n2026-05-01;100\n");
        Assert.False(guard.TryRead(inDataDir, out _, out var dataErr));
        Assert.Contains("datamappe", dataErr);

        // Hemmelighetsmappe avvises
        var sshDir = Path.Combine(_statementDir, ".ssh");
        Directory.CreateDirectory(sshDir);
        var sshCsv = Path.Combine(sshDir, "bank.csv");
        File.WriteAllText(sshCsv, "Dato;Beløp\n2026-05-01;100\n");
        Assert.False(guard.TryRead(sshCsv, out _, out var sshErr));
        Assert.Contains("hemmelighetsmapper", sshErr);

        // Spoofet .xlsx og PDF omdøpt til .csv avvises
        var fakeXlsx = Path.Combine(_statementDir, "fake.xlsx");
        File.WriteAllText(fakeXlsx, "ikke en zip-fil");
        Assert.False(guard.TryRead(fakeXlsx, out _, out var fakeXlsxErr));
        Assert.Contains("stemmer ikke", fakeXlsxErr);

        var pdfAsCsv = Path.Combine(_statementDir, "fake.csv");
        File.WriteAllBytes(pdfAsCsv, "%PDF-1.4\nhello"u8.ToArray());
        Assert.False(guard.TryRead(pdfAsCsv, out _, out var fakeCsvErr));
        Assert.Contains("stemmer ikke", fakeCsvErr);

        // AllowedUploadDirectories håndheves
        var restrictedGuard = new LocalBankStatementGuard(
            new McpSettings { AllowedUploadDirectories = Path.Combine(_statementDir, "kun-her") },
            store);
        Assert.False(restrictedGuard.TryRead(csvPath, out _, out var allowErr));
        Assert.Contains("Mcp__AllowedUploadDirectories", allowErr);
    }

    // ---------- Del 2: MCP-verktøy reconcile_bank_statement ----------

    [Fact]
    public async Task ReconcileBankStatement_AutoSelectsByAccountNumberAndReturnsReadOnlyReport()
    {
        var ct = TestContext.Current.CancellationToken;
        var csvPath = Path.Combine(_statementDir, "romsdalsbanken_mai.csv");
        File.WriteAllText(csvPath, """
            Kontonummer;9000.12.34568
            Dato;Beskrivelse;Inn;Ut
            10.05.2026;Innbetaling faktura 2001;;
            10.05.2026;Innbetaling faktura 2001;900,00;
            12.05.2026;Uført overføring;1 500,00;
            """, Encoding.UTF8);

        _api.Get("companies/test-as/bankAccounts", """
            [
              {"bankAccountId":1,"name":"Driftskonto","accountCode":"1920:10001","bankAccountNumber":"90001234567","type":"normal","inactive":false},
              {"bankAccountId":2,"name":"Leirkonto","accountCode":"1920:10002","bankAccountNumber":"90001234568","type":"normal","inactive":false}
            ]
            """)
            .Get("companies/test-as/journalEntries", """
            [
              {"journalEntryId":10,"transactionId":100,"journalEntryNumber":4,"description":"Innbetaling faktura 2001","date":"2026-05-10","lines":[{"amount":90000,"account":"1920:10002"}]}
            ]
            """)
            .Get("companies/test-as/invoices", """
            [
              {"invoiceId":700,"invoiceNumber":2002,"issueDate":"2026-05-01","dueDate":"2026-05-15","gross":150000,"grossInNok":150000,"customer":{"contactId":5,"name":"Fjord speidergruppe","customer":true,"supplier":false,"inactive":false}}
            ]
            """)
            .Get("companies/test-as/sales", "[]")
            .Get("companies/test-as/purchases", "[]");

        var tools = CreateTools();
        var json = ToJson(await tools.ReconcileBankStatement(csvPath, includeMatched: true, ct: ct));

        Assert.True(json.GetProperty("resolved").GetBoolean());
        Assert.Equal("1920:10002", json.GetProperty("bankAccount").GetProperty("accountCode").GetString());
        Assert.Equal("detectedBankAccountNumber", json.GetProperty("bankAccount").GetProperty("selectionMethod").GetString());
        Assert.Equal(1, json.GetProperty("summary").GetProperty("matchedCount").GetInt32());
        Assert.Equal(1, json.GetProperty("summary").GetProperty("unmatchedStatementCount").GetInt32());

        var unmatched = json.GetProperty("unmatchedTransactions")[0];
        Assert.Equal(1500m, unmatched.GetProperty("amountKr").GetDecimal());
        Assert.Equal("inn", unmatched.GetProperty("direction").GetString());
        Assert.Equal(700, unmatched.GetProperty("suggestions")[0].GetProperty("id").GetInt64());

        Assert.Equal(1, json.GetProperty("matchedTransactions").GetArrayLength());
        Assert.All(_api.Calls, c => Assert.Equal(HttpMethod.Get, c.Method));
    }

    [Fact]
    public async Task ReconcileBankStatement_AsksForBankAccountWhenMultipleExistAndNoAccountNumberDetected()
    {
        var ct = TestContext.Current.CancellationToken;
        var csvPath = Path.Combine(_statementDir, "uten_kontonr.csv");
        File.WriteAllText(csvPath, "Dato;Beskrivelse;Beløp\n10.05.2026;Test;500,00\n", Encoding.UTF8);

        _api.Get("companies/test-as/bankAccounts", """
            [
              {"bankAccountId":1,"name":"Driftskonto","accountCode":"1920:10001","bankAccountNumber":"90001234567","type":"normal","inactive":false},
              {"bankAccountId":2,"name":"Leirkonto","accountCode":"1920:10002","bankAccountNumber":"90001234568","type":"normal","inactive":false}
            ]
            """);

        var tools = CreateTools();
        var json = ToJson(await tools.ReconcileBankStatement(csvPath, ct: ct));

        Assert.False(json.GetProperty("resolved").GetBoolean());
        Assert.Equal(2, json.GetProperty("bankAccountCandidates").GetArrayLength());
    }

    public void Dispose()
    {
        _api.Dispose();
        if (Directory.Exists(_statementDir))
        {
            Directory.Delete(_statementDir, recursive: true);
        }
    }
}
