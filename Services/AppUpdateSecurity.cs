using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Journal.Services;

/// <summary>
/// Jot 自动更新的安全校验、镜像解析、版本筛选与安全解压纯函数集合。
/// 与参考项目保持同等的安全边界，便于无头测试全面覆盖。
/// </summary>
public static partial class AppUpdateSecurity
{
    public const string GitHubOwner = "met-tk";
    public const string GitHubRepo = "Jot";
    public const string ReleasesPagePrefix = "/" + GitHubOwner + "/" + GitHubRepo + "/releases";
    public const string ReleasesApiUrl = "https://api.github.com/repos/" + GitHubOwner + "/" + GitHubRepo + "/releases?per_page=30";
    public const string ReleasesManifestName = "Jot-updates.json";
    public const string ReleasesManifestUrl = "https://github.com" + ReleasesPagePrefix + "/latest/download/" + ReleasesManifestName;

    public static readonly IReadOnlyList<string> BuiltInMirrors = Array.AsReadOnly(new[]
    {
        "https://hk.gh-proxy.org",
        "https://ghproxy.icu",
        "https://fastfile.asfd.cn",
        "https://gh.monlor.com",
        "https://github.ihnic.com",
        "https://github.880824.xyz",
        "https://gh-proxy.gdpicp.top",
        "https://git.yylx.win"
    });

    public static readonly IReadOnlyList<string> MirrorHubListUrls = Array.AsReadOnly(new[]
    {
        "https://cdn.jsdelivr.net/gh/mihsian77/MirrorHub@main/active-nodes.json",
        "https://fastly.jsdelivr.net/gh/mihsian77/MirrorHub@main/active-nodes.json",
        "https://gcore.jsdelivr.net/gh/mihsian77/MirrorHub@main/active-nodes.json"
    });

    private static readonly HashSet<string> TrustedJsDelivrHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "cdn.jsdelivr.net",
        "fastly.jsdelivr.net",
        "gcore.jsdelivr.net"
    };

    private const string TrustedJsDelivrPath = "/gh/mihsian77/MirrorHub@main/active-nodes.json";

    private static readonly HashSet<string> SecondLevelSuffixes = new(StringComparer.OrdinalIgnoreCase)
    {
        "com.cn", "net.cn", "org.cn", "gov.cn", "edu.cn",
        "co.uk", "eu.org", "nyc.mn", "dpdns.org", "xx.kg"
    };

    private static readonly string[] ReservedHostSuffixes =
    {
        ".local", ".internal", ".localhost", ".lan", ".home", ".arpa"
    };

    public const int MaxReleasesJsonBytes = 2 * 1024 * 1024;
    public const int MaxChecksumsBytes = 256 * 1024;
    public const int MaxMirrorListBytes = 64 * 1024;
    public const long MaxUpdateAssetBytes = 512L * 1024L * 1024L;
    public const int MaxRedirects = 5;
    public const int MirrorConsensusCount = 2;
    public const int MirrorConcurrency = 4;
    public const int MaxDynamicMirrors = 12;
    public const int MaxDownloadMirrors = 10;

    [GeneratedRegex(@"^v?(\d+)\.(\d+)\.(\d+)$", RegexOptions.CultureInvariant)]
    private static partial Regex SemverRegex();

    [GeneratedRegex(@"^(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z]{2,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex PublicDomainRegex();

    [GeneratedRegex(@"^[0-9a-fA-F]{64}$", RegexOptions.CultureInvariant)]
    private static partial Regex Sha256HexRegex();

    [GeneratedRegex(@"^sha256:([0-9a-fA-F]{64})$", RegexOptions.CultureInvariant)]
    private static partial Regex Sha256DigestRegex();

    [GeneratedRegex(@"^([0-9a-fA-F]{64})\s+\*?(.+)$", RegexOptions.CultureInvariant)]
    private static partial Regex Sha256LineRegex();

    [GeneratedRegex(@"^https://[^/?#]*@", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HttpsUserInfoRegex();

    [GeneratedRegex(@"[\x00-\x08\x0b\x0c\x0e-\x1f\x7f]", RegexOptions.CultureInvariant)]
    private static partial Regex ControlCharRegex();

    [GeneratedRegex(@"^\s*#{1,6}\s*", RegexOptions.CultureInvariant)]
    private static partial Regex MarkdownHeadingPrefixRegex();

    public static bool TryParseSemver(string? raw, out (int Major, int Minor, int Patch) version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var match = SemverRegex().Match(raw.Trim());
        if (!match.Success) return false;
        if (!int.TryParse(match.Groups[1].Value, out int major) || major < 0) return false;
        if (!int.TryParse(match.Groups[2].Value, out int minor) || minor < 0) return false;
        if (!int.TryParse(match.Groups[3].Value, out int patch) || patch < 0) return false;
        version = (major, minor, patch);
        return true;
    }

    public static int CompareSemver((int Major, int Minor, int Patch) a, (int Major, int Minor, int Patch) b)
    {
        int cmp = a.Major.CompareTo(b.Major);
        if (cmp != 0) return cmp;
        cmp = a.Minor.CompareTo(b.Minor);
        if (cmp != 0) return cmp;
        return a.Patch.CompareTo(b.Patch);
    }

    public static bool IsValidSha256Hex(string? value) =>
        !string.IsNullOrEmpty(value) && Sha256HexRegex().IsMatch(value);

    public static string TrustedUpdateUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || HttpsUserInfoRegex().IsMatch(value))
            throw new UpdateSecurityException("只允许从 GitHub 官方安全域名获取更新。");

        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri))
            throw new UpdateSecurityException("更新地址无效。");

        string host = uri.Host.ToLowerInvariant();
        bool allowedHost = host == "api.github.com"
            || host == "github.com"
            || host.EndsWith(".githubusercontent.com", StringComparison.Ordinal);

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrEmpty(uri.UserInfo)
            || uri.Port != 443
            || !allowedHost)
        {
            throw new UpdateSecurityException("只允许从 GitHub 官方安全域名获取更新。");
        }

        return uri.AbsoluteUri;
    }

    public static string TrustedReleasePageUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || HttpsUserInfoRegex().IsMatch(value))
            throw new UpdateSecurityException("发布页地址必须是当前项目的 GitHub Releases 页面。");

        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri))
            throw new UpdateSecurityException("发布页地址无效。");

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrEmpty(uri.UserInfo)
            || uri.Port != 443
            || !string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase)
            || (uri.AbsolutePath != ReleasesPagePrefix && !uri.AbsolutePath.StartsWith(ReleasesPagePrefix + "/", StringComparison.Ordinal)))
        {
            throw new UpdateSecurityException("发布页地址必须是当前项目的 GitHub Releases 页面。");
        }

        return uri.AbsoluteUri;
    }

    public static string MirrorApex(string? hostname)
    {
        if (string.IsNullOrWhiteSpace(hostname)) return string.Empty;
        string host = hostname.Trim().ToLowerInvariant().TrimEnd('.');
        string[] parts = host.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length <= 2) return host;
        string tail2 = $"{parts[^2]}.{parts[^1]}";
        if (SecondLevelSuffixes.Contains(tail2) && parts.Length >= 3)
        {
            return $"{parts[^3]}.{tail2}";
        }
        return tail2;
    }

    public static string ValidateMirrorBase(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new UpdateSecurityException("镜像地址无效。");

        string trimmed = value.Trim();
        if (trimmed.Contains('?') || trimmed.Contains('#') || HttpsUserInfoRegex().IsMatch(trimmed))
            throw new UpdateSecurityException("镜像地址不能包含查询参数、片段或凭据。");

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            throw new UpdateSecurityException("镜像地址无效。");

        string host = uri.Host.ToLowerInvariant();
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrEmpty(uri.UserInfo)
            || uri.Port != 443
            || (uri.AbsolutePath != "/" && !string.IsNullOrEmpty(uri.AbsolutePath))
            || !string.IsNullOrEmpty(uri.Query)
            || !string.IsNullOrEmpty(uri.Fragment)
            || !PublicDomainRegex().IsMatch(host)
            || host == "localhost"
            || ReservedHostSuffixes.Any(suffix => host.EndsWith(suffix, StringComparison.Ordinal))
            || host == "github.com"
            || host.EndsWith(".github.com", StringComparison.Ordinal)
            || host == "githubusercontent.com"
            || host.EndsWith(".githubusercontent.com", StringComparison.Ordinal)
            || host == "jsdelivr.net"
            || host.EndsWith(".jsdelivr.net", StringComparison.Ordinal))
        {
            throw new UpdateSecurityException("镜像地址不符合安全要求。");
        }

        return $"https://{host}";
    }

    public static string TrustedJsDelivrUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || HttpsUserInfoRegex().IsMatch(value))
            throw new UpdateSecurityException("动态节点列表地址不受信任。");

        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri))
            throw new UpdateSecurityException("动态节点列表地址不受信任。");

        string host = uri.Host.ToLowerInvariant();
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrEmpty(uri.UserInfo)
            || uri.Port != 443
            || !TrustedJsDelivrHosts.Contains(host)
            || !string.Equals(uri.AbsolutePath, TrustedJsDelivrPath, StringComparison.Ordinal)
            || !string.IsNullOrEmpty(uri.Query)
            || !string.IsNullOrEmpty(uri.Fragment))
        {
            throw new UpdateSecurityException("动态节点列表地址不受信任。");
        }

        return uri.AbsoluteUri;
    }

    public static string TrustedMirrorRequestUrl(string? value, string mirrorBase)
    {
        string normalizedBase = ValidateMirrorBase(mirrorBase);
        var baseUri = new Uri(normalizedBase);
        if (string.IsNullOrWhiteSpace(value) || HttpsUserInfoRegex().IsMatch(value))
            throw new UpdateSecurityException("镜像请求不允许包含凭据。");

        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri))
            throw new UpdateSecurityException("镜像请求地址无效。");

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrEmpty(uri.UserInfo)
            || uri.Port != 443
            || !string.Equals(uri.Host, baseUri.Host, StringComparison.OrdinalIgnoreCase))
        {
            throw new UpdateSecurityException("镜像请求不允许跨站重定向。");
        }

        return uri.AbsoluteUri;
    }

    public static IReadOnlyList<string> ParseMirrorHubNodes(JsonElement root, ISet<string>? excludedApexes = null)
    {
        if (root.ValueKind != JsonValueKind.Object) return Array.Empty<string>();
        if (!root.TryGetProperty("nodes", out var nodes) || nodes.ValueKind != JsonValueKind.Array)
            return Array.Empty<string>();

        var candidates = new List<(string Base, string Apex, double Latency)>();
        foreach (var node in nodes.EnumerateArray())
        {
            if (node.ValueKind != JsonValueKind.Object) continue;
            if (!TryGetString(node, "category", out var category) || category != "universal_proxy") continue;
            if (!node.TryGetProperty("verified", out var verifiedEl) || verifiedEl.ValueKind != JsonValueKind.True) continue;
            if (!node.TryGetProperty("capabilities", out var capsEl) || capsEl.ValueKind != JsonValueKind.Array) continue;

            bool supportsRelease = false;
            foreach (var cap in capsEl.EnumerateArray())
            {
                if (cap.ValueKind == JsonValueKind.String && cap.GetString() == "release")
                {
                    supportsRelease = true;
                    break;
                }
            }
            if (!supportsRelease) continue;

            if (!TryGetString(node, "domain", out var domain) || string.IsNullOrWhiteSpace(domain)) continue;
            string validatedBase;
            try
            {
                validatedBase = ValidateMirrorBase("https://" + domain.Trim());
            }
            catch
            {
                continue;
            }

            double latency = double.MaxValue;
            if (node.TryGetProperty("latency_ms", out var latEl) && latEl.ValueKind == JsonValueKind.Number
                && latEl.TryGetDouble(out var parsedLatency) && double.IsFinite(parsedLatency) && parsedLatency >= 0)
            {
                latency = parsedLatency;
            }

            string apex = MirrorApex(new Uri(validatedBase).Host);
            candidates.Add((validatedBase, apex, latency));
        }

        candidates.Sort((a, b) => a.Latency.CompareTo(b.Latency));
        var seen = new HashSet<string>(excludedApexes ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        foreach (var item in candidates)
        {
            if (!seen.Add(item.Apex)) continue;
            result.Add(item.Base);
            if (result.Count >= MaxDynamicMirrors) break;
        }
        return result;
    }

    public static string? ParseSha256Sums(string? text, string? filename)
    {
        if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(filename)) return null;
        foreach (string rawLine in text.Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.None))
        {
            string line = rawLine.Trim();
            if (string.IsNullOrEmpty(line)) continue;
            var match = Sha256LineRegex().Match(line);
            if (!match.Success) continue;
            if (string.Equals(match.Groups[2].Value.Trim(), filename, StringComparison.Ordinal))
            {
                return match.Groups[1].Value.ToLowerInvariant();
            }
        }
        return null;
    }

    public static string SummarizeReleaseNotes(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return string.Empty;
        var kept = new List<string>();
        foreach (string rawLine in body.Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.None))
        {
            string cleaned = ControlCharRegex().Replace(rawLine, string.Empty);
            cleaned = MarkdownHeadingPrefixRegex().Replace(cleaned, string.Empty).Trim();
            if (string.IsNullOrEmpty(cleaned)) continue;
            kept.Add(cleaned);
            if (kept.Count >= 12) break;
        }
        string joined = string.Join("\n", kept);
        return joined.Length > 1200 ? joined[..1199] + "…" : joined;
    }

    public static UpdateReleaseInfo? SelectBestRelease(JsonElement releasesArray, string currentVersion, UpdateInstallMode mode)
    {
        if (!TryParseSemver(currentVersion, out var currentParsed)) return null;
        if (releasesArray.ValueKind != JsonValueKind.Array) return null;

        var candidates = new List<((int Major, int Minor, int Patch) Parsed, UpdateReleaseInfo Info)>();
        foreach (var rel in releasesArray.EnumerateArray())
        {
            if (rel.ValueKind != JsonValueKind.Object) continue;
            if (IsTrue(rel, "draft") || IsTrue(rel, "prerelease")) continue;

            if (!TryGetString(rel, "tag_name", out var tagRaw)) continue;
            string tag = tagRaw.Trim();
            if (!TryParseSemver(tag, out var parsed) || CompareSemver(parsed, currentParsed) <= 0) continue;

            if (!TryGetString(rel, "html_url", out var htmlUrlRaw)) continue;
            string releaseUrl;
            try
            {
                releaseUrl = TrustedReleasePageUrl(htmlUrlRaw);
                if (!string.Equals(releaseUrl, $"https://github.com{ReleasesPagePrefix}/tag/{tag}", StringComparison.Ordinal))
                    continue;
            }
            catch
            {
                continue;
            }

            if (!rel.TryGetProperty("assets", out var assetsEl) || assetsEl.ValueKind != JsonValueKind.Array)
                continue;

            string latestVersion = $"{parsed.Major}.{parsed.Minor}.{parsed.Patch}";
            string setupName = $"Jot_Setup_v{latestVersion}.exe";
            string portableName = $"Jot_Portable_v{latestVersion}.zip";
            string checksumName = $"Jot_v{latestVersion}_SHA256SUMS.txt";

            AssetMatch? FindTrustedAsset(string name)
            {
                string expectedUrl = $"https://github.com{ReleasesPagePrefix}/download/{tag}/{name}";
                foreach (var asset in assetsEl.EnumerateArray())
                {
                    if (asset.ValueKind != JsonValueKind.Object) continue;
                    if (!TryGetString(asset, "name", out var assetName) || !string.Equals(assetName, name, StringComparison.Ordinal))
                        continue;
                    if (!TryGetString(asset, "browser_download_url", out var dlUrl) || !string.Equals(dlUrl, expectedUrl, StringComparison.Ordinal))
                        continue;
                    if (TryGetString(asset, "state", out var state) && !string.IsNullOrEmpty(state) && state != "uploaded")
                        continue;

                    long size = 0;
                    if (asset.TryGetProperty("size", out var sizeEl) && sizeEl.ValueKind == JsonValueKind.Number
                        && sizeEl.TryGetInt64(out var parsedSize) && parsedSize > 0)
                    {
                        size = parsedSize;
                    }
                    if (size > MaxUpdateAssetBytes) return null;

                    string? sha256 = null;
                    if (TryGetString(asset, "digest", out var digestRaw))
                    {
                        var digestMatch = Sha256DigestRegex().Match(digestRaw.Trim());
                        if (digestMatch.Success)
                        {
                            sha256 = digestMatch.Groups[1].Value.ToLowerInvariant();
                        }
                    }

                    return new AssetMatch(name, size, expectedUrl, sha256);
                }
                return null;
            }

            string notes = TryGetString(rel, "body", out var bodyText) ? SummarizeReleaseNotes(bodyText) : string.Empty;
            string publishedAt = TryGetString(rel, "published_at", out var pubText) ? pubText : string.Empty;
            string currentVerNorm = $"{currentParsed.Major}.{currentParsed.Minor}.{currentParsed.Patch}";

            var checksumAsset = FindTrustedAsset(checksumName);

            if (mode is UpdateInstallMode.Installed or UpdateInstallMode.Portable)
            {
                string expectedAssetName = mode == UpdateInstallMode.Installed ? setupName : portableName;
                var primaryAsset = FindTrustedAsset(expectedAssetName);
                if (primaryAsset == null || (primaryAsset.Sha256 == null && checksumAsset == null))
                    continue;

                candidates.Add((parsed, new UpdateReleaseInfo(
                    CurrentVersion: currentVerNorm,
                    LatestVersion: latestVersion,
                    TagName: tag,
                    ReleaseUrl: releaseUrl,
                    Notes: notes,
                    PublishedAt: publishedAt,
                    Mode: mode,
                    CanAutoUpdate: true,
                    AssetName: primaryAsset.Name,
                    AssetSize: primaryAsset.Size,
                    AssetUrl: primaryAsset.Url,
                    ChecksumUrl: checksumAsset?.Url,
                    Sha256: primaryAsset.Sha256,
                    MirrorBases: Array.Empty<string>()
                )));
            }
            else
            {
                var fallbackAsset = FindTrustedAsset(setupName) ?? FindTrustedAsset(portableName);
                if (fallbackAsset == null) continue;

                candidates.Add((parsed, new UpdateReleaseInfo(
                    CurrentVersion: currentVerNorm,
                    LatestVersion: latestVersion,
                    TagName: tag,
                    ReleaseUrl: releaseUrl,
                    Notes: notes,
                    PublishedAt: publishedAt,
                    Mode: UpdateInstallMode.Dev,
                    CanAutoUpdate: false,
                    AssetName: fallbackAsset.Name,
                    AssetSize: fallbackAsset.Size,
                    AssetUrl: null,
                    ChecksumUrl: null,
                    Sha256: null,
                    MirrorBases: Array.Empty<string>()
                )));
            }
        }

        if (candidates.Count == 0) return null;
        candidates.Sort((a, b) => CompareSemver(b.Parsed, a.Parsed));
        return candidates[0].Info;
    }

    public static void EnsurePlainPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new UpdateSecurityException("路径无效。");

        string fullPath = Path.GetFullPath(path);
        var current = new DirectoryInfo(fullPath);
        while (current != null)
        {
            if (current.Exists || File.Exists(current.FullName))
            {
                var attrs = File.GetAttributes(current.FullName);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                {
                    throw new UpdateSecurityException("更新路径包含符号链接或目录联接点，已中止更新。");
                }
            }
            current = current.Parent;
        }
    }

    public static void EnsureDirectoryNoReparsePoints(string directory)
    {
        string root = Path.GetFullPath(directory);
        if (!Directory.Exists(root)) return;
        var rootAttrs = File.GetAttributes(root);
        if ((rootAttrs & FileAttributes.ReparsePoint) != 0)
            throw new UpdateSecurityException("更新包目录包含非法符号链接，已中止更新。");

        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            string current = stack.Pop();
            foreach (string entry in Directory.EnumerateFileSystemEntries(current))
            {
                var attrs = File.GetAttributes(entry);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                {
                    throw new UpdateSecurityException("更新包包含非法符号链接，已中止更新。");
                }
                if ((attrs & FileAttributes.Directory) != 0)
                {
                    stack.Push(entry);
                }
            }
        }
    }

    public static void ExtractZipSafely(string zipPath, string extractDir)
    {
        string normalizedRoot = Path.GetFullPath(extractDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        EnsurePlainPath(normalizedRoot);
        Directory.CreateDirectory(normalizedRoot);
        EnsurePlainPath(normalizedRoot);

        using var archive = ZipFile.OpenRead(zipPath);
        const long maxExtractedBytes = 1024L * 1024L * 1024L;
        long totalWritten = 0;

        foreach (var entry in archive.Entries)
        {
            // 检查 Unix symlink 文件模式位 (S_IFLNK = 0xA000)
            int unixMode = (entry.ExternalAttributes >> 16) & 0xF000;
            if (unixMode == 0xA000)
            {
                throw new UpdateSecurityException("更新压缩包包含非法符号链接条目。");
            }

            string rawName = entry.FullName.Replace('/', Path.DirectorySeparatorChar);
            if (Path.IsPathRooted(rawName) || rawName.Contains(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                || rawName.EndsWith(Path.DirectorySeparatorChar + "..", StringComparison.Ordinal)
                || string.Equals(rawName, "..", StringComparison.Ordinal))
            {
                throw new UpdateSecurityException($"更新压缩包包含非法路径：{entry.FullName}");
            }

            string destinationPath = Path.GetFullPath(Path.Combine(normalizedRoot, rawName));
            if (!destinationPath.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
            {
                throw new UpdateSecurityException($"更新压缩包存在路径穿越风险：{entry.FullName}");
            }

            if (string.IsNullOrEmpty(entry.Name))
            {
                Directory.CreateDirectory(destinationPath);
                continue;
            }

            string? parentDir = Path.GetDirectoryName(destinationPath);
            if (!string.IsNullOrEmpty(parentDir))
            {
                Directory.CreateDirectory(parentDir);
            }

            using var inStream = entry.Open();
            using var outStream = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None);
            byte[] buffer = new byte[64 * 1024];
            int read;
            while ((read = inStream.Read(buffer, 0, buffer.Length)) > 0)
            {
                totalWritten += read;
                if (totalWritten > maxExtractedBytes)
                {
                    throw new UpdateSecurityException("更新包解压总体积超出安全限制。");
                }
                outStream.Write(buffer, 0, read);
            }
        }

        EnsureDirectoryNoReparsePoints(normalizedRoot);
    }

    public static string LocatePortableAppRoot(string extractDir, string expectedVersion)
    {
        bool HasAppMarkers(string dir)
        {
            string exePath = Path.Combine(dir, "Jot.exe");
            string priPath = Path.Combine(dir, "resources.pri");
            if (!File.Exists(exePath) || !File.Exists(priPath)) return false;
            if ((File.GetAttributes(exePath) & FileAttributes.ReparsePoint) != 0) return false;
            if ((File.GetAttributes(priPath) & FileAttributes.ReparsePoint) != 0) return false;
            return true;
        }

        string rootDir = Path.GetFullPath(extractDir);
        string? appRoot = null;
        if (HasAppMarkers(rootDir))
        {
            appRoot = rootDir;
        }
        else
        {
            var subDirs = Directory.EnumerateDirectories(rootDir)
                .Where(d => (File.GetAttributes(d) & FileAttributes.ReparsePoint) == 0)
                .ToList();
            if (subDirs.Count == 1 && HasAppMarkers(subDirs[0]))
            {
                appRoot = subDirs[0];
            }
        }

        if (appRoot == null)
        {
            throw new UpdateSecurityException("解压后的便携包目录结构无效。");
        }

        EnsureDirectoryNoReparsePoints(appRoot);

        string exeFullPath = Path.Combine(appRoot, "Jot.exe");
        var versionInfo = FileVersionInfo.GetVersionInfo(exeFullPath);
        string? rawProductVer = versionInfo.ProductVersion;
        if (!string.IsNullOrEmpty(rawProductVer))
        {
            int plusIdx = rawProductVer.IndexOf('+');
            if (plusIdx > 0) rawProductVer = rawProductVer[..plusIdx];
        }
        string actualVer = !string.IsNullOrWhiteSpace(rawProductVer)
            ? rawProductVer.Trim()
            : $"{versionInfo.FileMajorPart}.{versionInfo.FileMinorPart}.{versionInfo.FileBuildPart}";

        if (!TryParseSemver(actualVer, out var actualSemver)
            || !TryParseSemver(expectedVersion, out var expectedSemver)
            || CompareSemver(actualSemver, expectedSemver) != 0)
        {
            throw new UpdateSecurityException($"解压后的版本 ({actualVer}) 与目标版本 ({expectedVersion}) 不一致，已中止更新。");
        }

        return appRoot;
    }

    private sealed record AssetMatch(string Name, long Size, string Url, string? Sha256);

    private static bool TryGetString(JsonElement obj, string propertyName, out string value)
    {
        value = string.Empty;
        if (!obj.TryGetProperty(propertyName, out var el) || el.ValueKind != JsonValueKind.String)
            return false;
        value = el.GetString() ?? string.Empty;
        return true;
    }

    private static bool IsTrue(JsonElement obj, string propertyName) =>
        obj.TryGetProperty(propertyName, out var el) && el.ValueKind == JsonValueKind.True;
}
