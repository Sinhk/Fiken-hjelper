using System.Text;
using FikenHjelper.Core.Config;
using FikenHjelper.Mcp;
using FikenHjelper.Mcp.Safety;
using ModelContextProtocol;

namespace FikenHjelper.Tests;

public sealed class LocalAttachmentGuardTests : IDisposable
{
    private readonly string _rootDir = Path.Combine(Path.GetTempPath(), "fh-local-guard-" + Guid.NewGuid().ToString("N"));
    private readonly string _dataDir;
    private readonly string _uploadDir;

    public LocalAttachmentGuardTests()
    {
        _dataDir = Path.Combine(_rootDir, "data");
        _uploadDir = Path.Combine(_rootDir, "uploads");
        Directory.CreateDirectory(_dataDir);
        Directory.CreateDirectory(_uploadDir);
    }

    private LocalAttachmentGuard CreateGuard(string? allowedUploadDirectories = null)
    {
        var store = new LocalConfigStore(new AppSettingsDefaults(), _dataDir);
        var settings = new McpSettings { AllowedUploadDirectories = allowedUploadDirectories };
        return new LocalAttachmentGuard(settings, store);
    }

    private string WriteBytes(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static byte[] ValidPdfBytes() => "%PDF-1.4\n1 0 obj\n<<>>\nendobj\n"u8.ToArray();
    private static byte[] ValidPngBytes() => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00];
    private static byte[] ValidJpegBytes() => [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10];
    private static byte[] ValidGifBytes() => "GIF89a\x01\x00\x01\x00"u8.ToArray();

    [Fact]
    public void TryInspect_AcceptsValidPdfPngJpgAndGif()
    {
        var guard = CreateGuard();
        var cases = new[]
        {
            (Path.Combine(_uploadDir, "faktura.pdf"), ValidPdfBytes(), "application/pdf"),
            (Path.Combine(_uploadDir, "bilde.png"), ValidPngBytes(), "image/png"),
            (Path.Combine(_uploadDir, "foto.jpg"), ValidJpegBytes(), "image/jpeg"),
            (Path.Combine(_uploadDir, "foto.JPEG"), ValidJpegBytes(), "image/jpeg"),
            (Path.Combine(_uploadDir, "kvittering.gif"), ValidGifBytes(), "image/gif")
        };

        foreach (var (path, bytes, expectedMime) in cases)
        {
            WriteBytes(path, bytes);
            var ok = guard.TryInspect(path, out var file, out var error);
            Assert.True(ok, $"{path}: {error}");
            Assert.NotNull(file);
            Assert.Equal(Path.GetFullPath(path), file!.FullPath);
            Assert.Equal(Path.GetFileName(path), file.FileName);
            Assert.Equal(expectedMime, file.ContentType);
            Assert.Equal(bytes.LongLength, file.SizeBytes);
            Assert.False(string.IsNullOrWhiteSpace(file.Sha256Hex));
        }
    }

    [Fact]
    public void TryInspect_AllowsAntigravityScratchAndRejectsUnsupportedOrSpoofedOrEmptyOrOversized()
    {
        var guard = CreateGuard();

        var scratchFile = WriteBytes(
            Path.Combine(_rootDir, ".gemini", "antigravity", "brain", "conv-1", "scratch", "gmail_kvittering.pdf"),
            ValidPdfBytes());
        Assert.True(guard.TryInspect(scratchFile, out _, out var scratchError), scratchError);

        var txtFile = WriteBytes(Path.Combine(_uploadDir, "notat.txt"), "hei"u8.ToArray());
        Assert.False(guard.TryInspect(txtFile, out _, out var txtError));
        Assert.Contains("støttes ikke", txtError);

        var spoofedPdf = WriteBytes(Path.Combine(_uploadDir, "fake.pdf"), "{\"not\":\"pdf\"}"u8.ToArray());
        Assert.False(guard.TryInspect(spoofedPdf, out _, out var spoofError));
        Assert.Contains("stemmer ikke med filendelsen", spoofError);

        var spoofedJpg = WriteBytes(Path.Combine(_uploadDir, "fake.jpg"), ValidPngBytes());
        Assert.False(guard.TryInspect(spoofedJpg, out _, out var jpgError));
        Assert.Contains("stemmer ikke med filendelsen", jpgError);

        var emptyPdf = WriteBytes(Path.Combine(_uploadDir, "empty.pdf"), []);
        Assert.False(guard.TryInspect(emptyPdf, out _, out var emptyError));
        Assert.Contains("tom", emptyError);

        var bigPath = Path.Combine(_uploadDir, "too-big.pdf");
        using (var fs = new FileStream(bigPath, FileMode.Create, FileAccess.Write))
        {
            fs.Write(ValidPdfBytes());
            fs.SetLength(LocalAttachmentGuard.MaxFileBytes + 1);
        }

        Assert.False(guard.TryInspect(bigPath, out _, out var bigError));
        Assert.Contains("for stor", bigError);
    }

    [Fact]
    public void TryInspect_RejectsRelativeMissingDataDirAndSecretSegments()
    {
        var guard = CreateGuard();

        Assert.False(guard.TryInspect("relative/file.pdf", out _, out var relError));
        Assert.Contains("fullstendig", relError);

        Assert.False(guard.TryInspect(Path.Combine(_uploadDir, "finnes-ikke.pdf"), out _, out var missingError));
        Assert.Contains("Fant ikke filen", missingError);

        var inDataDir = WriteBytes(Path.Combine(_dataDir, "secret.pdf"), ValidPdfBytes());
        Assert.False(guard.TryInspect(inDataDir, out _, out var dataError));
        Assert.Contains("datamappe", dataError);

        var inSsh = WriteBytes(Path.Combine(_rootDir, ".ssh", "key.pdf"), ValidPdfBytes());
        Assert.False(guard.TryInspect(inSsh, out _, out var sshError));
        Assert.Contains("system- eller hemmelighetsmapper", sshError);

        var inGit = WriteBytes(Path.Combine(_rootDir, ".git", "obj.pdf"), ValidPdfBytes());
        Assert.False(guard.TryInspect(inGit, out _, out var gitError));
        Assert.Contains("system- eller hemmelighetsmapper", gitError);

        var inUserSecrets = WriteBytes(Path.Combine(_rootDir, "Microsoft", "UserSecrets", "sec.pdf"), ValidPdfBytes());
        Assert.False(guard.TryInspect(inUserSecrets, out _, out var secretError));
        Assert.Contains("system- eller hemmelighetsmapper", secretError);
    }

    [Fact]
    public void TryInspect_WithAllowedUploadDirectories_EnforcesPrefixBoundaryAndBlocksDataDir()
    {
        var siblingDir = Path.Combine(_rootDir, "uploads-other");
        var allowedFile = WriteBytes(Path.Combine(_uploadDir, "ok.pdf"), ValidPdfBytes());
        var siblingFile = WriteBytes(Path.Combine(siblingDir, "nope.pdf"), ValidPdfBytes());

        var guard = CreateGuard(_uploadDir);
        Assert.True(guard.TryInspect(allowedFile, out _, out var okError), okError);
        Assert.False(guard.TryInspect(siblingFile, out _, out var siblingError));
        Assert.Contains("Mcp__AllowedUploadDirectories", siblingError);

        // DataDirectory blokkeres selv om den skulle ligge inni eller eksplisitt i AllowedUploadDirectories.
        var dataFile = WriteBytes(Path.Combine(_dataDir, "leak.pdf"), ValidPdfBytes());
        var guardWithDataDir = CreateGuard($"{_uploadDir}{Path.PathSeparator}{_dataDir}");
        Assert.False(guardWithDataDir.TryInspect(dataFile, out _, out var dataError));
        Assert.Contains("datamappe", dataError);
    }

    [Fact]
    public async Task ReadVerifiedAsync_DetectsModifiedOrDeletedFile()
    {
        var guard = CreateGuard();
        var path = WriteBytes(Path.Combine(_uploadDir, "kvittering.pdf"), ValidPdfBytes());
        var inspected = guard.InspectOrThrow(path);

        var verified = await guard.ReadVerifiedAsync(inspected, TestContext.Current.CancellationToken);
        Assert.Equal("kvittering.pdf", verified.FileName);
        Assert.Equal("application/pdf", verified.ContentType);

        File.WriteAllBytes(path, Encoding.UTF8.GetBytes("%PDF-1.4\nmodified"));
        var changedEx = await Assert.ThrowsAsync<McpException>(() =>
            guard.ReadVerifiedAsync(inspected, TestContext.Current.CancellationToken));
        Assert.Contains("endret siden forhåndsvisningen", changedEx.Message);

        var attachChangedEx = await Assert.ThrowsAsync<McpException>(() =>
            guard.ReadVerifiedAsync(inspected, TestContext.Current.CancellationToken, sincePreview: false));
        Assert.Contains("endret siden den ble kontrollert", attachChangedEx.Message);

        File.Delete(path);
        var deletedEx = await Assert.ThrowsAsync<McpException>(() =>
            guard.ReadVerifiedAsync(inspected, TestContext.Current.CancellationToken));
        Assert.Contains("Fant ikke filen", deletedEx.Message);
    }

    [Fact]
    public void TryInspect_RejectsUncAndDevicePaths_AndAllowsFilesOpenForReadWrite()
    {
        var guard = CreateGuard();

        Assert.False(guard.TryInspect(@"\\evil.example\share\kvittering.pdf", out _, out var uncError));
        Assert.Contains("Nettverksstier (UNC)", uncError);

        Assert.False(guard.TryInspect(@"\\?\C:\temp\kvittering.pdf", out _, out var deviceError));
        Assert.Contains("Nettverksstier (UNC)", deviceError);

        var openPath = WriteBytes(Path.Combine(_uploadDir, "aapen.pdf"), ValidPdfBytes());
        using var openHandle = new FileStream(openPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        Assert.True(guard.TryInspect(openPath, out var inspected, out var openError), openError);
        Assert.NotNull(inspected);
    }

    public void Dispose()
    {
        if (Directory.Exists(_rootDir))
        {
            Directory.Delete(_rootDir, recursive: true);
        }
    }
}
