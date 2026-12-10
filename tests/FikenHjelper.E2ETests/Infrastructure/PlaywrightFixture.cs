using Microsoft.Playwright;

namespace FikenHjelper.E2ETests.Infrastructure;

/// <summary>
/// Én per testklasse (<c>IClassFixture</c> via <see cref="E2ETestBase"/>): starter appen med falsk Fiken,
/// Playwright og headless Chromium én gang for klassen. Testklassene kjører parallelt, hver med egen app og datamappe;
/// testene i én klasse kjører etter hverandre. Hver test får egen nettleserkontekst og side via
/// <see cref="NewPageAsync"/>, og <see cref="E2ETestBase"/> nullstiller dataene før hver test.
/// </summary>
public sealed class PlaywrightFixture : IAsyncLifetime
{
    /// <summary>
    /// Handlinger og venting på kretsen har 30 s, men Playwrights standard for <c>Expect</c> er 5 s. Flere apper og
    /// nettlesere kjører parallelt, så første <c>Expect</c> etter innlasting kan ta lengre tid på en treg maskin.
    /// Innstillingen er global for alle <c>Assertions.Expect</c>-kall i prosessen.
    /// </summary>
    [System.Runtime.CompilerServices.ModuleInitializer]
    internal static void SetExpectTimeout() => Assertions.SetDefaultExpectTimeout(10_000);

    private IPlaywright? _playwright;
    private IBrowser? _browser;

    public FikenHjelperAppFactory App { get; } = new();

    /// <summary>Den falske Fiken-klienten. Bruk den til å legge inn data og sjekke at ingenting ble skrevet.</summary>
    public FakeFikenClient Fiken => App.Fiken;

    /// <summary>Kall mot falsk Min speiding (tom når demodata brukes).</summary>
    public IReadOnlyList<MinSpeidingCall> MinSpeidingCalls => App.MinSpeiding.Calls;

    public string BaseUrl => App.BaseUrl;

    public async ValueTask InitializeAsync()
    {
        try
        {
            App.EnsureStarted();
            _playwright = await Playwright.CreateAsync();
            _browser = await _playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions { Headless = true });
        }
        catch (PlaywrightException ex) when (ex.Message.Contains("Executable doesn't exist", StringComparison.Ordinal)
            || ex.Message.Contains("playwright install", StringComparison.OrdinalIgnoreCase))
        {
            await TryDisposeAsync();
            throw new InvalidOperationException(
                "Chromium for Playwright er ikke installert. Installer den én gang med: "
                + "pwsh tests/FikenHjelper.E2ETests/bin/Debug/net11.0/playwright.ps1 install chromium "
                + "(bygg testprosjektet først, og bruk bin/Release/net11.0 hvis du bygger i Release). "
                + "På Linux uten pwsh: bin/Debug/net11.0/.playwright/node/linux-x64/node bin/Debug/net11.0/.playwright/package/cli.js install chromium.",
                ex);
        }
        catch
        {
            await TryDisposeAsync();
            throw;
        }
    }

    /// <summary>Rydder etter mislykket oppstart uten at et unntak fra oppryddingen skjuler den opprinnelige feilen.</summary>
    private async Task TryDisposeAsync()
    {
        try
        {
            await DisposeAsync();
        }
        catch
        {
            // Den opprinnelige oppstartsfeilen er viktigst.
        }
    }

    /// <summary>Nullstiller falsk Fiken, cache og datafiler. Kalles av <see cref="E2ETestBase"/> før hver test.</summary>
    public void Reset() => App.Reset();

    /// <summary>Åpner en ny, isolert side (egen kontekst med norsk språk og tidssone). Lukkes når <see cref="E2EPage"/> avhendes.</summary>
    public async Task<E2EPage> NewPageAsync()
    {
        var context = await _browser!.NewContextAsync(new BrowserNewContextOptions
        {
            Locale = "nb-NO",
            TimezoneId = "Europe/Oslo",
            ViewportSize = new ViewportSize { Width = 1366, Height = 900 }
        });
        var page = await context.NewPageAsync();
        return new E2EPage(context, page, BaseUrl);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            var browser = _browser;
            _browser = null;
            if (browser is not null)
            {
                await browser.CloseAsync();
            }
        }
        finally
        {
            try
            {
                var playwright = _playwright;
                _playwright = null;
                playwright?.Dispose();
            }
            finally
            {
                await App.DisposeAsync();
            }
        }
    }
}

/// <summary>
/// Basisklasse for E2E-testklasser (fixture per klasse). Nullstiller
/// falsk Fiken, cache og datamappe før hver test, så testene er uavhengige av rekkefølgen.
/// Seed data i testen selv, før siden åpnes.
/// </summary>
public abstract class E2ETestBase : IAsyncLifetime, IClassFixture<PlaywrightFixture>
{
    protected E2ETestBase(PlaywrightFixture fixture)
    {
        Fixture = fixture;
    }

    protected PlaywrightFixture Fixture { get; }

    public virtual ValueTask InitializeAsync()
    {
        Fixture.Reset();
        return ValueTask.CompletedTask;
    }

    public virtual ValueTask DisposeAsync()
    {
        // Ingen test skal ha utløst utgående nettkall (de er blokkert, men skal heller ikke forsøkes).
        Assert.Empty(Fixture.App.BlockedRequests);
        // Ingen test skal ha utløst feil på serveren (f.eks. ubehandlede unntak i komponenter).
        Assert.Empty(Fixture.App.ServerErrors);
        return ValueTask.CompletedTask;
    }
}

/// <summary>En side i en egen nettleserkontekst, med hjelpere som venter på at Blazor er interaktiv.</summary>
public sealed class E2EPage : IAsyncDisposable
{
    private static readonly TimeSpan InteractiveTimeout = TimeSpan.FromSeconds(30);

    private readonly IBrowserContext _context;
    private readonly string _baseUrl;
    private readonly List<string> _consoleErrors = [];
    private readonly List<string> _pageErrors = [];

    public E2EPage(IBrowserContext context, IPage page, string baseUrl)
    {
        _context = context;
        Page = page;
        _baseUrl = baseUrl;
        page.Console += (_, message) =>
        {
            if (message.Type == "error")
            {
                lock (_consoleErrors)
                {
                    _consoleErrors.Add(message.Text);
                }
            }
        };
        // Ubehandlede JavaScript-unntak havner ikke i konsollen som «error», men som pageerror.
        page.PageError += (_, message) =>
        {
            lock (_consoleErrors)
            {
                _pageErrors.Add(message);
            }
        };
    }

    public IPage Page { get; }

    /// <summary>Feilmeldinger nettleseren har skrevet til konsollen, og ubehandlede JavaScript-unntak.</summary>
    public IReadOnlyList<string> ConsoleErrors
    {
        get
        {
            lock (_consoleErrors)
            {
                return [.. _consoleErrors, .. _pageErrors.Select(e => "Ubehandlet JavaScript-unntak: " + e)];
            }
        }
    }

    /// <summary>
    /// Sjekker at siden ikke viser noen feilgrense (siden eller layouten) eller Blazors feillinje,
    /// og at nettleseren ikke har logget konsollfeil eller ubehandlede JavaScript-unntak.
    /// </summary>
    public async Task AssertNoErrorsAsync()
    {
        await Assertions.Expect(Page.GetByText("Noe gikk galt")).ToHaveCountAsync(0);
        await Assertions.Expect(Page.Locator("#blazor-error-ui")).ToBeHiddenAsync();
        Assert.Empty(ConsoleErrors);
    }

    /// <summary>
    /// Navigerer til en sti (f.eks. <c>/budsjett</c>). Er siden interaktiv (InteractiveServer), venter den til
    /// Blazor-kretsen er oppe og første render fra serveren er brukt. Sidene prerendres først, så uten ventingen
    /// kan et klikk gå tapt. Statiske sider (som /Error) har ingen krets, og da er DOMContentLoaded nok.
    /// </summary>
    public async Task GotoAsync(string path)
    {
        var response = await Page.GotoAsync(_baseUrl + path, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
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
    /// Venter til Blazor Server-kretsen er oppe og har tatt over det prerendrede innholdet. Kontrollert mot
    /// blazor.web.js i .NET 11: <c>Blazor.disconnect</c> settes først etter at <c>start()</c> har lyktet
    /// (til forskjell fra <c>pauseCircuit</c> og <c>forceCloseConnection</c>, som settes før), så den viser at
    /// kretsen finnes. Prerendrede komponenter har markørkommentarer («Blazor:{...}») som fjernes når
    /// interaktiv render overtar, og først da har knappene hendelsesbehandlere. Feiler kretsen, logger Blazor
    /// «Failed to start the circuit» som konsollfeil, og da kastes en tydelig feil med en gang.
    /// </summary>
    public async Task WaitForInteractiveAsync()
    {
        var deadline = DateTime.UtcNow + InteractiveTimeout;
        while (DateTime.UtcNow < deadline)
        {
            if (await Page.EvaluateAsync<bool>(IsReadyScript))
            {
                return;
            }

            string? failure;
            lock (_consoleErrors)
            {
                failure = _consoleErrors.FirstOrDefault(m => m.Contains("Failed to start the circuit", StringComparison.OrdinalIgnoreCase));
            }

            if (failure is not null)
            {
                throw new InvalidOperationException($"Blazor-kretsen kunne ikke startes: {failure}");
            }

            await Task.Delay(50);
        }

        string errors;
        lock (_consoleErrors)
        {
            errors = _consoleErrors.Count == 0 ? "ingen" : string.Join(" | ", _consoleErrors);
        }

        throw new TimeoutException(
            $"Blazor-kretsen ble ikke interaktiv innen {InteractiveTimeout.TotalSeconds:0} s på {Page.Url}. Konsollfeil: {errors}.");
    }

    private const string IsReadyScript = """
        () => {
            if (typeof window.Blazor !== 'object' || typeof Blazor.disconnect !== 'function') { return false; }
            const walker = document.createTreeWalker(document, NodeFilter.SHOW_COMMENT);
            while (walker.nextNode()) {
                if (/^\s*Blazor:/.test(walker.currentNode.nodeValue)) { return false; }
            }
            return true;
        }
        """;

    public async ValueTask DisposeAsync()
    {
        await _context.CloseAsync();
    }
}
