using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace Journal.Services;

/// <summary>
/// Jot 自动更新核心服务：
/// 1) 三级更新发现（GitHub Releases API -> 官方 Jot-updates.json -> 内置镜像 + MirrorHub 动态节点防女巫共识）；
/// 2) 多源并发竞速下载（响应头预检、SHA-256 流式校验、失败冷却、剪枝慢源与慢速重对冲）；
/// 3) 两阶段原子交接更新（便携版回滚保护、安装版静默升级、日记保存门禁）；
/// 4) 后台 6 小时定时静默检查与启动状态恢复。
/// </summary>
public sealed class AppUpdateService : IDisposable
{
    public const string UninstallRegKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\Jot";
    private const int MetaTimeoutMs = 20_000;
    private const int MirrorMetaTimeoutMs = 8_000;
    private const int MirrorListTimeoutMs = 6_000;
    private const int ProgressThrottleMs = 120;
    private const int AutoCheckDelayMs = 2_500;
    private static readonly TimeSpan AutoCheckInterval = TimeSpan.FromHours(6);

    private static readonly string[] InvalidDownloadMediaPrefixes = { "text/" };
    private static readonly HashSet<string> InvalidDownloadMediaTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "application/json",
        "application/xml",
        "application/xhtml+xml"
    };

    private static readonly string StartUpdateWorkerScript = string.Join("\n", new[]
    {
        "$ErrorActionPreference = 'Stop'",
        "$argsLine = '-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"' + $env:JOT_UPDATER_SCRIPT + '\"'",
        "$worker = Start-Process -FilePath (Join-Path $PSHOME 'powershell.exe') -ArgumentList $argsLine -WorkingDirectory $env:JOT_UPDATER_UPDATES_DIR -WindowStyle Hidden -PassThru",
        "for ($i = 0; $i -lt 200; $i++) {",
        "  if ($worker.HasExited) { exit 1 }",
        "  if ([IO.File]::Exists($env:JOT_UPDATER_READY)) { exit 0 }",
        "  Start-Sleep -Milliseconds 50",
        "}",
        "exit 2"
    });

    private static AppUpdateService? _instance;
    public static AppUpdateService Instance => _instance ??= new AppUpdateService();

    private readonly string _dataDir;
    private readonly string _currentVersion;
    private readonly UpdateInstallMode _mode;
    private readonly string _execPath;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly IReadOnlyList<string> _builtInMirrors;
    private readonly IReadOnlyList<string> _mirrorListUrls;
    private readonly DownloadRacePolicy _racePolicy;
    private readonly Func<string, Dictionary<string, string>, Task<Func<Task>>> _spawnWorker;
    private readonly ConcurrentDictionary<string, long> _recentFailedMirrors = new(StringComparer.OrdinalIgnoreCase);

    private readonly object _stateLock = new();
    private UpdateStateSnapshot _state;
    private UpdateReleaseInfo? _activeInfo;
    private CancellationTokenSource? _activeCts;
    private CancellationTokenSource? _checkCts;
    private bool _checkIsSilent;
    private int _activeOpId;
    private Task<UpdateStateSnapshot>? _activeTask;
    private bool _cancelRequested;
    private bool _autoEnabled;
    private Timer? _autoTimer;
    private DateTimeOffset _nextCheckAtUtc = DateTimeOffset.MinValue;
    private bool _disposed;

    public Func<Task<bool>>? PrepareForQuitAsync { get; set; }
    public Action? QuitApp { get; set; }
    public PreviousUpdateFailure? LastPreviousFailure { get; private set; }
    public event EventHandler<UpdateStateSnapshot>? StateChanged;

    public UpdateStateSnapshot CurrentState
    {
        get
        {
            lock (_stateLock) return _state;
        }
    }

    public AppUpdateService(
        string? dataDir = null,
        string? currentVersion = null,
        UpdateInstallMode? mode = null,
        string? execPath = null,
        HttpMessageHandler? httpMessageHandler = null,
        IReadOnlyList<string>? builtInMirrors = null,
        IReadOnlyList<string>? mirrorListUrls = null,
        DownloadRacePolicy? racePolicy = null,
        Func<string, Dictionary<string, string>, Task<Func<Task>>>? spawnWorker = null)
    {
        _dataDir = Path.GetFullPath(string.IsNullOrWhiteSpace(dataDir) ? JournalPaths.DataDirectory : dataDir);
        _currentVersion = NormalizeCurrentVersion(currentVersion ?? GetEntryVersionString());
        _execPath = string.IsNullOrWhiteSpace(execPath)
            ? (Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "Jot.exe"))
            : Path.GetFullPath(execPath);
        _mode = mode ?? DetectInstallMode(AppContext.BaseDirectory);
        _racePolicy = racePolicy ?? DownloadRacePolicy.Default;

        _builtInMirrors = (builtInMirrors ?? AppUpdateSecurity.BuiltInMirrors)
            .Select(m =>
            {
                try { return AppUpdateSecurity.ValidateMirrorBase(m); }
                catch { return null; }
            })
            .Where(m => m != null)
            .Cast<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList()
            .AsReadOnly();

        _mirrorListUrls = (mirrorListUrls ?? AppUpdateSecurity.MirrorHubListUrls)
            .ToList()
            .AsReadOnly();

        _spawnWorker = spawnWorker ?? DefaultSpawnPowerShellWorkerAsync;

        if (httpMessageHandler != null)
        {
            _httpClient = new HttpClient(httpMessageHandler, disposeHandler: false)
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
            _ownsHttpClient = true;
        }
        else
        {
            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                ConnectTimeout = TimeSpan.FromMilliseconds(_racePolicy.ConnectTimeoutMs),
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            };
            _httpClient = new HttpClient(handler, disposeHandler: true)
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
            _ownsHttpClient = true;
        }

        _state = new UpdateStateSnapshot(
            Phase: UpdatePhase.Idle,
            Mode: _mode,
            CurrentVersion: _currentVersion,
            Update: null,
            ReceivedBytes: 0,
            TotalBytes: 0,
            Percent: null,
            Error: string.Empty
        );
    }

    private static string NormalizeCurrentVersion(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "1.8.0";
        string trimmed = raw.Trim();
        int plusIdx = trimmed.IndexOf('+');
        if (plusIdx > 0) trimmed = trimmed[..plusIdx];
        if (AppUpdateSecurity.TryParseSemver(trimmed, out var parsed))
        {
            return $"{parsed.Major}.{parsed.Minor}.{parsed.Patch}";
        }
        var asmVer = Assembly.GetEntryAssembly()?.GetName().Version;
        return asmVer != null ? $"{asmVer.Major}.{asmVer.Minor}.{Math.Max(0, asmVer.Build)}" : "1.8.0";
    }

    private static string GetEntryVersionString()
    {
        var entry = Assembly.GetEntryAssembly();
        var infoVer = entry?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(infoVer)) return infoVer;
        var ver = entry?.GetName().Version;
        return ver != null ? $"{ver.Major}.{ver.Minor}.{Math.Max(0, ver.Build)}" : "1.8.0";
    }

    public static UpdateInstallMode DetectInstallMode(string baseDirectory)
    {
        try
        {
            string normalizedBase = Path.GetFullPath(baseDirectory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            // 开发调试输出目录或源码树下的运行态统一标记为 Dev
            if (normalizedBase.Contains(@"\bin\Debug\", StringComparison.OrdinalIgnoreCase)
                || normalizedBase.Contains(@"\bin\Release\", StringComparison.OrdinalIgnoreCase)
                || normalizedBase.EndsWith(@"\bin\Debug", StringComparison.OrdinalIgnoreCase)
                || normalizedBase.EndsWith(@"\bin\Release", StringComparison.OrdinalIgnoreCase))
            {
                return UpdateInstallMode.Dev;
            }

            var probe = new DirectoryInfo(normalizedBase);
            for (int depth = 0; depth < 4 && probe != null; depth++)
            {
                if (File.Exists(Path.Combine(probe.FullName, "Journal.csproj")))
                {
                    return UpdateInstallMode.Dev;
                }
                probe = probe.Parent;
            }

            // 匹配安装器写入的卸载注册表路径或同目录 Uninstall.exe
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(UninstallRegKey);
                string? installLoc = key?.GetValue("InstallLocation") as string;
                if (!string.IsNullOrWhiteSpace(installLoc))
                {
                    string normalizedInstall = Path.GetFullPath(installLoc)
                        .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    if (string.Equals(normalizedBase, normalizedInstall, StringComparison.OrdinalIgnoreCase))
                    {
                        return UpdateInstallMode.Installed;
                    }
                }
            }
            catch { }

            if (File.Exists(Path.Combine(normalizedBase, "Uninstall.exe")))
            {
                return UpdateInstallMode.Installed;
            }
        }
        catch { }

        return UpdateInstallMode.Portable;
    }

    public static bool IsUpdateWorkerActive(string dataDir)
    {
        try
        {
            string resolved = Path.GetFullPath(dataDir);
            string marker = Path.Combine(resolved, "updates", "running");
            string lockFile = Path.Combine(resolved, "updates", "worker.lock");
            if (!File.Exists(marker) || !File.Exists(lockFile)) return false;

            AppUpdateSecurity.EnsurePlainPath(marker);
            AppUpdateSecurity.EnsurePlainPath(lockFile);

            string pidText = File.ReadAllText(marker, Encoding.UTF8).Trim();
            if (!int.TryParse(pidText, out int pid) || pid <= 0) return false;

            try
            {
                using var proc = Process.GetProcessById(pid);
                if (proc.HasExited) return false;
            }
            catch
            {
                return false;
            }

            // Windows 崩溃后可能复用 PID，只有工作进程独占持有 worker.lock 才算活跃交接中
            try
            {
                using var fs = new FileStream(lockFile, FileMode.Open, FileAccess.Read, FileShare.None);
                return false;
            }
            catch (IOException)
            {
                return true;
            }
        }
        catch
        {
            return false;
        }
    }

    public static PreviousUpdateFailure? ConsumePreviousFailure(string dataDir)
    {
        try
        {
            string resolved = Path.GetFullPath(dataDir);
            string updatesDir = Path.Combine(resolved, "updates");
            string failedMarker = Path.Combine(updatesDir, "failed");
            string runningMarker = Path.Combine(updatesDir, "running");
            string logPath = Path.Combine(resolved, "logs", "update.log");

            if (File.Exists(failedMarker))
            {
                AppUpdateSecurity.EnsurePlainPath(failedMarker);
                string detail = string.Empty;
                try { detail = File.ReadAllText(failedMarker, Encoding.UTF8).Trim(); } catch { }
                return new PreviousUpdateFailure(
                    string.IsNullOrWhiteSpace(detail) ? "上次更新未完成。" : detail,
                    logPath);
            }

            if (File.Exists(runningMarker) && !IsUpdateWorkerActive(resolved))
            {
                return new PreviousUpdateFailure("上次更新流程意外中断。", logPath);
            }
        }
        catch { }

        return null;
    }

    public static void CleanupStaleUpdates(string dataDir)
    {
        if (string.IsNullOrWhiteSpace(dataDir)) return;
        try
        {
            string resolved = Path.GetFullPath(dataDir);
            string updatesDir = Path.Combine(resolved, "updates");
            if (!Directory.Exists(updatesDir)) return;
            AppUpdateSecurity.EnsurePlainPath(updatesDir);
            if (IsUpdateWorkerActive(resolved)) return;

            // 若回滚目录非空，严禁删除以免丢失用户程序文件的唯一副本
            string rollbackDir = Path.Combine(updatesDir, "rollback");
            if (Directory.Exists(rollbackDir))
            {
                AppUpdateSecurity.EnsurePlainPath(rollbackDir);
                if (Directory.EnumerateFileSystemEntries(rollbackDir).Any()) return;
            }

            Directory.Delete(updatesDir, recursive: true);
        }
        catch { }
    }

    public void ClearFailedMirrorCooldowns() => _recentFailedMirrors.Clear();

    public void InitializeStartupState()
    {
        LastPreviousFailure = ConsumePreviousFailure(_dataDir);
        CleanupStaleUpdates(_dataDir);
    }

    public void ConfigureAutoCheck(bool enabled, bool defer = false)
    {
        lock (_stateLock)
        {
            if (_disposed) return;
            _autoEnabled = enabled;
            if (!enabled)
            {
                _nextCheckAtUtc = DateTimeOffset.MinValue;
                _autoTimer?.Dispose();
                _autoTimer = null;
                if (_checkIsSilent && _checkCts != null)
                {
                    try { _checkCts.Cancel(); } catch { }
                }
                return;
            }

            if (defer)
            {
                _nextCheckAtUtc = DateTimeOffset.UtcNow + AutoCheckInterval;
            }
            else if (_nextCheckAtUtc == DateTimeOffset.MinValue)
            {
                _nextCheckAtUtc = DateTimeOffset.UtcNow + TimeSpan.FromMilliseconds(AutoCheckDelayMs);
            }

            ScheduleAutoCheckLocked();
        }
    }

    private void ScheduleAutoCheckLocked()
    {
        _autoTimer?.Dispose();
        _autoTimer = null;
        if (!_autoEnabled || _disposed) return;

        TimeSpan remaining = _nextCheckAtUtc - DateTimeOffset.UtcNow;
        int delayMs = (int)Math.Clamp(remaining.TotalMilliseconds, AutoCheckDelayMs, AutoCheckInterval.TotalMilliseconds);
        _autoTimer = new Timer(_ => _ = CheckForUpdatesAsync(silent: true), null, delayMs, Timeout.Infinite);
    }

    private UpdateStateSnapshot EmitState(
        UpdatePhase? phase = null,
        UpdateReleaseInfo? update = null,
        bool updateProvided = false,
        long? receivedBytes = null,
        long? totalBytes = null,
        int? percent = null,
        bool percentProvided = false,
        string? error = null,
        string? activeSourceLabel = null)
    {
        UpdateStateSnapshot snapshot;
        lock (_stateLock)
        {
            _state = _state with
            {
                Phase = phase ?? _state.Phase,
                Update = updateProvided ? update : _state.Update,
                ReceivedBytes = receivedBytes ?? _state.ReceivedBytes,
                TotalBytes = totalBytes ?? _state.TotalBytes,
                Percent = percentProvided ? percent : _state.Percent,
                Error = error ?? _state.Error,
                ActiveSourceLabel = activeSourceLabel ?? _state.ActiveSourceLabel
            };
            snapshot = _state;
        }

        try
        {
            StateChanged?.Invoke(this, snapshot);
        }
        catch { }

        return snapshot;
    }

    private UpdateStateSnapshot EmitSnapshot(UpdateStateSnapshot snapshot)
    {
        lock (_stateLock)
        {
            _state = snapshot;
        }
        try
        {
            StateChanged?.Invoke(this, snapshot);
        }
        catch { }
        return snapshot;
    }

    public async Task<UpdateStateSnapshot> CheckForUpdatesAsync(bool silent = false, CancellationToken externalCt = default)
    {
        UpdateStateSnapshot previous;
        CancellationTokenSource cts;
        lock (_stateLock)
        {
            if (_disposed) return _state;
            _nextCheckAtUtc = DateTimeOffset.UtcNow + AutoCheckInterval;
            ScheduleAutoCheckLocked();

            if (_state.Phase is UpdatePhase.Checking
                or UpdatePhase.Downloading
                or UpdatePhase.Verifying
                or UpdatePhase.Extracting
                or UpdatePhase.Installing)
            {
                return _state;
            }

            previous = _state;
            cts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
            _checkCts = cts;
            _checkIsSilent = silent;
        }

        EmitState(
            phase: UpdatePhase.Checking,
            receivedBytes: 0,
            totalBytes: 0,
            percent: null,
            percentProvided: true,
            error: string.Empty,
            activeSourceLabel: string.Empty);

        try
        {
            var found = await FindUpdateAsync(cts.Token).ConfigureAwait(false);
            cts.Token.ThrowIfCancellationRequested();

            lock (_stateLock)
            {
                _activeInfo = found;
            }

            if (found == null)
            {
                return EmitState(
                    phase: UpdatePhase.UpToDate,
                    update: null,
                    updateProvided: true,
                    receivedBytes: 0,
                    totalBytes: 0,
                    percent: null,
                    percentProvided: true,
                    error: string.Empty,
                    activeSourceLabel: string.Empty);
            }

            return EmitState(
                phase: UpdatePhase.Available,
                update: found,
                updateProvided: true,
                receivedBytes: 0,
                totalBytes: found.AssetSize,
                percent: null,
                percentProvided: true,
                error: string.Empty,
                activeSourceLabel: string.Empty);
        }
        catch (OperationCanceledException) when (silent)
        {
            return EmitSnapshot(previous);
        }
        catch (Exception ex)
        {
            string message = UpdateFormatHelper.FriendlyErrorMessage(ex.Message);
            Debug.WriteLine($"[AppUpdateService] CheckForUpdatesAsync failed: {message}");
            if (silent) return EmitSnapshot(previous);
            lock (_stateLock)
            {
                _activeInfo = null;
            }
            return EmitState(
                phase: UpdatePhase.Error,
                update: null,
                updateProvided: true,
                receivedBytes: 0,
                totalBytes: 0,
                percent: null,
                percentProvided: true,
                error: message,
                activeSourceLabel: string.Empty);
        }
        finally
        {
            lock (_stateLock)
            {
                if (ReferenceEquals(_checkCts, cts))
                {
                    _checkCts = null;
                    _checkIsSilent = false;
                }
            }
            cts.Dispose();
        }
    }

    public async Task<UpdateReleaseInfo?> FindUpdateAsync(CancellationToken ct = default)
    {
        try
        {
            var releasesBytes = await FetchReleaseListBytesAsync(AppUpdateSecurity.ReleasesApiUrl, ct).ConfigureAwait(false);
            using var doc = ParseReleaseListJson(releasesBytes);
            return AppUpdateSecurity.SelectBestRelease(doc.RootElement, _currentVersion, _mode);
        }
        catch (GitHubUnavailableException)
        {
            ct.ThrowIfCancellationRequested();

            bool officialManifestLoaded = false;
            try
            {
                var manifestBytes = await FetchReleaseListBytesAsync(AppUpdateSecurity.ReleasesManifestUrl, ct).ConfigureAwait(false);
                officialManifestLoaded = true;
                using var doc = ParseReleaseListJson(manifestBytes);
                var best = AppUpdateSecurity.SelectBestRelease(doc.RootElement, _currentVersion, _mode);
                if (best != null || AppUpdateSecurity.SelectBestRelease(doc.RootElement, "0.0.0", _mode) != null)
                {
                    return best;
                }
            }
            catch (Exception manifestEx) when (manifestEx is not OperationCanceledException)
            {
                ct.ThrowIfCancellationRequested();
                if (manifestEx is not GitHubUnavailableException)
                {
                    throw;
                }
            }

            if (officialManifestLoaded)
            {
                throw;
            }

            var mirrorResult = await FindUpdateViaMirrorsAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (mirrorResult.Matched)
            {
                return mirrorResult.Info;
            }

            throw;
        }
    }

    private static JsonDocument ParseReleaseListJson(byte[] bytes)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(bytes);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("GitHub 返回的版本信息无效，请稍后重试。", ex);
        }

        if (doc.RootElement.ValueKind != JsonValueKind.Array)
        {
            doc.Dispose();
            throw new InvalidDataException("GitHub 返回的版本信息格式无效，请稍后重试。");
        }
        return doc;
    }

    private async Task<byte[]> FetchReleaseListBytesAsync(string url, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(MetaTimeoutMs);
        string accept = string.Equals(url, AppUpdateSecurity.ReleasesApiUrl, StringComparison.Ordinal)
            ? "application/vnd.github+json"
            : "*/*";

        try
        {
            using var response = await SendWithRedirectsAsync(
                url,
                accept,
                AppUpdateSecurity.TrustedUpdateUrl,
                markUnavailableOnTransportError: true,
                timeoutCts.Token).ConfigureAwait(false);

            return await ReadLimitedBytesAsync(response, AppUpdateSecurity.MaxReleasesJsonBytes, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new GitHubUnavailableException("检查更新超时", ex);
        }
    }

    private async Task<HttpResponseMessage> SendWithRedirectsAsync(
        string startUrl,
        string accept,
        Func<string, string> validator,
        bool markUnavailableOnTransportError,
        CancellationToken ct)
    {
        string current = validator(startUrl);
        for (int redirect = 0; redirect <= AppUpdateSecurity.MaxRedirects; redirect++)
        {
            ct.ThrowIfCancellationRequested();
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            request.Headers.TryAddWithoutValidation("Accept", accept);
            request.Headers.TryAddWithoutValidation("User-Agent", $"Jot/{_currentVersion}");

            HttpResponseMessage response;
            try
            {
                response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
            {
                if (!markUnavailableOnTransportError) throw;
                throw new GitHubUnavailableException(ex.Message, ex);
            }

            int statusCode = (int)response.StatusCode;
            if (statusCode is 301 or 302 or 303 or 307 or 308)
            {
                var location = response.Headers.Location;
                response.Dispose();
                if (location == null)
                {
                    throw new InvalidDataException("更新重定向缺少目标地址。");
                }
                var resolved = new Uri(new Uri(current), location);
                current = validator(resolved.AbsoluteUri);
                continue;
            }

            if (!response.IsSuccessStatusCode)
            {
                response.Dispose();
                if (statusCode is 403 or 429)
                {
                    throw new GitHubUnavailableException($"GitHub 接口请求受限 (HTTP {statusCode})");
                }
                throw new InvalidDataException($"GitHub 更新检查失败 (HTTP {statusCode})");
            }

            return response;
        }

        throw new InvalidDataException("更新重定向次数过多。");
    }

    private static async Task<byte[]> ReadLimitedBytesAsync(HttpResponseMessage response, int maxBytes, CancellationToken ct)
    {
        if (response.Content.Headers.ContentLength is long contentLength && contentLength > maxBytes)
        {
            throw new InvalidDataException("更新响应体积超出限制。");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        byte[] buffer = new byte[16 * 1024];
        int total = 0;

        while (true)
        {
            int read;
            try
            {
                read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException)
            {
                throw new GitHubUnavailableException(ex.Message, ex);
            }

            if (read == 0) break;
            total += read;
            if (total > maxBytes)
            {
                throw new InvalidDataException("更新响应体积超出限制。");
            }
            ms.Write(buffer, 0, read);
        }

        return ms.ToArray();
    }

    private sealed record MirrorVote(string MirrorBase, string Apex, string Key, UpdateReleaseInfo? Info);
    private sealed record MirrorConsensusResult(bool Matched, UpdateReleaseInfo? Info);

    private sealed class VoteBucket
    {
        public HashSet<string> Apexes { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> Mirrors { get; } = new();
        public UpdateReleaseInfo? Info { get; set; }
        public bool HasBuiltIn { get; set; }
    }

    private async Task<MirrorVote?> ProbeMirrorManifestAsync(string mirrorBase, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(MirrorMetaTimeoutMs);
        try
        {
            string url = $"{mirrorBase}/{AppUpdateSecurity.ReleasesManifestUrl}";
            using var response = await SendWithRedirectsAsync(
                url,
                "*/*",
                target => AppUpdateSecurity.TrustedMirrorRequestUrl(target, mirrorBase),
                markUnavailableOnTransportError: true,
                timeoutCts.Token).ConfigureAwait(false);

            byte[] bytes = await ReadLimitedBytesAsync(response, AppUpdateSecurity.MaxReleasesJsonBytes, timeoutCts.Token).ConfigureAwait(false);
            timeoutCts.Token.ThrowIfCancellationRequested();

            using var doc = JsonDocument.Parse(bytes);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;

            var latestAny = AppUpdateSecurity.SelectBestRelease(doc.RootElement, "0.0.0", _mode);
            if (latestAny == null) return null;

            var best = AppUpdateSecurity.SelectBestRelease(doc.RootElement, _currentVersion, _mode);
            // 非开发模式下通过镜像发现的新版必须具备内联 64 位 SHA-256
            if (best != null && _mode != UpdateInstallMode.Dev && !AppUpdateSecurity.IsValidSha256Hex(best.Sha256))
            {
                return null;
            }

            string key = best != null
                ? (_mode == UpdateInstallMode.Dev
                    ? $"update:{best.TagName}|{best.LatestVersion}|{best.AssetName}|{best.AssetSize}|dev"
                    : $"update:{best.TagName}|{best.LatestVersion}|{best.AssetName}|{best.AssetSize}|{best.Sha256!.ToLowerInvariant()}")
                : $"uptodate:{latestAny.TagName}|{latestAny.LatestVersion}";

            string apex = AppUpdateSecurity.MirrorApex(new Uri(mirrorBase).Host);
            return new MirrorVote(mirrorBase, apex, key, best);
        }
        catch
        {
            return null;
        }
    }

    private async Task<IReadOnlyList<string>> FetchDynamicMirrorsAsync(ISet<string> excludedApexes, CancellationToken ct)
    {
        foreach (string listUrl in _mirrorListUrls)
        {
            if (ct.IsCancellationRequested) return Array.Empty<string>();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(MirrorListTimeoutMs);
            try
            {
                using var response = await SendWithRedirectsAsync(
                    listUrl,
                    "application/json",
                    AppUpdateSecurity.TrustedJsDelivrUrl,
                    markUnavailableOnTransportError: true,
                    timeoutCts.Token).ConfigureAwait(false);

                byte[] bytes = await ReadLimitedBytesAsync(response, AppUpdateSecurity.MaxMirrorListBytes, timeoutCts.Token).ConfigureAwait(false);
                timeoutCts.Token.ThrowIfCancellationRequested();

                using var doc = JsonDocument.Parse(bytes);
                var nodes = AppUpdateSecurity.ParseMirrorHubNodes(doc.RootElement, excludedApexes);
                if (nodes.Count > 0) return nodes;
            }
            catch
            {
                if (ct.IsCancellationRequested) return Array.Empty<string>();
            }
        }
        return Array.Empty<string>();
    }

    private async Task<MirrorConsensusResult> FindUpdateViaMirrorsAsync(CancellationToken ct)
    {
        var builtInSet = new HashSet<string>(_builtInMirrors, StringComparer.OrdinalIgnoreCase);
        var votes = new Dictionary<string, VoteBucket>(StringComparer.Ordinal);
        var triedApexes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var failedMirrors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var voteLock = new object();

        VoteBucket? RecordVote(MirrorVote vote)
        {
            lock (voteLock)
            {
                if (!votes.TryGetValue(vote.Key, out var bucket))
                {
                    bucket = new VoteBucket { Info = vote.Info };
                    votes[vote.Key] = bucket;
                }
                if (builtInSet.Contains(vote.MirrorBase)) bucket.HasBuiltIn = true;
                if (bucket.Apexes.Add(vote.Apex))
                {
                    bucket.Mirrors.Add(vote.MirrorBase);
                }

                // 防女巫攻击：必须至少有 2 个不同根域一致，且其中至少 1 票来自内置可信镜像
                return bucket.Apexes.Count >= AppUpdateSecurity.MirrorConsensusCount && bucket.HasBuiltIn
                    ? bucket
                    : null;
            }
        }

        MirrorConsensusResult BuildResult(VoteBucket bucket)
        {
            if (bucket.Info == null) return new MirrorConsensusResult(true, null);
            var orderedBases = bucket.Mirrors
                .Concat(_builtInMirrors.Where(m => !failedMirrors.Contains(m)))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(AppUpdateSecurity.MaxDownloadMirrors)
                .ToList()
                .AsReadOnly();
            return new MirrorConsensusResult(true, bucket.Info.WithMirrorBases(orderedBases));
        }

        async Task<MirrorConsensusResult?> ProbeBatchesAsync(IReadOnlyList<string> candidates)
        {
            for (int i = 0; i < candidates.Count; i += AppUpdateSecurity.MirrorConcurrency)
            {
                if (ct.IsCancellationRequested) return null;
                var batch = candidates.Skip(i).Take(AppUpdateSecurity.MirrorConcurrency).ToList();
                foreach (string b in batch)
                {
                    triedApexes.Add(AppUpdateSecurity.MirrorApex(new Uri(b).Host));
                }

                using var batchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                VoteBucket? winner = null;

                var tasks = batch.Select(async mirrorBase =>
                {
                    var vote = await ProbeMirrorManifestAsync(mirrorBase, batchCts.Token).ConfigureAwait(false);
                    if (vote == null)
                    {
                        lock (voteLock)
                        {
                            if (winner == null && !ct.IsCancellationRequested)
                            {
                                failedMirrors.Add(mirrorBase);
                            }
                        }
                        return;
                    }

                    VoteBucket? reached = RecordVote(vote);
                    if (reached != null)
                    {
                        lock (voteLock)
                        {
                            if (winner == null)
                            {
                                winner = reached;
                                try { batchCts.Cancel(); } catch { }
                            }
                        }
                    }
                }).ToList();

                await Task.WhenAll(tasks).ConfigureAwait(false);
                if (winner != null) return BuildResult(winner);
            }
            return null;
        }

        var builtInMatch = await ProbeBatchesAsync(_builtInMirrors).ConfigureAwait(false);
        if (builtInMatch != null) return builtInMatch;
        if (ct.IsCancellationRequested) return new MirrorConsensusResult(false, null);

        // 内置镜像 0 票有效时，绝不仅凭第三方动态节点列表两票放行安装包
        bool hasAnyBuiltInVote;
        lock (voteLock)
        {
            hasAnyBuiltInVote = votes.Values.Any(b => b.HasBuiltIn);
        }
        if (!hasAnyBuiltInVote)
        {
            return new MirrorConsensusResult(false, null);
        }

        var dynamicMirrors = await FetchDynamicMirrorsAsync(triedApexes, ct).ConfigureAwait(false);
        if (dynamicMirrors.Count > 0)
        {
            var dynamicMatch = await ProbeBatchesAsync(dynamicMirrors).ConfigureAwait(false);
            if (dynamicMatch != null) return dynamicMatch;
        }

        return new MirrorConsensusResult(false, null);
    }

    private sealed record CandidateSource(
        string? MirrorBase,
        string Url,
        string Apex,
        Func<string, string> Validator,
        bool IsOfficial,
        bool Cooling,
        string Label
    );

    private sealed class RacerState
    {
        public int Slot { get; }
        public CandidateSource Source { get; }
        public string PartPath { get; }
        public CancellationTokenSource Cts { get; }
        public long HeaderDeadlineMs;
        public long LastProgressMs;
        public long ReceivedBytes;
        public long TotalBytes;
        public long RecentRateBps;
        public long SlowSinceMs;
        public int HeadersValid;
        public int WorkerCancelled;
        public int Finished;
        public int HeaderTimedOut;
        public int ReadTimedOut;

        public RacerState(int slot, CandidateSource source, string partPath, CancellationTokenSource cts, long headerDeadlineMs)
        {
            Slot = slot;
            Source = source;
            PartPath = partPath;
            Cts = cts;
            HeaderDeadlineMs = headerDeadlineMs;
        }

        public void Cancel()
        {
            Interlocked.Exchange(ref WorkerCancelled, 1);
            try { Cts.Cancel(); } catch { }
        }
    }

    private enum RaceEventType
    {
        HeaderValid,
        Progress,
        Succeeded,
        Failed,
        DynamicReady
    }

    private sealed record RaceEvent(
        RaceEventType Type,
        RacerState? Racer,
        Exception? Error,
        IReadOnlyList<string>? DynamicBases
    );

    private bool IsCoolingMirror(string mirrorBase, long nowMs)
    {
        if (!_recentFailedMirrors.TryGetValue(mirrorBase, out long failedAt)) return false;
        if (nowMs - failedAt < _racePolicy.MirrorCooldownMs) return true;
        _recentFailedMirrors.TryRemove(new KeyValuePair<string, long>(mirrorBase, failedAt));
        return false;
    }

    private void AddMirrorCandidates(
        IEnumerable<string> rawBases,
        int maxCount,
        string assetUrl,
        long nowMs,
        HashSet<string> seenUrls,
        HashSet<string> seenApexes,
        List<CandidateSource> healthyOut,
        List<CandidateSource> coolingOut)
    {
        int added = 0;
        foreach (string raw in rawBases)
        {
            if (added >= maxCount) break;
            string validated;
            try
            {
                validated = AppUpdateSecurity.ValidateMirrorBase(raw);
            }
            catch
            {
                continue;
            }

            string fullUrl = $"{validated}/{assetUrl}";
            if (!seenUrls.Add(fullUrl)) continue;
            string host = new Uri(validated).Host;
            string apex = AppUpdateSecurity.MirrorApex(host);
            seenApexes.Add(apex);
            string capturedBase = validated;
            bool cooling = IsCoolingMirror(capturedBase, nowMs);
            var source = new CandidateSource(
                capturedBase,
                fullUrl,
                apex,
                target => AppUpdateSecurity.TrustedMirrorRequestUrl(target, capturedBase),
                IsOfficial: false,
                Cooling: cooling,
                Label: host);

            if (cooling) coolingOut.Add(source);
            else healthyOut.Add(source);
            added++;
        }
    }

    private static CandidateSource? PollDistinctApex(LinkedList<CandidateSource> queue, HashSet<string> activeApexes)
    {
        var node = queue.First;
        while (node != null)
        {
            if (!activeApexes.Contains(node.Value.Apex))
            {
                var chosen = node.Value;
                queue.Remove(node);
                return chosen;
            }
            node = node.Next;
        }
        return null;
    }

    private static CandidateSource? PollNextCandidate(
        LinkedList<CandidateSource> healthyQueue,
        LinkedList<CandidateSource> coolingQueue,
        HashSet<string> activeApexes,
        bool preferDistinctApex)
    {
        if (preferDistinctApex)
        {
            var distinctHealthy = PollDistinctApex(healthyQueue, activeApexes);
            if (distinctHealthy != null) return distinctHealthy;
            var distinctCooling = PollDistinctApex(coolingQueue, activeApexes);
            if (distinctCooling != null) return distinctCooling;
        }
        if (healthyQueue.First != null)
        {
            var first = healthyQueue.First.Value;
            healthyQueue.RemoveFirst();
            return first;
        }
        if (coolingQueue.First != null)
        {
            var first = coolingQueue.First.Value;
            coolingQueue.RemoveFirst();
            return first;
        }
        return null;
    }

    private static void ValidateAssetResponseHeader(HttpResponseMessage response, long expectedAssetSize)
    {
        string? mediaType = response.Content.Headers.ContentType?.MediaType;
        if (!string.IsNullOrWhiteSpace(mediaType))
        {
            string normalized = mediaType.Trim();
            if (InvalidDownloadMediaPrefixes.Any(p => normalized.StartsWith(p, StringComparison.OrdinalIgnoreCase))
                || InvalidDownloadMediaTypes.Contains(normalized))
            {
                throw new InvalidDataException($"下载源返回了非安装包内容 ({normalized})");
            }
        }

        if (response.Content.Headers.ContentLength is long contentLength)
        {
            if (contentLength > AppUpdateSecurity.MaxUpdateAssetBytes)
            {
                throw new InvalidDataException("更新安装包大小超过限制。");
            }
            if (expectedAssetSize > 0 && contentLength != expectedAssetSize)
            {
                throw new InvalidDataException("安装包体积与发布清单不匹配。");
            }
        }
    }

    private async Task<string> FetchOfficialChecksumAsync(UpdateReleaseInfo info, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(info.ChecksumUrl) || string.IsNullOrWhiteSpace(info.AssetName))
        {
            throw new InvalidDataException("缺少安装包 SHA-256 校验值。");
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(_racePolicy.ResponseHeaderTimeoutMs);
        using var response = await SendWithRedirectsAsync(
            info.ChecksumUrl,
            "*/*",
            AppUpdateSecurity.TrustedUpdateUrl,
            markUnavailableOnTransportError: true,
            timeoutCts.Token).ConfigureAwait(false);

        byte[] bytes = await ReadLimitedBytesAsync(response, AppUpdateSecurity.MaxChecksumsBytes, timeoutCts.Token).ConfigureAwait(false);
        string text = Encoding.UTF8.GetString(bytes);
        string? sha = AppUpdateSecurity.ParseSha256Sums(text, info.AssetName);
        if (string.IsNullOrEmpty(sha))
        {
            throw new InvalidDataException("校验清单中缺少对应安装包的 SHA-256 校验值。");
        }
        return sha;
    }

    private static string EnsureSafeUpdatesDir(string dataDir)
    {
        string updatesDir = Path.Combine(dataDir, "updates");
        if (IsUpdateWorkerActive(dataDir))
        {
            throw new InvalidOperationException("更新正在进行中，请等待 Jot 重新打开。");
        }
        CleanupStaleUpdates(dataDir);
        string rollbackDir = Path.Combine(updatesDir, "rollback");
        if (Directory.Exists(rollbackDir) && Directory.EnumerateFileSystemEntries(rollbackDir).Any())
        {
            throw new InvalidOperationException("上次更新的备份尚未恢复，请保留 updates/rollback 目录并手动更新。");
        }

        AppUpdateSecurity.EnsurePlainPath(dataDir);
        Directory.CreateDirectory(updatesDir);
        AppUpdateSecurity.EnsurePlainPath(updatesDir);
        return updatesDir;
    }

    private static void ValidateAssetFileName(string? assetName)
    {
        if (string.IsNullOrWhiteSpace(assetName)
            || assetName.Contains('/')
            || assetName.Contains('\\')
            || assetName.Contains("..", StringComparison.Ordinal)
            || Path.GetFileName(assetName) != assetName)
        {
            throw new UpdateSecurityException("非法安装包文件名。");
        }
    }

    public async Task<(string UpdatesDir, string AssetPath)> DownloadVerifiedAssetAsync(
        UpdateReleaseInfo info,
        int opId,
        CancellationToken externalCt)
    {
        ValidateAssetFileName(info.AssetName);
        if (string.IsNullOrWhiteSpace(info.AssetUrl))
        {
            throw new InvalidDataException("缺少有效的安装包下载地址。");
        }

        string updatesDir = EnsureSafeUpdatesDir(_dataDir);
        string normalizedUpdatesPrefix = Path.GetFullPath(updatesDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        string finalPath = Path.GetFullPath(Path.Combine(updatesDir, info.AssetName!));
        if (!finalPath.StartsWith(normalizedUpdatesPrefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new UpdateSecurityException("非法安装包文件名。");
        }
        TryDeleteFile(finalPath);

        EnsureOpActive(opId, externalCt);

        // 若清单未内联 SHA-256，必须先从官方获取校验清单并钉死哈希
        string expectedSha = info.Sha256 ?? await FetchOfficialChecksumAsync(info, externalCt).ConfigureAwait(false);
        if (!AppUpdateSecurity.IsValidSha256Hex(expectedSha))
        {
            throw new UpdateSecurityException("安装包 SHA-256 校验值格式无效。");
        }
        byte[] expectedHashBytes = Convert.FromHexString(expectedSha);

        EnsureOpActive(opId, externalCt);

        long nowMs = Environment.TickCount64;
        if (_recentFailedMirrors.Count > 128)
        {
            foreach (var kv in _recentFailedMirrors)
            {
                if (nowMs - kv.Value >= _racePolicy.MirrorCooldownMs)
                {
                    _recentFailedMirrors.TryRemove(kv.Key, out _);
                }
            }
        }

        var healthyQueue = new LinkedList<CandidateSource>();
        var coolingQueue = new LinkedList<CandidateSource>();
        var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenApexes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var official = new CandidateSource(
            MirrorBase: null,
            Url: info.AssetUrl,
            Apex: "github.com",
            Validator: AppUpdateSecurity.TrustedUpdateUrl,
            IsOfficial: true,
            Cooling: false,
            Label: "github.com");

        var healthyMirrors = new List<CandidateSource>();
        var coolingMirrors = new List<CandidateSource>();
        bool preferMirrorsFirst = info.MirrorBases.Count > 0;

        if (preferMirrorsFirst)
        {
            var combined = info.MirrorBases.Concat(_builtInMirrors);
            AddMirrorCandidates(combined, AppUpdateSecurity.MaxDownloadMirrors, info.AssetUrl, nowMs,
                seenUrls, seenApexes, healthyMirrors, coolingMirrors);
            foreach (var m in healthyMirrors) healthyQueue.AddLast(m);
            if (seenUrls.Add(official.Url)) healthyQueue.AddLast(official);
            foreach (var m in coolingMirrors) coolingQueue.AddLast(m);
        }
        else
        {
            if (seenUrls.Add(official.Url)) healthyQueue.AddLast(official);
            AddMirrorCandidates(_builtInMirrors, AppUpdateSecurity.MaxDownloadMirrors, info.AssetUrl, nowMs,
                seenUrls, seenApexes, healthyMirrors, coolingMirrors);
            foreach (var m in healthyMirrors) healthyQueue.AddLast(m);
            foreach (var m in coolingMirrors) coolingQueue.AddLast(m);
        }

        if (healthyQueue.Count == 0 && coolingQueue.Count == 0 && _mirrorListUrls.Count == 0)
        {
            throw new IOException("缺少可用的下载源。");
        }

        var channel = Channel.CreateUnbounded<RaceEvent>();
        var inFlight = new List<RacerState>();
        var allRacers = new List<RacerState>();
        var racerTasks = new List<Task>();
        var activeApexes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var promotionLock = new object();
        int wonFlag = 0;
        int raceClosedFlag = 0;
        int slotSeq = 0;
        bool won = false;
        bool dynamicStarted = false;
        bool dynamicDone = _mirrorListUrls.Count == 0;
        bool loserCutActive = false;
        bool hasValidProgress = false;
        Exception? lastFailure = null;
        RacerState? leader = null;
        long raceStartMs = Environment.TickCount64;
        long lastLaunchMs = raceStartMs;
        long rehedgeProtectUntilMs = 0;
        long maxEmittedBytes = 0;
        int? maxEmittedPercent = null;
        long lastProgressEmitMs = 0;

        using var raceGuardCts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);

        void LaunchSource(CandidateSource src)
        {
            int slot = slotSeq++;
            string partPath = Path.GetFullPath(Path.Combine(updatesDir, $"{info.AssetName}.r{slot}.part"));
            if (!partPath.StartsWith(normalizedUpdatesPrefix, StringComparison.OrdinalIgnoreCase))
            {
                throw new UpdateSecurityException("非法临时更新路径。");
            }
            var racerCts = CancellationTokenSource.CreateLinkedTokenSource(raceGuardCts.Token);
            var racer = new RacerState(slot, src, partPath, racerCts, Environment.TickCount64 + _racePolicy.ResponseHeaderTimeoutMs);
            inFlight.Add(racer);
            allRacers.Add(racer);
            activeApexes.Add(src.Apex);
            lastLaunchMs = Environment.TickCount64;

            racerTasks.Add(Task.Run(() => RunRacerAsync(
                racer,
                finalPath,
                info.AssetSize,
                expectedHashBytes,
                promotionLock,
                () => Volatile.Read(ref raceClosedFlag) == 1,
                () => Interlocked.CompareExchange(ref wonFlag, 1, 0) == 0,
                () => Interlocked.Exchange(ref wonFlag, 0),
                channel.Writer,
                externalCt)));
        }

        void StartDynamicFetchIfNeeded()
        {
            if (dynamicStarted || _mirrorListUrls.Count == 0 || raceGuardCts.IsCancellationRequested) return;
            dynamicStarted = true;
            var excludeSnapshot = new HashSet<string>(seenApexes, StringComparer.OrdinalIgnoreCase);
            racerTasks.Add(Task.Run(async () =>
            {
                IReadOnlyList<string> nodes = Array.Empty<string>();
                try
                {
                    nodes = await FetchDynamicMirrorsAsync(excludeSnapshot, raceGuardCts.Token).ConfigureAwait(false);
                }
                catch { }
                channel.Writer.TryWrite(new RaceEvent(RaceEventType.DynamicReady, null, null, nodes));
            }));
        }

        var watchdogTask = Task.Run(async () =>
        {
            while (!raceGuardCts.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(120, raceGuardCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                long tickNow = Environment.TickCount64;
                List<RacerState> snapshot;
                lock (inFlight)
                {
                    snapshot = inFlight.ToList();
                }
                foreach (var r in snapshot)
                {
                    if (Volatile.Read(ref r.Finished) == 1 || Volatile.Read(ref r.WorkerCancelled) == 1) continue;
                    if (Volatile.Read(ref r.HeadersValid) == 0)
                    {
                        if (tickNow >= Interlocked.Read(ref r.HeaderDeadlineMs))
                        {
                            Interlocked.Exchange(ref r.HeaderTimedOut, 1);
                            r.Cancel();
                        }
                    }
                    else if (tickNow - Interlocked.Read(ref r.LastProgressMs) >= _racePolicy.FinalReadTimeoutMs)
                    {
                        Interlocked.Exchange(ref r.ReadTimedOut, 1);
                        r.Cancel();
                    }
                }
            }
        });

        try
        {
            int initialCount = preferMirrorsFirst ? _racePolicy.InitialMirrorConcurrency : 1;
            for (int i = 0; i < initialCount; i++)
            {
                CandidateSource? next = null;
                if (healthyQueue.Count > 0)
                {
                    next = PollDistinctApex(healthyQueue, activeApexes) ?? PollNextCandidate(healthyQueue, coolingQueue, activeApexes, false);
                }
                else if (inFlight.Count == 0 && coolingQueue.Count > 0)
                {
                    next = PollDistinctApex(coolingQueue, activeApexes) ?? PollNextCandidate(healthyQueue, coolingQueue, activeApexes, false);
                }
                if (next == null) break;
                lock (inFlight)
                {
                    LaunchSource(next);
                }
            }

            if (inFlight.Count == 0)
            {
                StartDynamicFetchIfNeeded();
            }

            while (true)
            {
                int currentInFlight;
                lock (inFlight) currentInFlight = inFlight.Count;
                if (currentInFlight == 0 && healthyQueue.Count == 0 && coolingQueue.Count == 0 && dynamicDone)
                {
                    break;
                }

                EnsureOpActive(opId, externalCt);

                using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
                waitCts.CancelAfter(120);
                try
                {
                    if (await channel.Reader.WaitToReadAsync(waitCts.Token).ConfigureAwait(false))
                    {
                        while (channel.Reader.TryRead(out var ev))
                        {
                            if (ev.Type == RaceEventType.DynamicReady)
                            {
                                dynamicDone = true;
                                if (ev.DynamicBases != null && ev.DynamicBases.Count > 0)
                                {
                                    var dynHealthy = new List<CandidateSource>();
                                    var dynCooling = new List<CandidateSource>();
                                    AddMirrorCandidates(ev.DynamicBases, 6, info.AssetUrl, Environment.TickCount64,
                                        seenUrls, seenApexes, dynHealthy, dynCooling);
                                    foreach (var m in dynHealthy) healthyQueue.AddLast(m);
                                    foreach (var m in dynCooling) coolingQueue.AddLast(m);
                                }
                            }
                            else if (ev.Type == RaceEventType.Succeeded && ev.Racer != null)
                            {
                                EnsureOpActive(opId, externalCt);
                                won = true;
                                if (!ev.Racer.Source.IsOfficial && ev.Racer.Source.MirrorBase != null)
                                {
                                    _recentFailedMirrors.TryRemove(ev.Racer.Source.MirrorBase, out _);
                                }
                                lock (inFlight)
                                {
                                    foreach (var other in inFlight)
                                    {
                                        if (!ReferenceEquals(other, ev.Racer)) other.Cancel();
                                    }
                                }
                                long doneBytes = Math.Max(Interlocked.Read(ref ev.Racer.ReceivedBytes), info.AssetSize);
                                EmitState(
                                    phase: UpdatePhase.Downloading,
                                    receivedBytes: doneBytes,
                                    totalBytes: doneBytes,
                                    percent: 100,
                                    percentProvided: true,
                                    activeSourceLabel: ev.Racer.Source.Label);
                                return (updatesDir, finalPath);
                            }
                            else if (ev.Type == RaceEventType.Failed && ev.Racer != null)
                            {
                                lock (inFlight)
                                {
                                    inFlight.Remove(ev.Racer);
                                }
                                if (ReferenceEquals(ev.Racer, leader))
                                {
                                    leader = null;
                                    loserCutActive = false;
                                }
                                if (Volatile.Read(ref ev.Racer.WorkerCancelled) == 0 && !externalCt.IsCancellationRequested)
                                {
                                    lastFailure = ev.Error ?? new IOException("下载源失败");
                                    if (!ev.Racer.Source.IsOfficial && ev.Racer.Source.MirrorBase != null)
                                    {
                                        _recentFailedMirrors[ev.Racer.Source.MirrorBase] = Environment.TickCount64;
                                    }
                                }
                            }
                        }
                    }
                }
                catch (OperationCanceledException) when (!externalCt.IsCancellationRequested)
                {
                    // 定期巡检竞速进度、慢源剪枝与重对冲
                }

                EnsureOpActive(opId, externalCt);

                long loopNow = Environment.TickCount64;
                RacerState? best = null;
                int liveCount = 0;
                lock (inFlight)
                {
                    activeApexes.Clear();
                    foreach (var r in inFlight)
                    {
                        if (Volatile.Read(ref r.WorkerCancelled) == 1) continue;
                        liveCount++;
                        activeApexes.Add(r.Source.Apex);
                        if (Volatile.Read(ref r.HeadersValid) == 1)
                        {
                            long bytes = Interlocked.Read(ref r.ReceivedBytes);
                            if (bytes >= Math.Min(_racePolicy.ValidProgressBytes, Math.Max(1L, info.AssetSize)))
                            {
                                hasValidProgress = true;
                            }
                            if (best == null || bytes > Interlocked.Read(ref best.ReceivedBytes))
                            {
                                best = r;
                            }
                        }
                    }
                }
                if (best != null) leader = best;

                // 领先者单调进度上报（SHA-256 通过前封顶 99%）
                if (leader != null && Volatile.Read(ref leader.HeadersValid) == 1)
                {
                    long rec = Interlocked.Read(ref leader.ReceivedBytes);
                    long total = Math.Max(Interlocked.Read(ref leader.TotalBytes), info.AssetSize);
                    if (rec > maxEmittedBytes && (lastProgressEmitMs == 0 || loopNow - lastProgressEmitMs >= ProgressThrottleMs))
                    {
                        maxEmittedBytes = rec;
                        lastProgressEmitMs = loopNow;
                        int? pct = total > 0 ? Math.Min(99, (int)Math.Round(rec * 100.0 / total)) : null;
                        if (pct.HasValue && (!maxEmittedPercent.HasValue || pct.Value > maxEmittedPercent.Value))
                        {
                            maxEmittedPercent = pct;
                        }
                        EmitState(
                            phase: UpdatePhase.Downloading,
                            receivedBytes: maxEmittedBytes,
                            totalBytes: total,
                            percent: maxEmittedPercent,
                            percentProvided: true,
                            activeSourceLabel: leader.Source.Label);
                    }
                }

                long leaderIdleMs = leader != null ? loopNow - Interlocked.Read(ref leader.LastProgressMs) : 0;

                // 领先者速率良好且推进显著时，剪枝其余落后竞速源
                if (leader != null && !loserCutActive
                    && leaderIdleMs < _racePolicy.LeaderStallMs
                    && loopNow >= rehedgeProtectUntilMs
                    && Interlocked.Read(ref leader.ReceivedBytes) >= _racePolicy.FastLeaderMinBytes
                    && Interlocked.Read(ref leader.RecentRateBps) >= _racePolicy.FastLeaderRateBps)
                {
                    loserCutActive = true;
                    Interlocked.Exchange(ref leader.SlowSinceMs, 0);
                    lock (inFlight)
                    {
                        foreach (var other in inFlight)
                        {
                            if (!ReferenceEquals(other, leader)) other.Cancel();
                        }
                    }
                }

                // 领先者停滞或持续低速时重新对冲（不杀掉领先者）
                bool leaderStruggling = false;
                if (leader != null && (loserCutActive || (hasValidProgress && liveCount == 1)) && loopNow >= rehedgeProtectUntilMs)
                {
                    long rate = Interlocked.Read(ref leader.RecentRateBps);
                    if (leaderIdleMs >= _racePolicy.LeaderStallMs)
                    {
                        leaderStruggling = true;
                    }
                    else if (rate > 0 && rate < _racePolicy.SlowLeaderRateBps)
                    {
                        long slowStart = Interlocked.Read(ref leader.SlowSinceMs);
                        if (slowStart == 0)
                        {
                            Interlocked.Exchange(ref leader.SlowSinceMs, loopNow);
                        }
                        else if (loopNow - slowStart >= _racePolicy.SlowLeaderWindowMs)
                        {
                            leaderStruggling = true;
                        }
                    }
                    else
                    {
                        Interlocked.Exchange(ref leader.SlowSinceMs, 0);
                    }
                }

                if (!dynamicStarted && _mirrorListUrls.Count > 0)
                {
                    bool needDynamic = (liveCount == 0 && healthyQueue.Count == 0 && coolingQueue.Count == 0)
                        || (!hasValidProgress && (loopNow - raceStartMs >= _racePolicy.HedgeDelayMs || healthyQueue.Count == 0))
                        || leaderStruggling;
                    if (needDynamic) StartDynamicFetchIfNeeded();
                }

                int totalTracked;
                lock (inFlight) totalTracked = inFlight.Count;

                int targetToLaunch = 0;
                if (leaderStruggling)
                {
                    loserCutActive = false;
                    Interlocked.Exchange(ref leader!.RecentRateBps, 0);
                    Interlocked.Exchange(ref leader.SlowSinceMs, 0);
                    rehedgeProtectUntilMs = loopNow + _racePolicy.HedgeDelayMs;
                    int liveSlots = Math.Max(0, _racePolicy.MaxConcurrency - liveCount);
                    int totalCap = Math.Max(0, _racePolicy.MaxConcurrency + 2 - totalTracked);
                    targetToLaunch = Math.Min(2, Math.Min(liveSlots, totalCap));
                }
                else if (liveCount == 0)
                {
                    int targetWave = preferMirrorsFirst ? _racePolicy.InitialMirrorConcurrency : 1;
                    targetToLaunch = Math.Min(targetWave, Math.Max(0, _racePolicy.MaxConcurrency - totalTracked));
                }
                else if (!hasValidProgress && !loserCutActive
                    && loopNow - lastLaunchMs >= _racePolicy.HedgeDelayMs
                    && totalTracked < _racePolicy.MaxConcurrency)
                {
                    targetToLaunch = 1;
                }
                else if (!hasValidProgress && !loserCutActive
                    && preferMirrorsFirst
                    && liveCount < _racePolicy.InitialMirrorConcurrency
                    && healthyQueue.Count > 0
                    && totalTracked < _racePolicy.MaxConcurrency)
                {
                    targetToLaunch = 1;
                }

                for (int i = 0; i < targetToLaunch; i++)
                {
                    bool allowCooling = liveCount == 0 || !hasValidProgress || leaderStruggling;
                    var next = allowCooling
                        ? PollNextCandidate(healthyQueue, coolingQueue, activeApexes, true)
                        : PollDistinctApex(healthyQueue, activeApexes);
                    if (next == null && healthyQueue.Count > 0)
                    {
                        next = PollNextCandidate(healthyQueue, coolingQueue, activeApexes, false);
                    }
                    if (next == null) break;
                    lock (inFlight)
                    {
                        LaunchSource(next);
                    }
                    liveCount++;
                }
            }

            throw lastFailure ?? new IOException("所有下载源均失败，请稍后重试。");
        }
        finally
        {
            raceGuardCts.Cancel();
            List<RacerState> tracked;
            List<Task> pendingTasks;
            lock (inFlight)
            {
                tracked = allRacers.ToList();
                pendingTasks = racerTasks.ToList();
            }
            foreach (var r in tracked)
            {
                r.Cancel();
            }
            lock (promotionLock)
            {
                Interlocked.Exchange(ref raceClosedFlag, 1);
                if (!won) TryDeleteFile(finalPath);
            }
            try { await watchdogTask.ConfigureAwait(false); } catch { }
            try { await Task.WhenAll(pendingTasks).ConfigureAwait(false); } catch { }
            foreach (var r in tracked)
            {
                TryDeleteFile(r.PartPath);
                r.Cts.Dispose();
            }
        }
    }

    private async Task RunRacerAsync(
        RacerState state,
        string finalPath,
        long expectedAssetSize,
        byte[] expectedHashBytes,
        object promotionLock,
        Func<bool> isRaceClosed,
        Func<bool> tryClaimWin,
        Action releaseWin,
        ChannelWriter<RaceEvent> writer,
        CancellationToken externalCt)
    {
        bool promoted = false;
        try
        {
            TryDeleteFile(state.PartPath);
            if (externalCt.IsCancellationRequested || Volatile.Read(ref state.WorkerCancelled) == 1)
            {
                throw new OperationCanceledException("更新请求已取消");
            }

            using var response = await SendWithRedirectsAsync(
                state.Source.Url,
                "*/*",
                state.Source.Validator,
                markUnavailableOnTransportError: true,
                state.Cts.Token).ConfigureAwait(false);

            if (Volatile.Read(ref state.HeaderTimedOut) == 1)
                throw new IOException("下载源连接超时");
            if (externalCt.IsCancellationRequested || Volatile.Read(ref state.WorkerCancelled) == 1)
                throw new OperationCanceledException("更新请求已取消");

            ValidateAssetResponseHeader(response, expectedAssetSize);

            long headerLen = response.Content.Headers.ContentLength ?? -1;
            long totalBytes = headerLen > 0 ? headerLen : Math.Max(0, expectedAssetSize);
            long nowInit = Environment.TickCount64;
            Interlocked.Exchange(ref state.TotalBytes, totalBytes);
            Interlocked.Exchange(ref state.LastProgressMs, nowInit);
            Interlocked.Exchange(ref state.HeadersValid, 1);
            writer.TryWrite(new RaceEvent(RaceEventType.HeaderValid, state, null, null));

            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long received = 0;
            long sampleStartMs = nowInit;
            long sampleStartBytes = 0;
            long sampleWindowMs = Math.Max(150, Math.Min(1000, _racePolicy.SlowLeaderWindowMs / 2));
            long lastEmitMs = 0;

            await using (var inStream = await response.Content.ReadAsStreamAsync(state.Cts.Token).ConfigureAwait(false))
            await using (var outStream = new FileStream(state.PartPath, FileMode.Create, FileAccess.Write, FileShare.None, 32 * 1024, useAsync: true))
            {
                byte[] buffer = new byte[32 * 1024];
                while (true)
                {
                    int read = await inStream.ReadAsync(buffer, state.Cts.Token).ConfigureAwait(false);
                    if (read == 0) break;

                    if (Volatile.Read(ref state.ReadTimedOut) == 1)
                        throw new IOException("下载源响应停滞");

                    received += read;
                    if (received > AppUpdateSecurity.MaxUpdateAssetBytes)
                        throw new InvalidDataException("更新安装包大小超过限制。");

                    long now = Environment.TickCount64;
                    Interlocked.Exchange(ref state.ReceivedBytes, received);
                    Interlocked.Exchange(ref state.LastProgressMs, now);

                    long elapsed = now - sampleStartMs;
                    if (elapsed >= sampleWindowMs)
                    {
                        long bps = (received - sampleStartBytes) * 1000 / Math.Max(1, elapsed);
                        Interlocked.Exchange(ref state.RecentRateBps, bps);
                        sampleStartMs = now;
                        sampleStartBytes = received;
                    }
                    else if (sampleStartBytes == 0 && now > nowInit)
                    {
                        long bps = received * 1000 / Math.Max(1, now - nowInit);
                        Interlocked.Exchange(ref state.RecentRateBps, bps);
                    }

                    hasher.AppendData(buffer, 0, read);
                    await outStream.WriteAsync(buffer.AsMemory(0, read), state.Cts.Token).ConfigureAwait(false);

                    if (lastEmitMs == 0 || now - lastEmitMs >= ProgressThrottleMs)
                    {
                        lastEmitMs = now;
                        writer.TryWrite(new RaceEvent(RaceEventType.Progress, state, null, null));
                    }
                }

                await outStream.FlushAsync(state.Cts.Token).ConfigureAwait(false);
            }

            if (externalCt.IsCancellationRequested || Volatile.Read(ref state.WorkerCancelled) == 1)
                throw new OperationCanceledException("更新请求已取消");

            if (expectedAssetSize > 0 && received != expectedAssetSize)
                throw new InvalidDataException("安装包下载不完整。");

            byte[] actualHash = hasher.GetHashAndReset();
            if (!CryptographicOperations.FixedTimeEquals(actualHash, expectedHashBytes))
            {
                throw new UpdateSecurityException("更新安装包 SHA-256 校验失败，文件可能已损坏。");
            }

            lock (promotionLock)
            {
                if (externalCt.IsCancellationRequested || Volatile.Read(ref state.WorkerCancelled) == 1 || isRaceClosed())
                {
                    throw new OperationCanceledException("更新请求已取消");
                }
                if (!tryClaimWin())
                {
                    throw new OperationCanceledException("其他下载源已率先完成");
                }
                try
                {
                    File.Move(state.PartPath, finalPath, overwrite: true);
                    promoted = true;
                }
                catch
                {
                    releaseWin();
                    throw;
                }
            }

            Interlocked.Exchange(ref state.Finished, 1);
            writer.TryWrite(new RaceEvent(RaceEventType.Succeeded, state, null, null));
        }
        catch (Exception ex)
        {
            if (Volatile.Read(ref state.HeaderTimedOut) == 1 && !externalCt.IsCancellationRequested && Volatile.Read(ref state.WorkerCancelled) == 0)
            {
                ex = new IOException("下载源连接超时", ex);
            }
            else if (Volatile.Read(ref state.ReadTimedOut) == 1 && !externalCt.IsCancellationRequested && Volatile.Read(ref state.WorkerCancelled) == 0)
            {
                ex = new IOException("下载源响应停滞", ex);
            }
            Interlocked.Exchange(ref state.Finished, 1);
            writer.TryWrite(new RaceEvent(RaceEventType.Failed, state, ex, null));
        }
        finally
        {
            Interlocked.Exchange(ref state.Finished, 1);
            if (!promoted) TryDeleteFile(state.PartPath);
        }
    }

    private void EnsureOpActive(int opId, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || _cancelRequested || opId != Volatile.Read(ref _activeOpId))
        {
            throw new OperationCanceledException("用户取消更新");
        }
    }

    public Task<UpdateStateSnapshot> StartUpdateAsync(CancellationToken externalCt = default)
    {
        UpdateReleaseInfo targetInfo;
        CancellationTokenSource cts;
        int opId;

        lock (_stateLock)
        {
            if (_disposed) return Task.FromResult(_state);
            if (_state.Phase is UpdatePhase.Checking
                or UpdatePhase.Downloading
                or UpdatePhase.Verifying
                or UpdatePhase.Extracting
                or UpdatePhase.Installing)
            {
                return Task.FromResult(_state);
            }

            if (_activeInfo == null || !_activeInfo.CanAutoUpdate)
            {
                return Task.FromResult(EmitState(phase: UpdatePhase.Error, error: "当前版本不支持应用内自动更新。"));
            }

            targetInfo = _activeInfo;
            opId = ++_activeOpId;
            _cancelRequested = false;
            cts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
            _activeCts = cts;
        }

        EmitState(
            phase: UpdatePhase.Downloading,
            receivedBytes: 0,
            totalBytes: targetInfo.AssetSize,
            percent: 0,
            percentProvided: true,
            error: string.Empty,
            activeSourceLabel: string.Empty);

        var task = Task.Run(async () =>
        {
            try
            {
                var (updatesDir, assetPath) = await DownloadVerifiedAssetAsync(targetInfo, opId, cts.Token).ConfigureAwait(false);
                EnsureOpActive(opId, cts.Token);

                EmitState(
                    phase: UpdatePhase.Verifying,
                    receivedBytes: Math.Max(CurrentState.ReceivedBytes, targetInfo.AssetSize),
                    totalBytes: Math.Max(CurrentState.TotalBytes, targetInfo.AssetSize),
                    percent: 100,
                    percentProvided: true,
                    error: string.Empty);

                string appDir = Path.GetDirectoryName(_execPath) ?? AppContext.BaseDirectory;
                string newRoot = string.Empty;

                if (_mode == UpdateInstallMode.Portable)
                {
                    AppUpdateSecurity.EnsurePlainPath(appDir);
                    EmitState(phase: UpdatePhase.Extracting, percent: 100, percentProvided: true, error: string.Empty);

                    string extractDir = Path.Combine(updatesDir, "extracted");
                    if (Directory.Exists(extractDir)) Directory.Delete(extractDir, recursive: true);
                    AppUpdateSecurity.ExtractZipSafely(assetPath, extractDir);
                    TryDeleteFile(assetPath);
                    newRoot = AppUpdateSecurity.LocatePortableAppRoot(extractDir, targetInfo.LatestVersion);
                }
                else if (_mode != UpdateInstallMode.Installed)
                {
                    throw new InvalidOperationException("不支持的更新运行模式。");
                }

                EnsureOpActive(opId, cts.Token);
                EmitState(phase: UpdatePhase.Installing, percent: 100, percentProvided: true, error: string.Empty);

                string scriptTemplatePath = Path.Combine(AppContext.BaseDirectory, "Assets", "Scripts", "apply-update.ps1");
                if (!File.Exists(scriptTemplatePath))
                {
                    throw new FileNotFoundException("缺少内置更新助手脚本 apply-update.ps1。", scriptTemplatePath);
                }

                string scriptDestPath = Path.Combine(updatesDir, _mode == UpdateInstallMode.Installed ? "apply-update.ps1" : "apply-portable-update.ps1");
                string scriptContent = await File.ReadAllTextAsync(scriptTemplatePath, Encoding.UTF8, cts.Token).ConfigureAwait(false);
                // Windows PowerShell 5.1 需要 UTF-8 BOM 正确识别中文字符串
                await File.WriteAllTextAsync(scriptDestPath, scriptContent, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), cts.Token).ConfigureAwait(false);

                // 在启动更新助手前先通过日记保存门禁，避免门禁失败时留下占锁的孤儿更新进程
                if (PrepareForQuitAsync != null)
                {
                    bool readyToQuit = await PrepareForQuitAsync().ConfigureAwait(false);
                    if (!readyToQuit)
                    {
                        throw new InvalidOperationException("当前有尚未成功保存的日记，已中止本次更新。");
                    }
                }

                // 在启动安装器前传递预期 SHA-256 以便脚本执行前复核（降低 TOCTOU 风险）
                string verifiedSha = targetInfo.Sha256 ?? string.Empty;
                if (string.IsNullOrEmpty(verifiedSha) && _mode == UpdateInstallMode.Installed)
                {
                    using var shaStream = File.OpenRead(assetPath);
                    verifiedSha = Convert.ToHexString(await SHA256.HashDataAsync(shaStream, cts.Token).ConfigureAwait(false)).ToLowerInvariant();
                }

                var workerEnv = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["JOT_UPDATER_PID"] = Environment.ProcessId.ToString(),
                    ["JOT_UPDATER_VERSION"] = targetInfo.LatestVersion,
                    ["JOT_UPDATER_INSTALLER"] = _mode == UpdateInstallMode.Installed ? assetPath : string.Empty,
                    ["JOT_UPDATER_SHA256"] = _mode == UpdateInstallMode.Installed ? verifiedSha : string.Empty,
                    ["JOT_UPDATER_APP_DIR"] = appDir,
                    ["JOT_UPDATER_NEW_DIR"] = newRoot,
                    ["JOT_UPDATER_UPDATES_DIR"] = updatesDir,
                    ["JOT_UPDATER_DATA_DIR"] = _dataDir,
                    ["JOT_UPDATER_TARGET_EXE"] = _execPath
                };

                var commitUpdate = await _spawnWorker(scriptDestPath, workerEnv).ConfigureAwait(false);
                if (commitUpdate == null)
                {
                    throw new InvalidOperationException("更新助手未就绪，Jot 将保持打开。");
                }

                await commitUpdate().ConfigureAwait(false);
                QuitApp?.Invoke();
                return CurrentState;
            }
            catch (Exception ex)
            {
                if (opId != Volatile.Read(ref _activeOpId))
                {
                    return CurrentState;
                }

                CleanupStaleUpdates(_dataDir);

                if (_cancelRequested || ex is OperationCanceledException)
                {
                    return EmitState(
                        phase: _activeInfo != null ? UpdatePhase.Available : UpdatePhase.Idle,
                        receivedBytes: 0,
                        totalBytes: _activeInfo?.AssetSize ?? 0,
                        percent: null,
                        percentProvided: true,
                        error: string.Empty,
                        activeSourceLabel: string.Empty);
                }

                string msg = UpdateFormatHelper.FriendlyErrorMessage(ex.Message);
                Debug.WriteLine($"[AppUpdateService] StartUpdateAsync failed: {msg}");
                return EmitState(
                    phase: UpdatePhase.Error,
                    receivedBytes: 0,
                    totalBytes: _activeInfo?.AssetSize ?? 0,
                    percent: null,
                    percentProvided: true,
                    error: msg,
                    activeSourceLabel: string.Empty);
            }
            finally
            {
                lock (_stateLock)
                {
                    if (ReferenceEquals(_activeCts, cts))
                    {
                        _activeCts = null;
                    }
                    if (_activeTask != null && _activeTask.IsCompleted)
                    {
                        _activeTask = null;
                    }
                }
                cts.Dispose();
            }
        });

        lock (_stateLock)
        {
            _activeTask = task;
        }
        return task;
    }

    public async Task<UpdateStateSnapshot> CancelUpdateAsync()
    {
        Task<UpdateStateSnapshot>? runningTask;
        CancellationTokenSource? cts;
        lock (_stateLock)
        {
            if (_state.Phase is UpdatePhase.Extracting or UpdatePhase.Installing)
            {
                return _state;
            }
            _activeOpId++;
            _cancelRequested = true;
            cts = _activeCts;
            _activeCts = null;
            runningTask = _activeTask;
        }

        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
        }
        if (runningTask != null)
        {
            try { await runningTask.ConfigureAwait(false); } catch { }
        }

        CleanupStaleUpdates(_dataDir);
        return EmitState(
            phase: _activeInfo != null ? UpdatePhase.Available : UpdatePhase.Idle,
            receivedBytes: 0,
            totalBytes: _activeInfo?.AssetSize ?? 0,
            percent: null,
            percentProvided: true,
            error: string.Empty,
            activeSourceLabel: string.Empty);
    }

    private static async Task<Func<Task>> DefaultSpawnPowerShellWorkerAsync(string scriptPath, Dictionary<string, string> extraEnv)
    {
        string updatesDir = Path.GetDirectoryName(scriptPath)!;
        string readyFile = Path.Combine(updatesDir, $"ready-{Guid.NewGuid():N}");
        string systemRoot = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (string.IsNullOrWhiteSpace(systemRoot)) systemRoot = @"C:\Windows";
        string powershellPath = Path.Combine(systemRoot, "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
        const string failureMessage = "更新助手未能启动，Jot 将保持打开。请重试或从发布页手动下载。";

        string encodedLauncher = Convert.ToBase64String(Encoding.Unicode.GetBytes(StartUpdateWorkerScript));
        var psi = new ProcessStartInfo
        {
            FileName = powershellPath,
            Arguments = $"-NoLogo -NoProfile -NonInteractive -EncodedCommand {encodedLauncher}",
            WorkingDirectory = updatesDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        foreach (var kv in extraEnv)
        {
            psi.Environment[kv.Key] = kv.Value;
        }
        psi.Environment["JOT_UPDATER_SCRIPT"] = scriptPath;
        psi.Environment["JOT_UPDATER_READY"] = readyFile;

        using var launcher = Process.Start(psi) ?? throw new InvalidOperationException(failureMessage);
        using var waitCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            await launcher.WaitForExitAsync(waitCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { launcher.Kill(); } catch { }
            throw new InvalidOperationException("等待更新助手超时，Jot 将保持打开。请稍后重试。");
        }

        if (launcher.ExitCode != 0 || !File.Exists(readyFile))
        {
            throw new InvalidOperationException(failureMessage);
        }

        string pidText = (await File.ReadAllTextAsync(readyFile, Encoding.UTF8).ConfigureAwait(false)).Trim();
        if (!int.TryParse(pidText, out int workerPid) || workerPid <= 0)
        {
            throw new InvalidOperationException(failureMessage);
        }

        return () =>
        {
            try
            {
                using var worker = Process.GetProcessById(workerPid);
                if (worker.HasExited) throw new InvalidOperationException(failureMessage);
            }
            catch
            {
                TryDeleteFile(readyFile);
                throw new InvalidOperationException(failureMessage);
            }

            try
            {
                string runningFile = Path.Combine(updatesDir, "running");
                File.Move(readyFile, runningFile, overwrite: true);
            }
            catch
            {
                TryDeleteFile(readyFile);
                throw;
            }
            return Task.CompletedTask;
        };
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch { }
    }

    public void Dispose()
    {
        lock (_stateLock)
        {
            if (_disposed) return;
            _disposed = true;
            _autoEnabled = false;
            _autoTimer?.Dispose();
            _autoTimer = null;
            try { _checkCts?.Cancel(); } catch { }
            if (_state.Phase is not (UpdatePhase.Extracting or UpdatePhase.Installing))
            {
                try { _activeCts?.Cancel(); } catch { }
            }
        }

        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }
}
