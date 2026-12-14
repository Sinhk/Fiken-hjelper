using System.IO.Pipelines;
using System.Text.Json;
using FikenHjelper.Core.Budgeting;
using FikenHjelper.Core.Fiken;
using FikenHjelper.Core.Purchasing;
using FikenHjelper.Mcp;
using FikenHjelper.Mcp.Safety;
using FikenHjelper.Mcp.Services;
using FikenHjelper.Mcp.Tools;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace FikenHjelper.Tests;

public sealed class McpPurchaseFlowTests : IDisposable
{
    private readonly FakeFikenApi _api = new();
    private readonly ManualTimeProvider _time = new(new DateTimeOffset(2026, 11, 24, 10, 0, 0, TimeSpan.Zero));
    private bool _inboxUsed;
    private bool _secondInboxUsed;

    private PurchaseTools CreateTools(
        bool testCompany = true,
        string? allowList = null,
        PendingDraftStore? pending = null,
        bool allowWithoutElicitation = false,
        bool inboxAlreadyUsed = false)
    {
        _api.Get("companies", $$"""[{"name":"Krets AS","slug":"test-as","hasApiAccess":true,"testCompany":{{(testCompany ? "true" : "false")}}}]""")
            .Get("companies/test-as/contacts/42", """{"contactId":42,"name":"Rema","supplier":true,"customer":false,"inactive":false}""")
            .Get("companies/test-as/purchases", "[]")
            .Get("companies/test-as/accounts", """[{"code":"6800","name":"Kontorrekvisita"}]""")
            .Get("companies/test-as/projects", """[{"projectId":7,"number":"7","name":"Landsleir 2026","completed":false},{"projectId":8,"number":"8","name":"Kretsting 2026","completed":false}]""")
            .Get("companies/test-as/purchases/drafts", "[]")
            .On(HttpMethod.Get, "companies/test-as/inbox/11", (_, _) => FakeFikenApi.Json(
                $$"""{"documentId":11,"name":"Faktura Rema","filename":"rema.pdf","status":{{(inboxAlreadyUsed || _inboxUsed ? "true" : "false")}}}"""))
            .On(HttpMethod.Get, "companies/test-as/inbox/12", (_, _) => FakeFikenApi.Json(
                $$"""{"documentId":12,"name":"Flybillett","filename":"fly.pdf","status":{{(_secondInboxUsed ? "true" : "false")}}}"""))
            .On(HttpMethod.Post, "companies/test-as/purchases/drafts", (_, _) =>
                FakeFikenApi.Created("https://api.fiken.no/api/v2/companies/test-as/purchases/drafts/99"))
            .On(HttpMethod.Post, "companies/test-as/purchases/drafts/99/attachments", (_, _) =>
                FakeFikenApi.Created("https://api.fiken.no/api/v2/companies/test-as/purchases/drafts/99/attachments/x"));

        var store = _api.CreateStore();
        var client = _api.CreateClient(store);
        var cache = new FikenDataCache(_time);
        var context = new FikenContextService(store, client, cache);
        var settings = new McpSettings { AllowDraftsForCompany = allowList, AllowDraftsWithoutElicitation = allowWithoutElicitation };
        return new PurchaseTools(
            context,
            new FikenLookups(client, client, cache),
            client,
            new JsonBudgetStore(_api.DataDirectory),
            new WriteGuard(settings, context, _time),
            new LocalAttachmentGuard(settings, store),
            pending ?? new PendingDraftStore(_time),
            settings,
            _time);
    }

    private static JsonElement ToJson(object value) =>
        JsonSerializer.SerializeToElement(value, ToolSupport.JsonOptions);

    private static PurchaseLineArgument[] Lines() =>
    [
        new() { Text = "Mat", Account = "6800", AmountKr = 1000m, ProjectId = 7 },
        new() { Text = "Diverse", Account = "6800", AmountKr = 249.5m, ProjectId = 7 }
    ];

    private static PurchaseLineArgument[] MixedProjectLines() =>
    [
        new() { Text = "Mat", Account = "6800", AmountKr = 1000m, ProjectId = 7 },
        new() { Text = "Diverse", Account = "6800", AmountKr = 249.5m, ProjectId = 8 }
    ];

    /// <summary>
    /// Kjører create_purchase_draft gjennom en ekte MCP-server i minnet, med en klient som svarer på
    /// bekreftelsesdialogen (elicitation) slik <paramref name="answer"/> sier.
    /// </summary>
    private async Task<(CallToolResult Result, string? DialogText)> CreateViaClientWithElicitationAsync(
        PurchaseTools tools,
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
                    (string confirmationToken, McpServer server, CancellationToken toolCt) => tools.CreatePurchaseDraft(confirmationToken, server, toolCt),
                    new McpServerToolCreateOptions { Name = "create_purchase_draft", SerializerOptions = ToolSupport.JsonOptions })
            ]
        };
        await using var server = McpServer.Create(
            new StreamServerTransport(clientToServer.Reader.AsStream(), serverToClient.Writer.AsStream()), options);
        var serverRun = server.RunAsync(ct);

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
        await using (var client = await McpClient.CreateAsync(
            new StreamClientTransport(clientToServer.Writer.AsStream(), serverToClient.Reader.AsStream()), clientOptions, cancellationToken: ct))
        {
            var result = await client.CallToolAsync(
                "create_purchase_draft",
                new Dictionary<string, object?> { ["confirmationToken"] = token },
                cancellationToken: ct);
            return (result, dialogText);
        }
    }

    private static ElicitResult Answer(string action, bool? confirm = null) => new()
    {
        Action = action,
        Content = confirm is { } value
            ? new Dictionary<string, JsonElement> { ["bekreft"] = JsonSerializer.SerializeToElement(value) }
            : null
    };

    [Fact]
    public async Task Elicitation_Accepted_CreatesDraftAndDialogShowsLinesAccountsAndProjects()
    {
        var tools = CreateTools(testCompany: false, allowList: "test-as");
        var preview = ToJson(await tools.PreviewPurchaseDraft(Lines(), inboxDocumentId: 11, supplierContactId: 42,
            invoiceNumber: "F-1", issueDate: "2026-11-20", dueDate: "2026-12-04", kid: "12345678", ct: TestContext.Current.CancellationToken));
        var token = preview.GetProperty("confirmationToken").GetString()!;

        var (result, dialog) = await CreateViaClientWithElicitationAsync(tools, token, () => Answer("accept", confirm: true));

        Assert.NotEqual(true, result.IsError);
        Assert.Contains(_api.Calls, c => c.Method == HttpMethod.Post && c.PathAndQuery.EndsWith("/purchases/drafts", StringComparison.Ordinal));
        Assert.NotNull(dialog);
        Assert.Contains("Mat: konto 6800 Kontorrekvisita, prosjekt 7 Landsleir 2026", dialog);
        Assert.Contains("Diverse: konto 6800 Kontorrekvisita, prosjekt 7 Landsleir 2026", dialog);
        Assert.Contains("KID 12345678", dialog);
        Assert.Contains("Rema", dialog);
    }

    [Theory]
    [InlineData("accept", false)]
    [InlineData("decline", null)]
    [InlineData("cancel", null)]
    public async Task Elicitation_NotConfirmed_CreatesNothingAndConsumesToken(string action, bool? confirm)
    {
        var tools = CreateTools(testCompany: false, allowList: "test-as");
        var preview = ToJson(await tools.PreviewPurchaseDraft(Lines(), inboxDocumentId: 11, supplierContactId: 42,
            issueDate: "2026-11-20", ct: TestContext.Current.CancellationToken));
        var token = preview.GetProperty("confirmationToken").GetString()!;

        var (result, _) = await CreateViaClientWithElicitationAsync(tools, token, () => Answer(action, confirm));

        Assert.True(result.IsError);
        Assert.Contains("bekreftet ikke", Text(result));
        Assert.DoesNotContain(_api.Calls, c => c.Method == HttpMethod.Post);

        // Samme token kan ikke brukes igjen: et avslag krever ny forhåndsvisning.
        var again = await Assert.ThrowsAsync<McpException>(() => tools.CreatePurchaseDraft(token, ct: TestContext.Current.CancellationToken));
        Assert.Contains("confirmationToken", again.Message);
    }

    private static string Text(CallToolResult result) =>
        string.Join("\n", result.Content.OfType<TextContentBlock>().Select(b => b.Text));

    [Fact]
    public async Task PreviewThenCreate_CreatesExactlyThePreviewedDraftAndAttachesInboxDocument()
    {
        var tools = CreateTools();

        var preview = ToJson(await tools.PreviewPurchaseDraft(Lines(), inboxDocumentId: 11, supplierContactId: 42,
            invoiceNumber: "F-1", issueDate: "2026-11-20", dueDate: "2026-12-04", ct: TestContext.Current.CancellationToken));

        Assert.True(preview.GetProperty("valid").GetBoolean());
        Assert.True(preview.GetProperty("writeAllowed").GetBoolean());
        Assert.Equal(1249.5m, preview.GetProperty("totalKr").GetDecimal());
        Assert.Equal(7, preview.GetProperty("projectId").GetInt64());
        Assert.Equal("Landsleir 2026", preview.GetProperty("projectName").GetString());
        var token = preview.GetProperty("confirmationToken").GetString();
        Assert.False(string.IsNullOrWhiteSpace(token));
        Assert.DoesNotContain(_api.Calls, c => c.Method == HttpMethod.Post);

        var created = ToJson(await tools.CreatePurchaseDraft(token!, ct: TestContext.Current.CancellationToken));
        Assert.Equal(99, created.GetProperty("draftId").GetInt64());

        var posts = _api.Calls.Where(c => c.Method == HttpMethod.Post).ToList();
        Assert.Equal(2, posts.Count);
        Assert.Equal("/api/v2/companies/test-as/purchases/drafts", posts[0].PathAndQuery);
        using var body = JsonDocument.Parse(posts[0].Body!);
        Assert.False(body.RootElement.GetProperty("paid").GetBoolean());
        Assert.False(body.RootElement.GetProperty("cash").GetBoolean());
        Assert.Equal(7, body.RootElement.GetProperty("projectId").GetInt64());
        Assert.Equal(100000, body.RootElement.GetProperty("lines")[0].GetProperty("gross").GetInt64());
        Assert.Equal(7, body.RootElement.GetProperty("lines")[0].GetProperty("projectId").GetInt64());
        Assert.Equal(7, body.RootElement.GetProperty("lines")[1].GetProperty("projectId").GetInt64());
        Assert.Equal("/api/v2/companies/test-as/purchases/drafts/99/attachments?inboxDocumentId=11", posts[1].PathAndQuery);

        // Tokenet kan bare brukes én gang.
        await Assert.ThrowsAsync<McpException>(() => tools.CreatePurchaseDraft(token!, ct: TestContext.Current.CancellationToken));
        Assert.Equal(2, _api.Calls.Count(c => c.Method == HttpMethod.Post));
    }

    [Fact]
    public async Task RealCompanyWithoutAllowList_IsReadOnly()
    {
        var tools = CreateTools(testCompany: false);

        var preview = ToJson(await tools.PreviewPurchaseDraft(Lines(), supplierContactId: 42, issueDate: "2026-11-20", ct: TestContext.Current.CancellationToken));
        Assert.True(preview.GetProperty("valid").GetBoolean());
        Assert.False(preview.GetProperty("writeAllowed").GetBoolean());
        Assert.Equal(JsonValueKind.Null, preview.TryGetProperty("confirmationToken", out var t) ? t.ValueKind : JsonValueKind.Null);

        var ex = await Assert.ThrowsAsync<McpException>(() => tools.CreatePurchaseDraft("whatever", ct: TestContext.Current.CancellationToken));
        Assert.Contains("Mcp__AllowDraftsForCompany", ex.Message);
        await Assert.ThrowsAsync<McpException>(() => tools.AttachDocumentToPurchaseDraft(99, inboxDocumentId: 11, ct: TestContext.Current.CancellationToken));
        Assert.DoesNotContain(_api.Calls, c => c.Method != HttpMethod.Get);
    }

    [Fact]
    public async Task RealCompanyOnAllowList_RequiresElicitationUnlessExplicitlyWaived()
    {
        var tools = CreateTools(testCompany: false, allowList: "annet-as, TEST-AS");
        var preview = ToJson(await tools.PreviewPurchaseDraft(Lines(), supplierContactId: 42, issueDate: "2026-11-20", ct: TestContext.Current.CancellationToken));
        Assert.True(preview.GetProperty("writeAllowed").GetBoolean());
        var token = preview.GetProperty("confirmationToken").GetString();
        Assert.False(string.IsNullOrEmpty(token));

        // Uten bekreftelsesdialog (server = null betyr ingen elicitation) avvises opprettelsen i ekte foretak.
        var ex = await Assert.ThrowsAsync<McpException>(() => tools.CreatePurchaseDraft(token!, ct: TestContext.Current.CancellationToken));
        Assert.Contains("elicitation", ex.Message);
        Assert.DoesNotContain(_api.Calls, c => c.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task RealCompanyOnAllowList_WithElicitationWaived_CanCreate()
    {
        var tools = CreateTools(testCompany: false, allowList: "test-as", allowWithoutElicitation: true);
        var preview = ToJson(await tools.PreviewPurchaseDraft(Lines(), supplierContactId: 42, issueDate: "2026-11-20", ct: TestContext.Current.CancellationToken));

        var created = ToJson(await tools.CreatePurchaseDraft(preview.GetProperty("confirmationToken").GetString()!, ct: TestContext.Current.CancellationToken));
        Assert.Equal(99, created.GetProperty("draftId").GetInt64());
    }

    [Fact]
    public async Task AntigravityClient_InstantAutoCancel_WithElicitationWaived_FallsBackAndCreatesDraft()
    {
        var tools = CreateTools(testCompany: false, allowList: "test-as", allowWithoutElicitation: true);
        var preview = ToJson(await tools.PreviewPurchaseDraft(Lines(), supplierContactId: 42, issueDate: "2026-11-20", ct: TestContext.Current.CancellationToken));
        var token = preview.GetProperty("confirmationToken").GetString()!;

        var (result, _) = await CreateViaClientWithElicitationAsync(
            tools, token, () => Answer("cancel"), clientName: "antigravity-client");

        Assert.False(result.IsError ?? false);
        Assert.Single(_api.Calls, c => c.Method == HttpMethod.Post && c.PathAndQuery.EndsWith("/purchases/drafts", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AntigravityClient_InstantAutoCancel_WithoutWaiver_ThrowsMissingElicitation()
    {
        var tools = CreateTools(testCompany: false, allowList: "test-as", allowWithoutElicitation: false);
        var preview = ToJson(await tools.PreviewPurchaseDraft(Lines(), supplierContactId: 42, issueDate: "2026-11-20", ct: TestContext.Current.CancellationToken));
        var token = preview.GetProperty("confirmationToken").GetString()!;

        var (result, _) = await CreateViaClientWithElicitationAsync(
            tools, token, () => Answer("cancel"), clientName: "antigravity-client");

        Assert.True(result.IsError);
        Assert.Contains("støtter ikke bekreftelsesdialog", Text(result));
        Assert.Contains("Stopp og spør brukeren", Text(result));
        Assert.DoesNotContain(_api.Calls, c => c.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task AntigravityClient_SlowCancel_DoesNotFallBack()
    {
        var tools = CreateTools(testCompany: false, allowList: "test-as", allowWithoutElicitation: true);
        var preview = ToJson(await tools.PreviewPurchaseDraft(Lines(), supplierContactId: 42, issueDate: "2026-11-20", ct: TestContext.Current.CancellationToken));
        var token = preview.GetProperty("confirmationToken").GetString()!;

        var (result, _) = await CreateViaClientWithElicitationAsync(
            tools,
            token,
            () =>
            {
                _time.Now = _time.Now.AddSeconds(1);
                return Answer("cancel");
            },
            clientName: "antigravity-client");

        Assert.True(result.IsError);
        Assert.Contains("bekreftet ikke i dialogen", Text(result));
        Assert.Contains("Stopp og spør brukeren", Text(result));
        Assert.DoesNotContain(_api.Calls, c => c.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task AntigravityClient_Accepted_CreatesDraftEvenWithoutWaiver()
    {
        var tools = CreateTools(testCompany: false, allowList: "test-as", allowWithoutElicitation: false);
        var preview = ToJson(await tools.PreviewPurchaseDraft(Lines(), supplierContactId: 42, issueDate: "2026-11-20", ct: TestContext.Current.CancellationToken));
        var token = preview.GetProperty("confirmationToken").GetString()!;

        var (result, _) = await CreateViaClientWithElicitationAsync(
            tools,
            token,
            () =>
            {
                _time.Now = _time.Now.AddSeconds(1);
                return Answer("accept", true);
            },
            clientName: "antigravity-client");

        Assert.False(result.IsError ?? false);
        Assert.Single(_api.Calls, c => c.Method == HttpMethod.Post && c.PathAndQuery.EndsWith("/purchases/drafts", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DocumentAlreadyUsed_IsAValidationErrorWithoutToken()
    {
        var tools = CreateTools(inboxAlreadyUsed: true);
        var preview = ToJson(await tools.PreviewPurchaseDraft(Lines(), inboxDocumentId: 11, supplierContactId: 42, issueDate: "2026-11-20", ct: TestContext.Current.CancellationToken));

        Assert.False(preview.GetProperty("valid").GetBoolean());
        Assert.Contains(preview.GetProperty("errors").EnumerateArray(), e => e.GetString()!.Contains("allerede brukt"));
        Assert.False(preview.TryGetProperty("confirmationToken", out _));
    }

    [Fact]
    public async Task DocumentUsedSincePreview_AbortsBeforeCreating()
    {
        var tools = CreateTools();
        var preview = ToJson(await tools.PreviewPurchaseDraft(Lines(), inboxDocumentId: 11, supplierContactId: 42, issueDate: "2026-11-20", ct: TestContext.Current.CancellationToken));
        Assert.True(preview.GetProperty("valid").GetBoolean());
        _inboxUsed = true; // f.eks. brukt i Fiken eller Web mellom forhåndsvisning og opprettelse

        var ex = await Assert.ThrowsAsync<McpException>(() => tools.CreatePurchaseDraft(preview.GetProperty("confirmationToken").GetString()!, ct: TestContext.Current.CancellationToken));
        Assert.Contains("brukt som bilag", ex.Message);
        Assert.DoesNotContain(_api.Calls, c => c.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task InvalidPreview_GivesErrorsAndNoToken()
    {
        var tools = CreateTools();
        var preview = ToJson(await tools.PreviewPurchaseDraft(
            [new PurchaseLineArgument { Text = "x", Account = "9999", AmountKr = 10.001m }],
            supplierContactId: 42,
            issueDate: "2026-11-20", ct: TestContext.Current.CancellationToken));

        Assert.False(preview.GetProperty("valid").GetBoolean());
        Assert.True(preview.GetProperty("errors").GetArrayLength() >= 2);
        Assert.False(preview.TryGetProperty("confirmationToken", out _));
    }

    [Fact]
    public async Task ExpiredToken_IsRejected()
    {
        var pending = new PendingDraftStore(_time);
        var tools = CreateTools(pending: pending);
        var preview = ToJson(await tools.PreviewPurchaseDraft(Lines(), supplierContactId: 42, issueDate: "2026-11-20", ct: TestContext.Current.CancellationToken));
        var token = preview.GetProperty("confirmationToken").GetString();

        _time.Now += PendingDraftStore.Lifetime + TimeSpan.FromSeconds(1);

        await Assert.ThrowsAsync<McpException>(() => tools.CreatePurchaseDraft(token!, ct: TestContext.Current.CancellationToken));
        Assert.DoesNotContain(_api.Calls, c => c.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task PreviewThenCreate_WithMultipleInboxDocuments_AttachesAllSequentially()
    {
        var tools = CreateTools(testCompany: false, allowList: "test-as");
        var preview = ToJson(await tools.PreviewPurchaseDraft(
            Lines(),
            inboxDocumentIds: [11, 12],
            supplierContactId: 42,
            issueDate: "2026-11-20",
            ct: TestContext.Current.CancellationToken));

        Assert.True(preview.GetProperty("valid").GetBoolean());
        Assert.Equal(2, preview.GetProperty("attachments").GetArrayLength());
        var summary = preview.GetProperty("summary").GetString()!;
        Assert.Contains("vedlegg (2)", summary);
        Assert.Contains("Faktura Rema", summary);
        Assert.Contains("Flybillett", summary);

        var token = preview.GetProperty("confirmationToken").GetString()!;
        var (result, dialog) = await CreateViaClientWithElicitationAsync(tools, token, () => Answer("accept", confirm: true));

        Assert.NotEqual(true, result.IsError);
        Assert.Contains("Faktura Rema", dialog!);
        Assert.Contains("Flybillett", dialog!);

        var posts = _api.Calls.Where(c => c.Method == HttpMethod.Post).ToList();
        Assert.Equal(3, posts.Count);
        Assert.Equal("/api/v2/companies/test-as/purchases/drafts", posts[0].PathAndQuery);
        Assert.Equal("/api/v2/companies/test-as/purchases/drafts/99/attachments?inboxDocumentId=11", posts[1].PathAndQuery);
        Assert.Equal("/api/v2/companies/test-as/purchases/drafts/99/attachments?inboxDocumentId=12", posts[2].PathAndQuery);
    }

    [Fact]
    public async Task PreviewPurchaseDraft_DeduplicatesInboxDocumentIds()
    {
        var tools = CreateTools();
        var preview = ToJson(await tools.PreviewPurchaseDraft(
            Lines(),
            inboxDocumentId: 11,
            inboxDocumentIds: [11, 12, 11],
            supplierContactId: 42,
            issueDate: "2026-11-20",
            ct: TestContext.Current.CancellationToken));

        Assert.True(preview.GetProperty("valid").GetBoolean());
        Assert.Equal(2, preview.GetProperty("attachments").GetArrayLength());
        Assert.Single(_api.Calls, c => c.PathAndQuery.Contains("inbox/11"));
        Assert.Single(_api.Calls, c => c.PathAndQuery.Contains("inbox/12"));
    }

    [Fact]
    public async Task CreatePurchaseDraft_WhenOneAttachmentFails_ReportsPartialResultAndDoesNotRecreateDraft()
    {
        var tools = CreateTools();
        _api.On(HttpMethod.Post, "companies/test-as/purchases/drafts/99/attachments", (req, _) =>
        {
            if (req.RequestUri!.Query.Contains("inboxDocumentId=12"))
            {
                return FakeFikenApi.Json("""{"error":"feil"}""", System.Net.HttpStatusCode.BadRequest);
            }

            return FakeFikenApi.Created("https://api.fiken.no/api/v2/companies/test-as/purchases/drafts/99/attachments/x");
        });

        var preview = ToJson(await tools.PreviewPurchaseDraft(
            Lines(),
            inboxDocumentIds: [11, 12],
            supplierContactId: 42,
            issueDate: "2026-11-20",
            ct: TestContext.Current.CancellationToken));

        var created = ToJson(await tools.CreatePurchaseDraft(
            preview.GetProperty("confirmationToken").GetString()!,
            ct: TestContext.Current.CancellationToken));

        Assert.True(created.GetProperty("created").GetBoolean());
        Assert.Equal(99, created.GetProperty("draftId").GetInt64());
        Assert.Contains("1 av 2 vedlegg", created.GetProperty("attachment").GetString());
        Assert.Single(created.GetProperty("attachments").GetProperty("attached").EnumerateArray());
        Assert.Single(created.GetProperty("attachments").GetProperty("failed").EnumerateArray());
        Assert.Single(_api.Calls, c => c.Method == HttpMethod.Post && c.PathAndQuery.EndsWith("/purchases/drafts", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CreatePurchaseDraft_WhenSecondDocumentUsedSincePreview_AbortsBeforeCreating()
    {
        var tools = CreateTools();
        var preview = ToJson(await tools.PreviewPurchaseDraft(
            Lines(),
            inboxDocumentIds: [11, 12],
            supplierContactId: 42,
            issueDate: "2026-11-20",
            ct: TestContext.Current.CancellationToken));
        Assert.True(preview.GetProperty("valid").GetBoolean());

        _secondInboxUsed = true;

        var ex = await Assert.ThrowsAsync<McpException>(() => tools.CreatePurchaseDraft(
            preview.GetProperty("confirmationToken").GetString()!,
            ct: TestContext.Current.CancellationToken));
        Assert.Contains("Innboksdokument 12", ex.Message);
        Assert.DoesNotContain(_api.Calls, c => c.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task AttachDocumentToPurchaseDraft_SupportsMultipleInboxDocumentsInOneConfirmation()
    {
        var tools = CreateTools();
        _api.Get("companies/test-as/purchases/drafts",
            """[{"draftId":99,"invoiceNumber":"F-1","contact":{"contactId":42,"name":"Rema","customer":false,"supplier":true,"inactive":false},"paid":false,"lines":[{"text":"Mat","gross":100000}]}]""");

        var result = ToJson(await tools.AttachDocumentToPurchaseDraft(
            99,
            inboxDocumentIds: [11, 12],
            ct: TestContext.Current.CancellationToken));

        Assert.True(result.GetProperty("attached").GetBoolean());
        Assert.Contains("2 vedlegg", result.GetProperty("message").GetString());
        Assert.Equal(2, result.GetProperty("documents").GetArrayLength());
        Assert.Equal(0, result.GetProperty("failed").GetArrayLength());
        var posts = _api.Calls.Where(c => c.Method == HttpMethod.Post).ToList();
        Assert.Equal(2, posts.Count);
        Assert.Equal("/api/v2/companies/test-as/purchases/drafts/99/attachments?inboxDocumentId=11", posts[0].PathAndQuery);
        Assert.Equal("/api/v2/companies/test-as/purchases/drafts/99/attachments?inboxDocumentId=12", posts[1].PathAndQuery);
    }

    [Fact]
    public async Task PreviewPurchaseDraft_TooManyAttachments_ReturnsValidationErrorWithoutFetchingInboxDocs()
    {
        var tools = CreateTools();
        var ids = Enumerable.Range(100, PurchaseDraftValidator.MaxAttachments + 1).Select(i => (long)i).ToArray();

        var preview = ToJson(await tools.PreviewPurchaseDraft(
            Lines(),
            inboxDocumentIds: ids,
            supplierContactId: 42,
            issueDate: "2026-11-20",
            ct: TestContext.Current.CancellationToken));

        Assert.False(preview.GetProperty("valid").GetBoolean());
        Assert.Contains(preview.GetProperty("errors").EnumerateArray(), e => e.GetString()!.Contains("For mange vedlegg"));
        Assert.DoesNotContain(_api.Calls, c => c.PathAndQuery.Contains("/inbox/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PreviewThenCreate_WithMixedProjects_WarnsAndCreatesDraftWithoutProject()
    {
        var tools = CreateTools(testCompany: false, allowList: "test-as");
        var preview = ToJson(await tools.PreviewPurchaseDraft(
            MixedProjectLines(),
            inboxDocumentId: 11,
            supplierContactId: 42,
            issueDate: "2026-11-20",
            ct: TestContext.Current.CancellationToken));

        Assert.True(preview.GetProperty("valid").GetBoolean());
        Assert.False(preview.TryGetProperty("projectId", out var pidProp) && pidProp.ValueKind != JsonValueKind.Null);
        var warnings = preview.GetProperty("warnings").EnumerateArray().Select(w => w.GetString()!).ToList();
        var mixedWarning = Assert.Single(warnings, w => w.Contains("Fiken API støtter bare ett felles prosjekt"));
        Assert.Contains("Landsleir 2026", mixedWarning);
        Assert.Contains("Kretsting 2026", mixedWarning);
        Assert.Contains("Advarsel: Fiken API støtter bare ett felles prosjekt", preview.GetProperty("summary").GetString()!);

        var token = preview.GetProperty("confirmationToken").GetString()!;
        var (result, dialog) = await CreateViaClientWithElicitationAsync(tools, token, () => Answer("accept", confirm: true));
        Assert.NotEqual(true, result.IsError);
        Assert.Contains("uten prosjekt", dialog!);
        Assert.Contains("Advarsel: Fiken API støtter bare ett felles prosjekt", dialog!);

        var post = Assert.Single(_api.Calls, c => c.Method == HttpMethod.Post && c.PathAndQuery.EndsWith("/purchases/drafts", StringComparison.Ordinal));
        using var body = JsonDocument.Parse(post.Body!);
        Assert.False(body.RootElement.TryGetProperty("projectId", out _));
        Assert.All(body.RootElement.GetProperty("lines").EnumerateArray(), l => Assert.False(l.TryGetProperty("projectId", out _)));
    }

    [Fact]
    public async Task ListPurchaseDrafts_ReturnsTopLevelAndPerLineProjects()
    {
        var tools = CreateTools();
        _api.Get("companies/test-as/purchases/drafts", """
            [
              {
                "draftId": 55,
                "invoiceNumber": "F-55",
                "invoiceIssueDate": "2026-11-20",
                "paid": false,
                "project": {"projectId": 7, "number": "7", "name": "Landsleir 2026"},
                "lines": [
                  {"text": "Mat", "incomeAccount": "6800", "gross": 10000, "project": {"projectId": 7, "number": "7", "name": "Landsleir 2026"}}
                ]
              },
              {
                "draftId": 56,
                "paid": false,
                "lines": [
                  {"text": "Kake", "incomeAccount": "6800", "gross": 10000, "project": {"projectId": 7, "number": "7", "name": "Landsleir 2026"}},
                  {"text": "Pizza", "incomeAccount": "7160", "gross": 5000, "project": {"projectId": 8, "number": "8", "name": "Kretsting 2026"}}
                ]
              }
            ]
            """);

        var list = ToJson(await tools.ListPurchaseDrafts(ct: TestContext.Current.CancellationToken));

        Assert.Equal(2, list.GetProperty("total").GetInt32());
        var first = list.GetProperty("drafts")[0];
        Assert.Equal(7, first.GetProperty("projectId").GetInt64());
        Assert.Equal("Landsleir 2026", first.GetProperty("project").GetString());
        Assert.Equal(7, first.GetProperty("lines")[0].GetProperty("projectId").GetInt64());
        Assert.Equal("Landsleir 2026", first.GetProperty("lines")[0].GetProperty("project").GetString());

        var second = list.GetProperty("drafts")[1];
        Assert.False(second.TryGetProperty("projectId", out var p) && p.ValueKind != JsonValueKind.Null);
        Assert.Equal(7, second.GetProperty("lines")[0].GetProperty("projectId").GetInt64());
        Assert.Equal(8, second.GetProperty("lines")[1].GetProperty("projectId").GetInt64());
    }

    [Fact]
    public async Task PreviewThenCreate_WithLocalFilesAndInbox_ShowsPathsInDialogAndUploadsAll()
    {
        var tools = CreateTools(testCompany: false, allowList: "test-as");
        var tempDir = Path.Combine(Path.GetTempPath(), "fh-mcp-flow-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var pdfPath = Path.Combine(tempDir, "kvittering.pdf");
            var pngPath = Path.Combine(tempDir, "bilde.png");
            File.WriteAllBytes(pdfPath, "%PDF-1.4\n1 0 obj\n<<>>\nendobj\n"u8.ToArray());
            File.WriteAllBytes(pngPath, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00]);

            var preview = ToJson(await tools.PreviewPurchaseDraft(
                Lines(),
                inboxDocumentId: 11,
                localFilePaths: [pdfPath, pngPath],
                supplierContactId: 42,
                issueDate: "2026-11-20",
                ct: TestContext.Current.CancellationToken));

            Assert.True(preview.GetProperty("valid").GetBoolean());
            Assert.Equal(3, preview.GetProperty("attachments").GetArrayLength());
            var summary = preview.GetProperty("summary").GetString()!;
            Assert.Contains(pdfPath, summary);
            Assert.Contains(pngPath, summary);
            Assert.Contains("vedlegg (3)", summary);

            var token = preview.GetProperty("confirmationToken").GetString()!;
            var (result, dialog) = await CreateViaClientWithElicitationAsync(tools, token, () => Answer("accept", confirm: true));

            Assert.NotEqual(true, result.IsError);
            Assert.Contains(pdfPath, dialog!);
            Assert.Contains(pngPath, dialog!);

            var posts = _api.Calls.Where(c => c.Method == HttpMethod.Post).ToList();
            Assert.Equal(4, posts.Count);
            Assert.Equal("/api/v2/companies/test-as/purchases/drafts", posts[0].PathAndQuery);
            Assert.Equal("/api/v2/companies/test-as/purchases/drafts/99/attachments?inboxDocumentId=11", posts[1].PathAndQuery);
            Assert.Equal("/api/v2/companies/test-as/purchases/drafts/99/attachments", posts[2].PathAndQuery);
            Assert.Contains("kvittering.pdf", posts[2].Body!);
            Assert.Equal("/api/v2/companies/test-as/purchases/drafts/99/attachments", posts[3].PathAndQuery);
            Assert.Contains("bilde.png", posts[3].Body!);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task CreatePurchaseDraft_WhenLocalFileChangesAfterPreview_AbortsBeforeCreating()
    {
        var tools = CreateTools();
        var tempDir = Path.Combine(Path.GetTempPath(), "fh-mcp-toctou-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var pdfPath = Path.Combine(tempDir, "kvittering.pdf");
            File.WriteAllBytes(pdfPath, "%PDF-1.4\n1 0 obj\n<<>>\nendobj\n"u8.ToArray());

            var preview = ToJson(await tools.PreviewPurchaseDraft(
                Lines(),
                localFilePath: pdfPath,
                supplierContactId: 42,
                issueDate: "2026-11-20",
                ct: TestContext.Current.CancellationToken));
            Assert.True(preview.GetProperty("valid").GetBoolean());

            File.WriteAllBytes(pdfPath, "%PDF-1.4\nmodified"u8.ToArray());

            var ex = await Assert.ThrowsAsync<McpException>(() => tools.CreatePurchaseDraft(
                preview.GetProperty("confirmationToken").GetString()!,
                ct: TestContext.Current.CancellationToken));
            Assert.Contains("endret siden forhåndsvisningen", ex.Message);
            Assert.DoesNotContain(_api.Calls, c => c.Method == HttpMethod.Post);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task PreviewPurchaseDraft_InvalidLocalFile_ReturnsValidationErrorWithoutToken()
    {
        var tools = CreateTools();
        var tempDir = Path.Combine(Path.GetTempPath(), "fh-mcp-invalid-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var badPath = Path.Combine(tempDir, "falsk.pdf");
            File.WriteAllText(badPath, "ikke en pdf");

            var preview = ToJson(await tools.PreviewPurchaseDraft(
                Lines(),
                localFilePath: badPath,
                supplierContactId: 42,
                issueDate: "2026-11-20",
                ct: TestContext.Current.CancellationToken));

            Assert.False(preview.GetProperty("valid").GetBoolean());
            Assert.Contains(preview.GetProperty("errors").EnumerateArray(), e => e.GetString()!.Contains("stemmer ikke med filendelsen"));
            Assert.False(preview.TryGetProperty("confirmationToken", out _));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task AttachDocumentToPurchaseDraft_WithLocalFiles_ShowsPathAndHandlesPartialFailure()
    {
        var tools = CreateTools(testCompany: false, allowList: "test-as", allowWithoutElicitation: true);
        _api.Get("companies/test-as/purchases/drafts",
            """[{"draftId":99,"invoiceNumber":"F-1","contact":{"contactId":42,"name":"Rema","customer":false,"supplier":true,"inactive":false},"paid":false,"lines":[{"text":"Mat","gross":100000}]}]""");

        var tempDir = Path.Combine(Path.GetTempPath(), "fh-mcp-attach-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var pdfPath = Path.Combine(tempDir, "kvittering.pdf");
            var pngPath = Path.Combine(tempDir, "feil.png");
            File.WriteAllBytes(pdfPath, "%PDF-1.4\n1 0 obj\n<<>>\nendobj\n"u8.ToArray());
            File.WriteAllBytes(pngPath, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00]);

            var uploadCount = 0;
            _api.On(HttpMethod.Post, "companies/test-as/purchases/drafts/99/attachments", (_, _) =>
            {
                uploadCount++;
                return uploadCount == 1
                    ? FakeFikenApi.Created("https://api.fiken.no/api/v2/companies/test-as/purchases/drafts/99/attachments/x")
                    : FakeFikenApi.Json("""{"error":"feil"}""", System.Net.HttpStatusCode.BadRequest);
            });

            var ct = TestContext.Current.CancellationToken;
            var clientToServer = new Pipe();
            var serverToClient = new Pipe();
            var options = new McpServerOptions
            {
                ToolCollection =
                [
                    McpServerTool.Create(
                        (long draftId, McpServer server, CancellationToken toolCt,
                            long? inboxDocumentId = null, long[]? inboxDocumentIds = null, long? ehfDocumentId = null,
                            string? localFilePath = null, string[]? localFilePaths = null) =>
                            tools.AttachDocumentToPurchaseDraft(draftId, inboxDocumentId, inboxDocumentIds, ehfDocumentId, localFilePath, localFilePaths, server, toolCt),
                        new McpServerToolCreateOptions { Name = "attach_to_purchase_draft", SerializerOptions = ToolSupport.JsonOptions })
                ]
            };
            await using var server = McpServer.Create(
                new StreamServerTransport(clientToServer.Reader.AsStream(), serverToClient.Writer.AsStream()), options);
            _ = server.RunAsync(ct);

            string? dialogText = null;
            await using var client = await McpClient.CreateAsync(
                new StreamClientTransport(clientToServer.Writer.AsStream(), serverToClient.Reader.AsStream()),
                new McpClientOptions
                {
                    Handlers = new McpClientHandlers
                    {
                        ElicitationHandler = (req, _) =>
                        {
                            dialogText = req?.Message;
                            return ValueTask.FromResult(Answer("accept", confirm: true));
                        }
                    }
                },
                cancellationToken: ct);

            var callResult = await client.CallToolAsync(
                "attach_to_purchase_draft",
                new Dictionary<string, object?>
                {
                    ["draftId"] = 99,
                    ["localFilePaths"] = new[] { pdfPath, pngPath }
                },
                cancellationToken: ct);

            Assert.NotEqual(true, callResult.IsError);
            Assert.Contains(pdfPath, dialogText!);
            Assert.Contains(pngPath, dialogText!);

            var json = JsonDocument.Parse(Text(callResult)).RootElement;
            Assert.False(json.GetProperty("attached").GetBoolean());
            Assert.Contains("1 av 2 vedlegg", json.GetProperty("message").GetString());
            Assert.Single(json.GetProperty("documents").EnumerateArray());
            Assert.Single(json.GetProperty("failed").EnumerateArray());
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    public void Dispose() => _api.Dispose();
}

public sealed class McpSafetyTests
{
    [Theory]
    [InlineData(true, null, true)]
    [InlineData(false, null, false)]
    [InlineData(false, "krets", true)]
    [InlineData(false, "annet, KRETS", true)]
    [InlineData(false, "annet", false)]
    public void WriteGuard_AllowsTestCompaniesAndExplicitAllowList(bool isTest, string? allowList, bool expected)
    {
        var settings = new McpSettings { AllowDraftsForCompany = allowList };
        var decision = WriteGuard.Decide(new ActiveCompany("krets", "Kretsen", isTest, Found: true), settings.AllowedDraftCompanies);
        Assert.Equal(expected, decision.Allowed);
    }

    [Fact]
    public void PendingDraftStore_TokensAreUniqueAndSingleUse()
    {
        var store = new PendingDraftStore(TimeProvider.System);
        var request = new FikenPurchaseDraftRequest(null, null, null, null, "NOK", null, []);
        var (a, _) = store.Add("x", request, [], "s");
        var (b, _) = store.Add("x", request, [], "s");

        Assert.NotEqual(a, b);
        Assert.True(a.Length >= 20);
        Assert.True(store.TryTake(a, out var draft));
        Assert.Equal("x", draft!.CompanySlug);
        Assert.False(store.TryTake(a, out _));
        Assert.False(store.TryTake("ukjent", out _));
        Assert.False(store.TryTake(null, out _));
    }
}

/// <summary>Starter den bygde MCP-serveren over stdio, slik Claude Desktop gjør, med en tom datamappe.</summary>
public sealed class McpStdioEndToEndTests : IDisposable
{
    // MCP/LLM-klienter håndhever ofte maks 64 tegn på fullt prefikset verktøynavn (f.eks. «mcp_fiken-hjelper_fiken-hjelper_<verktøy>» bruker 32 tegn i prefikset).
    private const int MaxToolNameLength = 32;
    private static readonly string[] WriteTools = ["create_purchase_draft", "attach_to_purchase_draft", "create_invoice_draft"];
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "fh-mcp-e2e-" + Guid.NewGuid().ToString("N"));

    private async Task<McpClient> StartAsync()
    {
        var serverDll = FindServerDll();
        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "fiken-hjelper",
            Command = DotnetHost(),
            Arguments = [serverDll],
            EnvironmentVariables = new Dictionary<string, string?>
            {
                ["FikenHjelper__DataDirectory"] = _dataDir,
                ["DOTNET_ENVIRONMENT"] = "Production",
                // Overstyr eventuelle user-secrets på maskinen, så testen aldri kaller ekte Fiken.
                ["Fiken__ApiToken"] = "",
                ["Fiken__ClientId"] = "",
                ["Fiken__CompanySlug"] = "",
                ["Mcp__CompanySlug"] = ""
            }
        });
        return await McpClient.CreateAsync(transport);
    }

    /// <summary>
    /// Serveren må startes fra sin egen byggmappe. Testprosjektet bruker ASP.NET Core-rammeverket,
    /// så pakker som Microsoft.Extensions.Hosting kopieres ikke til testmappa.
    /// </summary>
    /// <summary>Samme dotnet som kjører testene, så serveren får riktig runtime selv om en annen dotnet ligger først i PATH.</summary>
    private static string DotnetHost()
    {
        var current = Environment.ProcessPath;
        if (current is not null && Path.GetFileNameWithoutExtension(current).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            return current;
        }

        // Testverten kan være en egen kjørbar fil (testhost). Finn dotnet ut fra runtime-mappa:
        // {root}/shared/Microsoft.NETCore.App/{versjon}/
        var runtimeDir = new DirectoryInfo(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory().TrimEnd(Path.DirectorySeparatorChar));
        var root = runtimeDir.Parent?.Parent?.Parent?.FullName;
        var candidate = root is null ? null : Path.Combine(root, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
        return candidate is not null && File.Exists(candidate) ? candidate : "dotnet";
    }

    private static string FindServerDll()
    {
        // .../tests/FikenHjelper.Tests/bin/{Configuration}/{TargetFramework}/
        var testOutput = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
        var framework = testOutput.Name;
        var configuration = testOutput.Parent!.Name;
        var repoRoot = testOutput.Parent.Parent!.Parent!.Parent!.Parent!.FullName;
        var serverDll = Path.Combine(repoRoot, "src", "FikenHjelper.Mcp", "bin", configuration, framework, "FikenHjelper.Mcp.dll");
        Assert.True(File.Exists(serverDll), $"Fant ikke den bygde MCP-serveren: {serverDll}");
        return serverDll;
    }

    [Fact]
    public async Task ListsToolsWithCorrectAnnotations_PromptsAndInstructions()
    {
        await using var client = await StartAsync();

        var tools = await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);
        var names = tools.Select(t => t.Name).ToHashSet();
        foreach (var expected in new[]
                 {
                     "get_fiken_context", "find_suppliers", "find_customers",
                     "list_inbox_documents", "list_ehf_documents", "get_inbox_document",
                     "suggest_accounting_and_projects", "preview_purchase_draft", "create_purchase_draft",
                     "attach_to_purchase_draft",
                     "list_invoices", "get_invoice", "list_invoice_drafts",
                     "preview_invoice_draft", "create_invoice_draft",
                     "get_budget_status", "explain_project_variance", "find_accounting_anomalies",
                     "inspect_transaction", "inspect_contact_ledger", "get_grant_status"
                 })
        {
            Assert.Contains(expected, names);
        }

        foreach (var tool in tools)
        {
            Assert.True(tool.Name.Length <= MaxToolNameLength,
                $"Verktøynavnet «{tool.Name}» er {tool.Name.Length} tegn (maks {MaxToolNameLength} så klientprefiks ikke sprenger 64-tegnsgrensen).");
            Assert.Equal(JsonValueKind.Object, tool.JsonSchema.ValueKind);
            Assert.Equal("object", tool.JsonSchema.GetProperty("type").GetString());

            var annotations = tool.ProtocolTool.Annotations;
            Assert.NotNull(annotations);
            if (WriteTools.Contains(tool.Name))
            {
                Assert.False(annotations.ReadOnlyHint);
                Assert.False(annotations.DestructiveHint);
            }
            else
            {
                Assert.True(annotations.ReadOnlyHint, $"{tool.Name} skal være kun lesing");
            }
        }

        var previewTool = Assert.Single(tools, t => t.Name == "preview_purchase_draft");
        var previewProps = previewTool.JsonSchema.GetProperty("properties");
        foreach (var prop in new[] { "lines", "inboxDocumentId", "inboxDocumentIds", "ehfDocumentId", "localFilePath", "localFilePaths" })
        {
            Assert.True(previewProps.TryGetProperty(prop, out _), $"preview_purchase_draft mangler parameter {prop}");
        }

        var attachTool = Assert.Single(tools, t => t.Name == "attach_to_purchase_draft");
        var attachProps = attachTool.JsonSchema.GetProperty("properties");
        foreach (var prop in new[] { "draftId", "inboxDocumentId", "inboxDocumentIds", "ehfDocumentId", "localFilePath", "localFilePaths" })
        {
            Assert.True(attachProps.TryGetProperty(prop, out _), $"attach_to_purchase_draft mangler parameter {prop}");
        }

        var previewInvoiceTool = Assert.Single(tools, t => t.Name == "preview_invoice_draft");
        var previewInvoiceProps = previewInvoiceTool.JsonSchema.GetProperty("properties");
        foreach (var prop in new[] { "customerId", "lines", "incomeAccount", "projectId", "issueDate", "daysUntilDueDate", "dueDate" })
        {
            Assert.True(previewInvoiceProps.TryGetProperty(prop, out _), $"preview_invoice_draft mangler parameter {prop}");
        }

        var prompts = await client.ListPromptsAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Contains(prompts, p => p.Name == "behandle_innboks");
        Assert.Contains("KJØPSUTKAST", client.ServerInstructions);
        Assert.Contains("SALGSFAKTURAUTKAST", client.ServerInstructions);
    }

    [Fact]
    public async Task WithoutFikenLogin_ToolsReturnClearErrorInsteadOfCrashing()
    {
        await using var client = await StartAsync();

        var result = await client.CallToolAsync("get_fiken_context", cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        var text = string.Join(" ", result.Content.OfType<TextContentBlock>().Select(c => c.Text));
        Assert.Contains("Ikke koblet til Fiken", text);
    }

    [Fact]
    public async Task InvoiceTools_ValidateArgumentsAndHandleMissingLoginOverStdio()
    {
        await using var client = await StartAsync();
        var ct = TestContext.Current.CancellationToken;

        var missingArg = await client.CallToolAsync("get_invoice", cancellationToken: ct);
        Assert.True(missingArg.IsError);
        Assert.Contains("Oppgi nøyaktig én", TextContent(missingArg));

        var badDates = await client.CallToolAsync(
            "list_invoices",
            new Dictionary<string, object?> { ["issueDateFrom"] = "2026-09-01", ["issueDateTo"] = "2026-08-01" },
            cancellationToken: ct);
        Assert.True(badDates.IsError);
        Assert.Contains("issueDateFrom kan ikke være etter issueDateTo", TextContent(badDates));

        var previewWithoutLogin = await client.CallToolAsync(
            "preview_invoice_draft",
            new Dictionary<string, object?>
            {
                ["customerId"] = 50L,
                ["lines"] = new[]
                {
                    new Dictionary<string, object?>
                    {
                        ["description"] = "Deltakeravgift",
                        ["quantity"] = 1m,
                        ["unitPriceKr"] = 700m,
                        ["incomeAccount"] = "3907"
                    }
                }
            },
            cancellationToken: ct);
        Assert.True(previewWithoutLogin.IsError);
        Assert.Contains("Ikke koblet til Fiken", TextContent(previewWithoutLogin));
    }

    private static string TextContent(CallToolResult result) =>
        string.Join(" ", result.Content.OfType<TextContentBlock>().Select(c => c.Text));

    public void Dispose()
    {
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }
}
