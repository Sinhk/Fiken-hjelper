using FikenHjelper.Core.Config;
using ModelContextProtocol;

namespace FikenHjelper.Mcp.Safety;

public sealed record ValidatedBankStatementFile(
    string FullPath,
    string FileName,
    string ContentType,
    byte[] Content);

/// <summary>
/// Validerer lokale kontoutskrifter (.csv eller .xlsx) før de leses for bankavstemming.
/// Bruker samme sikkerhetspolicy som <see cref="LocalAttachmentGuard"/> (absolutt sti, blokkerer
/// datamappen samt system- og hemmelighetsmapper, følger symlinks, håndhever
/// <see cref="McpSettings.AllowedUploadDirectories"/> og maks 10 MB).
/// </summary>
public sealed class LocalBankStatementGuard(McpSettings settings, ILocalConfigStore configStore)
{
    public const long MaxFileBytes = LocalFilePolicy.MaxFileBytes;

    private readonly LocalFilePolicy _policy = new(settings, configStore);

    private static readonly IReadOnlyDictionary<string, string> AllowedExtensions =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [".csv"] = "text/csv",
            [".xlsx"] = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"
        };

    private static readonly byte[] ZipMagic = [0x50, 0x4B, 0x03, 0x04];
    private static readonly byte[] PngMagic = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly byte[] JpegMagic = [0xFF, 0xD8, 0xFF];

    public bool TryRead(string rawPath, out ValidatedBankStatementFile? file, out string? error)
    {
        file = null;
        if (!_policy.TryValidateAndReadFile(
                rawPath,
                actionVerb: "leses",
                resolveExtension: ext => !string.IsNullOrEmpty(ext) && AllowedExtensions.TryGetValue(ext, out var ct) ? ct : null,
                validateContent: (content, contentType, extension) => ValidateContent(content, contentType, Path.GetFileName(rawPath.Trim()), extension),
                out var fullPath,
                out var contentType,
                out var bytes,
                out error))
        {
            if (error is not null && (error.Contains("mangler filendelse", StringComparison.Ordinal) || error.Contains("støttes ikke", StringComparison.Ordinal)))
            {
                error += " Støttede formater for kontoutskrift er CSV (.csv) og Excel (.xlsx).";
            }

            return false;
        }

        file = new ValidatedBankStatementFile(fullPath!, Path.GetFileName(fullPath!), contentType!, bytes!);
        return true;
    }

    public ValidatedBankStatementFile ReadOrThrow(string rawPath)
    {
        if (!TryRead(rawPath, out var file, out var error))
        {
            throw new McpException(error ?? "Ugyldig lokal kontoutskrift.");
        }

        return file!;
    }

    private static string? ValidateContent(ReadOnlySpan<byte> data, string contentType, string fileName, string extension)
    {
        if (contentType == "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet")
        {
            return data.StartsWith(ZipMagic)
                ? null
                : $"Innholdet i «{fileName}» stemmer ikke med filendelsen {extension} (ikke gyldig .xlsx/ZIP-fil).";
        }

        if (contentType == "text/csv")
        {
            // Tillat UTF-16 LE BOM (FF FE), ellers skal en CSV-tekstfil ikke inneholde NUL-bytes eller binærsignaturer.
            var isUtf16Le = data.Length >= 2 && data[0] == 0xFF && data[1] == 0xFE;
            if (!isUtf16Le && data.IndexOf((byte)0) >= 0)
            {
                return $"Innholdet i «{fileName}» ser ut til å være en binærfil, ikke en tekstbasert CSV-fil.";
            }

            if (data.StartsWith("%PDF-"u8) || data.StartsWith(ZipMagic) || data.StartsWith(PngMagic) || data.StartsWith(JpegMagic))
            {
                return $"Innholdet i «{fileName}» stemmer ikke med filendelsen {extension}.";
            }

            return null;
        }

        return $"Filtypen «{extension}» støttes ikke.";
    }
}
