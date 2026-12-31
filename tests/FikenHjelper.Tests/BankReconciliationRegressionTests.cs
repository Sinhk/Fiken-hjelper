using System.Globalization;
using System.Text;
using System.Text.Json;
using ClosedXML.Excel;
using FikenHjelper.Core.Analysis;
using FikenHjelper.Core.Budgeting;
using FikenHjelper.Core.Fiken;
using FikenHjelper.Mcp;
using FikenHjelper.Mcp.Safety;
using FikenHjelper.Mcp.Services;
using FikenHjelper.Mcp.Tools;

namespace FikenHjelper.Tests;

/// <summary>Tilfeller der bankavstemmingen kunne gitt en rapport som ser riktig ut, men er feil.</summary>
public sealed class BankReconciliationRegressionTests : IDisposable
{
    private const string Account = "1920:10001";

    private const string OneBankAccount = """
        [{"bankAccountId":1,"name":"Driftskonto","accountCode":"1920:10001","bankAccountNumber":"90001234567","type":"normal","inactive":false}]
        """;

    private readonly FakeFikenApi _api = new();
    private readonly ManualTimeProvider _time = new(new DateTimeOffset(2026, 6, 15, 10, 0, 0, TimeSpan.Zero));
    private readonly string _statementDir = Directory.CreateTempSubdirectory("fh-bank-regr-").FullName;

    // ---------- Valg av bankkonto ----------

    [Fact]
    public async Task Tool_DoesNotFallBackToOnlyAccountWhenStatementBelongsToAnother()
    {
        var json = await ReconcileAsync("Kontonummer;9000.99.99999\n", OneBankAccount);

        Assert.False(json.GetProperty("resolved").GetBoolean());
        Assert.Contains("90009999999", json.GetProperty("message").GetString());
        Assert.Equal(1, json.GetProperty("bankAccountCandidates").GetArrayLength());
    }

    [Theory]
    [InlineData(Account, null)]
    [InlineData(null, "Drift")]
    public async Task Tool_WarnsWhenChosenAccountContradictsStatement(string? accountCode, string? name)
    {
        var json = await ReconcileAsync("Kontonummer;9000.99.99999\n", OneBankAccount, accountCode, name);

        Assert.True(json.GetProperty("resolved").GetBoolean());
        Assert.Contains(Warnings(json), w => w.Contains("90009999999") && w.Contains("90001234567"));
    }

    [Fact]
    public async Task Tool_WarnsWhenOnlyAccountHasNoNumberToCheckAgainst()
    {
        var json = await ReconcileAsync("Kontonummer;9000.99.99999\n", """
            [{"bankAccountId":1,"name":"Driftskonto","accountCode":"1920:10001","type":"normal","inactive":false}]
            """);

        Assert.True(json.GetProperty("resolved").GetBoolean());
        Assert.Contains(Warnings(json), w => w.Contains("mangler kontonummer"));
    }

    [Theory]
    [InlineData("Kontonummer;9000.12.34567\n")]
    [InlineData("")]
    public async Task Tool_DoesNotWarnWhenAccountNumberMatchesOrIsAbsent(string metadata)
    {
        var json = await ReconcileAsync(metadata, OneBankAccount, Account);

        Assert.True(json.GetProperty("resolved").GetBoolean());
        Assert.Empty(Warnings(json));
    }

    [Theory]
    [InlineData("1920:1001")]
    [InlineData("1920")]
    [InlineData("3000")] // Har posteringer, men er ikke en bankkonto.
    public async Task Tool_RejectsUnknownAccountCode(string accountCode)
    {
        var json = await ReconcileAsync("", OneBankAccount, accountCode);

        Assert.False(json.GetProperty("resolved").GetBoolean());
        Assert.Contains($"«{accountCode}»", json.GetProperty("message").GetString());
        Assert.Equal(1, json.GetProperty("bankAccountCandidates").GetArrayLength());
    }

    [Fact]
    public async Task Tool_AcceptsInactiveAccountWithPostingsButWarns()
    {
        var json = await ReconcileAsync("", OneBankAccount, "1920:10009");

        Assert.True(json.GetProperty("resolved").GetBoolean());
        Assert.Contains(Warnings(json), w => w.Contains("ikke blant de aktive"));
    }

    // ---------- Saldo fra en annen dato ----------

    [Theory]
    [InlineData("2026-05-31", "2026-06-10")] // Bevegelse etter banksaldoen
    [InlineData("2026-06-20", "2026-06-10")] // Banksaldo nyere enn valgt dato
    public void Builder_DoesNotReportDiscrepancyWhenBalancesAreFromDifferentDates(string bankDate, string movementDate)
    {
        var report = BuildReport(bankDate, movementDate);

        Assert.Equal(BankReconciliationBuilder.StatusDifferentBalanceDate, Assert.Single(report.Accounts).Status);
        Assert.Equal(1, report.DifferentBalanceDateCount);
        Assert.Equal(0, report.DiscrepancyCount);
        Assert.Null(report.TotalDifferenceKr);
        Assert.DoesNotContain(report.Warnings, w => w.Contains("uavstemt differanse"));
        Assert.Contains(report.Warnings, w => w.Contains("annen dato"));
    }

    [Theory]
    [InlineData("2026-06-15", "2026-06-10")] // Samme dato
    [InlineData("2026-05-31", "2026-05-20")] // Eldre banksaldo, men ingen bevegelser siden
    public void Builder_StillReportsRealDiscrepancy(string bankDate, string movementDate)
    {
        var report = BuildReport(bankDate, movementDate);

        Assert.Equal(BankReconciliationBuilder.StatusDiscrepancy, Assert.Single(report.Accounts).Status);
        Assert.Equal(1, report.DiscrepancyCount);
        Assert.Equal(2000m, report.TotalDifferenceKr);
    }

    [Theory]
    [InlineData("2026-05-31")] // Bevegelsen 10.06 kan ha skjult en differanse per 31.05
    [InlineData("2026-06-20")] // Nyere enn valgt dato
    public void Builder_DoesNotCallEqualBalancesFromDifferentDatesReconciled(string bankDate)
    {
        var report = BuildReport(bankDate, "2026-06-10", ledgerBalance: 1000000);

        Assert.Equal(BankReconciliationBuilder.StatusDifferentBalanceDate, Assert.Single(report.Accounts).Status);
        Assert.Equal(0, report.ReconciledCount);
        Assert.Equal(1, report.DifferentBalanceDateCount);
        Assert.Contains(report.Warnings, w => w.Contains("annen dato"));
    }

    [Theory]
    [InlineData("2026-01-01", 800000, BankReconciliationBuilder.StatusDiscrepancy)]
    [InlineData("2026-01-01", 1000000, BankReconciliationBuilder.StatusReconciledStaleBalance)]
    [InlineData("2026-06-01", 800000, BankReconciliationBuilder.StatusDifferentBalanceDate)] // Dekker ikke tiden siden 31.05
    [InlineData("2026-06-01", 1000000, BankReconciliationBuilder.StatusDifferentBalanceDate)]
    public void Builder_ComparesQuietAccountOnlyWhenPostingsCoverThePeriod(string postingsFrom, long ledgerBalance, string expected)
    {
        var report = BuildReport("2026-05-31", movementDate: null, ledgerBalance, DateOnly.Parse(postingsFrom, CultureInfo.InvariantCulture));

        Assert.Equal(expected, Assert.Single(report.Accounts).Status);
    }

    [Theory]
    [InlineData("2025-03-31", "differanse")] // Forrige år hentes også, så perioden er dekket
    [InlineData("2024-12-31", "ulik_saldodato")]
    public async Task Tool_KnowsWhichPeriodPostingsCoverForQuietAccount(string bankDate, string expected)
    {
        _api.Get("companies/test-as/bankAccounts", OneBankAccount)
            .Get("companies/test-as/bankBalances", $$"""[{"source":"BANK","bankAccountId":1,"bankAccountCode":"1920:10001","date":"{{bankDate}}","amount":1000000}]""")
            .Get("companies/test-as/accountBalances", """[{"code":"1920:10001","name":"Driftskonto","balance":800000}]""")
            .Get("companies/test-as/journalEntries", "[]");

        var result = await CreateTools().GetBankReconciliation(date: "2026-06-15", ct: TestContext.Current.CancellationToken);
        var json = JsonSerializer.SerializeToElement(result, ToolSupport.JsonOptions);

        Assert.Equal(expected, json.GetProperty("accounts")[0].GetProperty("status").GetString());
    }

    // ---------- Lesing av kontoutskrift ----------

    [Theory]
    [InlineData(3, 5)]
    [InlineData(30, 40)] // Etter radene som brukes til å finne skilletegnet
    public void Reader_RejectsUnclosedQuoteInsteadOfLosingRows(int brokenRow, int rowCount)
    {
        var csv = new StringBuilder("\"Dato\";\"Beløp\";\"Tekst\"\n");
        for (var i = 1; i <= rowCount; i++)
        {
            var date = new DateOnly(2026, 5, 1).AddDays(i).ToString("dd.MM.yyyy", CultureInfo.InvariantCulture);
            csv.Append(CultureInfo.InvariantCulture, $"\"{date}\";\"{i},00\";\"Tekst {i}{(i == brokenRow ? "" : "\"")}\n");
        }

        var ex = Assert.Throws<InvalidDataException>(() => ReadCsv(csv.ToString()));

        Assert.Contains("anførselstegn", ex.Message);
        Assert.Contains($"rad {brokenRow + 1}", ex.Message);
    }

    [Theory]
    [InlineData("Dato;Beløp;Tekst")]
    [InlineData("Dato, bokført;Beløp;Tekst")]
    public void Reader_RejectsUnclosedQuoteInFileWithoutOtherQuotes(string header)
    {
        var ex = Assert.Throws<InvalidDataException>(() => ReadCsv(
            header + "\n10.05.2026;100,00;A\n11.05.2026;200,00;\"Ulukket\n12.05.2026;300,00;C\n13.05.2026;400,00;D\n14.05.2026;500,00;E\n"));

        Assert.Contains("anførselstegn", ex.Message);
        Assert.Contains("rad 3", ex.Message);
    }

    [Fact]
    public void Reader_KeepsDelimiterWhenTextHasQuoteAfterComma()
    {
        var parsed = ReadCsv("Dato;Tekst;Beløp\n10.05.2026;Kiosk,\"Leir\";100,00\n11.05.2026;Leie;-50,00\n");

        Assert.Equal([10000L, -5000L], parsed.Transactions.Select(t => t.AmountOre));
    }

    [Fact]
    public void Reader_AcceptsEscapedAndLooseQuotes()
    {
        var parsed = ReadCsv("Dato;Tekst;Beløp\n10.05.2026;\"Kiosk \"\"Leir\"\"\";100,00\n11.05.2026;12\" panne;-50,00\n");

        Assert.Equal(["Kiosk \"Leir\"", "12\" panne"], parsed.Transactions.Select(t => t.Description));
    }

    [Fact]
    public void Reader_KeepsSignOfReversedDeposit()
    {
        var parsed = ReadCsv("Dato;Tekst;Inn;Ut\n10.05.2026;Innbetaling;500,00;\n11.05.2026;Retur;-500,00;\n12.05.2026;Gebyr;;-20,00\n13.05.2026;Leie;;30,00\n");

        Assert.Equal([50000L, -50000L, -2000L, -3000L], parsed.Transactions.Select(t => t.AmountOre));
    }

    [Theory]
    [InlineData("Dato;Tekst;Godskrevet;Ut", "Godskrevet", null)]
    [InlineData("Dato;Tekst;Inn;Belastet", null, "Belastet")]
    public void Reader_FindsOtherAmountColumnWhenOnlyOneIsGiven(string header, string? inColumn, string? outColumn)
    {
        var parsed = ReadCsv(
            header + "\n10.05.2026;Inn;500,00;\n11.05.2026;Ut;;200,00\n",
            new BankStatementColumnMapping(InAmountColumn: inColumn, OutAmountColumn: outColumn));

        Assert.Equal([50000L, -20000L], parsed.Transactions.Select(t => t.AmountOre));
        Assert.Empty(parsed.Warnings);
    }

    [Theory]
    [InlineData("Godskrevet", "Belastet", "outAmountColumn")]
    [InlineData("Belastet", "Godskrevet", "inAmountColumn")]
    public void Reader_WarnsWhenOtherAmountColumnIsNotFound(string given, string unknown, string expectedHint)
    {
        var mapping = given == "Godskrevet"
            ? new BankStatementColumnMapping(InAmountColumn: given)
            : new BankStatementColumnMapping(OutAmountColumn: given);

        var parsed = ReadCsv($"Dato;Tekst;{given};{unknown}\n10.05.2026;Test;500,00;\n", mapping);

        Assert.Contains(parsed.Warnings, w => w.Contains(expectedHint));
    }

    [Fact]
    public void Reader_ReadsNumericKidFromExcelWithoutDecimals()
    {
        using var wb = new XLWorkbook();
        var ws = wb.AddWorksheet("Ark1");
        ws.Cell(1, 1).Value = "Dato";
        ws.Cell(1, 2).Value = "Tekst";
        ws.Cell(1, 3).Value = "Beløp";
        ws.Cell(1, 4).Value = "KID";
        ws.Cell(2, 1).Value = new DateTime(2026, 6, 3);
        ws.Cell(2, 2).Value = "Deltakeravgift";
        ws.Cell(2, 3).Value = 1000.5;
        ws.Cell(2, 4).Value = 9000012345;
        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        ms.Position = 0;

        var tx = Assert.Single(BankStatementReader.ReadXlsx(ms, "kontoutskrift.xlsx").Transactions);

        Assert.Equal("9000012345", tx.Reference);
        Assert.Equal(100050, tx.AmountOre);
    }

    // ---------- Matching og forslag ----------

    [Fact]
    public void Reconciler_FindsAllMatchesWhenNearestDateWouldBlockOne()
    {
        var report = Reconcile(
            "Dato;Tekst;Beløp\n01.05.2026;Kontingent;500,00\n06.05.2026;Kontingent;500,00\n",
            [Entry(1, "2026-05-05", 50000), Entry(2, "2026-05-11", 50000)]);

        Assert.Equal([1L, 2L], report.MatchedTransactions.Select(m => m.Ledger.JournalEntryId));
        Assert.Empty(report.UnmatchedTransactions);
        Assert.Empty(report.UnmatchedLedgerMovements);
    }

    [Fact]
    public void Reconciler_UsesTextToChooseBetweenEquallyGoodMatches()
    {
        var report = Reconcile(
            "Dato;Tekst;Beløp\n05.05.2026;Ola Testesen;500,00\n05.05.2026;Kari Testesen;500,00\n05.05.2026;Per Eksempel;500,00\n",
            [Entry(1, "2026-05-05", 50000, "Innbetaling Per Eksempel"), Entry(2, "2026-05-05", 50000, "Innbetaling Ola Testesen")]);

        Assert.Equal(
            [("Ola Testesen", 2L), ("Per Eksempel", 1L)],
            report.MatchedTransactions.Select(m => (m.Statement.Description, m.Ledger.JournalEntryId)));
        Assert.Equal("Kari Testesen", Assert.Single(report.UnmatchedTransactions).Statement.Description);
    }

    [Fact]
    public void Matcher_FindsMostPairsWithSmallestDateDistance()
    {
        var random = new Random(20261231);
        var start = new DateOnly(2026, 5, 1);
        for (var round = 0; round < 500; round++)
        {
            var bank = Enumerable.Range(0, random.Next(1, 6))
                .Select(i => new BankStatementTransaction(i, start.AddDays(random.Next(20)), 100, "x")).ToList();
            var ledger = Enumerable.Range(0, random.Next(1, 6))
                .Select(i => new LedgerBankMovement(i, null, null, start.AddDays(random.Next(20)), 100, "x")).ToList();

            var pairs = BankTransactionMatcher.Match(bank, ledger, 5, (tx, lm) => (tx.RowNumber * 7 + (int)lm.JournalEntryId * 13) % 10);

            int Days(int s, int l) => Math.Abs(bank[s].Date.DayNumber - ledger[l].Date.DayNumber);
            Assert.Equal(pairs.Count, pairs.Select(p => p.StatementIndex).Distinct().Count());
            Assert.Equal(pairs.Count, pairs.Select(p => p.LedgerIndex).Distinct().Count());
            Assert.All(pairs, p => Assert.InRange(Days(p.StatementIndex, p.LedgerIndex), 0, 5));
            Assert.Equal(BruteForce(0, []), (-pairs.Count, pairs.Sum(p => Days(p.StatementIndex, p.LedgerIndex))));

            // Laveste (−antall par, samlet datoavstand) blant alle mulige koblinger.
            (int, int) BruteForce(int s, HashSet<int> used)
            {
                if (s == bank.Count)
                {
                    return (0, 0);
                }

                var best = BruteForce(s + 1, used);
                for (var l = 0; l < ledger.Count; l++)
                {
                    if (Days(s, l) <= 5 && used.Add(l))
                    {
                        var (count, days) = BruteForce(s + 1, used);
                        used.Remove(l);
                        var candidate = (count - 1, days + Days(s, l));
                        best = candidate.CompareTo(best) < 0 ? candidate : best;
                    }
                }

                return best;
            }
        }
    }

    [Fact]
    public void Reconciler_SuggestsInvoiceOnceWithOutstandingAmountFromSaleWithSameKid()
    {
        var customer = new FikenContact(10, "Kari Testesen", null, null, 10010, "1500:10010", true, false, false, 14, null);
        var invoice = new FikenInvoice(300, 1042, "2026-05-01", "2026-05-15", 100000, 100000, null, "900010420", customer, null, null);
        var sale = new FikenSale(200, "1042", "2026-05-01", "2026-05-15", "invoice", 100000, 0, false, 40000, customer, false, Kid: "900010420");

        var report = Reconcile("Dato;Tekst;Beløp\n10.05.2026;KID 900010420;400,00\n", [], [invoice], [sale]);

        var suggestion = Assert.Single(Assert.Single(report.UnmatchedTransactions).Suggestions);
        Assert.Equal(("salgsfaktura", 300L, 400m), (suggestion.Kind, suggestion.Id, suggestion.OutstandingKr));
        Assert.Equal(200, suggestion.SecondaryId);
    }

    // ---------- Feilmeldinger for lokale filer ----------

    [Fact]
    public void Guards_ListSupportedFormatsOnlyWhenFormatIsTheProblem()
    {
        var store = _api.CreateStore();
        var statementGuard = new LocalBankStatementGuard(new McpSettings(), store);
        var attachmentGuard = new LocalAttachmentGuard(new McpSettings(), store);
        var txt = Path.Combine(_statementDir, "notat.txt");
        var noExtension = Path.Combine(_statementDir, "notat");
        File.WriteAllText(txt, "test");
        File.WriteAllText(noExtension, "test");

        Assert.False(statementGuard.TryRead(@"\\server\share\bank.csv", out _, out var statementUnc));
        Assert.DoesNotContain("Støttede formater", statementUnc);
        Assert.False(attachmentGuard.TryInspect(@"\\server\share\bilag.pdf", out _, out var attachmentUnc));
        Assert.DoesNotContain("Støttede formater", attachmentUnc);

        foreach (var path in new[] { txt, noExtension })
        {
            Assert.False(statementGuard.TryRead(path, out _, out var statementError));
            Assert.Contains("Excel (.xlsx)", statementError);
            Assert.False(attachmentGuard.TryInspect(path, out _, out var attachmentError));
            Assert.Contains("PDF, PNG", attachmentError);
        }
    }

    public void Dispose()
    {
        _api.Dispose();
        Directory.Delete(_statementDir, recursive: true);
    }

    private static BankStatementParseResult ReadCsv(string csv, BankStatementColumnMapping? mapping = null)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(csv));
        return BankStatementReader.ReadCsv(stream, "kontoutskrift.csv", mapping);
    }

    private static BankStatementReconciliationReport Reconcile(
        string csv,
        FikenJournalEntry[] entries,
        FikenInvoice[]? invoices = null,
        FikenSale[]? sales = null) =>
        BankStatementReconciler.Reconcile(ReadCsv(csv), Account, entries, invoices ?? [], sales ?? [], []);

    private static FikenJournalEntry Entry(int id, string date, long amount, string description = "Kontingent") =>
        new(id, id, "Salg", id, description, date, [new FikenJournalEntryLine(amount, Account, null, null)]);

    private static BankReconciliationReport BuildReport(
        string bankDate, string? movementDate, long ledgerBalance = 800000, DateOnly? postingsFrom = null) =>
        BankReconciliationBuilder.Build(
            new DateOnly(2026, 6, 15),
            [new FikenBankAccount(1, "Driftskonto", Account, "90001234567", "normal", false)],
            [new FikenBankBalance("BANK", 1, Account, bankDate, 1000000)],
            [new FikenAccountBalance(Account, "Driftskonto", ledgerBalance)],
            movementDate is null ? [] : [Entry(1, movementDate, -200000)],
            postingsFrom);

    private static List<string> Warnings(JsonElement json) =>
        json.GetProperty("warnings").EnumerateArray().Select(w => w.GetString()!).ToList();

    private async Task<JsonElement> ReconcileAsync(string metadata, string bankAccounts, string? accountCode = null, string? name = null)
    {
        var path = Path.Combine(_statementDir, "kontoutskrift.csv");
        await File.WriteAllTextAsync(path, metadata + "Dato;Beskrivelse;Beløp\n10.05.2026;Kontingent;500,00\n", TestContext.Current.CancellationToken);
        _api.Get("companies/test-as/bankAccounts", bankAccounts)
            .Get("companies/test-as/journalEntries", """
                [{"journalEntryId":10,"transactionId":100,"journalEntryNumber":4,"description":"Kontingent","date":"2026-05-10","lines":[
                  {"amount":50000,"account":"1920:10001"},{"amount":50000,"account":"1920:10009"},{"amount":-100000,"account":"3000"}]}]
                """)
            .Get("companies/test-as/invoices", "[]")
            .Get("companies/test-as/sales", "[]")
            .Get("companies/test-as/purchases", "[]");

        var result = await CreateTools().ReconcileBankStatement(path, accountCode, name, ct: TestContext.Current.CancellationToken);
        Assert.All(_api.Calls, c => Assert.Equal(HttpMethod.Get, c.Method));
        return JsonSerializer.SerializeToElement(result, ToolSupport.JsonOptions);
    }

    private BankTools CreateTools()
    {
        var store = _api.CreateStore();
        var client = _api.CreateClient(store);
        var cache = new FikenDataCache(_time);
        return new BankTools(
            new BudgetReportService(client, new JsonBudgetStore(_api.DataDirectory), store, cache),
            new FikenContextService(store, client, cache),
            new FikenLookups(client, client, cache),
            client,
            client,
            new LocalBankStatementGuard(new McpSettings(), store),
            _time);
    }
}
