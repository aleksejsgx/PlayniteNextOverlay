using System;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace PlayniteGameOverlay
{
    public sealed class UpdateCheckResult
    {
        public bool Success { get; set; }
        public bool IsUpdateAvailable { get; set; }
        public bool IsSimulated { get; set; }
        public string CurrentVersion { get; set; }
        public string LatestVersion { get; set; }
        public string ReleaseUrl { get; set; }
        public string PackageUrl { get; set; }
        public string PackageFileName { get; set; }
        public bool HasPackage => !string.IsNullOrWhiteSpace(PackageUrl);
        public DateTime CheckedAtUtc { get; set; }
        public string Error { get; set; }
    }

    /// <summary>
    /// Checks GitHub Releases for a newer version of Playnite Next Overlay and downloads .pext packages for 1-click updates.
    /// Caches real results for 24 hours so startup stays fast and offline-safe.
    /// </summary>
    public sealed class UpdateChecker
    {
        public const string LatestReleaseApiUrl = "https://api.github.com/repos/aleksejsgx/PlayniteNextOverlay/releases/latest";
        public const string ExpectedAddonId = "PlayniteNextOverlay_fc70f846-3640-46f0-9f86-5f0b991ca4aa";
        public static readonly TimeSpan CacheTtl = TimeSpan.FromHours(24);
        private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(6);
        private static readonly TimeSpan DownloadTimeout = TimeSpan.FromSeconds(45);
        private const string CacheFileName = "update-cache.json";
        private const string UpdatesFolderName = "updates";
        private static readonly Regex VersionInFileNameRegex = new Regex(@"_(\d+\.\d+(?:\.\d+){0,2})\.pext$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly string[] ForbiddenDlls = { "Playnite.SDK.dll", "Playnite.dll", "Playnite.Common.dll" };

        private readonly string _cacheDirectory;
        private readonly string _cachePath;
        private readonly string _apiUrl;

        private sealed class CacheEntry
        {
            public string LatestVersion { get; set; }
            public string ReleaseUrl { get; set; }
            public string PackageUrl { get; set; }
            public string PackageFileName { get; set; }
            public DateTime CheckedAtUtc { get; set; }
        }

        public UpdateChecker(string cacheDirectory, string apiUrl = LatestReleaseApiUrl)
        {
            _cacheDirectory = cacheDirectory;
            if (!string.IsNullOrWhiteSpace(cacheDirectory))
            {
                _cachePath = Path.Combine(cacheDirectory, CacheFileName);
            }
            _apiUrl = string.IsNullOrWhiteSpace(apiUrl) ? LatestReleaseApiUrl : apiUrl;
        }

        public async Task<UpdateCheckResult> CheckAsync(
            bool force = false,
            string currentVersionOverride = null,
            bool simulateBannerFromLatest = false)
        {
            string currentVer = string.IsNullOrWhiteSpace(currentVersionOverride)
                ? AppVersion.Version
                : currentVersionOverride.Trim();

            CacheEntry cached = (!simulateBannerFromLatest && currentVersionOverride == null)
                ? LoadCache()
                : null;

            try
            {
                if (!force && currentVersionOverride == null && !simulateBannerFromLatest)
                {
                    if (cached != null &&
                        !string.IsNullOrWhiteSpace(cached.LatestVersion) &&
                        (DateTime.UtcNow - cached.CheckedAtUtc) < CacheTtl)
                    {
                        return new UpdateCheckResult
                        {
                            Success = true,
                            IsUpdateAvailable = IsNewerVersion(cached.LatestVersion, currentVer),
                            IsSimulated = false,
                            CurrentVersion = currentVer,
                            LatestVersion = cached.LatestVersion,
                            ReleaseUrl = string.IsNullOrWhiteSpace(cached.ReleaseUrl) ? AppVersion.ReleasesUrl : cached.ReleaseUrl,
                            PackageUrl = IsAllowedPackageUrl(cached.PackageUrl) ? cached.PackageUrl : null,
                            PackageFileName = SanitizeFileName(cached.PackageFileName),
                            CheckedAtUtc = cached.CheckedAtUtc
                        };
                    }
                }

                // Ensure TLS 1.2 is enabled on .NET Framework 4.6.2 (required by GitHub API).
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;

                string json;
                using (var client = new HttpClient { Timeout = RequestTimeout })
                {
                    client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", $"PlayniteNextOverlay/{currentVer}");
                    client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/vnd.github+json");
                    json = await client.GetStringAsync(_apiUrl).ConfigureAwait(false);
                }

                string latestTag = null;
                string releaseUrl = AppVersion.ReleasesUrl;
                string packageUrl = null;
                string packageFileName = null;

                using (JsonDocument doc = JsonDocument.Parse(json))
                {
                    JsonElement root = doc.RootElement;
                    if (root.TryGetProperty("tag_name", out JsonElement tagEl) && tagEl.ValueKind == JsonValueKind.String)
                        latestTag = NormalizeVersionString(tagEl.GetString());
                    if (root.TryGetProperty("html_url", out JsonElement urlEl) && urlEl.ValueKind == JsonValueKind.String)
                    {
                        string parsedUrl = urlEl.GetString();
                        if (!string.IsNullOrWhiteSpace(parsedUrl))
                            releaseUrl = parsedUrl;
                    }

                    if (root.TryGetProperty("assets", out JsonElement assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
                    {
                        string fallbackUrl = null;
                        string fallbackName = null;

                        foreach (JsonElement asset in assetsEl.EnumerateArray())
                        {
                            string name = null;
                            string dlUrl = null;
                            if (asset.TryGetProperty("name", out JsonElement nameEl) && nameEl.ValueKind == JsonValueKind.String)
                                name = nameEl.GetString();
                            if (asset.TryGetProperty("browser_download_url", out JsonElement dlEl) && dlEl.ValueKind == JsonValueKind.String)
                                dlUrl = dlEl.GetString();

                            if (string.IsNullOrWhiteSpace(name) || !name.EndsWith(".pext", StringComparison.OrdinalIgnoreCase))
                                continue;
                            if (!IsAllowedPackageUrl(dlUrl))
                                continue;

                            string safeName = SanitizeFileName(name);
                            if (name.IndexOf("PlayniteNextOverlay", StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                packageUrl = dlUrl;
                                packageFileName = safeName;
                                break;
                            }
                            if (fallbackUrl == null)
                            {
                                fallbackUrl = dlUrl;
                                fallbackName = safeName;
                            }
                        }

                        if (packageUrl == null && fallbackUrl != null)
                        {
                            packageUrl = fallbackUrl;
                            packageFileName = fallbackName;
                        }
                    }
                }

                if (string.IsNullOrWhiteSpace(latestTag))
                {
                    return new UpdateCheckResult
                    {
                        Success = false,
                        CurrentVersion = currentVer,
                        ReleaseUrl = AppVersion.ReleasesUrl,
                        CheckedAtUtc = DateTime.UtcNow,
                        Error = "No tag_name in GitHub response"
                    };
                }

                DateTime now = DateTime.UtcNow;
                if (!simulateBannerFromLatest && currentVersionOverride == null)
                {
                    SaveCache(new CacheEntry
                    {
                        LatestVersion = latestTag,
                        ReleaseUrl = releaseUrl,
                        PackageUrl = packageUrl,
                        PackageFileName = packageFileName,
                        CheckedAtUtc = now
                    });
                }

                bool available = simulateBannerFromLatest
                    ? !string.IsNullOrWhiteSpace(latestTag)
                    : IsNewerVersion(latestTag, currentVer);

                return new UpdateCheckResult
                {
                    Success = true,
                    IsUpdateAvailable = available,
                    IsSimulated = simulateBannerFromLatest,
                    CurrentVersion = currentVer,
                    LatestVersion = latestTag,
                    ReleaseUrl = releaseUrl,
                    PackageUrl = packageUrl,
                    PackageFileName = packageFileName,
                    CheckedAtUtc = now
                };
            }
            catch (Exception ex)
            {
                if (!force &&
                    cached != null &&
                    !string.IsNullOrWhiteSpace(cached.LatestVersion) &&
                    IsNewerVersion(cached.LatestVersion, currentVer))
                {
                    return new UpdateCheckResult
                    {
                        Success = true,
                        IsUpdateAvailable = true,
                        IsSimulated = false,
                        CurrentVersion = currentVer,
                        LatestVersion = cached.LatestVersion,
                        ReleaseUrl = string.IsNullOrWhiteSpace(cached.ReleaseUrl) ? AppVersion.ReleasesUrl : cached.ReleaseUrl,
                        PackageUrl = IsAllowedPackageUrl(cached.PackageUrl) ? cached.PackageUrl : null,
                        PackageFileName = SanitizeFileName(cached.PackageFileName),
                        CheckedAtUtc = cached.CheckedAtUtc,
                        Error = ex.Message
                    };
                }

                return new UpdateCheckResult
                {
                    Success = false,
                    IsUpdateAvailable = false,
                    IsSimulated = simulateBannerFromLatest,
                    CurrentVersion = currentVer,
                    ReleaseUrl = AppVersion.ReleasesUrl,
                    CheckedAtUtc = DateTime.UtcNow,
                    Error = ex.Message
                };
            }
        }

        public static bool IsAllowedPackageUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url))
                return false;
            Uri uri;
            if (!Uri.TryCreate(url, UriKind.Absolute, out uri))
                return false;
            if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                return false;
            string host = uri.Host;
            return host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
                || host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase)
                || host.EndsWith(".github.com", StringComparison.OrdinalIgnoreCase);
        }

        public async Task<string> DownloadPackageAsync(UpdateCheckResult updateInfo)
        {
            if (updateInfo == null || !IsAllowedPackageUrl(updateInfo.PackageUrl))
                throw new InvalidOperationException("Invalid or untrusted update package URL.");

            string updatesDir = GetUpdatesDirectory();
            if (!Directory.Exists(updatesDir))
                Directory.CreateDirectory(updatesDir);

            string safeFileName = SanitizeFileName(updateInfo.PackageFileName);
            if (string.IsNullOrWhiteSpace(safeFileName) || !safeFileName.EndsWith(".pext", StringComparison.OrdinalIgnoreCase))
            {
                string ver = NormalizeVersionString(updateInfo.LatestVersion);
                safeFileName = string.IsNullOrWhiteSpace(ver)
                    ? "PlayniteNextOverlay_update.pext"
                    : $"PlayniteNextOverlay_{ver}.pext";
            }

            string targetPath = Path.Combine(updatesDir, safeFileName);
            string partPath = targetPath + ".part";

            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;

            try
            {
                if (File.Exists(partPath))
                    File.Delete(partPath);

                using (var client = new HttpClient { Timeout = DownloadTimeout })
                {
                    client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", $"PlayniteNextOverlay/{AppVersion.Version}");
                    using (var response = await client.GetAsync(updateInfo.PackageUrl, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false))
                    {
                        response.EnsureSuccessStatusCode();
                        using (var source = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                        using (var dest = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None))
                        {
                            await source.CopyToAsync(dest).ConfigureAwait(false);
                        }
                    }
                }

                ValidatePextPackage(partPath);

                if (File.Exists(targetPath))
                    File.Delete(targetPath);
                File.Move(partPath, targetPath);

                return targetPath;
            }
            catch
            {
                TryDeleteFile(partPath);
                throw;
            }
        }

        public void CleanupOldPackages(string currentVersion = null)
        {
            try
            {
                string updatesDir = GetUpdatesDirectory();
                if (!Directory.Exists(updatesDir))
                    return;

                string currentVer = string.IsNullOrWhiteSpace(currentVersion)
                    ? AppVersion.Version
                    : currentVersion.Trim();
                DateTime nowUtc = DateTime.UtcNow;

                foreach (string partFile in Directory.GetFiles(updatesDir, "*.part"))
                {
                    try
                    {
                        if ((nowUtc - File.GetLastWriteTimeUtc(partFile)) > TimeSpan.FromHours(1))
                            TryDeleteFile(partFile);
                    }
                    catch
                    {
                    }
                }

                foreach (string pextFile in Directory.GetFiles(updatesDir, "*.pext"))
                {
                    try
                    {
                        bool tooOld = (nowUtc - File.GetLastWriteTimeUtc(pextFile)) > TimeSpan.FromDays(7);
                        string pkgVer = ReadPackageVersion(pextFile);
                        bool notNewer = !string.IsNullOrWhiteSpace(pkgVer) && !IsNewerVersion(pkgVer, currentVer);

                        if (tooOld || notNewer)
                            TryDeleteFile(pextFile);
                    }
                    catch
                    {
                    }
                }
            }
            catch
            {
            }
        }

        private string GetUpdatesDirectory()
        {
            string baseDir = string.IsNullOrWhiteSpace(_cacheDirectory) ? Path.GetTempPath() : _cacheDirectory;
            return Path.Combine(baseDir, UpdatesFolderName);
        }

        private static string SanitizeFileName(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return null;
            string fileName = Path.GetFileName(name.Trim());
            return string.IsNullOrWhiteSpace(fileName) ? null : fileName;
        }

        private static void ValidatePextPackage(string packagePath)
        {
            using (ZipArchive zip = ZipFile.OpenRead(packagePath))
            {
                ZipArchiveEntry manifestEntry = null;
                foreach (ZipArchiveEntry entry in zip.Entries)
                {
                    string entryName = entry.Name;
                    foreach (string forbidden in ForbiddenDlls)
                    {
                        if (string.Equals(entryName, forbidden, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException($"Package contains forbidden dependency: {entryName}");
                    }

                    if (manifestEntry == null && string.Equals(entry.FullName, "extension.yaml", StringComparison.OrdinalIgnoreCase))
                        manifestEntry = entry;
                }

                if (manifestEntry == null)
                    throw new InvalidDataException("Package is missing extension.yaml.");

                string id = null;
                string versionText = null;
                using (Stream stream = manifestEntry.Open())
                using (var reader = new StreamReader(stream))
                {
                    string line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        string trimmed = line.Trim();
                        if (trimmed.StartsWith("Id:", StringComparison.OrdinalIgnoreCase))
                            id = trimmed.Substring(3).Trim();
                        else if (trimmed.StartsWith("Version:", StringComparison.OrdinalIgnoreCase))
                            versionText = trimmed.Substring(8).Trim();
                    }
                }

                if (!string.Equals(id, ExpectedAddonId, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Unexpected extension Id in package: '{id ?? ""}'.");

                Version parsedVersion;
                if (!TryParseVersion(versionText, out parsedVersion))
                    throw new InvalidDataException($"Invalid extension Version in package: '{versionText ?? ""}'.");
            }
        }

        private static string ReadPackageVersion(string packagePath)
        {
            try
            {
                using (ZipArchive zip = ZipFile.OpenRead(packagePath))
                {
                    foreach (ZipArchiveEntry entry in zip.Entries)
                    {
                        if (!string.Equals(entry.FullName, "extension.yaml", StringComparison.OrdinalIgnoreCase))
                            continue;

                        using (Stream stream = entry.Open())
                        using (var reader = new StreamReader(stream))
                        {
                            string line;
                            while ((line = reader.ReadLine()) != null)
                            {
                                string trimmed = line.Trim();
                                if (trimmed.StartsWith("Version:", StringComparison.OrdinalIgnoreCase))
                                    return NormalizeVersionString(trimmed.Substring(8).Trim());
                            }
                        }
                    }
                }
            }
            catch
            {
            }

            Match match = VersionInFileNameRegex.Match(Path.GetFileName(packagePath));
            return match.Success ? NormalizeVersionString(match.Groups[1].Value) : null;
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                    File.Delete(path);
            }
            catch
            {
            }
        }

        public static string NormalizeVersionString(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return string.Empty;

            string s = text.Trim();
            if (s.StartsWith("v", StringComparison.OrdinalIgnoreCase))
                s = s.Substring(1);
            int plusIdx = s.IndexOf('+');
            if (plusIdx >= 0)
                s = s.Substring(0, plusIdx);
            int dashIdx = s.IndexOf('-');
            if (dashIdx >= 0)
                s = s.Substring(0, dashIdx);
            return s.Trim();
        }

        public static bool TryParseVersion(string text, out Version version)
        {
            version = null;
            string clean = NormalizeVersionString(text);
            if (string.IsNullOrWhiteSpace(clean))
                return false;

            if (!Version.TryParse(clean, out Version parsed))
                return false;

            // Normalize 2-part versions (e.g. 1.2 -> 1.2.0) and ignore unset Revision (-1).
            int build = parsed.Build < 0 ? 0 : parsed.Build;
            int rev = parsed.Revision < 0 ? 0 : parsed.Revision;
            version = new Version(parsed.Major, parsed.Minor, build, rev);
            return true;
        }

        public static bool IsNewerVersion(string remoteTag, string currentVersion)
        {
            if (!TryParseVersion(remoteTag, out Version remote))
                return false;
            if (!TryParseVersion(currentVersion, out Version current))
                return false;
            return remote > current;
        }

        private CacheEntry LoadCache()
        {
            try
            {
                if (string.IsNullOrEmpty(_cachePath) || !File.Exists(_cachePath))
                    return null;

                string json = File.ReadAllText(_cachePath);
                return JsonSerializer.Deserialize<CacheEntry>(json);
            }
            catch
            {
                return null;
            }
        }

        private void SaveCache(CacheEntry entry)
        {
            try
            {
                if (string.IsNullOrEmpty(_cachePath))
                    return;

                string dir = Path.GetDirectoryName(_cachePath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);

                string json = JsonSerializer.Serialize(entry);
                File.WriteAllText(_cachePath, json);
            }
            catch
            {
            }
        }
    }
}
