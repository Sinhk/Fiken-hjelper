using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;

namespace FikenHjelper.Core.Fiken;

public sealed partial class FikenClient : IFikenPurchasingClient
{
    private static readonly HashSet<string> InboxStatuses = new(StringComparer.Ordinal) { "unused", "used", "all" };
    private static readonly HashSet<string> EhfStatuses = new(StringComparer.Ordinal) { "unprocessed", "used", "processed" };

    public async Task<IReadOnlyList<FikenInboxDocument>> GetInboxDocumentsAsync(
        string companySlug,
        string status = "unused",
        string? nameContains = null,
        CancellationToken ct = default)
    {
        ValidateSlug(companySlug);
        if (!InboxStatuses.Contains(status))
        {
            throw new ArgumentException($"Ugyldig innboksstatus '{status}'.", nameof(status));
        }

        var auth = await ResolveAuthAsync(null, ct);
        var path = $"{CompanyPath(companySlug)}/inbox?status={status}&sortBy={Uri.EscapeDataString("createdDate desc")}";
        if (!string.IsNullOrWhiteSpace(nameContains))
        {
            path += $"&name={Uri.EscapeDataString(nameContains.Trim())}";
        }

        return await GetAllPagesAsync<FikenInboxDocument>(path, auth, ct);
    }

    public Task<FikenInboxDocument> GetInboxDocumentAsync(string companySlug, long inboxDocumentId, CancellationToken ct = default)
    {
        ValidateSlug(companySlug);
        return GetSingleAsync<FikenInboxDocument>($"{CompanyPath(companySlug)}/inbox/{inboxDocumentId}", ct);
    }

    public async Task<IReadOnlyList<FikenEhfDocument>> GetEhfDocumentsAsync(
        string companySlug,
        string? status = "unprocessed",
        DateOnly? issueDateFrom = null,
        CancellationToken ct = default)
    {
        ValidateSlug(companySlug);
        if (status is not null && !EhfStatuses.Contains(status))
        {
            throw new ArgumentException($"Ugyldig EHF-status '{status}'.", nameof(status));
        }

        var auth = await ResolveAuthAsync(null, ct);
        var query = new List<string> { $"sortBy={Uri.EscapeDataString("createdDate desc")}" };
        if (status is not null)
        {
            query.Add($"status={status}");
        }

        if (issueDateFrom is { } from)
        {
            query.Add($"issueDateGe={from:yyyy-MM-dd}");
        }

        return await GetAllPagesAsync<FikenEhfDocument>($"{CompanyPath(companySlug)}/ehf?{string.Join('&', query)}", auth, ct);
    }

    public Task<FikenEhfDocument> GetEhfDocumentAsync(string companySlug, long ehfDocumentId, CancellationToken ct = default)
    {
        ValidateSlug(companySlug);
        return GetSingleAsync<FikenEhfDocument>($"{CompanyPath(companySlug)}/ehf/{ehfDocumentId}", ct);
    }

    public async Task<IReadOnlyList<FikenPurchase>> GetPurchasesAsync(
        string companySlug,
        long? contactId = null,
        DateOnly? dateFrom = null,
        DateOnly? dateTo = null,
        bool? paid = null,
        CancellationToken ct = default)
    {
        ValidateSlug(companySlug);
        var auth = await ResolveAuthAsync(null, ct);
        var query = new List<string> { $"sortBy={Uri.EscapeDataString("date desc")}" };
        if (contactId is { } id)
        {
            query.Add($"contactId={id}");
        }

        if (dateFrom is { } from)
        {
            query.Add($"dateGe={from:yyyy-MM-dd}");
        }

        if (dateTo is { } to)
        {
            query.Add($"dateLe={to:yyyy-MM-dd}");
        }

        if (paid is { } p)
        {
            query.Add($"paid={(p ? "true" : "false")}");
        }

        return await GetAllPagesAsync<FikenPurchase>($"{CompanyPath(companySlug)}/purchases?{string.Join('&', query)}", auth, ct);
    }

    public async Task<IReadOnlyList<FikenSale>> GetSalesAsync(
        string companySlug,
        bool? settled = null,
        DateOnly? dateFrom = null,
        long? contactId = null,
        DateOnly? dateTo = null,
        CancellationToken ct = default)
    {
        ValidateSlug(companySlug);
        var auth = await ResolveAuthAsync(null, ct);
        var query = new List<string>();
        if (settled is { } s)
        {
            query.Add($"settled={(s ? "true" : "false")}");
        }

        if (dateFrom is { } from)
        {
            query.Add($"dateGe={from:yyyy-MM-dd}");
        }

        if (dateTo is { } to)
        {
            query.Add($"dateLe={to:yyyy-MM-dd}");
        }

        if (contactId is { } cid)
        {
            query.Add($"contactId={cid}");
        }

        var path = $"{CompanyPath(companySlug)}/sales" + (query.Count > 0 ? "?" + string.Join('&', query) : "");
        return await GetAllPagesAsync<FikenSale>(path, auth, ct);
    }

    public Task<FikenTransaction> GetTransactionAsync(string companySlug, long transactionId, CancellationToken ct = default)
    {
        ValidateSlug(companySlug);
        return GetSingleAsync<FikenTransaction>($"{CompanyPath(companySlug)}/transactions/{transactionId}", ct);
    }

    public Task<FikenJournalEntry> GetJournalEntryAsync(string companySlug, long journalEntryId, CancellationToken ct = default)
    {
        ValidateSlug(companySlug);
        return GetSingleAsync<FikenJournalEntry>($"{CompanyPath(companySlug)}/journalEntries/{journalEntryId}", ct);
    }

    public Task<FikenPurchase> GetPurchaseAsync(string companySlug, long purchaseId, CancellationToken ct = default)
    {
        ValidateSlug(companySlug);
        return GetSingleAsync<FikenPurchase>($"{CompanyPath(companySlug)}/purchases/{purchaseId}", ct);
    }

    public Task<FikenSale> GetSaleAsync(string companySlug, long saleId, CancellationToken ct = default)
    {
        ValidateSlug(companySlug);
        return GetSingleAsync<FikenSale>($"{CompanyPath(companySlug)}/sales/{saleId}", ct);
    }

    public async Task<IReadOnlyList<FikenPurchaseDraft>> GetPurchaseDraftsAsync(string companySlug, CancellationToken ct = default)
    {
        ValidateSlug(companySlug);
        var auth = await ResolveAuthAsync(null, ct);
        return await GetAllPagesAsync<FikenPurchaseDraft>($"{CompanyPath(companySlug)}/purchases/drafts", auth, ct);
    }

    public async Task<CreatedResourceResult> CreatePurchaseDraftAsync(
        string companySlug,
        FikenPurchaseDraftRequest request,
        CancellationToken ct = default)
    {
        ValidateSlug(companySlug);
        ArgumentNullException.ThrowIfNull(request);
        if (request.Lines.Count == 0)
        {
            throw new ArgumentException("Kjøpsutkastet må ha minst én linje.", nameof(request));
        }

        var auth = await ResolveAuthAsync(null, ct);
        return await PostForLocationAsync($"{CompanyPath(companySlug)}/purchases/drafts", request, auth, ct);
    }

    public Task<CreatedResourceResult> AttachDocumentToPurchaseDraftAsync(
        string companySlug,
        long draftId,
        PurchaseDocumentSource source,
        CancellationToken ct = default)
    {
        ValidateSlug(companySlug);
        ArgumentNullException.ThrowIfNull(source);
        if (!source.IsValid)
        {
            throw new ArgumentException("Oppgi nøyaktig ett av innboksdokument eller EHF-dokument.", nameof(source));
        }

        var query = source.InboxDocumentId is { } inboxId
            ? $"inboxDocumentId={inboxId}"
            : $"ehfDocumentId={source.EhfDocumentId}";
        var path = $"{CompanyPath(companySlug)}/purchases/drafts/{draftId}/attachments?{query}";

        var boundary = $"fiken{Guid.NewGuid():N}";
        var bodyBytes = Encoding.ASCII.GetBytes($"--{boundary}--\r\n");

        return PostMultipartAttachmentAsync(path, boundary, bodyBytes, ct);
    }

    public Task<CreatedResourceResult> UploadAttachmentToPurchaseDraftAsync(
        string companySlug,
        long draftId,
        FikenUploadFile file,
        CancellationToken ct = default)
    {
        ValidateSlug(companySlug);
        if (draftId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(draftId), "draftId må være et positivt tall.");
        }

        ArgumentNullException.ThrowIfNull(file);
        if (string.IsNullOrWhiteSpace(file.FileName))
        {
            throw new ArgumentException("Filnavn mangler.", nameof(file));
        }

        if (string.IsNullOrWhiteSpace(file.ContentType))
        {
            throw new ArgumentException("Content-Type mangler.", nameof(file));
        }

        if (file.Content is null || file.Content.Length == 0)
        {
            throw new ArgumentException("Filinnholdet er tomt.", nameof(file));
        }

        var safeFileName = Path.GetFileName(file.FileName.Trim());
        if (string.IsNullOrWhiteSpace(safeFileName) || ContainsControlChars(safeFileName))
        {
            throw new ArgumentException("Ugyldig filnavn.", nameof(file));
        }

        var contentType = file.ContentType.Trim();
        if (ContainsControlChars(contentType))
        {
            throw new ArgumentException("Ugyldig Content-Type.", nameof(file));
        }

        var headerSafeFileName = safeFileName.Replace('"', '_').Replace('\\', '_');
        var boundary = $"fiken{Guid.NewGuid():N}";
        var bodyBytes = BuildMultipartFileBody(boundary, safeFileName, headerSafeFileName, contentType, file.Content);
        var path = $"{CompanyPath(companySlug)}/purchases/drafts/{draftId}/attachments";

        return PostMultipartAttachmentAsync(path, boundary, bodyBytes, ct);
    }

    private async Task<CreatedResourceResult> PostMultipartAttachmentAsync(
        string path,
        string boundary,
        byte[] bodyBytes,
        CancellationToken ct)
    {
        var auth = await ResolveAuthAsync(null, ct);
        var (response, _) = await SendWithOAuthRetryAsync(
            token =>
            {
                // Fiken krever multipart/form-data uten anførselstegn rundt boundary (ellers 400 "bad multipart" / 415),
                // så .NETs MultipartFormDataContent kan ikke brukes direkte.
                var content = new ByteArrayContent(bodyBytes);
                var contentType = new MediaTypeHeaderValue("multipart/form-data");
                contentType.Parameters.Add(new NameValueHeaderValue("boundary", boundary));
                content.Headers.ContentType = contentType;

                var req = new HttpRequestMessage(HttpMethod.Post, path)
                {
                    Content = content
                };
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                return req;
            },
            auth,
            ct);

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                throw await BuildApiExceptionAsync(response, ct);
            }

            return new CreatedResourceResult(null, response.Headers.Location);
        }
    }

    private static byte[] BuildMultipartFileBody(
        string boundary,
        string safeFileName,
        string headerSafeFileName,
        string contentType,
        byte[] fileBytes)
    {
        using var stream = new MemoryStream();
        var part1Header =
            $"--{boundary}\r\n" +
            "Content-Disposition: form-data; name=\"filename\"\r\n" +
            "Content-Type: text/plain; charset=utf-8\r\n" +
            "\r\n";
        stream.Write(Encoding.UTF8.GetBytes(part1Header));
        stream.Write(Encoding.UTF8.GetBytes(safeFileName));

        var part2Header =
            $"\r\n--{boundary}\r\n" +
            $"Content-Disposition: form-data; name=\"file\"; filename=\"{headerSafeFileName}\"\r\n" +
            $"Content-Type: {contentType}\r\n" +
            "\r\n";
        stream.Write(Encoding.UTF8.GetBytes(part2Header));
        stream.Write(fileBytes);
        stream.Write(Encoding.ASCII.GetBytes($"\r\n--{boundary}--\r\n"));
        return stream.ToArray();
    }

    private static bool ContainsControlChars(string value) =>
        value.IndexOfAny(['\r', '\n', '\0']) >= 0;

    public async Task<IReadOnlyList<FikenAccount>> GetAccountsAsync(string companySlug, string range, CancellationToken ct = default)
    {
        ValidateSlug(companySlug);
        ArgumentException.ThrowIfNullOrWhiteSpace(range);
        var auth = await ResolveAuthAsync(null, ct);
        return await GetAllPagesAsync<FikenAccount>(
            $"{CompanyPath(companySlug)}/accounts?range={Uri.EscapeDataString(range.Trim())}",
            auth,
            ct);
    }

    public Task<IReadOnlyList<FikenContact>> GetContactsAsync(
        string companySlug,
        string? name = null,
        string? organizationNumber = null,
        CancellationToken ct = default) =>
        GetContactsInternalAsync(companySlug, supplierOnly: false, name, organizationNumber, ct);

    public Task<IReadOnlyList<FikenContact>> GetSuppliersAsync(
        string companySlug,
        string? name = null,
        string? organizationNumber = null,
        CancellationToken ct = default) =>
        GetContactsInternalAsync(companySlug, supplierOnly: true, name, organizationNumber, ct);

    private async Task<IReadOnlyList<FikenContact>> GetContactsInternalAsync(
        string companySlug,
        bool supplierOnly,
        string? name,
        string? organizationNumber,
        CancellationToken ct)
    {
        ValidateSlug(companySlug);
        var auth = await ResolveAuthAsync(null, ct);
        var path = supplierOnly
            ? $"{CompanyPath(companySlug)}/contacts?supplier=true&inactive=false"
            : $"{CompanyPath(companySlug)}/contacts?inactive=false";

        if (!string.IsNullOrWhiteSpace(name))
        {
            path += $"&name={Uri.EscapeDataString(name.Trim())}";
        }

        if (!string.IsNullOrWhiteSpace(organizationNumber))
        {
            path += $"&organizationNumber={Uri.EscapeDataString(organizationNumber.Trim())}";
        }

        return await GetAllPagesAsync<FikenContact>(path, auth, ct);
    }

    public Task<FikenContact> GetContactAsync(string companySlug, long contactId, CancellationToken ct = default)
    {
        ValidateSlug(companySlug);
        return GetSingleAsync<FikenContact>($"{CompanyPath(companySlug)}/contacts/{contactId}", ct);
    }

    public async Task<FikenDownloadedFile> DownloadDocumentAsync(string documentUrl, long maxBytes, CancellationToken ct = default)
    {
        if (!IsTrustedFikenUrl(documentUrl, out var uri))
        {
            throw new FikenApiException(
                HttpStatusCode.BadRequest,
                "Dokumentadressen peker ikke til Fiken, så den lastes ikke ned med Fiken-innloggingen.");
        }

        var auth = await ResolveAuthAsync(null, ct);
        var (response, _) = await SendWithOAuthRetryAsync(
            token =>
            {
                var req = new HttpRequestMessage(HttpMethod.Get, uri);
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                return req;
            },
            auth,
            ct);

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                throw await BuildApiExceptionAsync(response, ct);
            }

            var length = response.Content.Headers.ContentLength;
            if (length > maxBytes)
            {
                throw new FikenApiException(
                    HttpStatusCode.RequestEntityTooLarge,
                    $"Dokumentet er for stort ({length / 1024} kB, grense {maxBytes / 1024} kB).");
            }

            var bytes = await response.Content.ReadAsByteArrayAsync(ct);
            if (bytes.LongLength > maxBytes)
            {
                throw new FikenApiException(
                    HttpStatusCode.RequestEntityTooLarge,
                    $"Dokumentet er for stort ({bytes.LongLength / 1024} kB, grense {maxBytes / 1024} kB).");
            }

            var contentType = response.Content.Headers.ContentType?.MediaType ?? "application/octet-stream";
            var fileName = response.Content.Headers.ContentDisposition?.FileNameStar
                ?? response.Content.Headers.ContentDisposition?.FileName?.Trim('"');
            return new FikenDownloadedFile(bytes, contentType, fileName);
        }
    }

    /// <summary>Bare https-adresser hos fiken.no (inkl. underdomener) regnes som trygge for bearer-token.</summary>
    public static bool IsTrustedFikenUrl(string? url, out Uri uri)
    {
        uri = null!;
        if (string.IsNullOrWhiteSpace(url)
            || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var parsed)
            || parsed.Scheme != Uri.UriSchemeHttps
            || !string.IsNullOrEmpty(parsed.UserInfo))
        {
            return false;
        }

        var host = parsed.IdnHost.ToLowerInvariant();
        if (host != "fiken.no" && !host.EndsWith(".fiken.no", StringComparison.Ordinal))
        {
            return false;
        }

        uri = parsed;
        return true;
    }

    private async Task<T> GetSingleAsync<T>(string path, CancellationToken ct)
    {
        var auth = await ResolveAuthAsync(null, ct);
        var (response, _) = await SendWithOAuthRetryAsync(
            token =>
            {
                var req = new HttpRequestMessage(HttpMethod.Get, path);
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                return req;
            },
            auth,
            ct);

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                throw await BuildApiExceptionAsync(response, ct);
            }

            return await response.Content.ReadFromJsonAsync<T>(JsonOptions, ct)
                ?? throw new FikenApiException(HttpStatusCode.BadGateway, "Tomt svar fra Fiken.");
        }
    }

    private static string CompanyPath(string companySlug) => $"companies/{Uri.EscapeDataString(companySlug)}";
}
