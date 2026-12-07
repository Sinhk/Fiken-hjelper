using Microsoft.Playwright;

namespace FikenHjelper.E2ETests.Infrastructure;

/// <summary>
/// Klassefixture: starter appen med falsk Fiken, Playwright og headless Chromium én gang per testklasse.
/// Hver test får egen nettleserkontekst og side via <see cref="NewPageAsync"/>.
/// </summary>
public sealed class PlaywrightFixture : IAsyncLifetime
{
    private IPlaywright? _playwright;
    private IBrowser? _browser;

    public FikenHjelperAppFactory App { get; } = new();

    /// <summary>Den falske Fiken-klienten. Bruk den til å legge inn data og sjekke at ingenting ble skrevet.</summary>
    public FakeFikenClient Fiken => App.Fiken;

    public string BaseUrl => App.BaseUrl;

    public async ValueTask InitializeAsync()
    {
        App.EnsureStarted();
        _playwright = await Playwright.CreateAsync();
        try
        {
            _browser = await _playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions { Headless = true });
        }
        catch (PlaywrightException ex) when (ex.Message.Contains("Executable doesn't exist", StringComparison.Ordinal)
            || ex.Message.Contains("playwright install", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "Chromium for Playwright er ikke installert. Installer den én gang med: "
                + "pwsh tests/FikenHjelper.E2ETests/bin/Debug/net11.0/playwright.ps1 install chromium "
                + "(bygg testprosjektet først, og bruk bin/Release/net11.0 hvis du bygger i Release). "
                + "På Linux uten pwsh: bin/Debug/net11.0/.playwright/node/linux-x64/node bin/Debug/net11.0/.playwright/package/cli.js install chromium.",
                ex);
        }
    }

    /// <summary>Åpner en ny, isolert side (egen kontekst med norsk språk). Lukkes når <see cref="E2EPage"/> avhendes.</summary>
    public async Task<E2EPage> NewPageAsync()
    {
        var context = await _browser!.NewContextAsync(new BrowserNewContextOptions
        {
            Locale = "nb-NO",
            ViewportSize = new ViewportSize { Width = 1366, Height = 900 }
        });
        var page = await context.NewPageAsync();
        return new E2EPage(context, page, BaseUrl);
    }

    public async ValueTask DisposeAsync()
    {
        if (_browser is not null)
        {
            await _browser.CloseAsync();
        }

        _playwright?.Dispose();
        App.Dispose();
    }
}

/// <summary>En side i en egen nettleserkontekst, med hjelpere som venter på at Blazor er interaktiv.</summary>
public sealed class E2EPage(IBrowserContext context, IPage page, string baseUrl) : IAsyncDisposable
{
    private static readonly TimeSpan InteractiveTimeout = TimeSpan.FromSeconds(30);

    public IPage Page => page;

    /// <summary>
    /// Navigerer til en sti (f.eks. <c>/budsjett</c>). Er siden interaktiv (InteractiveServer), venter den til
    /// Blazor-kretsen er koblet til. Sidene prerendres først, så uten ventingen kan et klikk gå tapt før
    /// hendelsene er koblet. Statiske sider (som forsiden) har ingen krets, og da er det nok at siden er lastet.
    /// </summary>
    public async Task GotoAsync(string path)
    {
        var response = await page.GotoAsync(baseUrl + path, new PageGotoOptions { WaitUntil = WaitUntilState.NetworkIdle });
        if (response is null || !response.Ok)
        {
            throw new InvalidOperationException($"Fikk {response?.Status.ToString() ?? "ingen respons"} da {path} ble åpnet.");
        }

        // Prerendret interaktivt innhold har en markør med komponenttype «server» i HTML-en.
        var html = await response.TextAsync();
        if (html.Contains("\"type\":\"server\"", StringComparison.Ordinal))
        {
            await WaitForInteractiveAsync();
        }
    }

    /// <summary>
    /// Venter til Blazor Server-kretsen er startet. Blazor legger først til <c>Blazor.reconnect</c>,
    /// <c>pauseCircuit</c> og <c>_internal.forceCloseConnection</c> når SignalR-forbindelsen er oppe og
    /// kretsen er opprettet, så det er et sikkert tegn på at klikk og input når serveren.
    /// Venter deretter til nettverket er stille, slik at første render fra kretsen er ferdig.
    /// </summary>
    public async Task WaitForInteractiveAsync()
    {
        await page.WaitForFunctionAsync(
            "() => typeof window.Blazor === 'object' && typeof Blazor.pauseCircuit === 'function' && !!Blazor._internal.forceCloseConnection",
            null,
            new PageWaitForFunctionOptions { Timeout = (float)InteractiveTimeout.TotalMilliseconds });
        await page.WaitForLoadStateAsync(LoadState.NetworkIdle);
    }

    public async ValueTask DisposeAsync()
    {
        await context.CloseAsync();
    }
}
