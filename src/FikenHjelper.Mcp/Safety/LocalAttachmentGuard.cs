using System.Globalization;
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
    public const long MaxFileBytes = 10 * 1024 * 1024;

    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;

    private static readonly HashSet<string> BlockedSegments = new(StringComparer.OrdinalIgnoreCase)
    {
        ".ssh", ".gnupg", ".aws", ".azure", ".kube", ".git", ".docker", ".npm", ".nuget"
    };

    private static readonly HashSet<string> BlockedMicrosoftSubfolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "UserSecrets", "Credentials", "Protect", "Crypto"
    };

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

    public static string FormatSize(long bytes)
    {
        var nb = CultureInfo.GetCultureInfo("nb-NO");
        if (bytes < 1024)
        {
            return $"{bytes} B";
        }

        if (bytes < 1024 * 1024)
        {
            return $"{(bytes / 1024.0).ToString("0.#", nb)} kB";
        }

        return $"{(bytes / (1024.0 * 1024.0)).ToString("0.#", nb)} MB";
    }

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
        error = null;

        if (string.IsNullOrWhiteSpace(rawPath))
        {
            error = "Filsti mangler.";
            return false;
        }

        var trimmed = rawPath.Trim();
        if (trimmed.IndexOf('\0') >= 0)
        {
            error = "Ugyldig filsti.";
            return false;
        }

        if (trimmed.StartsWith(@"\\", StringComparison.Ordinal) || trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            error = "Nettverksstier (UNC) og enhetsstier støttes ikke av sikkerhetsgrunner. Lagre filen lokalt først.";
            return false;
        }

        if (!Path.IsPathFullyQualified(trimmed))
        {
            error = $"Filstien «{trimmed}» må være en fullstendig (absolutt) sti.";
            return false;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(trimmed);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = $"Ugyldig filsti «{trimmed}».";
            return false;
        }

        if (!IsPathAllowed(fullPath, out error))
        {
            return false;
        }

        try
        {
            if (!File.Exists(fullPath))
            {
                error = Directory.Exists(fullPath)
                    ? $"Stien «{fullPath}» peker til en mappe, ikke en fil."
                    : $"Fant ikke filen «{fullPath}».";
                return false;
            }

            var resolvedPath = ResolveFinalPath(fullPath);
            if (!string.Equals(resolvedPath, fullPath, PathComparison) && !IsPathAllowed(resolvedPath, out error))
            {
                return false;
            }

            var extension = Path.GetExtension(fullPath);
            if (string.IsNullOrEmpty(extension) || !AllowedExtensions.TryGetValue(extension, out var contentType))
            {
                error = string.IsNullOrEmpty(extension)
                    ? $"Filen «{Path.GetFileName(fullPath)}» mangler filendelse. Støttede formater er PDF, PNG, JPG/JPEG og GIF."
                    : $"Filtypen «{extension}» støttes ikke for «{Path.GetFileName(fullPath)}». Støttede formater er PDF, PNG, JPG/JPEG og GIF.";
                return false;
            }

            using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var declaredLength = stream.Length;
            if (declaredLength == 0)
            {
                error = $"Filen «{Path.GetFileName(fullPath)}» er tom (0 B).";
                return false;
            }

            if (declaredLength > MaxFileBytes)
            {
                error = $"Filen «{Path.GetFileName(fullPath)}» er for stor ({FormatSize(declaredLength)}, maks {FormatSize(MaxFileBytes)}).";
                return false;
            }

            var content = ReadUpToLimit(stream, MaxFileBytes);
            if (content is null)
            {
                error = $"Filen «{Path.GetFileName(fullPath)}» er for stor (maks {FormatSize(MaxFileBytes)}).";
                return false;
            }

            if (content.Length == 0)
            {
                error = $"Filen «{Path.GetFileName(fullPath)}» er tom (0 B).";
                return false;
            }

            var fileName = Path.GetFileName(fullPath);
            if (!MatchesMagicBytes(content, contentType))
            {
                error = $"Innholdet i «{fileName}» stemmer ikke med filendelsen {extension}.";
                return false;
            }

            var sha256 = Convert.ToHexString(SHA256.HashData(content));
            bytes = content;
            file = new ValidatedLocalFile(fullPath, fileName, contentType, content.LongLength, sha256);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            error = $"Har ikke lesetilgang til filen «{fullPath}».";
            return false;
        }
        catch (IOException ex)
        {
            error = $"Kunne ikke lese filen «{fullPath}»: {ex.Message}";
            return false;
        }
    }

    private bool IsPathAllowed(string candidatePath, out string? error)
    {
        error = null;
        var dataDir = TryNormalizeDirectory(configStore.DataDirectory);
        if (dataDir is not null && IsPathUnderDirectory(candidatePath, dataDir))
        {
            error = "Av sikkerhetsgrunner kan ikke filer lastes opp fra Fiken-hjelpers datamappe.";
            return false;
        }

        var configuredDirs = settings.ParsedAllowedUploadDirectories;
        if (configuredDirs.Count > 0)
        {
            foreach (var rawDir in configuredDirs)
            {
                var allowedDir = TryNormalizeDirectory(rawDir);
                if (allowedDir is not null && IsPathUnderDirectory(candidatePath, allowedDir))
                {
                    return true;
                }
            }

            error = $"Filstien «{candidatePath}» ligger utenfor mappene som er tillatt i Mcp__AllowedUploadDirectories.";
            return false;
        }

        if (HasBlockedSegment(candidatePath))
        {
            error = $"Av sikkerhetsgrunner kan ikke filer lastes opp fra system- eller hemmelighetsmapper («{candidatePath}»).";
            return false;
        }

        foreach (var systemDir in GetBlockedSystemDirectories())
        {
            if (IsPathUnderDirectory(candidatePath, systemDir))
            {
                error = $"Av sikkerhetsgrunner kan ikke filer lastes opp fra systemmapper («{candidatePath}»).";
                return false;
            }
        }

        return true;
    }

    private static bool HasBlockedSegment(string fullPath)
    {
        var root = Path.GetPathRoot(fullPath) ?? string.Empty;
        var relative = fullPath[root.Length..];
        var segments = relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);

        for (var i = 0; i < segments.Length; i++)
        {
            var segment = segments[i];
            if (BlockedSegments.Contains(segment))
            {
                return true;
            }

            if (string.Equals(segment, "Microsoft", StringComparison.OrdinalIgnoreCase)
                && i + 1 < segments.Length
                && BlockedMicrosoftSubfolders.Contains(segments[i + 1]))
            {
                return true;
            }
        }

        return false;
    }

    private static IEnumerable<string> GetBlockedSystemDirectories()
    {
        var folders = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
        };

        foreach (var folder in folders)
        {
            var normalized = TryNormalizeDirectory(folder);
            if (normalized is not null)
            {
                yield return normalized;
            }
        }

        if (!OperatingSystem.IsWindows())
        {
            foreach (var unixDir in new[] { "/etc", "/proc", "/sys", "/root" })
            {
                yield return unixDir;
            }
        }
    }

    private static string ResolveFinalPath(string fullPath)
    {
        var resolved = fullPath;
        for (var hop = 0; hop < 8; hop++)
        {
            var fileTarget = File.ResolveLinkTarget(resolved, returnFinalTarget: true);
            if (fileTarget is not null)
            {
                var next = Path.GetFullPath(fileTarget.FullName);
                if (!string.Equals(next, resolved, PathComparison))
                {
                    resolved = next;
                    continue;
                }
            }

            var updatedByParent = false;
            var parts = new Stack<string>();
            var current = resolved;
            while (!string.IsNullOrEmpty(current))
            {
                var parent = Path.GetDirectoryName(current);
                if (parent is null || Path.GetDirectoryName(parent) is null)
                {
                    break;
                }

                parts.Push(Path.GetFileName(current));
                var dirTarget = Directory.ResolveLinkTarget(parent, returnFinalTarget: true);
                if (dirTarget is not null)
                {
                    var combined = dirTarget.FullName;
                    while (parts.Count > 0)
                    {
                        combined = Path.Combine(combined, parts.Pop());
                    }

                    var next = Path.GetFullPath(combined);
                    if (!string.Equals(next, resolved, PathComparison))
                    {
                        resolved = next;
                        updatedByParent = true;
                        break;
                    }
                }

                current = parent;
            }

            if (!updatedByParent)
            {
                break;
            }
        }

        return resolved;
    }

    private static string? TryNormalizeDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var trimmed = path.Trim();
        if (!Path.IsPathFullyQualified(trimmed))
        {
            return null;
        }

        try
        {
            var full = Path.GetFullPath(trimmed);
            var root = Path.GetPathRoot(full);
            return string.Equals(full, root, PathComparison)
                ? full
                : full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static bool IsPathUnderDirectory(string candidatePath, string directoryPath)
    {
        var normalizedCandidate = candidatePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var root = Path.GetPathRoot(directoryPath);
        if (string.Equals(directoryPath, root, PathComparison))
        {
            return normalizedCandidate.StartsWith(directoryPath, PathComparison);
        }

        if (string.Equals(normalizedCandidate, directoryPath, PathComparison))
        {
            return true;
        }

        var prefix = directoryPath + Path.DirectorySeparatorChar;
        return normalizedCandidate.StartsWith(prefix, PathComparison);
    }

    private static byte[]? ReadUpToLimit(FileStream stream, long maxBytes)
    {
        var buffer = new byte[Math.Min((int)maxBytes + 1, 81920)];
        using var ms = new MemoryStream();
        long total = 0;
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            total += read;
            if (total > maxBytes)
            {
                return null;
            }

            ms.Write(buffer, 0, read);
        }

        return ms.ToArray();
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
