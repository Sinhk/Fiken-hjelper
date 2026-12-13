using System.ComponentModel;
using FikenHjelper.Mcp.Services;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace FikenHjelper.Mcp.Safety;

public sealed record WriteDecision(bool Allowed, string Reason);

/// <summary>Skjema for bekreftelsesdialogen (MCP elicitation) som vises direkte til brukeren.</summary>
public sealed class ConfirmationForm
{
    [Description("Kryss av for å bekrefte")]
    public bool Bekreft { get; set; }
}

/// <summary>
/// Skrivevern:
/// 1. Kjøps- og salgsfakturautkast kan bare opprettes i testforetak, eller i foretak brukeren eksplisitt har tillatt med
///    <c>Mcp__AllowDraftsForCompany</c>. Standard for kretsens ekte regnskap er derfor kun lesing.
/// 2. Hvis klienten støtter elicitation, må brukeren bekrefte i en dialog fra serveren (ikke via modellen),
///    så innhold i bilag eller kundedata ikke kan lure modellen til å opprette utkast. I ekte foretak kreves dette, med mindre
///    brukeren har valgt <c>Mcp__AllowDraftsWithoutElicitation=true</c> og stoler på klientens godkjenning av verktøykall.
/// </summary>
public sealed class WriteGuard(
    McpSettings settings,
    FikenContextService context,
    TimeProvider? time = null,
    ILogger<WriteGuard>? logger = null)
{
    private const string AntigravityClientName = "antigravity-client";

    /// <summary>
    /// Terskel for å skille Antigravitys umiddelbare klientavbrudd (0–1 ms uten dialog)
    /// fra at en bruker faktisk ser og avviser en bekreftelsesdialog.
    /// </summary>
    internal static readonly TimeSpan InstantAutoCancelThreshold = TimeSpan.FromMilliseconds(250);

    private readonly TimeProvider _time = time ?? TimeProvider.System;

    private static bool IsAntigravityClient(McpServer server) =>
        string.Equals(server.ClientInfo?.Name, AntigravityClientName, StringComparison.OrdinalIgnoreCase);
    public static WriteDecision Decide(ActiveCompany company, IReadOnlySet<string> allowList)
    {
        if (company.Found && company.IsTestCompany)
        {
            return new WriteDecision(true, "Testforetak: kjøps- og salgsfakturautkast kan opprettes.");
        }

        if (allowList.Contains(company.Slug))
        {
            return new WriteDecision(true, $"Foretaket {company.Slug} er tillatt i Mcp__AllowDraftsForCompany: kjøps- og salgsfakturautkast kan opprettes.");
        }

        return new WriteDecision(
            false,
            $"Kun lesing: «{company.Name ?? company.Slug}» er ikke et testforetak. For å tillate utkast her må brukeren selv sette " +
            $"miljøvariabelen Mcp__AllowDraftsForCompany={company.Slug} i MCP-klientens konfigurasjon og starte serveren på nytt.");
    }

    public async Task<WriteDecision> CheckAsync(CancellationToken ct)
    {
        var company = await context.GetActiveCompanyAsync(ct);
        return Decide(company, settings.AllowedDraftCompanies);
    }

    public async Task EnsureAllowedAsync(CancellationToken ct)
    {
        var decision = await CheckAsync(ct);
        if (!decision.Allowed)
        {
            throw new McpException(decision.Reason);
        }
    }

    /// <summary>Sjekker skrivevernet og ber brukeren bekrefte <paramref name="message"/> direkte.</summary>
    public async Task EnsureAllowedAndConfirmedAsync(McpServer? server, string message, CancellationToken ct)
    {
        var company = await context.GetActiveCompanyAsync(ct);
        var decision = Decide(company, settings.AllowedDraftCompanies);
        if (!decision.Allowed)
        {
            throw new McpException(decision.Reason);
        }

        // Bare skjema-elicitation kan vise bekreftelsesdialogen. En klient med bare URL-elicitation behandles som uten.
        if (server?.ClientCapabilities?.Elicitation?.Form is not null)
        {
            var start = _time.GetUtcNow();
            var result = await server.ElicitAsync<ConfirmationForm>(message, cancellationToken: ct);
            var elapsed = _time.GetUtcNow() - start;

            if (result.IsAccepted && result.Content?.Bekreft == true)
            {
                if (IsAntigravityClient(server))
                {
                    logger?.LogInformation("antigravity-client bekreftet utkast via elicitation.");
                }

                return;
            }

            // antigravity-client annonserer elicitation.form, men returnerer {"action":"cancel"} på 0-1 ms uten dialog.
            // Ved å måle responstiden oppdages det automatisk hvis fremtidige versjoner viser en ekte dialog.
            var isInstantAntigravityAutoCancel =
                IsAntigravityClient(server) &&
                string.Equals(result.Action, "cancel", StringComparison.OrdinalIgnoreCase) &&
                elapsed < InstantAutoCancelThreshold;

            if (!isInstantAntigravityAutoCancel)
            {
                throw new McpException(
                    "Brukeren bekreftet ikke i dialogen. Ingenting er opprettet i Fiken. " +
                    "Stopp og spør brukeren i chatten før du kjører forhåndsvisning eller opprettelse på nytt.");
            }

            logger?.LogWarning(
                "antigravity-client avbrøt elicitation på {ElapsedMs:F0} ms uten dialog; faller tilbake til håndtering uten elicitation.",
                elapsed.TotalMilliseconds);
        }

        if (company.IsTestCompany || settings.AllowDraftsWithoutElicitation)
        {
            return;
        }

        throw new McpException(
            "MCP-klienten støtter ikke bekreftelsesdialog (elicitation), og dette er ikke et testforetak. " +
            "Ingenting er opprettet i Fiken. Stopp og spør brukeren før du kjører verktøy på nytt: " +
            "utkastet kan opprettes i Fiken, i en klient med elicitation, eller ved at brukeren selv setter " +
            "Mcp__AllowDraftsWithoutElicitation=true for å stole på klientens godkjenning av verktøykall.");
    }
}
