using System.IO.Pipelines;
using System.Text.Json;
using FikenHjelper.Core.Budgeting;
using FikenHjelper.Core.Fiken;
using FikenHjelper.Mcp;
using FikenHjelper.Mcp.Safety;
using FikenHjelper.Mcp.Services;
using FikenHjelper.Mcp.Tools;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace FikenHjelper.Tests;

public sealed class McpInvoiceToolsTests : IDisposable
{
    private readonly FakeFikenApi _api = new();
    private readonly ManualTimeProvider _time = new(new DateTimeOffset(2026, 8, 20, 10, 0, 0, TimeSpan.Zero));

    private void SetupBaseFikenData(bool testCompany = true)
    {
        _api.Get("companies", $$"""[{"name":"Krets AS","slug":"test-as","hasApiAccess":true,"testCompany":{{(testCompany ? "true" : "false")}}}]""")
            .Get("companies/test-as/contacts/50", """{"contactId":50,"name":"Nordfjord speidergruppe","email":"kasserer@example.no","organizationNumber":"999000001","customerNumber":10010,"customerAccountCode":"1500:10010","customer":true,"supplier":true,"inactive":false,"daysUntilInvoicingDueDate":14}""")
            .Get("companies/test-as/contacts", """
                [
                  {"contactId":50,"name":"Nordfjord speidergruppe","email":"kasserer@example.no","organizationNumber":"999000001","customerNumber":10010,"customer":true,"supplier":true,"inactive":false,"daysUntilInvoicingDueDate":14},
                  {"contactId":51,"name":"Nordmøre speidergruppe","email":"nordmore@example.no","organizationNumber":"999000002","customerNumber":10011,"customer":true,"supplier":false,"inactive":false}
                ]
                """)
            .Get("companies/test-as/accounts", """[{"code":"3907","name":"Deltakeravgift på vegne av gruppe"},{"code":"3920","name":"Kursinntekter"}]""")
            .Get("companies/test-as/projects", """[{"projectId":9,"number":"9","name":"Kryss og Tvers 2026","completed":false}]""")
            .Get("companies/test-as/bankAccounts", """[{"bankAccountId":1,"name":"Driftskonto","accountCode":"1920:10001","bankAccountNumber":"12345678903","type":"normal","inactive":false}]""")
            .Get("companies/test-as/invoices/drafts", """
                [
                  {
                    "draftId": 77,
                    "uuid": "draft-uuid-77",
                    "type": "invoice",
                    "issueDate": "2026-08-18",
                    "daysUntilDueDate": 14,
                    "invoiceText": "Tidligere utkast",
                    "orderReference": "KT26-OLD",
                    "net": 70000,
                    "gross": 70000,
                    "projectId": 9,
                    "customers": [{"contactId":51,"name":"Nordmøre speidergruppe","customerNumber":10011,"customer":true,"supplier":false,"inactive":false}],
                    "lines": [{"description":"Deltakeravgift","quantity":1,"unitPrice":70000,"incomeAccount":"3907","vatType":"OUTSIDE"}]
                  }
                ]
                """)
            .Get("companies/test-as/invoices", """
                [
                  {
                    "invoiceId": 501,
                    "invoiceNumber": 1042,
                    "issueDate": "2026-08-15",
                    "dueDate": "2026-08-29",
                    "net": 140000,
                    "vat": 0,
                    "gross": 140000,
                    "currency": "NOK",
                    "invoiceText": "Etterfakturering Kryss og Tvers 2026",
                    "orderReference": "KT26-50",
                    "kid": "1042001",
                    "customer": {"contactId":50,"name":"Nordfjord speidergruppe","customerNumber":10010,"customerAccountCode":"1500:10010","customer":true,"supplier":true,"inactive":false},
                    "project": {"projectId":9,"number":"9","name":"Kryss og Tvers 2026"},
                    "sale": {"saleId":900,"transactionId":700,"saleNumber":"1042","settled":false,"outstandingBalance":140000,"totalPaid":0},
                    "lines": [
                      {"description":"Deltakeravgift leder","comment":"2 ledere","quantity":2,"unitPrice":70000,"net":140000,"vat":0,"gross":140000,"incomeAccount":"3907","vatType":"OUTSIDE"}
                    ]
                  }
                ]
                """)
            .Get("companies/test-as/invoices/501", """
                {
                  "invoiceId": 501,
                  "invoiceNumber": 1042,
                  "issueDate": "2026-08-15",
                  "dueDate": "2026-08-29",
                  "net": 140000,
                  "vat": 0,
                  "gross": 140000,
                  "currency": "NOK",
                  "invoiceText": "Etterfakturering Kryss og Tvers 2026",
                  "orderReference": "KT26-50",
                  "kid": "1042001",
                  "customer": {"contactId":50,"name":"Nordfjord speidergruppe","customerNumber":10010,"customerAccountCode":"1500:10010","customer":true,"supplier":true,"inactive":false},
                  "project": {"projectId":9,"number":"9","name":"Kryss og Tvers 2026"},
                  "sale": {"saleId":900,"transactionId":700,"saleNumber":"1042","settled":false,"outstandingBalance":140000,"totalPaid":0,"salePayments":[{"paymentId":1,"date":"2026-08-16","amount":0,"account":"1920:10001"}]},
                  "lines": [
                    {"description":"Deltakeravgift leder","comment":"2 ledere","quantity":2,"unitPrice":70000,"net":140000,"vat":0,"gross":140000,"incomeAccount":"3907","vatType":"OUTSIDE"}
                  ]
                }
                """)
            .On(HttpMethod.Post, "companies/test-as/invoices/drafts", (_, _) =>
                FakeFikenApi.Created("https://api.fiken.no/api/v2/companies/test-as/invoices/drafts/321"));
    }

    private (InvoiceTools Invoice, ContextTools Context, PendingDraftStore PurchasePending, PendingInvoiceDraftStore InvoicePending) CreateTools(
        bool testCompany = true,
        string? allowList = null,
        bool allowWithoutElicitation = false)
    {
        SetupBaseFikenData(testCompany);
        var store = _api.CreateStore();
        var client = _api.CreateClient(store);
        var cache = new FikenDataCache(_time);
        var context = new FikenContextService(store, client, cache);
        var lookups = new FikenLookups(client, client, cache);
        var settings = new McpSettings { AllowDraftsForCompany = allowList, AllowDraftsWithoutElicitation = allowWithoutElicitation };
        var writeGuard = new WriteGuard(settings, context, _time);
        var purchasePending = new PendingDraftStore(_time);
        var invoicePending = new PendingInvoiceDraftStore(_time);

        var invoiceTools = new InvoiceTools(context, lookups, client, client, store, writeGuard, invoicePending, settings, _time);
        var contextTools = new ContextTools(context, lookups, client, store, settings);
        return (invoiceTools, contextTools, purchasePending, invoicePending);
    }

    private static JsonElement ToJson(object value) =>
        JsonSerializer.SerializeToElement(value, ToolSupport.JsonOptions);

    private static InvoiceLineArgument[] SampleLines() =>
    [
        new() { Description = "Deltakeravgift", Quantity = 3m, UnitPriceKr = 700m, IncomeAccount = "3907", Comment = "Kryss og Tvers" }
    ];

    [Fact]
    public async Task FindCustomers_MatchesNameOrgNumberAndCustomerNumber()
    {
        var (_, contextTools, _, _) = CreateTools();
        var ct = TestContext.Current.CancellationToken;

        var byName = ToJson(await contextTools.FindCustomers("Nordfjord", ct));
        Assert.Single(byName.EnumerateArray());
        Assert.Equal(50, byName[0].GetProperty("contactId").GetInt64());

        var byOrg = ToJson(await contextTools.FindCustomers("999 000 002", ct));
        Assert.Single(byOrg.EnumerateArray());
        Assert.Equal(51, byOrg[0].GetProperty("contactId").GetInt64());

        var byCustNo = ToJson(await contextTools.FindCustomers("10010", ct));
        Assert.Single(byCustNo.EnumerateArray());
        Assert.Equal("Nordfjord speidergruppe", byCustNo[0].GetProperty("name").GetString());
    }

    [Fact]
    public async Task ListInvoices_And_GetInvoice_ReturnLinesAndSupportFilters()
    {
        var (tools, _, _, _) = CreateTools();
        var ct = TestContext.Current.CancellationToken;

        var ambiguous = ToJson(await tools.ListInvoices(customerName: "speidergruppe", ct: ct));
        Assert.False(ambiguous.GetProperty("found").GetBoolean());
        Assert.Equal(2, ambiguous.GetProperty("customerCandidates").GetArrayLength());

        var listed = ToJson(await tools.ListInvoices(customerName: "Nordfjord", projectId: 9, settled: false, ct: ct));
        Assert.True(listed.GetProperty("found").GetBoolean());
        Assert.Equal(1, listed.GetProperty("total").GetInt32());
        var inv = listed.GetProperty("invoices")[0];
        Assert.Equal(1042, inv.GetProperty("invoiceNumber").GetInt64());
        var line = inv.GetProperty("lines")[0];
        Assert.Equal("Deltakeravgift leder", line.GetProperty("description").GetString());
        Assert.Equal(2m, line.GetProperty("quantity").GetDecimal());
        Assert.Equal(700m, line.GetProperty("unitPriceKr").GetDecimal());
        Assert.Equal("3907", line.GetProperty("incomeAccount").GetString());
        Assert.Equal("OUTSIDE", line.GetProperty("vatType").GetString());

        var byId = ToJson(await tools.GetInvoice(invoiceId: 501, ct: ct));
        Assert.True(byId.GetProperty("found").GetBoolean());
        Assert.Equal(1042, byId.GetProperty("invoice").GetProperty("invoiceNumber").GetInt64());

        var byNumber = ToJson(await tools.GetInvoice(invoiceNumber: 1042, ct: ct));
        Assert.True(byNumber.GetProperty("found").GetBoolean());
        Assert.Equal(501, byNumber.GetProperty("invoice").GetProperty("invoiceId").GetInt64());
        Assert.Contains(_api.Calls, c => c.PathAndQuery.Contains("/invoices?invoiceNumber=1042&", StringComparison.Ordinal));

        var missingNumber = ToJson(await tools.GetInvoice(invoiceNumber: 9999, ct: ct));
        Assert.False(missingNumber.GetProperty("found").GetBoolean());

        var missingId = ToJson(await tools.GetInvoice(invoiceId: 404404, ct: ct));
        Assert.False(missingId.GetProperty("found").GetBoolean());
        Assert.Equal(404404, missingId.GetProperty("invoiceId").GetInt64());

        _api.Get("companies/test-as/sales/900", """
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
              "customer": {"contactId":50,"name":"Nordfjord speidergruppe","customer":true,"supplier":true,"inactive":false},
              "deleted": false
            }
            """);
        var bySale = ToJson(await tools.GetInvoice(saleId: 900, ct: ct));
        Assert.True(bySale.GetProperty("found").GetBoolean());
        Assert.Equal(501, bySale.GetProperty("invoice").GetProperty("invoiceId").GetInt64());

        _api.Get("companies/test-as/sales/901", """
            {
              "saleId": 901,
              "saleNumber": "K-1",
              "date": "2026-08-16",
              "kind": "cash_sale",
              "netAmount": 20000,
              "vatAmount": 0,
              "settled": true,
              "deleted": false,
              "lines": [{"description":"Kiosk","netPrice":20000,"vat":0,"account":"3000","vatType":"NONE"}]
            }
            """);
        var nonInvoiceSale = ToJson(await tools.GetInvoice(saleId: 901, ct: ct));
        Assert.False(nonInvoiceSale.GetProperty("found").GetBoolean());
        Assert.Equal("Kiosk", nonInvoiceSale.GetProperty("saleLines")[0].GetProperty("description").GetString());

        // Ekstern faktura med samme salgsnummer som en Fiken-faktura for samme kunde skal ikke matches.
        _api.Get("companies/test-as/sales/902", """
            {
              "saleId": 902,
              "saleNumber": "1042",
              "date": "2026-08-15",
              "kind": "external_invoice",
              "netAmount": 140000,
              "vatAmount": 0,
              "settled": false,
              "customer": {"contactId":50,"name":"Nordfjord speidergruppe","customer":true,"supplier":true,"inactive":false},
              "deleted": false
            }
            """);
        var externalSale = ToJson(await tools.GetInvoice(saleId: 902, ct: ct));
        Assert.False(externalSale.GetProperty("found").GetBoolean());

        await Assert.ThrowsAsync<McpException>(() => tools.GetInvoice(ct: ct));
        await Assert.ThrowsAsync<McpException>(() => tools.GetInvoice(invoiceId: 501, invoiceNumber: 1042, ct: ct));
    }

    [Fact]
    public async Task ListInvoiceDrafts_ReturnsLinesWithComputedTotalsAndFilters()
    {
        var (tools, _, _, _) = CreateTools();
        var ct = TestContext.Current.CancellationToken;

        var result = ToJson(await tools.ListInvoiceDrafts(customerId: 51, projectId: 9, ct: ct));
        Assert.Equal(1, result.GetProperty("total").GetInt32());
        var draft = result.GetProperty("drafts")[0];
        Assert.Equal(77, draft.GetProperty("draftId").GetInt64());
        Assert.Equal("2026-09-01", draft.GetProperty("dueDate").GetString());
        Assert.Equal("Kryss og Tvers 2026", draft.GetProperty("project").GetString());
        var line = draft.GetProperty("lines")[0];
        Assert.Equal(700m, line.GetProperty("netKr").GetDecimal());
        Assert.Equal("OUTSIDE", line.GetProperty("vatType").GetString());
    }

    [Fact]
    public async Task PreviewThenCreateInvoiceDraft_SendsExpectedPayloadAndConsumesSingleUseToken()
    {
        var (tools, _, purchasePending, _) = CreateTools();
        var ct = TestContext.Current.CancellationToken;

        var preview = ToJson(await tools.PreviewInvoiceDraft(
            customerId: 50,
            lines: SampleLines(),
            projectId: 9,
            issueDate: "2026-08-20",
            daysUntilDueDate: 14,
            invoiceText: "Etterfakturering",
            orderReference: "KT26-NEW",
            ct: ct));

        Assert.True(preview.GetProperty("valid").GetBoolean());
        Assert.True(preview.GetProperty("writeAllowed").GetBoolean());
        Assert.Equal("OUTSIDE", preview.GetProperty("vatType").GetString());
        Assert.Equal(2100m, preview.GetProperty("totalKr").GetDecimal());
        var token = preview.GetProperty("confirmationToken").GetString()!;
        Assert.False(string.IsNullOrWhiteSpace(token));
        Assert.DoesNotContain(_api.Calls, c => c.Method == HttpMethod.Post);

        // Kjøpstoken kan ikke brukes i create_invoice_draft.
        var (purchaseToken, _) = purchasePending.Add("test-as", new FikenPurchaseDraftRequest("2026-08-20", null, null, null, "NOK", null, []), [], "Kjøp");
        await Assert.ThrowsAsync<McpException>(() => tools.CreateInvoiceDraft(purchaseToken, ct: ct));

        var created = ToJson(await tools.CreateInvoiceDraft(token, ct: ct));
        Assert.True(created.GetProperty("created").GetBoolean());
        Assert.Equal(321, created.GetProperty("draftId").GetInt64());

        var post = Assert.Single(_api.Calls, c => c.Method == HttpMethod.Post);
        Assert.Equal("/api/v2/companies/test-as/invoices/drafts", post.PathAndQuery);
        using var body = JsonDocument.Parse(post.Body!);
        Assert.Equal("invoice", body.RootElement.GetProperty("type").GetString());
        Assert.Equal(50, body.RootElement.GetProperty("customerId").GetInt64());
        Assert.Equal(9, body.RootElement.GetProperty("projectId").GetInt64());
        Assert.Equal("OUTSIDE", body.RootElement.GetProperty("lines")[0].GetProperty("vatType").GetString());
        Assert.Equal(70000, body.RootElement.GetProperty("lines")[0].GetProperty("unitPrice").GetInt64());
        Assert.Equal(3m, body.RootElement.GetProperty("lines")[0].GetProperty("quantity").GetDecimal());
        Assert.Equal("3907", body.RootElement.GetProperty("lines")[0].GetProperty("incomeAccount").GetString());

        // Token kan ikke gjenbrukes.
        await Assert.ThrowsAsync<McpException>(() => tools.CreateInvoiceDraft(token, ct: ct));
    }

    [Fact]
    public async Task RealCompanyWriteGuardAndElicitation_WorkAsExpected()
    {
        var ct = TestContext.Current.CancellationToken;

        // 1. Ekte foretak uten allow-list er kun lesing.
        var (readOnlyTools, _, _, _) = CreateTools(testCompany: false);
        var roPreview = ToJson(await readOnlyTools.PreviewInvoiceDraft(50, SampleLines(), ct: ct));
        Assert.True(roPreview.GetProperty("valid").GetBoolean());
        Assert.False(roPreview.GetProperty("writeAllowed").GetBoolean());
        Assert.Equal(JsonValueKind.Null, roPreview.TryGetProperty("confirmationToken", out var tokProp) ? tokProp.ValueKind : JsonValueKind.Null);
        var roEx = await Assert.ThrowsAsync<McpException>(() => readOnlyTools.CreateInvoiceDraft("missing", ct: ct));
        Assert.Contains("Mcp__AllowDraftsForCompany", roEx.Message);

        // 2. Ekte foretak på allow-list krever elicitation uten waiver.
        var (guardedTools, _, _, _) = CreateTools(testCompany: false, allowList: "test-as", allowWithoutElicitation: false);
        var guardedPreview = ToJson(await guardedTools.PreviewInvoiceDraft(50, SampleLines(), projectId: 9, ct: ct));
        var guardedToken = guardedPreview.GetProperty("confirmationToken").GetString()!;
        var noElicitEx = await Assert.ThrowsAsync<McpException>(() => guardedTools.CreateInvoiceDraft(guardedToken, ct: ct));
        Assert.Contains("elicitation", noElicitEx.Message);

        // 3. Ekte MCP-server + elicitation: godkjent oppretter, avvist avbryter og forbruker token.
        var acceptPreview = ToJson(await guardedTools.PreviewInvoiceDraft(50, SampleLines(), projectId: 9, ct: ct));
        var acceptToken = acceptPreview.GetProperty("confirmationToken").GetString()!;
        var (resultAccept, dialogText) = await CreateViaClientWithElicitationAsync(guardedTools, acceptToken, () => Answer("accept", true));
        Assert.NotEqual(true, resultAccept.IsError);
        Assert.NotNull(dialogText);
        Assert.Contains("Nordfjord speidergruppe", dialogText);
        Assert.Contains("Deltakeravgift", dialogText);
        Assert.Contains("3907", dialogText);
        Assert.Contains("OUTSIDE", dialogText);

        var secondPreview = ToJson(await guardedTools.PreviewInvoiceDraft(50, SampleLines(), projectId: 9, ct: ct));
        var secondToken = secondPreview.GetProperty("confirmationToken").GetString()!;
        var (resultDecline, _) = await CreateViaClientWithElicitationAsync(guardedTools, secondToken, () => Answer("decline"));
        Assert.True(resultDecline.IsError);
        Assert.Contains("bekreftet ikke i dialogen", Text(resultDecline));
        await Assert.ThrowsAsync<McpException>(() => guardedTools.CreateInvoiceDraft(secondToken, ct: ct));

        // 4. Antigravity instant auto-cancel faller tilbake kun når waiver er satt.
        var (waivedTools, _, _, _) = CreateTools(testCompany: false, allowList: "test-as", allowWithoutElicitation: true);
        var waivedPreview = ToJson(await waivedTools.PreviewInvoiceDraft(50, SampleLines(), projectId: 9, ct: ct));
        var waivedToken = waivedPreview.GetProperty("confirmationToken").GetString()!;
        var (waivedResult, _) = await CreateViaClientWithElicitationAsync(
            waivedTools, waivedToken, () => Answer("cancel"), clientName: "antigravity-client");
        Assert.NotEqual(true, waivedResult.IsError);
    }

    private async Task<(CallToolResult Result, string? DialogText)> CreateViaClientWithElicitationAsync(
        InvoiceTools tools,
        string token,
        Func<ElicitResult> answer,
        string? clientName = null)
    {
        var ct = TestContext.Current.CancellationToken;
        var clientToServer = new Pipe();
        var serverToClient = new Pipe();
        var options = new McpServerOptions
        {
            ToolCollection =
            [
                McpServerTool.Create(
                    (string confirmationToken, McpServer server, CancellationToken toolCt) => tools.CreateInvoiceDraft(confirmationToken, server, toolCt),
                    new McpServerToolCreateOptions { Name = "create_invoice_draft", SerializerOptions = ToolSupport.JsonOptions })
            ]
        };
        await using var server = McpServer.Create(
            new StreamServerTransport(clientToServer.Reader.AsStream(), serverToClient.Writer.AsStream()), options);
        _ = server.RunAsync(ct);

        string? dialogText = null;
        var clientOptions = new McpClientOptions
        {
            ClientInfo = clientName is null ? null : new Implementation { Name = clientName, Version = "v1.0.0" },
            Handlers = new McpClientHandlers
            {
                ElicitationHandler = (request, _) =>
                {
                    dialogText = request?.Message;
                    return ValueTask.FromResult(answer());
                }
            }
        };
        await using var client = await McpClient.CreateAsync(
            new StreamClientTransport(clientToServer.Writer.AsStream(), serverToClient.Reader.AsStream()),
            clientOptions,
            cancellationToken: ct);
        var result = await client.CallToolAsync(
            "create_invoice_draft",
            new Dictionary<string, object?> { ["confirmationToken"] = token },
            cancellationToken: ct);
        return (result, dialogText);
    }

    private static ElicitResult Answer(string action, bool? confirm = null) => new()
    {
        Action = action,
        Content = confirm is { } value
            ? new Dictionary<string, JsonElement> { ["bekreft"] = JsonSerializer.SerializeToElement(value) }
            : null
    };

    private static string Text(CallToolResult result) =>
        string.Join("\n", result.Content.OfType<TextContentBlock>().Select(b => b.Text));

    public void Dispose() => _api.Dispose();
}
