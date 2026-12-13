using System.Net;

namespace FikenHjelper.Core.Fiken;

/// <summary>
/// Foretakene denne prosessen har lov til å bruke i Fiken. Tom liste betyr ingen begrensning.
/// Brukes på maskiner som bare skal nå testforetaket. OAuth gir tilgang til alle foretakene til brukeren,
/// så begrensningen må ligge i appen.
/// </summary>
public sealed class FikenCompanyAllowList
{
    public static FikenCompanyAllowList Unrestricted { get; } = new(null);

    private readonly HashSet<string> _slugs;

    /// <param name="commaSeparatedSlugs">Kommaseparerte foretak (slug), f.eks. fra <c>Fiken:AllowedCompanySlugs</c>.</param>
    public FikenCompanyAllowList(string? commaSeparatedSlugs)
    {
        _slugs = new HashSet<string>(
            (commaSeparatedSlugs ?? string.Empty)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            StringComparer.OrdinalIgnoreCase);
    }

    public bool IsRestricted => _slugs.Count > 0;

    public IReadOnlyCollection<string> Slugs => _slugs;

    public bool Allows(string companySlug) => !IsRestricted || _slugs.Contains(companySlug);
}

/// <summary>
/// Stopper kall til <c>companies/{slug}/…</c> når foretaket ikke står i <see cref="FikenCompanyAllowList"/>.
/// Listen over foretak (<c>GET companies</c>) slippes gjennom, så innstillingssiden kan vise foretakene.
/// </summary>
public sealed class FikenCompanyGuardHandler(FikenCompanyAllowList allowList) : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var slug = TryGetCompanySlug(request.RequestUri);
        if (slug is not null && !allowList.Allows(slug))
        {
            throw new FikenApiException(
                HttpStatusCode.Forbidden,
                $"Foretaket «{slug}» er sperret på denne maskinen. Tillatte foretak: {string.Join(", ", allowList.Slugs)}. "
                + "Velg et tillatt foretak i Innstillinger (eller i Mcp__CompanySlug for MCP-serveren), eller endre Fiken:AllowedCompanySlugs.");
        }

        return base.SendAsync(request, cancellationToken);
    }

    internal static string? TryGetCompanySlug(Uri? uri)
    {
        if (uri is null || !uri.IsAbsoluteUri)
        {
            return null;
        }

        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var index = Array.FindIndex(segments, s => s.Equals("companies", StringComparison.OrdinalIgnoreCase));
        return index >= 0 && index + 1 < segments.Length
            ? Uri.UnescapeDataString(segments[index + 1])
            : null;
    }
}
