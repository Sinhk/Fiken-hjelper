using FikenHjelper.Core.Budgeting;
using FikenHjelper.Core.Config;
using FikenHjelper.Core.Fiken;
using FikenHjelper.Core.Grants;
using FikenHjelper.Core.MinSpeiding;
using FikenHjelper.Core.QualityCheck;
using FikenHjelper.Web.Auth;
using FikenHjelper.Web.Components;
using FikenHjelper.Web.Components.Shared;
using Microsoft.AspNetCore.DataProtection;
using MudBlazor;
using MudBlazor.Services;
using Microsoft.Extensions.DependencyInjection.Extensions;
using System.Globalization;

// Appen er norsk: tall, datoer og sortering formateres alltid som nb-NO, uavhengig av nettleserens språk.
var norwegian = CultureInfo.GetCultureInfo("nb-NO");
CultureInfo.DefaultThreadCurrentCulture = norwegian;
CultureInfo.DefaultThreadCurrentUICulture = norwegian;

var builder = WebApplication.CreateBuilder(args);

// User-secrets lastes også utenfor Development, som i MCP-serveren. Ellers ville f.eks. Fiken:AllowedCompanySlugs
// stille forsvinne når appen startes uten launch-profil. Miljøvariabler og argumenter overstyrer fortsatt.
builder.Configuration.AddUserSecrets(typeof(Program).Assembly, optional: true);
builder.Configuration.AddEnvironmentVariables();
builder.Configuration.AddCommandLine(args);

builder.AddServiceDefaults();

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();
builder.Services.AddMudServices();
builder.Services.AddTransient<MudLocalizer, NorwegianMudLocalizer>();

var dataDirOverride = builder.Configuration["FikenHjelper:DataDirectory"];
if (!string.IsNullOrWhiteSpace(dataDirOverride))
{
    var dpKeysDir = Path.Combine(dataDirOverride, "dp-keys");
    Directory.CreateDirectory(dpKeysDir);
    builder.Services.AddDataProtection()
        .PersistKeysToFileSystem(new DirectoryInfo(dpKeysDir));
}

builder.Services.AddSingleton<ILocalConfigStore>(sp =>
{
    var config = sp.GetRequiredService<IConfiguration>();
    var defaults = new AppSettingsDefaults(
        FikenApiToken: config["Fiken:ApiToken"],
        FikenCompanySlug: config["Fiken:CompanySlug"],
        MinSpeidingBaseUrl: config["MinSpeiding:BaseUrl"],
        FikenOAuthClientId: config["Fiken:ClientId"],
        FikenOAuthClientSecret: config["Fiken:ClientSecret"]);
    return new LocalConfigStore(defaults, dataDirOverride);
});

builder.Services.AddSingleton<IBudgetStore>(sp =>
    new JsonBudgetStore(sp.GetRequiredService<ILocalConfigStore>().DataDirectory));
builder.Services.AddSingleton<IGrantStore>(sp =>
    new JsonGrantStore(sp.GetRequiredService<ILocalConfigStore>().DataDirectory));
builder.Services.AddSingleton<FikenDataCache>();
builder.Services.AddScoped<BudgetReportService>();
builder.Services.AddScoped<GrantService>();

builder.Services.AddSingleton<FikenOAuthStateStore>();
builder.Services.AddHttpClient(FikenOAuthService.HttpClientName, client =>
{
    client.Timeout = TimeSpan.FromSeconds(30);
});
builder.Services.AddSingleton<IFikenOAuthService>(sp =>
{
    var factory = sp.GetRequiredService<IHttpClientFactory>();
    return new FikenOAuthService(
        () => factory.CreateClient(FikenOAuthService.HttpClientName),
        sp.GetRequiredService<ILocalConfigStore>());
});

// Valgfri sperre: bare disse foretakene kan brukes (f.eks. bare testforetaket på en utviklingsmaskin).
builder.Services.AddSingleton(new FikenCompanyAllowList(builder.Configuration["Fiken:AllowedCompanySlugs"]));

// Delt med MCP-serveren via låsfil i datamappen. Må registreres før AddFikenApiClient (TryAdd).
builder.Services.AddSingleton(sp => FikenRateLimiter.CreateShared(sp.GetRequiredService<ILocalConfigStore>().DataDirectory));
builder.Services.AddFikenApiClient();

builder.Services.TryAddSingleton(TimeProvider.System);
builder.Services.AddTransient<QualityCheckService>();

builder.Services.AddHttpClient<IMinSpeidingClient, MinSpeidingClient>(client =>
{
    client.Timeout = TimeSpan.FromSeconds(30);
});

var app = builder.Build();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    app.UseHsts();
}

app.UseRequestLocalization(options =>
{
    options.SetDefaultCulture("nb-NO")
        .AddSupportedCultures("nb-NO")
        .AddSupportedUICultures("nb-NO");
    // Bare nb-NO: ikke la Accept-Language eller cookie bytte språk.
    options.RequestCultureProviders.Clear();
});

app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.UseHttpsRedirection();

app.UseAntiforgery();

app.MapGet("/fiken/oauth/login", async (
    HttpContext httpContext,
    ILocalConfigStore configStore,
    FikenOAuthStateStore stateStore,
    IFikenOAuthService oauthService,
    CancellationToken ct) =>
{
    var settings = await configStore.LoadSettingsAsync(ct);
    if (string.IsNullOrWhiteSpace(settings.FikenOAuthClientId))
    {
        return Results.Redirect("/innstillinger?oauthError=missing_client_id");
    }

    var redirectUri = $"{httpContext.Request.Scheme}://{httpContext.Request.Host}/fiken/oauth/callback";
    var codeVerifier = FikenPkceHelper.CreateRandomBase64Url(48);
    var codeChallenge = FikenPkceHelper.ComputeS256Challenge(codeVerifier);
    var state = stateStore.CreateState(codeVerifier, redirectUri);

    var authorizeUrl = oauthService.BuildAuthorizationUrl(
        settings.FikenOAuthClientId,
        redirectUri,
        state,
        codeChallenge);

    return Results.Redirect(authorizeUrl);
});

app.MapGet("/fiken/oauth/callback", async (
    string? code,
    string? state,
    string? error,
    FikenOAuthStateStore stateStore,
    IFikenOAuthService oauthService,
    FikenDataCache fikenCache,
    ILogger<Program> logger,
    CancellationToken ct) =>
{
    if (!string.IsNullOrWhiteSpace(error))
    {
        var safeError = error.Equals("access_denied", StringComparison.OrdinalIgnoreCase)
            ? "access_denied"
            : "oauth_error";
        return Results.Redirect($"/innstillinger?oauthError={safeError}");
    }

    if (string.IsNullOrWhiteSpace(code)
        || string.IsNullOrWhiteSpace(state)
        || !stateStore.TryConsume(state, out var pending)
        || pending is null)
    {
        return Results.Redirect("/innstillinger?oauthError=invalid_state");
    }

    try
    {
        await oauthService.ExchangeAuthorizationCodeAsync(
            code,
            pending.CodeVerifier,
            pending.RedirectUri,
            state,
            ct);
        fikenCache.Clear();
        return Results.Redirect("/innstillinger?oauth=connected");
    }
    catch (FikenApiException ex)
    {
        logger.LogWarning(ex, "Fiken OAuth token exchange failed");
        return Results.Redirect("/innstillinger?oauthError=token_exchange_failed");
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
        throw;
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Unexpected error during Fiken OAuth callback");
        return Results.Redirect("/innstillinger?oauthError=token_exchange_failed");
    }
});

app.MapGet("/budsjett/eksport", async (
    int? year,
    int? years,
    BudgetReportService reports,
    ILogger<BudgetReportService> logger,
    CancellationToken ct) =>
{
    var lastYear = year ?? DateTime.Today.Year;
    if (lastYear is < BudgetData.MinYear or > BudgetData.MaxYear)
    {
        return Results.BadRequest($"Året må være mellom {BudgetData.MinYear} og {BudgetData.MaxYear}.");
    }

    var count = Math.Clamp(years ?? 3, 1, Math.Min(10, lastYear - BudgetData.MinYear + 1));
    BudgetComparison comparison;
    try
    {
        comparison = await reports.BuildComparisonAsync(
            Enumerable.Range(0, count).Select(i => lastYear - i),
            refresh: false,
            ct);
    }
    catch (FikenApiException ex)
    {
        return Results.Problem(ex.UserMessage, statusCode: StatusCodes.Status502BadGateway, title: "Klarte ikke å hente data fra Fiken");
    }
    catch (Exception ex) when (ex is HttpRequestException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
    {
        logger.LogWarning(ex, "Fiken svarte ikke ved eksport av budsjett");
        return Results.Problem("Fiken svarte ikke. Prøv igjen om litt.", statusCode: StatusCodes.Status502BadGateway, title: "Klarte ikke å hente data fra Fiken");
    }

    var bytes = BudgetWorkbookExporter.Export(comparison);
    var firstYear = lastYear - count + 1;
    var period = firstYear == lastYear ? $"{lastYear}" : $"{firstYear}-{lastYear}";
    return Results.File(
        bytes,
        "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        $"Budsjett og regnskap {period}.xlsx");
});

app.MapGet("/tilskudd/eksport", async (
    string? id,
    string? year,
    string? status,
    GrantService grants,
    ILogger<GrantService> logger,
    CancellationToken ct) =>
{
    if (!GrantExportQuery.TryParse(id, year, status, out var query, out var error))
    {
        return Results.Text(error, "text/plain; charset=utf-8", statusCode: StatusCodes.Status400BadRequest);
    }

    var all = (await grants.LoadAsync(ct)).Grants;
    var today = grants.Today;
    var single = query.Id is { } grantId ? all.FirstOrDefault(g => g.Id == grantId) : null;
    if (query.Id is not null && single is null)
    {
        return Results.Text("Fant ikke tilskuddet. Det kan være slettet.", "text/plain; charset=utf-8", statusCode: StatusCodes.Status404NotFound);
    }

    // Bare lesing fra Fiken, og bare for årene til tilskuddene som eksporteres. Feil gir en norsk melding.
    var selected = single is not null ? [single] : GrantOverviewLogic.SelectGrants(all, query.Year, query.Status);
    GrantFikenData fiken;
    try
    {
        fiken = await grants.LoadFikenAsync(grants.YearsFor(selected), refresh: false, ct);
    }
    catch (FikenApiException ex)
    {
        return Results.Problem(ex.UserMessage, statusCode: StatusCodes.Status502BadGateway, title: "Klarte ikke å hente data fra Fiken");
    }
    catch (Exception ex) when (ex is HttpRequestException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
    {
        logger.LogWarning(ex, "Fiken svarte ikke ved eksport av tilskudd");
        return Results.Problem("Fiken svarte ikke. Prøv igjen om litt.", statusCode: StatusCodes.Status502BadGateway, title: "Klarte ikke å hente data fra Fiken");
    }

    if (single is not null)
    {
        var report = GrantReportBuilder.Build(single, all, fiken.Entries, fiken.Accounts, fiken.Projects);
        return Results.File(
            GrantWorkbookExporter.ExportGrant(report, fiken.Projects, today),
            GrantWorkbookExporter.ContentType,
            GrantWorkbookExporter.FileName(single, today));
    }

    var reports = selected.Select(g => GrantReportBuilder.Build(g, all, fiken.Entries, fiken.Accounts, fiken.Projects)).ToList();
    var rows = GrantOverviewLogic.Filter(reports, null, null);
    return Results.File(
        GrantWorkbookExporter.ExportOverview(rows, today, GrantOverviewLogic.FilterText(query.Year, query.Status)),
        GrantWorkbookExporter.ContentType,
        GrantWorkbookExporter.OverviewFileName(query.Year, query.Status, today));
});

app.MapStaticAssets();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.MapDefaultEndpoints();

app.Run();
