using System.Net;
using System.Text.Json;
using FikenHjelper.Core.Fiken;

namespace FikenHjelper.Tests;

public sealed class FikenPurchasingClientTests
{
    [Fact]
    public async Task CreatePurchaseDraftAsync_SendsTopLevelProjectIdWhenSetAndOmitsWhenNull()
    {
        using var api = new FakeFikenApi();
        api.On(HttpMethod.Post, "companies/test-as/purchases/drafts", (_, _) =>
            FakeFikenApi.Created("https://api.fiken.no/api/v2/companies/test-as/purchases/drafts/555"));
        var client = api.CreateClient();

        var result = await client.CreatePurchaseDraftAsync("test-as", new FikenPurchaseDraftRequest(
            "2026-11-01", "2026-11-15", "F-100", 42, "NOK", "1234567",
            [
                new FikenPurchaseDraftLineRequest("Mat", "NONE", "6800", 12550, 12550, 7),
                new FikenPurchaseDraftLineRequest("Telt", "NONE", "6540", 1000, 1000, null)
            ],
            ProjectId: 7), TestContext.Current.CancellationToken);

        await client.CreatePurchaseDraftAsync("test-as", new FikenPurchaseDraftRequest(
            "2026-11-01", null, null, null, "NOK", null,
            [new FikenPurchaseDraftLineRequest("Uten prosjekt", "NONE", "6800", 500, 500, null)]),
            TestContext.Current.CancellationToken);

        Assert.Equal(555, result.Id);
        Assert.Equal(2, api.Calls.Count);

        var withProject = api.Calls[0];
        Assert.Equal(HttpMethod.Post, withProject.Method);
        using var json = JsonDocument.Parse(withProject.Body!);
        var root = json.RootElement;
        Assert.False(root.GetProperty("cash").GetBoolean());
        Assert.False(root.GetProperty("paid").GetBoolean());
        Assert.False(root.TryGetProperty("payments", out _));
        Assert.Equal(42, root.GetProperty("contactId").GetInt64());
        Assert.Equal("F-100", root.GetProperty("invoiceNumber").GetString());
        Assert.Equal(7, root.GetProperty("projectId").GetInt64());
        var first = root.GetProperty("lines")[0];
        Assert.Equal("6800", first.GetProperty("incomeAccount").GetString());
        Assert.Equal(12550, first.GetProperty("net").GetInt64());
        Assert.Equal(12550, first.GetProperty("gross").GetInt64());
        Assert.Equal(7, first.GetProperty("projectId").GetInt64());
        Assert.False(root.GetProperty("lines")[1].TryGetProperty("projectId", out _));

        using var withoutProjectJson = JsonDocument.Parse(api.Calls[1].Body!);
        Assert.False(withoutProjectJson.RootElement.TryGetProperty("projectId", out _));
    }

    [Fact]
    public async Task GetPurchaseDraftsAsync_ParsesTopLevelAndPerLineProject()
    {
        using var api = new FakeFikenApi();
        api.Get("companies/test-as/purchases/drafts", """
            [
              {
                "draftId": 10,
                "invoiceIssueDate": "2026-12-01",
                "paid": false,
                "project": {"projectId": 7, "number": "7", "name": "Landsleir 2026"},
                "lines": [
                  {"text": "Mat", "vatType": "NONE", "incomeAccount": "6800", "net": 10000, "gross": 10000,
                   "project": {"projectId": 7, "number": "7", "name": "Landsleir 2026"}}
                ]
              },
              {
                "draftId": 11,
                "paid": false,
                "lines": [
                  {"text": "Kake", "vatType": "NONE", "incomeAccount": "6800", "net": 10000, "gross": 10000,
                   "project": {"projectId": 7, "number": "7", "name": "Landsleir 2026"}},
                  {"text": "Pizza", "vatType": "NONE", "incomeAccount": "7160", "net": 5000, "gross": 5000,
                   "project": {"projectId": 8, "number": "8", "name": "Kretsting 2026"}}
                ]
              }
            ]
            """);

        var drafts = await api.CreateClient().GetPurchaseDraftsAsync("test-as", TestContext.Current.CancellationToken);

        Assert.Equal(2, drafts.Count);
        Assert.Equal(7, drafts[0].Project?.ProjectId);
        Assert.Equal("Landsleir 2026", drafts[0].Project?.Name);
        Assert.Equal(7, drafts[0].Lines![0].Project?.ProjectId);

        Assert.Null(drafts[1].Project);
        Assert.Equal(7, drafts[1].Lines![0].Project?.ProjectId);
        Assert.Equal(8, drafts[1].Lines![1].Project?.ProjectId);
    }

    [Theory]
    [InlineData(11L, null, "inboxDocumentId=11")]
    [InlineData(null, 22L, "ehfDocumentId=22")]
    public async Task AttachDocumentToPurchaseDraftAsync_UsesQueryParameterAndUnquotedMultipartBoundaryForExistingDocument(long? inboxId, long? ehfId, string expectedQuery)
    {
        using var api = new FakeFikenApi();
        string? contentType = null;
        string? rawContentTypeHeader = null;
        string? boundary = null;
        api.On(HttpMethod.Post, "companies/test-as/purchases/drafts/555/attachments", (req, _) =>
        {
            contentType = req.Content?.Headers.ContentType?.MediaType;
            rawContentTypeHeader = req.Content?.Headers.ContentType?.ToString();
            boundary = req.Content?.Headers.ContentType?.Parameters
                .FirstOrDefault(p => string.Equals(p.Name, "boundary", StringComparison.OrdinalIgnoreCase))
                ?.Value;
            return FakeFikenApi.Created("https://api.fiken.no/api/v2/companies/test-as/purchases/drafts/555/attachments/abc");
        });
        var client = api.CreateClient();

        await client.AttachDocumentToPurchaseDraftAsync("test-as", 555, new PurchaseDocumentSource(inboxId, ehfId), TestContext.Current.CancellationToken);

        var call = Assert.Single(api.Calls);
        Assert.Equal($"/api/v2/companies/test-as/purchases/drafts/555/attachments?{expectedQuery}", call.PathAndQuery);
        Assert.Equal("multipart/form-data", contentType);
        Assert.NotNull(rawContentTypeHeader);
        Assert.NotNull(boundary);
        Assert.DoesNotContain("\"", rawContentTypeHeader, StringComparison.Ordinal);
        Assert.Equal($"--{boundary}--\r\n", call.Body);
        Assert.DoesNotContain("name=\"file\"", call.Body);
    }

    [Fact]
    public async Task AttachDocumentToPurchaseDraftAsync_RejectsAmbiguousSource()
    {
        using var api = new FakeFikenApi();
        var client = api.CreateClient();

        await Assert.ThrowsAsync<ArgumentException>(() =>
            client.AttachDocumentToPurchaseDraftAsync("test-as", 1, new PurchaseDocumentSource(1, 2), TestContext.Current.CancellationToken));
        Assert.Empty(api.Calls);
    }

    [Fact]
    public async Task UploadAttachmentToPurchaseDraftAsync_SendsUnquotedMultipartWithFilenameAndRawBytes()
    {
        using var api = new FakeFikenApi();
        string? contentType = null;
        string? rawContentTypeHeader = null;
        string? boundary = null;
        api.On(HttpMethod.Post, "companies/test-as/purchases/drafts/555/attachments", (req, _) =>
        {
            contentType = req.Content?.Headers.ContentType?.MediaType;
            rawContentTypeHeader = req.Content?.Headers.ContentType?.ToString();
            boundary = req.Content?.Headers.ContentType?.Parameters
                .FirstOrDefault(p => string.Equals(p.Name, "boundary", StringComparison.OrdinalIgnoreCase))
                ?.Value;
            return FakeFikenApi.Created("https://api.fiken.no/api/v2/companies/test-as/purchases/drafts/555/attachments/abc");
        });
        var client = api.CreateClient();
        var pngBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0xFF, 0x00, 0x80 };

        var result = await client.UploadAttachmentToPurchaseDraftAsync(
            "test-as",
            555,
            new FikenUploadFile("Kvittering_lør.png", "image/png", pngBytes),
            TestContext.Current.CancellationToken);

        Assert.NotNull(result.Location);
        var call = Assert.Single(api.Calls);
        Assert.Equal("/api/v2/companies/test-as/purchases/drafts/555/attachments", call.PathAndQuery);
        Assert.Equal("multipart/form-data", contentType);
        Assert.NotNull(rawContentTypeHeader);
        Assert.NotNull(boundary);
        Assert.DoesNotContain("\"", rawContentTypeHeader, StringComparison.Ordinal);

        var rawBody = Assert.Single(api.RawBodies)!;
        var expectedHeader = System.Text.Encoding.UTF8.GetBytes(
            $"--{boundary}\r\n" +
            "Content-Disposition: form-data; name=\"filename\"\r\n" +
            "Content-Type: text/plain; charset=utf-8\r\n" +
            "\r\n" +
            "Kvittering_lør.png\r\n" +
            $"--{boundary}\r\n" +
            "Content-Disposition: form-data; name=\"file\"; filename=\"Kvittering_lør.png\"\r\n" +
            "Content-Type: image/png\r\n" +
            "\r\n");
        var expectedFooter = System.Text.Encoding.ASCII.GetBytes($"\r\n--{boundary}--\r\n");
        var expected = expectedHeader.Concat(pngBytes).Concat(expectedFooter).ToArray();
        Assert.Equal(expected, rawBody);
    }

    [Fact]
    public async Task UploadAttachmentToPurchaseDraftAsync_RejectsInvalidInputs()
    {
        using var api = new FakeFikenApi();
        var client = api.CreateClient();
        var ct = TestContext.Current.CancellationToken;

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            client.UploadAttachmentToPurchaseDraftAsync("test-as", 0, new FikenUploadFile("a.pdf", "application/pdf", [1]), ct));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            client.UploadAttachmentToPurchaseDraftAsync("test-as", 1, new FikenUploadFile("a.pdf", "application/pdf", []), ct));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            client.UploadAttachmentToPurchaseDraftAsync("test-as", 1, new FikenUploadFile(" ", "application/pdf", [1]), ct));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            client.UploadAttachmentToPurchaseDraftAsync("test-as", 1, new FikenUploadFile("bad\r\nname.pdf", "application/pdf", [1]), ct));
        Assert.Empty(api.Calls);
    }

    [Fact]
    public async Task ReadEndpoints_UseExpectedPathsAndFilters()
    {
        using var api = new FakeFikenApi();
        api.Get("companies/test-as/inbox", "[]")
            .Get("companies/test-as/ehf", "[]")
            .Get("companies/test-as/purchases", "[]")
            .Get("companies/test-as/sales", "[]")
            .Get("companies/test-as/accounts", "[]")
            .Get("companies/test-as/contacts", "[]");
        var client = api.CreateClient();

        await client.GetInboxDocumentsAsync("test-as", "unused", "faktura", TestContext.Current.CancellationToken);
        await client.GetEhfDocumentsAsync("test-as", "unprocessed", new DateOnly(2026, 1, 1), TestContext.Current.CancellationToken);
        await client.GetPurchasesAsync("test-as", contactId: 42, dateFrom: new DateOnly(2024, 1, 1), paid: false, ct: TestContext.Current.CancellationToken);
        await client.GetSalesAsync("test-as", settled: false, ct: TestContext.Current.CancellationToken);
        await client.GetAccountsAsync("test-as", "4000-7999", TestContext.Current.CancellationToken);
        await client.GetSuppliersAsync("test-as", organizationNumber: "987654321", ct: TestContext.Current.CancellationToken);

        var urls = api.Calls.Select(c => Uri.UnescapeDataString(c.PathAndQuery)).ToList();
        Assert.Contains(urls, u => u.StartsWith("/api/v2/companies/test-as/inbox?status=unused&sortBy=createdDate desc&name=faktura&page=0"));
        Assert.Contains(urls, u => u.Contains("/ehf?sortBy=createdDate desc&status=unprocessed&issueDateGe=2026-01-01"));
        Assert.Contains(urls, u => u.Contains("/purchases?sortBy=date desc&contactId=42&dateGe=2024-01-01&paid=false"));
        Assert.Contains(urls, u => u.Contains("/sales?settled=false"));
        Assert.Contains(urls, u => u.Contains("/accounts?range=4000-7999"));
        Assert.Contains(urls, u => u.Contains("/contacts?supplier=true&inactive=false&organizationNumber=987654321"));
        Assert.All(api.Calls, c => Assert.Equal(HttpMethod.Get, c.Method));
    }

    [Fact]
    public async Task GetPurchasesAsync_ComputesGrossFromLines()
    {
        using var api = new FakeFikenApi();
        api.Get("companies/test-as/purchases", """
            [{"purchaseId":1,"date":"2026-03-01","kind":"supplier","paid":false,"currency":"NOK",
              "lines":[{"description":"a","netPrice":10000,"vat":2500,"account":"6800","vatType":"HIGH"},
                       {"description":"b","netPrice":500,"vat":0,"account":"6800","vatType":"NONE","projectId":7}]}]
            """);
        var purchases = await api.CreateClient().GetPurchasesAsync("test-as", ct: TestContext.Current.CancellationToken);

        var purchase = Assert.Single(purchases);
        Assert.Equal(13000, purchase.GrossAmount);
        Assert.Equal(7, purchase.Lines![1].ProjectId);
    }

    [Theory]
    [InlineData("https://fiken.no/api/v2/files/abc/faktura.pdf", true)]
    [InlineData("https://api.fiken.no/api/v2/files/abc", true)]
    [InlineData("http://fiken.no/files/abc", false)]
    [InlineData("https://fiken.no.evil.example/files/abc", false)]
    [InlineData("https://evilfiken.no/files/abc", false)]
    [InlineData("https://user:pw@fiken.no/files/abc", false)]
    [InlineData("/files/abc", false)]
    [InlineData(null, false)]
    public void IsTrustedFikenUrl_OnlyAllowsHttpsFikenHosts(string? url, bool expected)
    {
        Assert.Equal(expected, FikenClient.IsTrustedFikenUrl(url, out _));
    }

    [Fact]
    public async Task DownloadDocumentAsync_NeverSendsTokenToOtherHosts()
    {
        using var api = new FakeFikenApi();
        var client = api.CreateClient();

        var ex = await Assert.ThrowsAsync<FikenApiException>(() =>
            client.DownloadDocumentAsync("https://example.com/steal", 1024, TestContext.Current.CancellationToken));

        Assert.Equal(HttpStatusCode.BadRequest, ex.StatusCode);
        Assert.Empty(api.Calls);
    }

    [Fact]
    public async Task DownloadDocumentAsync_RejectsFilesOverLimit()
    {
        using var api = new FakeFikenApi();
        api.On(HttpMethod.Get, "files/big.pdf", (_, _) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(new byte[2048])
        });
        var client = api.CreateClient();

        var ex = await Assert.ThrowsAsync<FikenApiException>(() =>
            client.DownloadDocumentAsync("https://api.fiken.no/api/v2/files/big.pdf", 1024, TestContext.Current.CancellationToken));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, ex.StatusCode);
    }

    [Fact]
    public async Task LedgerReadEndpoints_ParseLedgerFieldsAndSendExpectedQueries()
    {
        using var api = new FakeFikenApi();
        api.Get("companies/test-as/transactions/700", """
            {
              "transactionId": 700,
              "createdDate": "2026-06-01",
              "lastModifiedDate": "2026-06-02",
              "description": "Kjøp motregnet",
              "type": "Kjøp",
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
                  "attachments": [{"uuid":"att-1","filename":"bilag.pdf","type":"invoice"}],
                  "lines": [
                    {"amount": 50000, "account": "6760", "projectId": [7]},
                    {"amount": -50000, "account": "2400:20010"}
                  ]
                }
              ]
            }
            """)
            .Get("companies/test-as/journalEntries/701", """
            {
              "journalEntryId": 701,
              "transactionId": 700,
              "transactionType": "Kjøp",
              "journalEntryNumber": 45,
              "description": "Arrangørutbetaling",
              "date": "2026-06-01",
              "deleted": true,
              "lines": [{"amount": 50000, "account": "6760"}]
            }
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
              "settledDate": "2026-06-10",
              "currency": "NOK",
              "deleted": false,
              "supplier": {"contactId": 50, "name": "Nordfjord speidergruppe", "customer": true, "supplier": true, "inactive": false, "supplierNumber": 20010, "supplierAccountCode": "2400:20010"},
              "lines": [{"description": "Utbetaling", "netPrice": 50000, "vat": 0, "account": "6760", "vatType": "NONE"}],
              "payments": [{"paymentId": 901, "date": "2026-06-10", "amount": 50000, "account": "1920:10001", "fee": 250}]
            }
            """)
            .Get("companies/test-as/sales/99", """
            {
              "saleId": 99,
              "transactionId": 710,
              "saleNumber": "S-12",
              "date": "2026-06-01",
              "dueDate": "2026-06-15",
              "kind": "invoice",
              "netAmount": 80000,
              "vatAmount": 0,
              "settled": true,
              "settledDate": "2026-06-10",
              "outstandingBalance": 0,
              "totalPaid": 80000,
              "deleted": false,
              "customer": {"contactId": 50, "name": "Nordfjord speidergruppe", "customerAccountCode": "1500:20010", "customer": true, "supplier": true, "inactive": false},
              "salePayments": [{"paymentId": 902, "date": "2026-06-10", "amount": 80000, "account": "2400:20010"}]
            }
            """)
            .Get("companies/test-as/sales", "[]")
            .Get("companies/test-as/contacts", """[{"contactId": 50, "name": "Nordfjord speidergruppe", "customerAccountCode": "1500:20010", "supplierAccountCode": "2400:20010", "customer": true, "supplier": true, "inactive": false}]""");

        var client = api.CreateClient();
        var ct = TestContext.Current.CancellationToken;

        var tx = await client.GetTransactionAsync("test-as", 700, ct);
        var entry = await client.GetJournalEntryAsync("test-as", 701, ct);
        var purchase = await client.GetPurchaseAsync("test-as", 88, ct);
        var sale = await client.GetSaleAsync("test-as", 99, ct);
        await client.GetSalesAsync("test-as", settled: false, dateFrom: new DateOnly(2026, 1, 1), contactId: 50, dateTo: new DateOnly(2026, 12, 31), ct: ct);
        var contacts = await client.GetContactsAsync("test-as", name: "Nordfjord", ct: ct);

        Assert.Equal("Kjøp", tx.Type);
        Assert.False(tx.Deleted);
        var txEntry = Assert.Single(tx.Entries!);
        Assert.Equal("bilag.pdf", Assert.Single(txEntry.Attachments!).Filename);

        Assert.True(entry.Deleted);
        Assert.Equal("2026-06-10", purchase.SettledDate);
        Assert.Equal("2400:20010", purchase.Supplier!.SupplierAccountCode);
        Assert.Equal("1920:10001", Assert.Single(purchase.Payments!).Account);
        Assert.Equal(250, purchase.Payments![0].Fee);

        Assert.Equal(710, sale.TransactionId);
        Assert.Equal("2026-06-10", sale.SettledDate);
        Assert.Equal("2400:20010", Assert.Single(sale.SalePayments!).Account);

        var contact = Assert.Single(contacts);
        Assert.Equal("2400:20010", contact.SupplierAccountCode);

        var urls = api.Calls.Select(c => Uri.UnescapeDataString(c.PathAndQuery)).ToList();
        Assert.Contains(urls, u => u.Contains("/sales?settled=false&dateGe=2026-01-01&dateLe=2026-12-31&contactId=50"));
        Assert.Contains(urls, u => u.Contains("/contacts?inactive=false&name=Nordfjord"));
    }
}
