using System.Security.Cryptography;
using FikenHjelper.Core.Config;
using FikenHjelper.Core.Fiken;
using ModelContextProtocol;

namespace FikenHjelper.Mcp.Safety;

public sealed record ValidatedLocalFile(
    string FullPath,
    string FileName,
    string ContentType,
    long SizeBytes,
    string Sha256Hex);

/// <summary>
/// Validerer lokale filer før de vises i forhåndsvisning eller lastes opp til Fiken:
/// krever absolutt sti, blokkerer datamappen samt system- og hemmelighetsmapper (eller håndhever
/// <see cref="McpSettings.AllowedUploadDirectories"/>), følger symlinks inn i policy-sjekk,
/// kontrollerer filendelse + magic bytes + størrelse (maks 10 MB), og verifiserer SHA-256 før opplasting.
/// </summary>
public sealed class LocalAttachmentGuard(McpSettings settings, ILocalConfigStore configStore)
{
    public const long MaxFileBytes = LocalFilePolicy.MaxFileBytes;

    private readonly LocalFilePolicy _policy = new(settings, configStore);

    private static readonly IReadOnlyDictionary<string, string> AllowedExtensions =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [".pdf"] = "application/pdf",
            [".png"] = "image/png",
            [".jpg"] = "image/jpeg",
            [".jpeg"] = "image/jpeg",
            [".gif"] = "image/gif"
        };

    public bool TryInspect(string rawPath, out ValidatedLocalFile? file, out string? error) =>
        TryInspectInternal(rawPath, out file, out _, out error);

    public ValidatedLocalFile InspectOrThrow(string rawPath)
    {
        if (!TryInspect(rawPath, out var file, out var error))
        {
            throw new McpException(error ?? "Ugyldig lokal fil.");
        }

        return file!;
    }

    public Task<FikenUploadFile> ReadVerifiedAsync(
        ValidatedLocalFile expected,
        CancellationToken ct = default,
        bool sincePreview = true)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ct.ThrowIfCancellationRequested();

        if (!TryInspectInternal(expected.FullPath, out var current, out var bytes, out var error))
        {
            throw new McpException($"Kan ikke laste opp lokal fil «{expected.FileName}»: {error}");
        }

        if (!string.Equals(current!.Sha256Hex, expected.Sha256Hex, StringComparison.OrdinalIgnoreCase))
        {
            var msg = sincePreview
                ? $"Den lokale filen «{expected.FileName}» ({expected.FullPath}) er endret siden forhåndsvisningen. Kjør forhåndsvisningen på nytt før opplasting."
                : $"Den lokale filen «{expected.FileName}» ({expected.FullPath}) er endret siden den ble kontrollert. Prøv på nytt.";
            throw new McpException(msg);
        }

        return Task.FromResult(new FikenUploadFile(current.FileName, current.ContentType, bytes!));
    }

    public static string FormatSize(long bytes) => LocalFilePolicy.FormatSize(bytes);

    public static string FormatLabel(ValidatedLocalFile file) =>
        $"lokal fil «{file.FileName}» ({FormatSize(file.SizeBytes)}, {file.FullPath})";

    private bool TryInspectInternal(
        string rawPath,
        out ValidatedLocalFile? file,
        out byte[]? bytes,
        out string? error)
    {
        file = null;
        bytes = null;

        if (!_policy.TryValidateAndReadFile(
                rawPath,
                actionVerb: "lastes opp",
                resolveExtension: ext => !string.IsNullOrEmpty(ext) && AllowedExtensions.TryGetValue(ext, out var ct) ? ct : null,
                validateContent: (content, contentType, extension) => MatchesMagicBytes(content, contentType)
                    ? null
                    : $"Innholdet i «{Path.GetFileName(rawPath.Trim())}» stemmer ikke med filendelsen {extension}.",
                out var fullPath,
                out var contentType,
                out var content,
                out error))
        {
            if (error is not null && (error.Contains("mangler filendelse", StringComparison.Ordinal) || error.Contains("støttes ikke", StringComparison.Ordinal)))
            {
                error += " Støttede formater er PDF, PNG, JPG/JPEG og GIF.";
            }

            return false;
        }

        var fileName = Path.GetFileName(fullPath!);
        var sha256 = Convert.ToHexString(SHA256.HashData(content!));
        bytes = content;
        file = new ValidatedLocalFile(fullPath!, fileName, contentType!, content!.LongLength, sha256);
        return true;
    }

    private static readonly byte[] PngMagic = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly byte[] JpegMagic = [0xFF, 0xD8, 0xFF];

    private static bool MatchesMagicBytes(ReadOnlySpan<byte> data, string contentType) => contentType switch
    {
        "application/pdf" => data.StartsWith("%PDF-"u8),
        "image/png" => data.StartsWith(PngMagic),
        "image/jpeg" => data.StartsWith(JpegMagic),
        "image/gif" => data.StartsWith("GIF87a"u8) || data.StartsWith("GIF89a"u8),
        _ => false
    };
}
