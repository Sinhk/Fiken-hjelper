using System.Collections.Concurrent;
using System.Text.Json;
using FikenHjelper.Core.Budgeting;
using FikenHjelper.Core.Fiken;
using FikenHjelper.Core.Grants;
using FikenHjelper.Core.MinSpeiding;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace FikenHjelper.E2ETests.Infrastructure;

/// <summary>
/// Starter hele Fiken-hjelper i prosessen på ekte Kestrel (tilfeldig ledig port, bare http) med
/// <see cref="FakeFikenClient"/> i stedet for ekte Fiken og en egen midlertidig datamappe.
/// Nettleseren (Playwright) snakker med <see cref="BaseUrl"/>.
///
/// «Tilkoblet» til Fiken oppnås med in-memory-konfigurasjon: <c>Fiken:ApiToken</c> (falsk verdi) og
/// <c>Fiken:CompanySlug</c> brukes som standardverdier i <c>LocalConfigStore</c> når config.json mangler,
/// så <c>IsFikenConfigured</c> blir sann og foretaket er valgt uten endringer i appkoden.
/// </summary>
public sealed class FikenHjelperAppFactory : WebApplicationFactory<Program>
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly Lock _startLock = new();
    private readonly ConcurrentQueue<string> _blocked = new();
    private readonly ConcurrentQueue<string> _serverErrors = new();
    private bool _started;

    public FikenHjelperAppFactory()
    {
        DataDirectory = Path.Combine(Path.GetTempPath(), "fiken-hjelper-e2e-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(DataDirectory);
        UseKestrel(0);
    }

    /// <summary>Den falske Fiken-klienten appen bruker. Endre dataene før siden åpnes.</summary>
    public FakeFikenClient Fiken { get; } = new();

    /// <summary>Falsk Min speiding: gir et arrangement med syntetiske deltakere uten nettverkskall.</summary>
    public FakeMinSpeidingClient MinSpeiding { get; } = new();

    /// <summary>Midlertidig datamappe for denne fabrikken (slettes ved Dispose).</summary>
    public string DataDirectory { get; }

    /// <summary>Adressen serveren lytter på, f.eks. <c>http://127.0.0.1:41234</c>. Starter serveren ved første bruk.</summary>
    public string BaseUrl
    {
        get
        {
            EnsureStarted();
            var addresses = Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()?.Addresses
                ?? throw new InvalidOperationException("Serveren oppgir ingen adresser.");
            return addresses.First().TrimEnd('/');
        }
    }

    /// <summary>Skriver en JSON-fil i datamappen (f.eks. <c>budgets.json</c>). Må gjøres før første forespørsel.</summary>
    public void SeedDataFile<T>(string fileName, T content)
    {
        File.WriteAllText(Path.Combine(DataDirectory, fileName), JsonSerializer.Serialize(content, JsonOptions));
    }

    /// <summary>Lagrer budsjetter i datamappen med appens egen lagring (budgets.json), så formatet alltid stemmer.</summary>
    public Task SeedBudgetsAsync(BudgetData budgets) => new JsonBudgetStore(DataDirectory).SaveAsync(budgets);

    /// <summary>Lagrer tilskudd i datamappen med appens egen lagring (grants.json).</summary>
    public Task SeedGrantsAsync(GrantData grants) => new JsonGrantStore(DataDirectory).SaveAsync(grants);

    /// <summary>
    /// Feil (loggnivå Error eller verre) som appen har logget, f.eks. ubehandlede unntak i komponenter.
    /// Skal være tom i tester som ikke venter feil.
    /// </summary>
    public IReadOnlyList<string> ServerErrors => _serverErrors.ToArray();

    /// <summary>Utgående HTTP-kall fra appen (som er blokkert). Skal være tom i alle tester.</summary>
    public IReadOnlyList<string> BlockedRequests => _blocked.ToArray();

    /// <summary>
    /// Nullstiller alt testene kan ha endret: den falske klienten, Fiken-cachen og datafilene
    /// (alt i datamappen unntatt <c>dp-keys/</c>, som appen trenger for kryptering av antiforgery og kretsen).
    /// </summary>
    public void Reset()
    {
        Fiken.Reset();
        MinSpeiding.Reset();
        if (_started)
        {
            Services.GetRequiredService<FikenDataCache>().Clear();
        }

        // Låsfilene holdes åpne av appens fildeling (rate limit) og er uten testdata, så de beholdes.
        foreach (var file in Directory.EnumerateFiles(DataDirectory)
            .Where(f => !f.EndsWith(".lock", StringComparison.OrdinalIgnoreCase)))
        {
            File.Delete(file);
        }

        foreach (var directory in Directory.EnumerateDirectories(DataDirectory)
            .Where(d => !string.Equals(Path.GetFileName(d), "dp-keys", StringComparison.Ordinal)))
        {
            Directory.Delete(directory, recursive: true);
        }

        _blocked.Clear();
        _serverErrors.Clear();
    }

    /// <summary>Starter serveren hvis den ikke allerede kjører.</summary>
    public void EnsureStarted()
    {
        lock (_startLock)
        {
            if (_started)
            {
                return;
            }

            StartServer();
            _started = true;
        }
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        // Bare http: ingen https-port, så UseHttpsRedirection har ingenting å omdirigere til.
        builder.UseSetting("URLS", "http://127.0.0.1:0");
        // UseSetting (ikke ConfigureAppConfiguration): Program.cs leser FikenHjelper:DataDirectory mens
        // tjenestene registreres, før fabrikkens konfigurasjonskall er brukt.
        builder.UseSetting("Fiken:CompanySlug", FakeFikenClient.DefaultSlug);
        builder.UseSetting("Fiken:ApiToken", "falsk-token-for-e2e");
        builder.UseSetting("FikenHjelper:DataDirectory", DataDirectory);
        // Aldri eksporter telemetri fra testene, selv om miljøet har et OTLP-endepunkt.
        builder.UseSetting("OTEL_EXPORTER_OTLP_ENDPOINT", "");
        builder.UseSetting("OTEL_SDK_DISABLED", "true");
        // Overstyr det som ellers kunne komme fra user-secrets (Development laster dem): ingen OAuth-klient
        // og Min speiding-adressen peker ingen steder.
        builder.UseSetting("Fiken:ClientId", "");
        builder.UseSetting("Fiken:ClientSecret", "");
        builder.UseSetting("MinSpeiding:BaseUrl", "http://127.0.0.1:9/blokkert");
        // Foretakssperren (#59) skal tillate det falske foretaket, uansett hva user-secrets på maskinen sier.
        builder.UseSetting("Fiken:AllowedCompanySlugs", FakeFikenClient.DefaultSlug);

        builder.ConfigureLogging(logging => logging.AddProvider(new ErrorCollectingLoggerProvider(_serverErrors)));

        builder.ConfigureTestServices(services =>
        {
            // Siste registrering vinner. IFikenPurchasingClient hentes fra IFikenClient i AddFikenApiClient,
            // men registreres eksplisitt for å være uavhengig av det.
            services.AddSingleton(Fiken);
            services.AddSingleton<IFikenClient>(sp => sp.GetRequiredService<FakeFikenClient>());
            // Overstyrer den typede HttpClient-registreringen (AddHttpClient<IMinSpeidingClient, MinSpeidingClient>).
            services.AddSingleton(MinSpeiding);
            services.AddSingleton<IMinSpeidingClient>(sp => sp.GetRequiredService<FakeMinSpeidingClient>());
            services.AddTransient<IFikenPurchasingClient>(sp => sp.GetRequiredService<FakeFikenClient>());

            // Ingen utgående nett: alle HttpClient-er får en handler som kaster og husker kallet.
            services.ConfigureHttpClientDefaults(http =>
                http.ConfigurePrimaryHttpMessageHandler(() => new BlockingHandler(_blocked)));
        });
    }

    public override async ValueTask DisposeAsync()
    {
        try
        {
            await base.DisposeAsync();
        }
        finally
        {
            DeleteDataDirectory();
        }

        GC.SuppressFinalize(this);
    }

    protected override void Dispose(bool disposing)
    {
        try
        {
            base.Dispose(disposing);
        }
        finally
        {
            if (disposing)
            {
                DeleteDataDirectory();
            }
        }
    }

    private void DeleteDataDirectory()
    {
        try
        {
            Directory.Delete(DataDirectory, recursive: true);
        }
        catch (DirectoryNotFoundException)
        {
        }
        catch (IOException)
        {
            // Best effort: midlertidige filer i temp-mappen kan ryddes av operativsystemet.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private sealed class BlockingHandler(ConcurrentQueue<string> blocked) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            blocked.Enqueue($"{request.Method} {request.RequestUri}");
            throw new HttpRequestException($"Utgående HTTP er blokkert i E2E-tester: {request.Method} {request.RequestUri}");
        }
    }

    private sealed class ErrorCollectingLoggerProvider(ConcurrentQueue<string> errors) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new CollectingLogger(categoryName, errors);

        public void Dispose()
        {
        }

        private sealed class CollectingLogger(string category, ConcurrentQueue<string> errors) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (IsEnabled(logLevel) && IsError(logLevel))
                {
                    errors.Enqueue($"{category}: {formatter(state, exception)} {exception}".Trim());
                }
            }

            /// <summary>
            /// Error og verre, pluss unntak som feilgrensen (<c>ErrorBoundary</c>/<c>PageErrorBoundary</c>) fanger:
            /// de logges bare som Warning (hendelse 100, «Unhandled exception rendering component»).
            /// Andre advarsler (DataProtection, render mode for seksjoner m.fl.) er støy og telles ikke.
            /// </summary>
            private bool IsError(LogLevel logLevel) =>
                logLevel >= LogLevel.Error
                || category == "Microsoft.AspNetCore.Components.Web.ErrorBoundary";
        }
    }
}
