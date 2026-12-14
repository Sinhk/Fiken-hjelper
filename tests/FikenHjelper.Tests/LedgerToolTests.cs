using System.Text.Json;
using FikenHjelper.Core.Analysis;
using FikenHjelper.Core.Budgeting;
using FikenHjelper.Core.Fiken;
using FikenHjelper.Mcp.Services;
using FikenHjelper.Mcp.Tools;
using ModelContextProtocol;

namespace FikenHjelper.Tests;

public sealed class LedgerToolTests : IDisposable
{
    private readonly FakeFikenApi _api = new();
    private readonly ManualTimeProvider _time = new(new DateTimeOffset(2026, 6, 15, 10, 0, 0, TimeSpan.Zero));

    private LedgerTools CreateTools()
    {
        var store = _api.CreateStore();
        var client = _api.CreateClient(store);
        var cache = new FikenDataCache(_time);
        var context = new FikenContextService(store, client, cache);
        var reports = new BudgetReportService(client, new JsonBudgetStore(_api.DataDirectory), store, cache);
        return new LedgerTools(reports, context, new FikenLookups(client, client, cache), client, client, _time);
    }

    private static JsonElement ToJson(object value) =>
        JsonSerializer.SerializeToElement(value, ToolSupport.JsonOptions);

    [Fact]
    public void ContactLedgerBuilder_ComputesDebitCreditBalancesAndDetectsOffsetPatterns()
    {
        var contact = new FikenContact(
            50, "Nordfjord speidergruppe", "kasserer@example.no", "999000001",
            10010, "1500:10010", true, true, false, 14, null,
            SupplierNumber: 20010, SupplierAccountCode: "2400:20010");

        var sales = new[]
        {
            new FikenSale(
                10, "F-100", "2026-05-01", "2026-05-15", "invoice",
                100000, 0, false, 60000, contact, false,
                TotalPaid: 40000,
                TransactionId: 500,
                SalePayments: [new FikenPayment(1, "2026-05-20", 40000, Account: "2400:20010")]),
            new FikenSale(
                11, "F-101", "2026-05-02", "2026-05-16", "invoice",
                50000, 0, true, 0, contact, false,
                TotalPaid: 0,
                TransactionId: 501,
                SalePayments: []),
            new FikenSale(
                12, "F-SLETTET", "2026-05-03", "2026-05-17", "invoice",
                99900, 0, false, 99900, contact, Deleted: true)
        };

        var purchases = new[]
        {
            new FikenPurchase(
                20, 600, "ARR-1", "2026-05-10", "2026-05-25", "supplier", false,
                [new FikenOrderLine(1, "Arrangørutbetaling", 45000, 0, "6760", "NONE", 7)],
                contact, "NOK",
                [new FikenPayment(2, "2026-05-20", 20000, Account: "1920:10001")],
                null, Deleted: false, Settled: false),
            new FikenPurchase(
                21, 601, "ARR-SLETTET", "2026-05-11", "2026-05-26", "supplier", false,
                [new FikenOrderLine(1, "Slettet", 99900, 0, "6760", "NONE", 7)],
                contact, "NOK", null, null, Deleted: true, Settled: false)
        };

        var entries = new[]
        {
            new FikenJournalEntry(1, 500, "Salg", 10, "Deltakerfaktura", "2026-05-01",
            [
                new FikenJournalEntryLine(100000, "1500:10010", null, [7]),
                new FikenJournalEntryLine(-100000, "3907", null, [7])
            ]),
            new FikenJournalEntry(2, 600, "Kjøp", 11, "Arrangørutbetaling", "2026-05-10",
            [
                new FikenJournalEntryLine(45000, "6760", null, [7]),
                new FikenJournalEntryLine(-45000, "2400:20010", null, null)
            ]),
            new FikenJournalEntry(3, 999, "Kjøp", 12, "Annen leverandør", "2026-05-12",
            [
                new FikenJournalEntryLine(10000, "6800", null, null),
                new FikenJournalEntryLine(-10000, "2400:20099", null, null)
            ])
        };

        var accountNames = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["1500"] = "Kundefordringer",
            ["2400"] = "Leverandørgjeld",
            ["1920:10001"] = "Driftskonto",
            ["3907"] = "Deltakeravgift på vegne av gruppe",
            ["6760"] = "Arrangement på vegne av kretsen"
        };
        var projectNames = new Dictionary<long, string> { [7] = "Kretskonkurranse 2026" };

        var report = ContactLedgerBuilder.Build(contact, sales, purchases, entries, accountNames, projectNames, maxEntries: 50);

        Assert.Equal(2, report.Sales.Count);
        Assert.Single(report.Purchases);
        Assert.Equal(600m, report.Summary.OpenSalesKr);
        Assert.Equal(250m, report.Summary.OpenPurchasesKr);
        Assert.Equal(350m, report.Summary.NetOpenKr);
        Assert.Equal(1000m, report.Summary.CustomerLedgerPeriodNetKr);
        Assert.Equal(-450m, report.Summary.SupplierLedgerPeriodNetKr);
        Assert.Equal(550m, report.Summary.CombinedLedgerPeriodNetKr);

        Assert.Equal(2, report.TotalJournalEntries);
        Assert.Equal(2, report.JournalEntries.Count);
        var saleEntry = report.JournalEntries.Single(e => e.JournalEntryId == 1);
        Assert.Equal(1000m, saleEntry.Lines[0].DebitKr);
        Assert.Null(saleEntry.Lines[0].CreditKr);
        Assert.Equal("Kundefordringer", saleEntry.Lines[0].AccountName);
        Assert.Null(saleEntry.Lines[1].DebitKr);
        Assert.Equal(1000m, saleEntry.Lines[1].CreditKr);

        Assert.Contains(report.Observations, o => o.Contains("både åpne salg og åpne kjøp"));
        Assert.Contains(report.Observations, o => o.Contains("2400:20010") && o.Contains("Leverandørgjeld"));
        Assert.Contains(report.Observations, o => o.Contains("F-101") && o.Contains("uten registrert betaling"));
    }

    [Fact]
    public async Task InspectTransaction_SupportsAllLookupIdsResolvesSubAccountNamesAndRejectsInvalidCounts()
    {
        _api.Get("companies", """[{"name":"Krets AS","slug":"test-as","hasApiAccess":true,"testCompany":true}]""")
            .Get("companies/test-as/accounts", """[{"code":"2400","name":"Leverandørgjeld"},{"code":"6760","name":"Arrangement på vegne av kretsen"},{"code":"1920:10001","name":"Bank"}]""")
            .Get("companies/test-as/projects", """[{"projectId":7,"number":"7","name":"Kretskonkurranse","completed":false}]""")
            .Get("companies/test-as/transactions/700", """
                {
                  "transactionId": 700,
                  "type": "Kjøp",
                  "description": "Arrangørutbetaling",
                  "deleted": false,
                  "entries": [
                    {
                      "journalEntryId": 701,
                      "transactionId": 700,
                      "transactionType": "Kjøp",
                      "journalEntryNumber": 45,
                      "description": "Arrangørutbetaling",
                      "date": "2026-06-01",
                      "deleted": false,
                      "lines": [
                        {"amount": 50000, "account": "6760", "projectId": [7]},
                        {"amount": -50000, "account": "2400:20010"}
                      ]
                    }
                  ]
                }
                """)
            .Get("companies/test-as/journalEntries/701", """
                {"journalEntryId":701,"transactionId":700,"transactionType":"Kjøp","journalEntryNumber":45,"description":"Arrangørutbetaling","date":"2026-06-01","lines":[]}
                """)
            .Get("companies/test-as/purchases/88", """
                {
                  "purchaseId": 88,
                  "transactionId": 700,
                  "identifier": "ARR-1",
                  "date": "2026-06-01",
                  "kind": "supplier",
                  "paid": true,
                  "settled": true,
                  "currency": "NOK",
                  "deleted": false,
                  "supplier": {"contactId": 50, "name": "Nordfjord speidergruppe", "customer": true, "supplier": true, "inactive": false, "supplierAccountCode": "2400:20010"},
                  "lines": [{"description": "Utbetaling", "netPrice": 50000, "vat": 0, "account": "6760", "vatType": "NONE"}],
                  "payments": [{"paymentId": 1, "date": "2026-06-05", "amount": 50000, "account": "1920:10001"}]
                }
                """)
            .Get("companies/test-as/sales/99", """
                {
                  "saleId": 99,
                  "transactionId": 700,
                  "saleNumber": "S-12",
                  "date": "2026-06-01",
                  "kind": "invoice",
                  "netAmount": 50000,
                  "vatAmount": 0,
                  "settled": true,
                  "outstandingBalance": 0,
                  "totalPaid": 50000,
                  "deleted": false,
                  "salePayments": [{"paymentId": 2, "date": "2026-06-05", "amount": 50000, "account": "2400:20010"}]
                }
                """);

        var tools = CreateTools();
        var ct = TestContext.Current.CancellationToken;

        await Assert.ThrowsAsync<McpException>(() => tools.InspectTransaction(ct: ct));
        await Assert.ThrowsAsync<McpException>(() => tools.InspectTransaction(transactionId: 700, purchaseId: 88, ct: ct));

        var byTx = ToJson(await tools.InspectTransaction(transactionId: 700, ct: ct));
        var lines = byTx.GetProperty("entries")[0].GetProperty("lines");
        Assert.Equal("2400:20010", lines[1].GetProperty("account").GetString());
        Assert.Equal("Leverandørgjeld", lines[1].GetProperty("accountName").GetString());
        Assert.Equal(500m, lines[1].GetProperty("creditKr").GetDecimal());
        Assert.Equal("Kretskonkurranse", lines[0].GetProperty("projects")[0].GetProperty("name").GetString());

        var byJe = ToJson(await tools.InspectTransaction(journalEntryId: 701, ct: ct));
        Assert.Equal(700, byJe.GetProperty("transaction").GetProperty("transactionId").GetInt64());

        var byPurchase = ToJson(await tools.InspectTransaction(purchaseId: 88, ct: ct));
        Assert.Equal("purchase", byPurchase.GetProperty("source").GetProperty("type").GetString());
        Assert.Equal("1920:10001", byPurchase.GetProperty("source").GetProperty("payments")[0].GetProperty("account").GetString());

        var bySale = ToJson(await tools.InspectTransaction(saleId: 99, ct: ct));
        Assert.Equal("sale", bySale.GetProperty("source").GetProperty("type").GetString());
        Assert.Equal("2400:20010", bySale.GetProperty("source").GetProperty("payments")[0].GetProperty("account").GetString());
    }

    [Fact]
    public async Task InspectContactLedger_SupportsContactNameSearchCandidatesPeriodAndOnlyOpen()
    {
        _api.Get("companies", """[{"name":"Krets AS","slug":"test-as","hasApiAccess":true,"testCompany":true}]""")
            .Get("companies/test-as/accounts", """[{"code":"1500","name":"Kundefordringer"},{"code":"2400","name":"Leverandørgjeld"}]""")
            .Get("companies/test-as/projects", "[]")
            .Get("companies/test-as/contacts", """
                [
                  {"contactId": 50, "name": "Nordfjord speidergruppe", "customer": true, "supplier": true, "inactive": false, "customerAccountCode": "1500:10010", "supplierAccountCode": "2400:20010"},
                  {"contactId": 51, "name": "Nordmøre speidergruppe", "customer": true, "supplier": false, "inactive": false}
                ]
                """)
            .Get("companies/test-as/contacts/50", """
                {"contactId": 50, "name": "Nordfjord speidergruppe", "customer": true, "supplier": true, "inactive": false, "customerAccountCode": "1500:10010", "supplierAccountCode": "2400:20010"}
                """)
            .Get("companies/test-as/journalEntries", """
                [
                  {"journalEntryId": 1, "transactionId": 100, "journalEntryNumber": 1, "description": "Utenfor dato", "date": "2026-01-10", "lines": [{"amount": 10000, "account": "1500:10010"}]},
                  {"journalEntryId": 2, "transactionId": 101, "journalEntryNumber": 2, "description": "Innenfor dato", "date": "2026-06-01", "lines": [{"amount": 25000, "account": "1500:10010"}]}
                ]
                """)
            .Get("companies/test-as/sales", """
                [
                  {"saleId": 1, "transactionId": 101, "saleNumber": "F-1", "date": "2026-06-01", "kind": "invoice", "netAmount": 25000, "vatAmount": 0, "settled": false, "outstandingBalance": 25000, "deleted": false}
                ]
                """)
            .Get("companies/test-as/purchases", "[]");

        var tools = CreateTools();
        var ct = TestContext.Current.CancellationToken;

        var noMatch = ToJson(await tools.InspectContactLedger(contactName: "Ukjent gruppe", ct: ct));
        Assert.False(noMatch.GetProperty("found").GetBoolean());
        Assert.Empty(noMatch.GetProperty("contactCandidates").EnumerateArray());

        var multiple = ToJson(await tools.InspectContactLedger(contactName: "speidergruppe", ct: ct));
        Assert.False(multiple.GetProperty("found").GetBoolean());
        Assert.Equal(2, multiple.GetProperty("contactCandidates").GetArrayLength());

        var singleByName = ToJson(await tools.InspectContactLedger(
            contactName: "Nordfjord",
            dateFrom: "2026-05-01",
            dateTo: "2026-06-30",
            onlyOpen: true,
            ct: ct));
        Assert.True(singleByName.GetProperty("found").GetBoolean());
        Assert.Equal(1, singleByName.GetProperty("totalJournalEntries").GetInt32());
        Assert.Equal(250m, singleByName.GetProperty("summary").GetProperty("openSalesKr").GetDecimal());

        var byId = ToJson(await tools.InspectContactLedger(contactId: 50, year: 2026, onlyOpen: true, ct: ct));
        Assert.True(byId.GetProperty("found").GetBoolean());
        Assert.Contains(_api.Calls, c => Uri.UnescapeDataString(c.PathAndQuery).Contains("/sales?settled=false&dateGe=2026-01-01&dateLe=2026-12-31&contactId=50"));
        Assert.Contains(_api.Calls, c => Uri.UnescapeDataString(c.PathAndQuery).Contains("/purchases?sortBy=date desc&contactId=50&dateGe=2026-01-01&dateLe=2026-12-31&paid=false"));
    }

    [Fact]
    public void ContactLedgerBuilder_DeletedWithCounterEntryCancelsOut_AndCashOrBank1921DoNotTriggerFalseObservations()
    {
        var contact = new FikenContact(
            50, "Nordfjord speidergruppe", null, null,
            10010, "1500:10010", true, true, false, 14, null,
            SupplierNumber: 20010, SupplierAccountCode: "2400:20010");

        var sales = new[]
        {
            new FikenSale(
                10, "K-1", "2026-05-01", null, "cash_sale",
                30000, 0, true, 0, contact, false,
                TotalPaid: 0, TransactionId: 500, SalePayments: []),
            new FikenSale(
                11, "F-2", "2026-05-02", "2026-05-16", "invoice",
                40000, 0, true, 5000, contact, false,
                TotalPaid: 40000, TransactionId: 501, SalePayments: [])
        };

        var purchases = new[]
        {
            new FikenPurchase(
                20, 600, "KONTANT-1", "2026-05-03", null, "cash_purchase", true,
                [new FikenOrderLine(1, "Kontantkjøp", 15000, 0, "6800", "NONE", null)],
                contact, "NOK", null, null, Deleted: false, Settled: true),
            new FikenPurchase(
                21, 601, "LEV-2", "2026-05-04", "2026-05-18", "supplier", true,
                [new FikenOrderLine(1, "Faktura", 20000, 0, "6800", "NONE", null)],
                contact, "NOK", [new FikenPayment(1, "2026-05-10", 20000, Account: "1921:10002")],
                null, Deleted: false, Settled: true)
        };

        var entries = new[]
        {
            new FikenJournalEntry(1, 500, "Salg", 1, "Opprinnelig", "2026-05-01",
                [new FikenJournalEntryLine(30000, "1500:10010", null, null)], Deleted: true),
            new FikenJournalEntry(2, 500, "Annullering", 2, "Motpostering", "2026-05-01",
                [new FikenJournalEntryLine(-30000, "1500:10010", null, null)], Deleted: false)
        };

        var report = ContactLedgerBuilder.Build(
            contact,
            sales,
            purchases,
            entries,
            new Dictionary<string, string>(),
            new Dictionary<long, string>());

        Assert.Equal(0m, report.Summary.CustomerLedgerPeriodNetKr);
        Assert.Equal(0m, report.Summary.OpenSalesKr);
        Assert.Equal(0m, report.Sales[0].OutstandingKr);
        Assert.Empty(report.Observations);
    }

    [Fact]
    public async Task InspectTransaction_SettledPurchaseWithoutPayments_ReturnsZeroOutstanding()
    {
        _api.Get("companies", """[{"name":"Krets AS","slug":"test-as","hasApiAccess":true,"testCompany":true}]""")
            .Get("companies/test-as/accounts", "[]")
            .Get("companies/test-as/projects", "[]")
            .Get("companies/test-as/purchases/89", """
                {
                  "purchaseId": 89,
                  "transactionId": null,
                  "identifier": "MOTREGN-1",
                  "date": "2026-06-01",
                  "kind": "supplier",
                  "paid": false,
                  "settled": true,
                  "currency": "NOK",
                  "deleted": false,
                  "lines": [{"description": "Utbetaling", "netPrice": 50000, "vat": 0, "account": "6760", "vatType": "NONE"}],
                  "payments": []
                }
                """);

        var tools = CreateTools();
        var result = ToJson(await tools.InspectTransaction(purchaseId: 89, ct: TestContext.Current.CancellationToken));

        Assert.Equal(0m, result.GetProperty("source").GetProperty("outstandingKr").GetDecimal());
    }

    [Fact]
    public async Task InspectTransaction_SaleId_EnrichesWithInvoiceLinesAndSaleOrderLines()
    {
        _api.Get("companies", """[{"name":"Krets AS","slug":"test-as","hasApiAccess":true,"testCompany":true}]""")
            .Get("companies/test-as/accounts", """[{"code":"3907","name":"Deltakeravgift på vegne av gruppe"},{"code":"1500","name":"Kundefordringer"}]""")
            .Get("companies/test-as/projects", """[{"projectId":9,"number":"9","name":"Kryss og Tvers 2026","completed":false}]""")
            .Get("companies/test-as/transactions/700", """{"transactionId":700,"type":"Salg","description":"Faktura 1042","deleted":false,"entries":[]}""")
            .Get("companies/test-as/sales/900", """
                {
                  "saleId": 900,
                  "transactionId": 700,
                  "saleNumber": "1042",
                  "date": "2026-08-15",
                  "kind": "invoice",
                  "netAmount": 140000,
                  "vatAmount": 0,
                  "settled": false,
                  "outstandingBalance": 140000,
                  "customer": {"contactId": 50, "name": "Nordfjord speidergruppe", "customer": true, "supplier": false, "inactive": false},
                  "deleted": false,
                  "lines": [{"lineId": 1, "description": "Salgslinje", "netPrice": 140000, "vat": 0, "account": "3907", "vatType": "OUTSIDE", "projectId": 9}]
                }
                """)
            .Get("companies/test-as/invoices", """
                [
                  {
                    "invoiceId": 501,
                    "invoiceNumber": 1042,
                    "issueDate": "2026-08-15",
                    "dueDate": "2026-08-29",
                    "gross": 140000,
                    "invoiceText": "Etterfakturering",
                    "orderReference": "KT26-50",
                    "sale": {"saleId": 900},
                    "project": {"projectId": 9, "number": "9", "name": "Kryss og Tvers 2026"},
                    "lines": [
                      {"description": "Deltakeravgift leder", "quantity": 2, "unitPrice": 70000, "net": 140000, "vat": 0, "gross": 140000, "incomeAccount": "3907", "vatType": "OUTSIDE", "comment": "2 ledere"}
                    ]
                  }
                ]
                """);

        var tools = CreateTools();
        var result = ToJson(await tools.InspectTransaction(saleId: 900, ct: TestContext.Current.CancellationToken));
        var source = result.GetProperty("source");

        Assert.Equal("Salgslinje", source.GetProperty("lines")[0].GetProperty("description").GetString());
        var invoice = source.GetProperty("invoice");
        Assert.Equal(501, invoice.GetProperty("invoiceId").GetInt64());
        Assert.Equal(1042, invoice.GetProperty("invoiceNumber").GetInt64());
        var invLine = invoice.GetProperty("lines")[0];
        Assert.Equal("Deltakeravgift leder", invLine.GetProperty("description").GetString());
        Assert.Equal(2m, invLine.GetProperty("quantity").GetDecimal());
        Assert.Equal(700m, invLine.GetProperty("unitPriceKr").GetDecimal());
        Assert.Equal("3907", invLine.GetProperty("incomeAccount").GetString());
    }

    [Fact]
    public void ResolvePeriod_RejectsInvertedRangeAndOverThreeYears()
    {
        var today = new DateOnly(2026, 6, 15);

        Assert.Throws<ArgumentException>(() => LedgerTools.ResolvePeriod(null, "2026-06-01", "2026-05-01", today));
        Assert.Throws<ArgumentException>(() => LedgerTools.ResolvePeriod(null, "2022-01-01", "2026-01-01", today));
    }

    public void Dispose() => _api.Dispose();
}
