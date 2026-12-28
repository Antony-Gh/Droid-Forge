using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Xml.Linq;
using DroidForge.Application.Services;
using DroidForge.Core.Enums;
using DroidForge.Core.Results;
using DroidForge.Platform.Abstractions;
using Microsoft.Extensions.Logging;

namespace DroidForge.Infrastructure.Adb;

/// <summary>
/// Downloads official Google Android SDK Platform-Tools over HTTPS from <c>dl.google.com</c>,
/// verifies manifest byte size and cryptographic checksum (plus optional explicit SHA-256)
/// before staging, guards every ZIP entry against path traversal (Zip Slip), and atomically
/// swaps the verified <c>platform-tools</c> directory without overwriting on verification failure.
/// </summary>
public sealed class PlatformToolsDownloader : IPlatformToolsDownloader, IDisposable
{
    public const string OfficialRepositoryManifestUrl = "https://dl.google.com/android/repository/repository2-3.xml";
    public const string OfficialDownloadBaseUrl = "https://dl.google.com/android/repository/";
    public const long MaxArchiveSizeBytes = 256L * 1024 * 1024;

    private readonly IPlatformService _platformService;
    private readonly ILogger<PlatformToolsDownloader> _logger;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly string _manifestUrl;

    public PlatformToolsDownloader(
        IPlatformService platformService,
        ILogger<PlatformToolsDownloader> logger,
        HttpMessageHandler? httpMessageHandler = null,
        string manifestUrl = OfficialRepositoryManifestUrl)
    {
        _platformService = platformService ?? throw new ArgumentNullException(nameof(platformService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _manifestUrl = manifestUrl;

        if (httpMessageHandler is not null)
        {
            _httpClient = new HttpClient(httpMessageHandler, disposeHandler: false);
            _ownsHttpClient = true;
        }
        else
        {
            var handler = new HttpClientHandler
            {
                AllowAutoRedirect = false,
            };
            _httpClient = new HttpClient(handler, disposeHandler: true);
            _ownsHttpClient = true;
        }

        _httpClient.Timeout = TimeSpan.FromMinutes(3);
    }

    public string InstallDirectory => Path.Combine(_platformService.ApplicationDataDirectory, "tools", "platform-tools");

    public async Task<Result<PlatformToolsReleaseInfo>> FetchLatestManifestAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var xml = await _httpClient.GetStringAsync(_manifestUrl, cancellationToken).ConfigureAwait(false);
            return ParseManifestForHost(xml, _platformService.OperatingSystem);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not fetch official Android SDK Platform-Tools repository XML.");
            return Result<PlatformToolsReleaseInfo>.Failure(
                ErrorCode.ConnectionRefused,
                $"Could not retrieve official Google Platform-Tools catalog: {ex.Message}");
        }
    }

    public async Task<Result<PlatformToolsInstallResult>> DownloadAndInstallAsync(
        bool androidSdkLicenseAccepted,
        PlatformToolsReleaseInfo? expectedManifest = null,
        string? explicitExpectedSha256Hex = null,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!androidSdkLicenseAccepted)
        {
            return Result<PlatformToolsInstallResult>.Failure(
                ErrorCode.ConfirmationDeclined,
                "Explicit acceptance of the Android Software Development Kit License Agreement is required before downloading Platform-Tools.");
        }

        var manifest = expectedManifest;
        if (manifest is null)
        {
            progress?.Report("Fetching official Google Android SDK Platform-Tools catalog...");
            var manifestRes = await FetchLatestManifestAsync(cancellationToken).ConfigureAwait(false);
            if (!manifestRes.IsSuccess)
            {
                return Result<PlatformToolsInstallResult>.Failure(manifestRes.Error);
            }

            manifest = manifestRes.Value;
        }

        if (!Uri.TryCreate(manifest.DownloadUrl, UriKind.Absolute, out var downloadUri)
            || !string.Equals(downloadUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(downloadUri.Host, "dl.google.com", StringComparison.OrdinalIgnoreCase))
        {
            return Result<PlatformToolsInstallResult>.Failure(
                ErrorCode.ValidationFailed,
                $"Refused Platform-Tools download from untrusted endpoint '{manifest.DownloadUrl}'. Only HTTPS dl.google.com URLs are permitted.");
        }

        var toolsRoot = Path.Combine(_platformService.ApplicationDataDirectory, "tools");
        Directory.CreateDirectory(toolsRoot);

        var tempArchivePath = Path.Combine(toolsRoot, $"platform-tools-{Guid.NewGuid():N}.zip.tmp");
        var stagingRoot = Path.Combine(toolsRoot, $"platform-tools-staging-{Guid.NewGuid():N}");

        try
        {
            progress?.Report($"Downloading Platform-Tools r{manifest.Version} from dl.google.com...");
            using (var response = await _httpClient.GetAsync(downloadUri, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false))
            {
                if (!response.IsSuccessStatusCode)
                {
                    return Result<PlatformToolsInstallResult>.Failure(
                        ErrorCode.ConnectionRefused,
                        $"Official download endpoint returned HTTP {(int)response.StatusCode} ({response.ReasonPhrase}).");
                }

                await using var netStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                await using var fileStream = new FileStream(tempArchivePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);

                var expectedBytes = response.Content.Headers.ContentLength
                    ?? (manifest.ExpectedSizeBytes > 0 ? manifest.ExpectedSizeBytes : null);
                var buffer = new byte[81920];
                long totalRead = 0;
                long lastReportedBytes = -1;
                int lastReportedPercent = -1;
                int read;
                while ((read = await netStream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    totalRead += read;
                    if (totalRead > MaxArchiveSizeBytes)
                    {
                        return Result<PlatformToolsInstallResult>.Failure(
                            ErrorCode.VerificationFailed,
                            $"Downloaded archive exceeded maximum allowed size ({MaxArchiveSizeBytes:N0} bytes).");
                    }

                    await fileStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    if (expectedBytes is > 0)
                    {
                        var pct = (int)Math.Clamp((totalRead * 95L) / expectedBytes.Value, 0, 95);
                        if (pct != lastReportedPercent && (pct >= lastReportedPercent + 2 || totalRead == expectedBytes.Value))
                        {
                            lastReportedPercent = pct;
                            progress?.Report(
                                $"Downloading Platform-Tools r{manifest.Version}... {pct}% ({totalRead / (1024.0 * 1024.0):F1} / {expectedBytes.Value / (1024.0 * 1024.0):F1} MB)");
                        }
                    }
                    else if (totalRead - lastReportedBytes >= 512 * 1024)
                    {
                        lastReportedBytes = totalRead;
                        progress?.Report($"Downloading Platform-Tools r{manifest.Version}... ({totalRead / (1024.0 * 1024.0):F1} MB)");
                    }
                }

                await fileStream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            var actualSize = new FileInfo(tempArchivePath).Length;
            if (manifest.ExpectedSizeBytes > 0 && actualSize != manifest.ExpectedSizeBytes)
            {
                return Result<PlatformToolsInstallResult>.Failure(
                    ErrorCode.VerificationFailed,
                    $"Platform-Tools archive size mismatch: expected {manifest.ExpectedSizeBytes:N0} bytes, downloaded {actualSize:N0} bytes.");
            }

            progress?.Report("Verifying cryptographic checksum before extracting... 96%");
            var actualSha256Hex = await ComputeHashHexAsync(tempArchivePath, HashAlgorithmName.SHA256, cancellationToken).ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(explicitExpectedSha256Hex))
            {
                if (!string.Equals(actualSha256Hex, explicitExpectedSha256Hex.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return Result<PlatformToolsInstallResult>.Failure(
                        ErrorCode.VerificationFailed,
                        $"Platform-Tools SHA-256 verification failed: expected '{explicitExpectedSha256Hex}', actual '{actualSha256Hex}'. Existing tools were not modified.");
                }
            }

            if (!string.IsNullOrWhiteSpace(manifest.ExpectedChecksumHex))
            {
                var algo = manifest.ChecksumAlgorithm.Equals("sha256", StringComparison.OrdinalIgnoreCase)
                    ? HashAlgorithmName.SHA256
                    : HashAlgorithmName.SHA1;
                var actualManifestHash = algo == HashAlgorithmName.SHA256
                    ? actualSha256Hex
                    : await ComputeHashHexAsync(tempArchivePath, HashAlgorithmName.SHA1, cancellationToken).ConfigureAwait(false);

                if (!string.Equals(actualManifestHash, manifest.ExpectedChecksumHex.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return Result<PlatformToolsInstallResult>.Failure(
                        ErrorCode.VerificationFailed,
                        $"Platform-Tools {manifest.ChecksumAlgorithm.ToUpperInvariant()} checksum mismatch. Existing tools were not modified.");
                }
            }

            progress?.Report("Extracting verified Platform-Tools safely... 98%");
            Directory.CreateDirectory(stagingRoot);
            ExtractZipSafely(tempArchivePath, stagingRoot);

            var extractedPayloadDir = Path.Combine(stagingRoot, "platform-tools");
            if (!Directory.Exists(extractedPayloadDir))
            {
                extractedPayloadDir = stagingRoot;
            }

            var adbExeName = _platformService.GetExecutableFileName("adb");
            var fastbootExeName = _platformService.GetExecutableFileName("fastboot");
            var stagedAdb = Path.Combine(extractedPayloadDir, adbExeName);
            var stagedFastboot = Path.Combine(extractedPayloadDir, fastbootExeName);

            if (!File.Exists(stagedAdb) || !File.Exists(stagedFastboot))
            {
                return Result<PlatformToolsInstallResult>.Failure(
                    ErrorCode.VerificationFailed,
                    $"Verified archive did not contain expected executables ({adbExeName} and {fastbootExeName}).");
            }

            EnsureUnixExecutablePermissions(extractedPayloadDir, adbExeName, fastbootExeName);

            // Atomic swap after complete cryptographic and structural validation.
            var backupDir = InstallDirectory + $".bak-{Guid.NewGuid():N}";
            var hadPrevious = Directory.Exists(InstallDirectory);
            if (hadPrevious)
            {
                Directory.Move(InstallDirectory, backupDir);
            }

            try
            {
                Directory.Move(extractedPayloadDir, InstallDirectory);
                if (hadPrevious && Directory.Exists(backupDir))
                {
                    try { Directory.Delete(backupDir, recursive: true); } catch { }
                }
            }
            catch
            {
                if (hadPrevious && Directory.Exists(backupDir) && !Directory.Exists(InstallDirectory))
                {
                    Directory.Move(backupDir, InstallDirectory);
                }

                throw;
            }

            var installedAdb = Path.Combine(InstallDirectory, adbExeName);
            var installedFastboot = Path.Combine(InstallDirectory, fastbootExeName);

            _logger.LogInformation(
                "Installed verified Platform-Tools r{Version} (SHA-256: {Sha256}) into {Dir}.",
                manifest.Version,
                actualSha256Hex,
                InstallDirectory);

            return Result<PlatformToolsInstallResult>.Success(new PlatformToolsInstallResult(
                InstallDirectory,
                installedAdb,
                installedFastboot,
                actualSha256Hex,
                manifest.Version));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Platform-Tools installation failed.");
            return Result<PlatformToolsInstallResult>.Failure(
                ErrorCode.StorageError,
                $"Platform-Tools installation failed: {ex.Message}");
        }
        finally
        {
            try { if (File.Exists(tempArchivePath)) File.Delete(tempArchivePath); } catch { }
            try { if (Directory.Exists(stagingRoot)) Directory.Delete(stagingRoot, recursive: true); } catch { }
        }
    }

    public static Result<PlatformToolsReleaseInfo> ParseManifestForHost(string repositoryXml, OperatingSystemKind hostOs)
    {
        if (string.IsNullOrWhiteSpace(repositoryXml))
        {
            return Result<PlatformToolsReleaseInfo>.Failure(ErrorCode.MalformedOutput, "Google SDK repository XML was empty.");
        }

        var targetHostToken = hostOs switch
        {
            OperatingSystemKind.Windows => "windows",
            OperatingSystemKind.Linux => "linux",
            OperatingSystemKind.MacOS => "macosx",
            _ => "linux",
        };

        try
        {
            var doc = XDocument.Parse(repositoryXml, LoadOptions.None);
            var packages = doc.Descendants()
                .Where(e => e.Name.LocalName == "remotePackage"
                            && string.Equals((string?)e.Attribute("path"), "platform-tools", StringComparison.OrdinalIgnoreCase));

            foreach (var pkg in packages)
            {
                var revision = pkg.Elements().FirstOrDefault(e => e.Name.LocalName == "revision");
                var major = revision?.Elements().FirstOrDefault(e => e.Name.LocalName == "major")?.Value ?? "0";
                var minor = revision?.Elements().FirstOrDefault(e => e.Name.LocalName == "minor")?.Value ?? "0";
                var micro = revision?.Elements().FirstOrDefault(e => e.Name.LocalName == "micro")?.Value ?? "0";
                var version = $"{major}.{minor}.{micro}";

                var archives = pkg.Descendants().Where(e => e.Name.LocalName == "archive");
                foreach (var archive in archives)
                {
                    var hostEl = archive.Elements().FirstOrDefault(e => e.Name.LocalName == "host-os")?.Value;
                    if (!string.Equals(hostEl, targetHostToken, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var complete = archive.Elements().FirstOrDefault(e => e.Name.LocalName == "complete");
                    if (complete is null)
                    {
                        continue;
                    }

                    var sizeStr = complete.Elements().FirstOrDefault(e => e.Name.LocalName == "size")?.Value;
                    var checksumEl = complete.Elements().FirstOrDefault(e => e.Name.LocalName == "checksum");
                    var urlStr = complete.Elements().FirstOrDefault(e => e.Name.LocalName == "url")?.Value?.Trim();
                    if (string.IsNullOrWhiteSpace(urlStr))
                    {
                        continue;
                    }

                    var fullUrl = urlStr.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                        ? urlStr
                        : OfficialDownloadBaseUrl + urlStr.TrimStart('/');

                    var size = long.TryParse(sizeStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedSize)
                        ? parsedSize
                        : 0;
                    var checksumHex = checksumEl?.Value.Trim() ?? string.Empty;
                    var algo = checksumEl?.Attribute("type")?.Value.Trim() ?? "sha1";

                    return Result<PlatformToolsReleaseInfo>.Success(new PlatformToolsReleaseInfo(
                        version,
                        fullUrl,
                        size,
                        checksumHex,
                        algo));
                }
            }

            return Result<PlatformToolsReleaseInfo>.Failure(
                ErrorCode.MalformedOutput,
                $"No 'platform-tools' archive entry matched host OS '{targetHostToken}' in official Google catalog.");
        }
        catch (Exception ex)
        {
            return Result<PlatformToolsReleaseInfo>.Failure(ErrorCode.MalformedOutput, $"Malformed SDK repository XML: {ex.Message}");
        }
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }

    private static void ExtractZipSafely(string archivePath, string destinationRoot)
    {
        var fullRoot = Path.GetFullPath(destinationRoot);
        if (!fullRoot.EndsWith(Path.DirectorySeparatorChar))
        {
            fullRoot += Path.DirectorySeparatorChar;
        }

        using var archive = ZipFile.OpenRead(archivePath);
        foreach (var entry in archive.Entries)
        {
            var normalizedName = entry.FullName.Replace('/', Path.DirectorySeparatorChar);
            var targetPath = Path.GetFullPath(Path.Combine(fullRoot, normalizedName));
            if (!targetPath.StartsWith(fullRoot, StringComparison.Ordinal))
            {
                throw new InvalidDataException($"Archive contains unsafe path traversal entry '{entry.FullName}'.");
            }

            if (string.IsNullOrEmpty(entry.Name) || entry.FullName.EndsWith('/'))
            {
                Directory.CreateDirectory(targetPath);
                continue;
            }

            var parentDir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(parentDir))
            {
                Directory.CreateDirectory(parentDir);
            }

            entry.ExtractToFile(targetPath, overwrite: true);
        }
    }

    private static void EnsureUnixExecutablePermissions(string directory, params string[] fileNames)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        const UnixFileMode execMode =
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
            UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
            UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

        foreach (var name in fileNames)
        {
            var path = Path.Combine(directory, name);
            if (File.Exists(path))
            {
                File.SetUnixFileMode(path, execMode);
            }
        }
    }

    private static async Task<string> ComputeHashHexAsync(
        string filePath,
        HashAlgorithmName algorithm,
        CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        var hash = algorithm == HashAlgorithmName.SHA256
            ? await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false)
            : await SHA1.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
