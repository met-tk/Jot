using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Journal.Models;
using Journal.Services;

namespace Journal.Verification;

/// <summary>
/// 自动更新系统离线无头验证套件（UV1 ~ UV10）。
/// 覆盖版本筛选、安全域名边界、MirrorHub 解析、三级回退、防女巫共识、并发竞速下载、SHA-256 校验、
/// 设置持久化、回滚目录保护、Zip Slip 防护与 Jot-updates.json 双模式清单解析闭环。
/// </summary>
public static class UpdaterVerificationRunner
{
    public static int RunTests()
    {
        Console.WriteLine("=================================================================");
        Console.WriteLine("    Jot - Auto-Update Security & Mirror Verification Suite       ");
        Console.WriteLine("=================================================================");
        Console.WriteLine($"[INFO] Execution Time (UTC): {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}");
        Console.WriteLine();

        int passed = 0;
        int failed = 0;

        void RunTest(string name, Action action)
        {
            try
            {
                Console.Write($"[TEST] {name.PadRight(56)} ... ");
                action();
                Console.ForegroundColor = ConsoleColor.Green;
                Console.WriteLine("PASS");
                Console.ResetColor();
                passed++;
            }
            catch (Exception ex)
            {
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine("FAIL");
                Console.ResetColor();
                Console.WriteLine($"       Error: {ex.Message}");
                failed++;
            }
        }

        string sampleSha = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

        // UV1: SemVer 与按模式筛选资产
        RunTest("UV1: Semver & Mode Asset Selection Guardrails", () =>
        {
            if (!AppUpdateSecurity.TryParseSemver("v1.8.0", out var v180) || v180 != (1, 8, 0))
                throw new Exception("Failed to parse v1.8.0");
            if (AppUpdateSecurity.TryParseSemver("1.8.0-beta.1", out _))
                throw new Exception("Prerelease tag must not parse as stable semver");
            if (AppUpdateSecurity.CompareSemver((1, 8, 0), (1, 7, 3)) <= 0)
                throw new Exception("Semver compare failed");

            string manifest = BuildManifestJson("1.8.0", sampleSha, includePortable: true);
            using var doc = JsonDocument.Parse(manifest);

            var installed = AppUpdateSecurity.SelectBestRelease(doc.RootElement, "1.7.3", UpdateInstallMode.Installed);
            if (installed == null || !installed.CanAutoUpdate || installed.AssetName != "Jot_Setup_v1.8.0.exe")
                throw new Exception("Installed mode did not pick setup exe");

            var portable = AppUpdateSecurity.SelectBestRelease(doc.RootElement, "1.7.3", UpdateInstallMode.Portable);
            if (portable == null || !portable.CanAutoUpdate || portable.AssetName != "Jot_Portable_v1.8.0.zip")
                throw new Exception("Portable mode did not pick portable zip");

            var dev = AppUpdateSecurity.SelectBestRelease(doc.RootElement, "1.7.3", UpdateInstallMode.Dev);
            if (dev == null || dev.CanAutoUpdate)
                throw new Exception("Dev mode must set CanAutoUpdate=false");

            var sameVer = AppUpdateSecurity.SelectBestRelease(doc.RootElement, "1.8.0", UpdateInstallMode.Installed);
            if (sameVer != null)
                throw new Exception("Same version must not trigger update");

            string tampered = manifest.Replace("https://github.com/met-tk/Jot/releases/download/v1.8.0/Jot_Setup_v1.8.0.exe",
                "https://evil.example/Jot_Setup_v1.8.0.exe");
            using var tamperedDoc = JsonDocument.Parse(tampered);
            if (AppUpdateSecurity.SelectBestRelease(tamperedDoc.RootElement, "1.7.3", UpdateInstallMode.Installed) != null)
                throw new Exception("Tampered asset download URL was accepted");

            string draftJson = manifest.Replace("\"draft\":false", "\"draft\":true").Replace("\"draft\": false", "\"draft\": true");
            using var draftDoc = JsonDocument.Parse(draftJson);
            if (AppUpdateSecurity.SelectBestRelease(draftDoc.RootElement, "1.7.3", UpdateInstallMode.Installed) != null)
                throw new Exception("Draft release must be ignored");
        });

        // UV2: URL 与域名安全边界校验
        RunTest("UV2: Trusted URLs, MirrorBase & Apex Security Checks", () =>
        {
            _ = AppUpdateSecurity.TrustedUpdateUrl("https://api.github.com/repos/met-tk/Jot/releases?per_page=30");
            _ = AppUpdateSecurity.TrustedUpdateUrl("https://objects.githubusercontent.com/abc/file");
            _ = AppUpdateSecurity.TrustedReleasePageUrl("https://github.com/met-tk/Jot/releases/tag/v1.8.0");
            _ = AppUpdateSecurity.TrustedJsDelivrUrl("https://cdn.jsdelivr.net/gh/mihsian77/MirrorHub@main/active-nodes.json");
            _ = AppUpdateSecurity.TrustedMirrorRequestUrl("https://hk.gh-proxy.org/https://github.com/met-tk/Jot/releases", "https://hk.gh-proxy.org");

            ExpectThrows(() => AppUpdateSecurity.TrustedUpdateUrl("http://api.github.com/repos/met-tk/Jot/releases"), "http scheme");
            ExpectThrows(() => AppUpdateSecurity.TrustedUpdateUrl("https://user@github.com/met-tk/Jot/releases"), "userinfo");
            ExpectThrows(() => AppUpdateSecurity.TrustedUpdateUrl("https://evil.example/api"), "untrusted host");
            ExpectThrows(() => AppUpdateSecurity.TrustedReleasePageUrl("https://github.com/other/repo/releases/tag/v1.8.0"), "wrong repo");
            ExpectThrows(() => AppUpdateSecurity.ValidateMirrorBase("https://mirror.local"), "local host");
            ExpectThrows(() => AppUpdateSecurity.ValidateMirrorBase("https://sub.github.com"), "github spoof");
            ExpectThrows(() => AppUpdateSecurity.ValidateMirrorBase("https://mirror.example/subpath"), "subpath");
            ExpectThrows(() => AppUpdateSecurity.ValidateMirrorBase("https://mirror.example?x=1"), "query");
            ExpectThrows(() => AppUpdateSecurity.TrustedMirrorRequestUrl("https://other.example/file", "https://hk.gh-proxy.org"), "cross-site redirect");
            ExpectThrows(() => AppUpdateSecurity.TrustedJsDelivrUrl("https://cdn.jsdelivr.net/gh/other/repo@main/x.json"), "untrusted jsdelivr path");

            if (AppUpdateSecurity.MirrorApex("a.b.example.com.cn") != "example.com.cn")
                throw new Exception("Two-level suffix apex failed");
            if (AppUpdateSecurity.MirrorApex("hk.gh-proxy.org") != "gh-proxy.org")
                throw new Exception("Standard apex failed");
        });

        // UV3: MirrorHub 动态节点过滤与延迟排序
        RunTest("UV3: MirrorHub Node Filtering, Sorting & Apex Dedup", () =>
        {
            const string json = """
            {
              "nodes": [
                { "domain": "slow.alpha.org", "category": "universal_proxy", "verified": true, "capabilities": ["release"], "latency_ms": 300 },
                { "domain": "fast.alpha.org", "category": "universal_proxy", "verified": true, "capabilities": ["release"], "latency_ms": 80 },
                { "domain": "beta.org", "category": "raw_proxy", "verified": true, "capabilities": ["release"], "latency_ms": 10 },
                { "domain": "gamma.org", "category": "universal_proxy", "verified": false, "capabilities": ["release"], "latency_ms": 10 },
                { "domain": "delta.org", "category": "universal_proxy", "verified": true, "capabilities": ["git"], "latency_ms": 10 },
                { "domain": "excluded.org", "category": "universal_proxy", "verified": true, "capabilities": ["release"], "latency_ms": 20 },
                { "domain": "zeta.com", "category": "universal_proxy", "verified": true, "capabilities": ["release"], "latency_ms": 120 }
              ]
            }
            """;
            using var doc = JsonDocument.Parse(json);
            var nodes = AppUpdateSecurity.ParseMirrorHubNodes(doc.RootElement, new HashSet<string> { "excluded.org" });
            if (nodes.Count != 2 || nodes[0] != "https://fast.alpha.org" || nodes[1] != "https://zeta.com")
                throw new Exception($"Unexpected parsed nodes: {string.Join(", ", nodes)}");
        });

        // UV4: 三级更新检查回退链
        RunTest("UV4: 3-Tier Discovery (API -> Official -> Mirror)", () =>
        {
            string manifest = BuildManifestJson("1.8.0", sampleSha, includePortable: true);
            string tempDir = CreateTempDir();
            try
            {
                // API 429 -> 官方 manifest 成功
                var handler1 = new StubHttpHandler(req =>
                {
                    if (req.RequestUri!.AbsoluteUri == AppUpdateSecurity.ReleasesApiUrl)
                        return new HttpResponseMessage((HttpStatusCode)429);
                    if (req.RequestUri.AbsoluteUri == AppUpdateSecurity.ReleasesManifestUrl)
                        return JsonResponse(manifest);
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                });
                using (var svc = new AppUpdateService(tempDir, "1.7.3", UpdateInstallMode.Installed, httpMessageHandler: handler1))
                {
                    var found = svc.FindUpdateAsync().GetAwaiter().GetResult();
                    if (found == null || found.LatestVersion != "1.8.0" || found.MirrorBases.Count != 0)
                        throw new Exception("Official manifest fallback did not succeed");
                }

                // API & 官方 manifest 失败 -> 2 个不同根域内置镜像达成共识
                var builtIns = new[] { "https://mirror1.alpha.org", "https://mirror2.beta.net" };
                var handler2 = new StubHttpHandler(req =>
                {
                    string url = req.RequestUri!.AbsoluteUri;
                    if (url.StartsWith("https://api.github.com", StringComparison.OrdinalIgnoreCase)
                        || url.StartsWith("https://github.com", StringComparison.OrdinalIgnoreCase))
                        throw new HttpRequestException("Network unreachable");
                    if (url == $"https://mirror1.alpha.org/{AppUpdateSecurity.ReleasesManifestUrl}"
                        || url == $"https://mirror2.beta.net/{AppUpdateSecurity.ReleasesManifestUrl}")
                        return JsonResponse(manifest);
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                });
                using (var svc = new AppUpdateService(tempDir, "1.7.3", UpdateInstallMode.Installed,
                    httpMessageHandler: handler2, builtInMirrors: builtIns, mirrorListUrls: Array.Empty<string>()))
                {
                    var found = svc.FindUpdateAsync().GetAwaiter().GetResult();
                    if (found == null || found.LatestVersion != "1.8.0" || found.MirrorBases.Count < 2)
                        throw new Exception("Built-in mirror consensus fallback did not succeed");
                }
            }
            finally
            {
                CleanupTempDir(tempDir);
            }
        });

        // UV5: 防女巫共识边界验证
        RunTest("UV5: Anti-Sybil Mirror Consensus Rules", () =>
        {
            string manifest = BuildManifestJson("1.8.0", sampleSha, includePortable: true);
            string tempDir = CreateTempDir();
            try
            {
                // 同根域两子域不算两票
                var sameApexBuiltIns = new[] { "https://a.same.org", "https://b.same.org" };
                var sameApexHandler = new StubHttpHandler(req =>
                {
                    string url = req.RequestUri!.AbsoluteUri;
                    if (url.StartsWith("https://api.github.com") || url.StartsWith("https://github.com"))
                        throw new HttpRequestException("offline");
                    return JsonResponse(manifest);
                });
                using (var svc = new AppUpdateService(tempDir, "1.7.3", UpdateInstallMode.Installed,
                    httpMessageHandler: sameApexHandler, builtInMirrors: sameApexBuiltIns, mirrorListUrls: Array.Empty<string>()))
                {
                    ExpectThrows(() => svc.FindUpdateAsync().GetAwaiter().GetResult(), "same apex should not reach consensus");
                }

                // 内置 0 票 + 动态列表 2 票绝不允许放行
                var dynamicListJson = """
                {
                  "nodes": [
                    { "domain": "dyn1.one.org", "category": "universal_proxy", "verified": true, "capabilities": ["release"], "latency_ms": 10 },
                    { "domain": "dyn2.two.org", "category": "universal_proxy", "verified": true, "capabilities": ["release"], "latency_ms": 20 }
                  ]
                }
                """;
                var dynamicOnlyHandler = new StubHttpHandler(req =>
                {
                    string url = req.RequestUri!.AbsoluteUri;
                    if (url.StartsWith("https://api.github.com") || url.StartsWith("https://github.com"))
                        throw new HttpRequestException("offline");
                    if (url.Contains("jsdelivr.net")) return JsonResponse(dynamicListJson);
                    if (url.Contains("builtin-down.org")) throw new HttpRequestException("down");
                    return JsonResponse(manifest);
                });
                using (var svc = new AppUpdateService(tempDir, "1.7.3", UpdateInstallMode.Installed,
                    httpMessageHandler: dynamicOnlyHandler,
                    builtInMirrors: new[] { "https://builtin-down.org" },
                    mirrorListUrls: new[] { "https://cdn.jsdelivr.net/gh/mihsian77/MirrorHub@main/active-nodes.json" }))
                {
                    ExpectThrows(() => svc.FindUpdateAsync().GetAwaiter().GetResult(), "dynamic-only consensus must be rejected");
                }

                // 1 个内置票 + 1 个不同根域动态票 -> 允许达成共识
                var hybridHandler = new StubHttpHandler(req =>
                {
                    string url = req.RequestUri!.AbsoluteUri;
                    if (url.StartsWith("https://api.github.com") || url.StartsWith("https://github.com"))
                        throw new HttpRequestException("offline");
                    if (url.Contains("jsdelivr.net")) return JsonResponse(dynamicListJson);
                    if (url.Contains("builtin-ok.net") || url.Contains("dyn1.one.org")) return JsonResponse(manifest);
                    throw new HttpRequestException("down");
                });
                using (var svc = new AppUpdateService(tempDir, "1.7.3", UpdateInstallMode.Installed,
                    httpMessageHandler: hybridHandler,
                    builtInMirrors: new[] { "https://builtin-ok.net" },
                    mirrorListUrls: new[] { "https://cdn.jsdelivr.net/gh/mihsian77/MirrorHub@main/active-nodes.json" }))
                {
                    var found = svc.FindUpdateAsync().GetAwaiter().GetResult();
                    if (found == null || found.LatestVersion != "1.8.0")
                        throw new Exception("Hybrid built-in + dynamic consensus failed");
                }

                // 两个不同根域但 AssetSize 不一致 -> 不得达成共识
                string sizeMismatchManifest = manifest.Replace("\"size\":1024", "\"size\":9999").Replace("\"size\": 1024", "\"size\": 9999");
                var sizeMismatchHandler = new StubHttpHandler(req =>
                {
                    string url = req.RequestUri!.AbsoluteUri;
                    if (url.StartsWith("https://api.github.com") || url.StartsWith("https://github.com"))
                        throw new HttpRequestException("offline");
                    if (url.Contains("alpha.org")) return JsonResponse(manifest);
                    if (url.Contains("beta.net")) return JsonResponse(sizeMismatchManifest);
                    throw new HttpRequestException("down");
                });
                using (var svc = new AppUpdateService(tempDir, "1.7.3", UpdateInstallMode.Installed,
                    httpMessageHandler: sizeMismatchHandler,
                    builtInMirrors: new[] { "https://m1.alpha.org", "https://m2.beta.net" },
                    mirrorListUrls: Array.Empty<string>()))
                {
                    ExpectThrows(() => svc.FindUpdateAsync().GetAwaiter().GetResult(), "mismatched asset size must not reach consensus");
                }
            }
            finally
            {
                CleanupTempDir(tempDir);
            }
        });

        // UV6: 多源并发竞速下载与校验
        RunTest("UV6: Parallel Race Download, Bad Source Eviction & SHA-256", () =>
        {
            byte[] goodPayload = Encoding.UTF8.GetBytes(new string('J', 4096) + "JotPayloadEnd");
            byte[] badPayload = Encoding.UTF8.GetBytes(new string('X', goodPayload.Length));
            string goodSha = Convert.ToHexString(SHA256.HashData(goodPayload)).ToLowerInvariant();
            string tempDir = CreateTempDir();
            var reportedPercents = new ConcurrentQueue<int>();

            try
            {
                var info = new UpdateReleaseInfo(
                    CurrentVersion: "1.7.3",
                    LatestVersion: "1.8.0",
                    TagName: "v1.8.0",
                    ReleaseUrl: "https://github.com/met-tk/Jot/releases/tag/v1.8.0",
                    Notes: "test",
                    PublishedAt: "",
                    Mode: UpdateInstallMode.Installed,
                    CanAutoUpdate: true,
                    AssetName: "Jot_Setup_v1.8.0.exe",
                    AssetSize: goodPayload.Length,
                    AssetUrl: "https://github.com/met-tk/Jot/releases/download/v1.8.0/Jot_Setup_v1.8.0.exe",
                    ChecksumUrl: null,
                    Sha256: goodSha,
                    MirrorBases: new[]
                    {
                        "https://html-fake.one.org",
                        "https://tampered.two.org",
                        "https://good.three.net"
                    }
                );

                var fastPolicy = new DownloadRacePolicy(
                    ConnectTimeoutMs: 2000,
                    ResponseHeaderTimeoutMs: 2000,
                    FinalReadTimeoutMs: 3000,
                    InitialMirrorConcurrency: 3,
                    MaxConcurrency: 4,
                    HedgeDelayMs: 200,
                    ValidProgressBytes: 256,
                    FastLeaderMinBytes: 1024 * 1024,
                    FastLeaderRateBps: 1024 * 1024,
                    SlowLeaderRateBps: 1024,
                    SlowLeaderWindowMs: 500,
                    LeaderStallMs: 1000,
                    MirrorCooldownMs: 60_000
                );

                var handler = new StubHttpHandler(req =>
                {
                    string url = req.RequestUri!.AbsoluteUri;
                    if (url.StartsWith("https://html-fake.one.org/"))
                    {
                        var r = new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new ByteArrayContent(Encoding.UTF8.GetBytes("<html>error</html>"))
                        };
                        r.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/html");
                        return r;
                    }
                    if (url.StartsWith("https://tampered.two.org/"))
                    {
                        var r = new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new ByteArrayContent(badPayload)
                        };
                        r.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
                        return r;
                    }
                    if (url.StartsWith("https://good.three.net/"))
                    {
                        Thread.Sleep(60);
                        var r = new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new ByteArrayContent(goodPayload)
                        };
                        r.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
                        return r;
                    }
                    throw new HttpRequestException("official offline");
                });

                using var svc = new AppUpdateService(tempDir, "1.7.3", UpdateInstallMode.Installed,
                    httpMessageHandler: handler,
                    builtInMirrors: Array.Empty<string>(),
                    mirrorListUrls: Array.Empty<string>(),
                    racePolicy: fastPolicy);

                svc.StateChanged += (_, st) =>
                {
                    if (st.Percent.HasValue) reportedPercents.Enqueue(st.Percent.Value);
                };

                var (updatesDir, assetPath) = svc.DownloadVerifiedAssetAsync(info, opId: 0, CancellationToken.None).GetAwaiter().GetResult();
                byte[] saved = File.ReadAllBytes(assetPath);
                if (!saved.SequenceEqual(goodPayload))
                    throw new Exception("Downloaded asset does not match good payload");
                if (Directory.EnumerateFiles(updatesDir, "*.part").Any())
                    throw new Exception("Leftover .part files were not cleaned up");
                var pcts = reportedPercents.ToArray();
                if (pcts.Length == 0 || pcts[^1] != 100)
                    throw new Exception("Expected final progress percent to be 100");
                for (int i = 1; i < pcts.Length; i++)
                {
                    if (pcts[i] < pcts[i - 1])
                        throw new Exception("Reported progress jumped backwards");
                }
            }
            finally
            {
                CleanupTempDir(tempDir);
            }
        });

        // UV7: SHA256SUMS 与更新说明清洗
        RunTest("UV7: SHA256SUMS Parser & Release Notes Sanitizer", () =>
        {
            string sums = $"{sampleSha}  Jot_Setup_v1.8.0.exe\n{sampleSha.Replace('0', 'a')} *Jot_Portable_v1.8.0.zip\n";
            if (AppUpdateSecurity.ParseSha256Sums(sums, "Jot_Setup_v1.8.0.exe") != sampleSha)
                throw new Exception("Failed to parse standard SHA256SUMS line");
            if (AppUpdateSecurity.ParseSha256Sums(sums, "Jot_Portable_v1.8.0.zip") != sampleSha.Replace('0', 'a'))
                throw new Exception("Failed to parse binary-mode (*) SHA256SUMS line");
            if (AppUpdateSecurity.ParseSha256Sums(sums, "missing.exe") != null)
                throw new Exception("Missing asset should return null");

            string rawNotes = "## 更新标题\n- 项目一\u0007\n- **重点** [文档](https://evil.example) `code`\n" + new string('A', 1500);
            string summary = AppUpdateSecurity.SummarizeReleaseNotes(rawNotes);
            if (summary.Contains('\u0007') || summary.StartsWith("##") || summary.Length > 1200)
                throw new Exception("SummarizeReleaseNotes did not sanitize/truncate properly");
            var lines = UpdateFormatHelper.FormatReleaseNoteLines(summary, "1.8.0");
            if (lines.Any(l => l.Contains("https://evil.example")))
                throw new Exception("Release note formatter leaked markdown URL");
        });

        // UV8: AppSettings 新字段默认值、JSON 往返与 Clone
        RunTest("UV8: AppSettings AutoUpdate Fields Default, JSON & Clone", () =>
        {
            var def = new AppSettings();
            if (!def.AutoCheckUpdates || def.IgnoredUpdateVersion != null)
                throw new Exception("Unexpected AppSettings update defaults");

            def.AutoCheckUpdates = false;
            def.IgnoredUpdateVersion = "1.8.0";
            var cloned = def.Clone();
            if (cloned.AutoCheckUpdates || cloned.IgnoredUpdateVersion != "1.8.0")
                throw new Exception("Clone dropped auto-update fields");

            string json = JsonSerializer.Serialize(def);
            var restored = JsonSerializer.Deserialize<AppSettings>(json) ?? throw new Exception("Deserialize returned null");
            if (restored.AutoCheckUpdates || restored.IgnoredUpdateVersion != "1.8.0")
                throw new Exception("JSON round-trip dropped auto-update fields");
        });

        // UV9: worker.lock、rollback 保护与 Zip Slip 防护
        RunTest("UV9: Worker Lock, Rollback Guard & Zip Slip Defense", () =>
        {
            string tempDir = CreateTempDir();
            try
            {
                string updatesDir = Path.Combine(tempDir, "updates");
                string rollbackDir = Path.Combine(updatesDir, "rollback");
                Directory.CreateDirectory(rollbackDir);
                string savedBackup = Path.Combine(rollbackDir, "keep.txt");
                File.WriteAllText(savedBackup, "important");
                string staleFile = Path.Combine(updatesDir, "stale.tmp");
                File.WriteAllText(staleFile, "stale");

                AppUpdateService.CleanupStaleUpdates(tempDir);
                if (!File.Exists(savedBackup))
                    throw new Exception("CleanupStaleUpdates deleted non-empty rollback directory");

                // 清空回滚目录后，应该可以清理
                File.Delete(savedBackup);
                AppUpdateService.CleanupStaleUpdates(tempDir);
                if (Directory.Exists(updatesDir))
                    throw new Exception("CleanupStaleUpdates failed after rollback dir became empty");

                // 模拟活跃 worker 独占锁
                Directory.CreateDirectory(updatesDir);
                File.WriteAllText(Path.Combine(updatesDir, "running"), Environment.ProcessId.ToString());
                string lockPath = Path.Combine(updatesDir, "worker.lock");
                using (var fs = new FileStream(lockPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
                {
                    if (!AppUpdateService.IsUpdateWorkerActive(tempDir))
                        throw new Exception("Active locked worker was not detected");
                }
                if (AppUpdateService.IsUpdateWorkerActive(tempDir))
                    throw new Exception("Unlocked stale running marker must not be treated as active");

                // Zip Slip 防护
                string maliciousZip = Path.Combine(tempDir, "evil.zip");
                using (var zip = ZipFile.Open(maliciousZip, ZipArchiveMode.Create))
                {
                    var entry = zip.CreateEntry("../escape.txt");
                    using var w = new StreamWriter(entry.Open());
                    w.Write("boom");
                }
                ExpectThrows(() => AppUpdateSecurity.ExtractZipSafely(maliciousZip, Path.Combine(tempDir, "out")), "Zip Slip");
                if (File.Exists(Path.Combine(tempDir, "escape.txt")))
                    throw new Exception("Zip Slip escaped target directory");
            }
            finally
            {
                CleanupTempDir(tempDir);
            }
        });

        // UV10: 双模式清单契约闭环校验
        RunTest("UV10: Release Manifest Dual-Mode Contract Check", () =>
        {
            string manifest = BuildManifestJson("1.8.0", sampleSha, includePortable: true);
            using var doc = JsonDocument.Parse(manifest);
            var installed = AppUpdateSecurity.SelectBestRelease(doc.RootElement, "0.0.0", UpdateInstallMode.Installed);
            var portable = AppUpdateSecurity.SelectBestRelease(doc.RootElement, "0.0.0", UpdateInstallMode.Portable);
            if (installed == null || portable == null)
                throw new Exception("Manifest failed dual-mode contract check");
            if (installed.Sha256 != sampleSha || portable.Sha256 != sampleSha)
                throw new Exception("Manifest inline digest missing");
            if (installed.ChecksumUrl != "https://github.com/met-tk/Jot/releases/download/v1.8.0/Jot_v1.8.0_SHA256SUMS.txt")
                throw new Exception("Checksum URL mismatch");
        });

        Console.WriteLine();
        Console.WriteLine("=================================================================");
        Console.WriteLine($"[SUMMARY] Updater Verification Total: {passed + failed}, Passed: {passed}, Failed: {failed}");
        Console.WriteLine("=================================================================");
        return failed == 0 ? 0 : 1;
    }

    private static string BuildManifestJson(string version, string sha256, bool includePortable)
    {
        string tag = $"v{version}";
        string baseUrl = $"https://github.com/met-tk/Jot/releases/download/{tag}";
        var assets = new List<object>
        {
            new
            {
                name = $"Jot_Setup_v{version}.exe",
                size = 1024,
                state = "uploaded",
                digest = $"sha256:{sha256}",
                browser_download_url = $"{baseUrl}/Jot_Setup_v{version}.exe"
            }
        };
        if (includePortable)
        {
            assets.Add(new
            {
                name = $"Jot_Portable_v{version}.zip",
                size = 2048,
                state = "uploaded",
                digest = $"sha256:{sha256}",
                browser_download_url = $"{baseUrl}/Jot_Portable_v{version}.zip"
            });
        }
        assets.Add(new
        {
            name = $"Jot_v{version}_SHA256SUMS.txt",
            size = 256,
            state = "uploaded",
            browser_download_url = $"{baseUrl}/Jot_v{version}_SHA256SUMS.txt"
        });

        var list = new[]
        {
            new
            {
                tag_name = tag,
                html_url = $"https://github.com/met-tk/Jot/releases/tag/{tag}",
                draft = false,
                prerelease = false,
                published_at = "2026-12-25T12:00:00Z",
                body = $"## Jot {tag}\n- 新增自动更新能力",
                assets
            }
        };
        return JsonSerializer.Serialize(list);
    }

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private static void ExpectThrows(Action action, string label)
    {
        try
        {
            action();
        }
        catch
        {
            return;
        }
        throw new Exception($"Expected exception for {label}, but succeeded");
    }

    private static string CreateTempDir()
    {
        string path = Path.Combine(Path.GetTempPath(), "Jot_VerifyUpdater_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void CleanupTempDir(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch { }
    }

    private sealed class StubHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(_responder(request));
        }
    }
}
