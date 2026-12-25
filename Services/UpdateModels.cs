using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Journal.Services;

/// <summary>
/// 应用分发与运行形态。
/// </summary>
public enum UpdateInstallMode
{
    Dev,
    Installed,
    Portable
}

/// <summary>
/// 自动更新状态机阶段。
/// </summary>
public enum UpdatePhase
{
    Idle,
    Checking,
    UpToDate,
    Available,
    Downloading,
    Verifying,
    Extracting,
    Installing,
    Error
}

/// <summary>
/// 已通过校验的候选发布版本信息。
/// </summary>
public sealed record UpdateReleaseInfo(
    string CurrentVersion,
    string LatestVersion,
    string TagName,
    string ReleaseUrl,
    string Notes,
    string PublishedAt,
    UpdateInstallMode Mode,
    bool CanAutoUpdate,
    string? AssetName,
    long AssetSize,
    string? AssetUrl,
    string? ChecksumUrl,
    string? Sha256,
    IReadOnlyList<string> MirrorBases
)
{
    public UpdateReleaseInfo WithMirrorBases(IReadOnlyList<string> mirrorBases) =>
        this with { MirrorBases = mirrorBases ?? Array.Empty<string>() };
}

/// <summary>
/// 向 UI 与订阅方广播的更新状态快照。
/// </summary>
public sealed record UpdateStateSnapshot(
    UpdatePhase Phase,
    UpdateInstallMode Mode,
    string CurrentVersion,
    UpdateReleaseInfo? Update,
    long ReceivedBytes,
    long TotalBytes,
    int? Percent,
    string Error,
    string ActiveSourceLabel = ""
);

/// <summary>
/// 上次未完成更新的提示信息。
/// </summary>
public sealed record PreviousUpdateFailure(
    string Detail,
    string LogPath
);

/// <summary>
/// 仅在连接中断、超时或 GitHub 限流 (HTTP 403/429) 时抛出，允许切换回退源。
/// 格式错误、体积超限与安全信任校验失败不得封装为此异常。
/// </summary>
public sealed class GitHubUnavailableException : Exception
{
    public GitHubUnavailableException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// 更新安全校验失败异常，禁止静默降级或绕过。
/// </summary>
public sealed class UpdateSecurityException : Exception
{
    public UpdateSecurityException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// 多源并发竞速下载策略参数（支持测试注入缩短超时）。
/// </summary>
public sealed record DownloadRacePolicy(
    int ConnectTimeoutMs = 8000,
    int ResponseHeaderTimeoutMs = 10000,
    int FinalReadTimeoutMs = 20000,
    int InitialMirrorConcurrency = 3,
    int MaxConcurrency = 4,
    int HedgeDelayMs = 2500,
    long ValidProgressBytes = 64 * 1024,
    long FastLeaderMinBytes = 512 * 1024,
    long FastLeaderRateBps = 256 * 1024,
    long SlowLeaderRateBps = 48 * 1024,
    int SlowLeaderWindowMs = 3000,
    int LeaderStallMs = 6000,
    int MirrorCooldownMs = 5 * 60 * 1000
)
{
    public static DownloadRacePolicy Default { get; } = new();
}

/// <summary>
/// 更新状态、体积、错误与纯文本发布说明格式化辅助方法。
/// </summary>
public static partial class UpdateFormatHelper
{
    [GeneratedRegex(@"!?\[([^\]]*)\]\(https?://[^)]+\)", RegexOptions.CultureInvariant)]
    private static partial Regex MarkdownLinkRegex();

    [GeneratedRegex(@"\*\*([^*]+)\*\*|`([^`]+)`", RegexOptions.CultureInvariant)]
    private static partial Regex MarkdownInlineRegex();

    [GeneratedRegex(@"(fetch failed|failed to fetch|failed to connect|unable to resolve|no such host|name or service not known|connection refused|connection reset|econnreset|socketexception|httpclient|ssl|tls|unexpected end of stream|broken pipe)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NetworkErrorRegex();

    [GeneratedRegex(@"(timed? ?out|timeout|taskcanceledexception|operationcanceledexception)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TimeoutErrorRegex();

    public static bool IsUpdating(UpdatePhase phase) =>
        phase is UpdatePhase.Downloading
            or UpdatePhase.Verifying
            or UpdatePhase.Extracting
            or UpdatePhase.Installing;

    public static string ModeDisplayName(UpdateInstallMode mode) => mode switch
    {
        UpdateInstallMode.Installed => "安装版",
        UpdateInstallMode.Portable => "便携版",
        _ => "开发版"
    };

    public static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "0 MB";
        if (bytes < 1024L * 1024L)
        {
            return $"{Math.Max(1, bytes / 1024.0):F0} KB";
        }
        return $"{bytes / (1024.0 * 1024.0):F1} MB";
    }

    public static string FriendlyErrorMessage(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "更新失败，请稍后重试。";
        string text = raw.Trim();
        if (text.Contains("SHA-256", StringComparison.OrdinalIgnoreCase)
            || text.Contains("安全", StringComparison.Ordinal)
            || text.Contains("取消", StringComparison.Ordinal)
            || text.Contains("占用", StringComparison.Ordinal)
            || text.Contains("回滚", StringComparison.Ordinal)
            || text.Contains("备份", StringComparison.Ordinal)
            || text.Contains("日记", StringComparison.Ordinal)
            || text.Contains("HTTP ", StringComparison.OrdinalIgnoreCase)
            || text.Contains("体积", StringComparison.Ordinal)
            || text.Contains("未完成", StringComparison.Ordinal))
        {
            return text;
        }
        if (TimeoutErrorRegex().IsMatch(text))
        {
            return "连接 GitHub 或镜像源超时，请检查网络或代理后重试。";
        }
        if (NetworkErrorRegex().IsMatch(text))
        {
            return "无法连接 GitHub 或镜像源，请检查网络或代理后重试。";
        }
        return text;
    }

    public static IReadOnlyList<string> FormatReleaseNoteLines(string? notes, string latestVersion)
    {
        if (string.IsNullOrWhiteSpace(notes))
        {
            return new[] { $"GitHub 已发布 Jot v{latestVersion}。" };
        }

        var lines = new List<string>();
        foreach (string rawLine in notes.Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.None))
        {
            string line = MarkdownLinkRegex().Replace(rawLine, "$1");
            line = MarkdownInlineRegex().Replace(line, m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value);
            line = line.Trim();
            if (!string.IsNullOrEmpty(line))
            {
                lines.Add(line);
            }
        }

        return lines.Count > 0
            ? lines
            : new[] { $"GitHub 已发布 Jot v{latestVersion}。" };
    }
}
