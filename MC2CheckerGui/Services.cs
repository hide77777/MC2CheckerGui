using MC2CheckerGui.Models;
using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace MC2CheckerGui.Services;

/// <summary>アプリケーション設定・タブセッション・日別ログ・Telegram 設定の永続化管理。</summary>
public static class SettingsService
{
    public static readonly string ToolsDir = Path.Combine(AppContext.BaseDirectory, "tools");
    public static readonly string YamlCacheDir = Path.Combine(AppContext.BaseDirectory, "yaml");
    public static readonly string LogsDir = Path.Combine(AppContext.BaseDirectory, "logs");
    public static readonly string SettingsPath = Path.Combine(AppContext.BaseDirectory, "settings.json");
    public static readonly string TabsSessionPath = Path.Combine(AppContext.BaseDirectory, "tabs_session.json");
    public static readonly string TgSessionPath = Path.Combine(ToolsDir, "tg_session.dat");
    public static readonly string TgConfigPath = Path.Combine(ToolsDir, "tg_config.json");

    public static int UiUpdateIntervalMs { get; set; } = 500;
    public static int MeasureTimeoutMs { get; set; } = 5000;
    public static int YellowThresholdMs { get; set; } = 400;
    public static int RedThresholdMs { get; set; } = 800;
    public static string MeasureIpMode { get; set; } = "IPV4";
    public const int LogRetentionDays = 30;

    private static readonly JsonSerializerOptions PrettyJson = new() { WriteIndented = true };
    private static readonly JsonSerializerOptions CompactJson = new() { WriteIndented = false };
    private static readonly JsonSerializerOptions ReadJson = new() { PropertyNameCaseInsensitive = true };
    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private static readonly Lock LogLock = new();

    private static T? LoadJson<T>(string path) where T : class
    {
        try
        {
            return File.Exists(path)
                ? JsonSerializer.Deserialize<T>(File.ReadAllText(path, Encoding.UTF8), ReadJson)
                : null;
        }
        catch { return null; }
    }

    private static void SaveJson<T>(string path, T data, bool indented = true)
    {
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(path, JsonSerializer.Serialize(data, indented ? PrettyJson : CompactJson), Utf8NoBom);
        }
        catch { }
    }

    public static AppSettings? LoadAppSettings() => LoadJson<AppSettings>(SettingsPath);
    public static void SaveAppSettings(AppSettings settings) => SaveJson(SettingsPath, settings, indented: true);
    public static TabsSessionData? LoadTabsSession() => LoadJson<TabsSessionData>(TabsSessionPath);
    public static void SaveTabsSession(TabsSessionData session) => SaveJson(TabsSessionPath, session, indented: false);

    public static void SaveResultFile(string filePath, SavedResultFile data)
    {
        data.Format = SavedResultFile.ExpectedFormat;
        data.Version = SavedResultFile.CurrentVersion;
        data.SavedAt = DateTime.Now;
        File.WriteAllText(filePath, JsonSerializer.Serialize(data, PrettyJson), Utf8NoBom);
    }

    public static bool TryLoadResultFile(string filePath, out SavedResultFile? result)
    {
        result = null;
        try
        {
            var text = File.ReadAllText(filePath, Encoding.UTF8);
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;

            if ((!doc.RootElement.TryGetProperty("Format", out var fmtProp) &&
                 !doc.RootElement.TryGetProperty("format", out fmtProp)) ||
                fmtProp.ValueKind != JsonValueKind.String ||
                !string.Equals(fmtProp.GetString(), SavedResultFile.ExpectedFormat, StringComparison.Ordinal))
                return false;

            if ((!doc.RootElement.TryGetProperty("Results", out var resProp) &&
                 !doc.RootElement.TryGetProperty("results", out resProp)) ||
                resProp.ValueKind != JsonValueKind.Array)
                return false;

            var parsed = JsonSerializer.Deserialize<SavedResultFile>(text, ReadJson);
            if (parsed == null ||
                !string.Equals(parsed.Format, SavedResultFile.ExpectedFormat, StringComparison.Ordinal) ||
                parsed.Version < 1 ||
                parsed.Results == null ||
                parsed.Results.Any(r => r == null || r.Node == null || r.Status == null))
                return false;

            result = parsed;
            return true;
        }
        catch { return false; }
    }

    public static string CleanupAndLoadAllLogs(int retentionDays = LogRetentionDays)
    {
        lock (LogLock)
        {
            try
            {
                if (!Directory.Exists(LogsDir)) return string.Empty;

                var cutoffDate = DateTime.Today.AddDays(-retentionDays);
                var validFiles = new List<(DateTime Date, string Path)>();

                foreach (var file in Directory.GetFiles(LogsDir, "*.log"))
                {
                    var name = Path.GetFileNameWithoutExtension(file);
                    if (!DateTime.TryParseExact(name, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var fileDate))
                        continue;

                    if (fileDate.Date < cutoffDate)
                    {
                        try { File.Delete(file); } catch { }
                    }
                    else
                    {
                        validFiles.Add((fileDate.Date, file));
                    }
                }

                if (validFiles.Count == 0) return string.Empty;

                var sb = new StringBuilder();
                foreach (var (_, path) in validFiles.OrderBy(x => x.Date))
                {
                    try
                    {
                        var content = File.ReadAllText(path, Encoding.UTF8);
                        if (string.IsNullOrEmpty(content)) continue;
                        sb.Append(content);
                        if (!content.EndsWith('\n')) sb.AppendLine();
                    }
                    catch { }
                }
                return sb.ToString();
            }
            catch { return string.Empty; }
        }
    }

    public static void AppendDailyLogLine(string line)
    {
        lock (LogLock)
        {
            try
            {
                Directory.CreateDirectory(LogsDir);
                var filePath = Path.Combine(LogsDir, $"{DateTime.Now:yyyy-MM-dd}.log");
                File.AppendAllText(filePath, line + Environment.NewLine, Utf8NoBom);
            }
            catch { }
        }
    }

    /// <summary>ファイル末尾の最終行のみをシークして高速置換する（全行再読込を回避）。</summary>
    public static void ReplaceLastDailyLogLine(string updatedLine)
    {
        lock (LogLock)
        {
            try
            {
                var filePath = Path.Combine(LogsDir, $"{DateTime.Now:yyyy-MM-dd}.log");
                if (!File.Exists(filePath)) return;

                using var fs = new FileStream(filePath, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
                long pos = fs.Length;
                if (pos == 0) return;

                // 末尾の改行（\r / \n）をスキップ
                while (pos > 0)
                {
                    fs.Position = pos - 1;
                    int b = fs.ReadByte();
                    if (b is '\r' or '\n') pos--;
                    else break;
                }

                // 直前の '\n' 位置を探索
                long lineStart = 0;
                while (pos > 0)
                {
                    fs.Position = pos - 1;
                    if (fs.ReadByte() == '\n')
                    {
                        lineStart = pos;
                        break;
                    }
                    pos--;
                }

                fs.SetLength(lineStart);
                fs.Position = lineStart;
                var bytes = Utf8NoBom.GetBytes(updatedLine + Environment.NewLine);
                fs.Write(bytes);
            }
            catch { }
        }
    }

    public static void DeleteAllLogFiles()
    {
        lock (LogLock)
        {
            try
            {
                if (!Directory.Exists(LogsDir)) return;
                foreach (var file in Directory.GetFiles(LogsDir, "*.log"))
                {
                    try { File.Delete(file); } catch { }
                }
            }
            catch { }
        }
    }

    public static TelegramConfig? LoadTelegramConfig()
    {
        var saved = LoadJson<TelegramConfig>(TgConfigPath);
        return saved != null &&
               !string.IsNullOrWhiteSpace(saved.ApiId) &&
               !string.IsNullOrWhiteSpace(saved.ApiHash) &&
               !string.IsNullOrWhiteSpace(saved.Phone)
            ? saved
            : null;
    }

    public static void SaveTelegramConfig(TelegramConfig config)
        => SaveJson(TgConfigPath, config, indented: true);

    public static string GetCachedYamlPath(string subUrl)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(subUrl.Trim()), hash);
        var hex = Convert.ToHexString(hash[..8]).ToLowerInvariant();
        return Path.Combine(YamlCacheDir, $"sub_{hex}.yaml");
    }
}

/// <summary>mihomo.exe と yt-dlp.exe の配置解決・リリース情報管理・最新リリース取得。</summary>
public static class ToolDownloadService
{
    public sealed record GitHubReleaseInfo(string TagName, DateTime PublishedAtLocal, string? AssetUrl, string? AssetName);

    public sealed class ToolMetadata
    {
        public string? Version { get; set; }
        public DateTime? ReleaseDate { get; set; }
    }

    public sealed class ToolsMetadataStore
    {
        public ToolMetadata? Mihomo { get; set; }
        public ToolMetadata? YtDlp { get; set; }
    }

    private static readonly HttpClient DownloadHttp = CreateClient(TimeSpan.FromMinutes(3));
    private static readonly HttpClient ApiHttp = CreateClient(TimeSpan.FromSeconds(12));
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };

    public static string MetadataPath => Path.Combine(SettingsService.ToolsDir, "tools_meta.json");

    private static HttpClient CreateClient(TimeSpan timeout)
    {
        var client = new HttpClient { Timeout = timeout };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("MC2CheckerGui/1.0");
        return client;
    }

    public static string? ResolveMihomoPath(string? configuredPath)
        => ResolveToolPath(configuredPath, "mihomo.exe");

    public static string? ResolveYtDlpPath(string? configuredPath)
        => ResolveToolPath(configuredPath, "yt-dlp.exe");

    private static string? ResolveToolPath(string? configuredPath, string defaultFileName)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            string expanded = Environment.ExpandEnvironmentVariables(configuredPath.Trim());
            if (File.Exists(expanded)) return Path.GetFullPath(expanded);

            string relToBase = Path.Combine(AppContext.BaseDirectory, expanded);
            if (File.Exists(relToBase)) return Path.GetFullPath(relToBase);
        }

        string defaultPath = Path.Combine(SettingsService.ToolsDir, defaultFileName);
        return File.Exists(defaultPath) ? Path.GetFullPath(defaultPath) : null;
    }

    public static ToolsMetadataStore LoadMetadata()
    {
        try
        {
            return File.Exists(MetadataPath)
                ? JsonSerializer.Deserialize<ToolsMetadataStore>(File.ReadAllText(MetadataPath, Encoding.UTF8), JsonOptions) ?? new()
                : new();
        }
        catch { return new(); }
    }

    private static void SaveToolMetadata(bool isMihomo, string tagName, DateTime releaseDate)
    {
        try
        {
            Directory.CreateDirectory(SettingsService.ToolsDir);
            var store = LoadMetadata();
            var info = new ToolMetadata { Version = tagName, ReleaseDate = releaseDate };
            if (isMihomo) store.Mihomo = info;
            else store.YtDlp = info;
            File.WriteAllText(MetadataPath, JsonSerializer.Serialize(store, JsonOptions), new UTF8Encoding(false));
        }
        catch { }
    }

    public static bool HasNewerRelease(ToolMetadata? localMeta, string? localExePath, GitHubReleaseInfo? latest)
    {
        if (latest == null || string.IsNullOrWhiteSpace(localExePath) || !File.Exists(localExePath))
            return false;

        if (!string.IsNullOrWhiteSpace(localMeta?.Version))
        {
            var localVer = localMeta.Version.Trim().TrimStart('v', 'V');
            var remoteVer = latest.TagName.Trim().TrimStart('v', 'V');
            return !string.Equals(localVer, remoteVer, StringComparison.OrdinalIgnoreCase);
        }

        return latest.PublishedAtLocal > File.GetLastWriteTime(localExePath).AddMinutes(5);
    }

    public static Task<GitHubReleaseInfo> FetchLatestMihomoReleaseAsync(CancellationToken ct = default)
        => FetchLatestReleaseAsync(
            "https://api.github.com/repos/MetaCubeX/mihomo/releases/latest",
            name => name.Contains("windows", StringComparison.OrdinalIgnoreCase) &&
                    name.Contains("amd64", StringComparison.OrdinalIgnoreCase) &&
                    !name.Contains("compatible", StringComparison.OrdinalIgnoreCase) &&
                    name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase),
            null,
            ct);

    public static Task<GitHubReleaseInfo> FetchLatestYtDlpReleaseAsync(CancellationToken ct = default)
        => FetchLatestReleaseAsync(
            "https://api.github.com/repos/yt-dlp/yt-dlp/releases/latest",
            name => string.Equals(name, "yt-dlp.exe", StringComparison.OrdinalIgnoreCase),
            "https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp.exe",
            ct);

    private static async Task<GitHubReleaseInfo> FetchLatestReleaseAsync(
        string apiUrl,
        Func<string, bool> assetMatcher,
        string? fallbackUrl,
        CancellationToken ct)
    {
        using var resp = await ApiHttp.GetAsync(apiUrl, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);

        string tagName = doc.RootElement.TryGetProperty("tag_name", out var t) ? (t.GetString() ?? "") : "";
        DateTime publishedAt = doc.RootElement.TryGetProperty("published_at", out var p) && p.TryGetDateTimeOffset(out var dto)
            ? dto.ToLocalTime().DateTime
            : DateTime.Now;

        string? downloadUrl = fallbackUrl;
        string? assetName = fallbackUrl != null ? "yt-dlp.exe" : null;

        if (doc.RootElement.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assets.EnumerateArray())
            {
                string? name = asset.TryGetProperty("name", out var n) ? n.GetString() : null;
                string? url = asset.TryGetProperty("browser_download_url", out var u) ? u.GetString() : null;
                if (!string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(url) && assetMatcher(name))
                {
                    downloadUrl = url;
                    assetName = name;
                    break;
                }
            }
        }

        return new GitHubReleaseInfo(tagName, publishedAt, downloadUrl, assetName);
    }

    public static async Task<string> DownloadLatestMihomoAsync(
        Func<string, Task>? onStatus,
        CancellationToken ct,
        Action<double, double, double>? onProgress = null)
    {
        Directory.CreateDirectory(SettingsService.ToolsDir);
        if (onStatus != null) await onStatus("Downloading mihomo...");

        var release = await FetchLatestMihomoReleaseAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(release.AssetUrl) || string.IsNullOrEmpty(release.AssetName))
            throw new InvalidOperationException("mihomo Windows amd64 release asset not found.");

        string tempZip = Path.Combine(SettingsService.ToolsDir, release.AssetName);
        string extractDir = Path.Combine(SettingsService.ToolsDir, "_mihomo_extract");
        try
        {
            await DownloadFileWithSpeedAsync(release.AssetUrl, tempZip, ct, onProgress).ConfigureAwait(false);

            if (Directory.Exists(extractDir)) Directory.Delete(extractDir, recursive: true);
            ZipFile.ExtractToDirectory(tempZip, extractDir, overwriteFiles: true);

            string? extractedExe = Directory.EnumerateFiles(extractDir, "*.exe", SearchOption.AllDirectories).FirstOrDefault();
            if (string.IsNullOrEmpty(extractedExe))
                throw new FileNotFoundException("Extracted mihomo executable not found.");

            string destExe = Path.Combine(SettingsService.ToolsDir, "mihomo.exe");
            File.Copy(extractedExe, destExe, overwrite: true);
            try { File.SetLastWriteTime(destExe, release.PublishedAtLocal); } catch { }
            SaveToolMetadata(isMihomo: true, release.TagName, release.PublishedAtLocal);
            return Path.GetFullPath(destExe);
        }
        finally
        {
            try { if (Directory.Exists(extractDir)) Directory.Delete(extractDir, recursive: true); } catch { }
            try { if (File.Exists(tempZip)) File.Delete(tempZip); } catch { }
        }
    }

    public static async Task<string> DownloadLatestYtDlpAsync(
        Func<string, Task>? onStatus,
        CancellationToken ct,
        Action<double, double, double>? onProgress = null)
    {
        Directory.CreateDirectory(SettingsService.ToolsDir);
        if (onStatus != null) await onStatus("Downloading yt-dlp...");

        var release = await FetchLatestYtDlpReleaseAsync(ct).ConfigureAwait(false);
        string url = release.AssetUrl ?? "https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp.exe";
        string destExe = Path.Combine(SettingsService.ToolsDir, "yt-dlp.exe");
        string tempExe = destExe + ".tmp";

        try
        {
            await DownloadFileWithSpeedAsync(url, tempExe, ct, onProgress).ConfigureAwait(false);
            File.Move(tempExe, destExe, overwrite: true);
            try { File.SetLastWriteTime(destExe, release.PublishedAtLocal); } catch { }
            SaveToolMetadata(isMihomo: false, release.TagName, release.PublishedAtLocal);
            return Path.GetFullPath(destExe);
        }
        finally
        {
            try { if (File.Exists(tempExe)) File.Delete(tempExe); } catch { }
        }
    }

    private static async Task DownloadFileWithSpeedAsync(
        string url,
        string destPath,
        CancellationToken ct,
        Action<double, double, double>? onProgress)
    {
        using var resp = await DownloadHttp.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        byte[] buffer = ArrayPool<byte>.Shared.Rent(65536);
        long totalBytes = 0;
        long prevBytes = 0;
        long startTs = Stopwatch.GetTimestamp();
        long lastReportTs = startTs;

        try
        {
            await using var remoteStream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using var fileStream = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true);

            int read;
            while ((read = await remoteStream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false)) > 0)
            {
                await fileStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                totalBytes += read;

                long nowTs = Stopwatch.GetTimestamp();
                double sinceLastMs = Stopwatch.GetElapsedTime(lastReportTs, nowTs).TotalMilliseconds;
                if (onProgress != null && sinceLastMs >= SettingsService.UiUpdateIntervalMs)
                {
                    double elapsedSec = Math.Max(Stopwatch.GetElapsedTime(startTs, nowTs).TotalSeconds, 0.05);
                    double intervalSec = Math.Max(sinceLastMs / 1000.0, 0.05);
                    double curMbs = ((totalBytes - prevBytes) / 1048576.0) / intervalSec;
                    double avgMbs = (totalBytes / 1048576.0) / elapsedSec;
                    double mb = totalBytes / 1048576.0;
                    onProgress(curMbs > 0 ? curMbs : avgMbs, mb, elapsedSec);
                    prevBytes = totalBytes;
                    lastReportTs = nowTs;
                }
            }

            if (onProgress != null)
            {
                double totalElapsedSec = Math.Max(Stopwatch.GetElapsedTime(startTs).TotalSeconds, 0.05);
                double mb = totalBytes / 1048576.0;
                onProgress(mb / totalElapsedSec, mb, totalElapsedSec);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}

/// <summary>サブスクリプション取得結果。</summary>
public sealed record SubscriptionDownloadResult(
    byte[] Content,
    string? ProfileName,
    long UploadBytes,
    long DownloadBytes,
    long TotalBytes,
    long ExpireUnix);

/// <summary>測定用ローカル Mihomo プロセスのライフサイクル・設定生成・API制御。</summary>
public sealed partial class LocalMihomoService : IDisposable
{
    public const int LocalApiPort = 19090;
    public const int LocalProxyPort = 17890;
    public const int RegionCheckConcurrency = 12;
    public const string TestGroupName = "TEST_GROUP";

    private const double ConnectTimeoutSeconds = 3.0;
    private const string BrowserUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";
    private const string RuntimeCacheDirName = "runtime_cache";

    private Process? _proc;
    private string? _workDir;
    private string _sessionSecret = Guid.NewGuid().ToString("N");
    private readonly ConcurrentQueue<string> _recentLogs = new();

    public bool IsRunning => _proc is { HasExited: false };

    [GeneratedRegex(@"filename\*\s*=\s*(?:UTF-8''|utf-8'')([^;\r\n]+)", RegexOptions.IgnoreCase)]
    private static partial Regex Rfc5987FileNameRegex();

    [GeneratedRegex(@"filename\s*=\s*""?([^"";\r\n]+)""?", RegexOptions.IgnoreCase)]
    private static partial Regex SimpleFileNameRegex();

    [GeneratedRegex(@"(upload|download|total|expire)\s*=\s*(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex UserInfoRegex();

    public static async Task<SubscriptionDownloadResult> DownloadSubscriptionAsync(string url, CancellationToken ct = default)
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = true,
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(10)
        };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(25) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("clash-verge/v1.7.7");

        using var resp = await client.GetAsync(url, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        var bytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        string? name = ExtractProfileName(resp, bytes);

        long upload = 0, download = 0, total = 0, expire = 0;
        if (resp.Headers.TryGetValues("subscription-userinfo", out var uiValues))
        {
            var header = string.Join(";", uiValues);
            foreach (Match m in UserInfoRegex().Matches(header))
            {
                if (!long.TryParse(m.Groups[2].ValueSpan, out long val)) continue;
                switch (m.Groups[1].Value.ToLowerInvariant())
                {
                    case "upload": upload = val; break;
                    case "download": download = val; break;
                    case "total": total = val; break;
                    case "expire": expire = val; break;
                }
            }
        }

        return new SubscriptionDownloadResult(bytes, name, upload, download, total, expire);
    }

    public async Task<List<string>> StartAndFetchNodesAsync(string mihomoPath, byte[] subBytes, TimeSpan timeout)
    {
        Stop();
        KillOrphanedLocalMihomo(mihomoPath);
        await Task.Delay(50).ConfigureAwait(false);

        while (_recentLogs.TryDequeue(out _)) { }
        _sessionSecret = Guid.NewGuid().ToString("N");

        var fullExePath = Path.GetFullPath(mihomoPath);
        var baseDir = Path.GetDirectoryName(fullExePath);
        _workDir = string.IsNullOrEmpty(baseDir)
            ? Path.Combine(SettingsService.ToolsDir, RuntimeCacheDirName)
            : Path.Combine(baseDir, RuntimeCacheDirName);
        Directory.CreateDirectory(_workDir);

        await File.WriteAllBytesAsync(Path.Combine(_workDir, "sub_nodes.yaml"), subBytes).ConfigureAwait(false);

        var configFile = Path.Combine(_workDir, "config.yaml");
        await File.WriteAllTextAsync(configFile, BuildConfigYaml(_sessionSecret), new UTF8Encoding(false)).ConfigureAwait(false);

        var psi = new ProcessStartInfo
        {
            FileName = fullExePath,
            Arguments = $"-d \"{_workDir}\" -f \"{configFile}\"",
            WorkingDirectory = _workDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        _proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start mihomo.exe.");
        _proc.OutputDataReceived += (_, e) => EnqueueLog(e.Data);
        _proc.ErrorDataReceived += (_, e) => EnqueueLog(e.Data);
        _proc.BeginOutputReadLine();
        _proc.BeginErrorReadLine();

        using var api = CreateApiClient();
        return await WaitAndFetchNodesAsync(api, timeout).ConfigureAwait(false);
    }

    /// <summary>外部の Clash Verge 等が起動している別パスの mihomo.exe を誤終了させないよう、実行パス一致分のみ終了する。</summary>
    private static void KillOrphanedLocalMihomo(string mihomoPath)
    {
        string targetExe = Path.GetFullPath(mihomoPath);
        string procName = Path.GetFileNameWithoutExtension(targetExe);
        if (string.IsNullOrWhiteSpace(procName)) return;

        foreach (var p in Process.GetProcessesByName(procName))
        {
            try
            {
                string? runningPath = p.MainModule?.FileName;
                if (!string.IsNullOrEmpty(runningPath) &&
                    string.Equals(Path.GetFullPath(runningPath), targetExe, StringComparison.OrdinalIgnoreCase))
                {
                    p.Kill(entireProcessTree: true);
                    p.WaitForExit(2000);
                }
            }
            catch { }
            finally { p.Dispose(); }
        }
    }

    private void EnqueueLog(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        _recentLogs.Enqueue(line);
        while (_recentLogs.Count > 20) _recentLogs.TryDequeue(out _);
    }

    public void Stop()
    {
        if (_proc == null) return;
        try
        {
            if (!_proc.HasExited)
            {
                _proc.Kill(entireProcessTree: true);
                _proc.WaitForExit(2000);
            }
        }
        catch { }
        finally
        {
            _proc.Dispose();
            _proc = null;
        }
    }

    public HttpClient CreateApiClient()
    {
        var handler = new SocketsHttpHandler { UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(3) };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _sessionSecret);
        return client;
    }

    public static HttpClient CreateProxyHttpClient(double timeoutSeconds, int proxyPort = LocalProxyPort)
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = true,
            Proxy = new WebProxy($"http://127.0.0.1:{proxyPort}"),
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 8,
            ConnectTimeout = TimeSpan.FromSeconds(ConnectTimeoutSeconds),
            PooledConnectionLifetime = TimeSpan.Zero,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(timeoutSeconds) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(BrowserUserAgent);
        client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en-US,en;q=0.9");
        client.DefaultRequestHeaders.ConnectionClose = true;
        return client;
    }

    public static async Task<bool> SwitchNodeAsync(HttpClient api, string groupName, string nodeName, CancellationToken ct)
    {
        var url = $"http://127.0.0.1:{LocalApiPort}/proxies/{Uri.EscapeDataString(groupName)}";
        using var content = new StringContent(JsonSerializer.Serialize(new { name = nodeName }), Encoding.UTF8, "application/json");
        using var resp = await api.PutAsync(url, content, ct).ConfigureAwait(false);
        return resp.IsSuccessStatusCode;
    }

    private static string? ExtractProfileName(HttpResponseMessage resp, byte[] yamlBytes)
    {
        if (resp.Headers.TryGetValues("profile-title", out var titles))
        {
            var raw = titles.FirstOrDefault()?.Trim();
            if (!string.IsNullOrEmpty(raw))
            {
                if (raw.StartsWith("base64:", StringComparison.OrdinalIgnoreCase))
                {
                    try { return Encoding.UTF8.GetString(Convert.FromBase64String(raw[7..].Trim())).Trim(); }
                    catch { }
                }
                else return raw;
            }
        }

        string? cdRaw = resp.Content.Headers.TryGetValues("Content-Disposition", out var cdVals)
            ? string.Join(";", cdVals)
            : null;

        if (!string.IsNullOrEmpty(cdRaw))
        {
            var m5987 = Rfc5987FileNameRegex().Match(cdRaw);
            if (m5987.Success)
            {
                var decoded = CleanFileName(Uri.UnescapeDataString(m5987.Groups[1].Value.Trim()));
                if (!string.IsNullOrEmpty(decoded)) return decoded;
            }
            var mSimple = SimpleFileNameRegex().Match(cdRaw);
            if (mSimple.Success)
            {
                var decoded = CleanFileName(Uri.UnescapeDataString(mSimple.Groups[1].Value.Trim()));
                if (!string.IsNullOrEmpty(decoded)) return decoded;
            }
        }

        try
        {
            var head = Encoding.UTF8.GetString(yamlBytes, 0, Math.Min(yamlBytes.Length, 4096));
            using var reader = new StringReader(head);
            bool inGroups = false;
            while (reader.ReadLine() is { } line)
            {
                var trimmed = line.Trim();
                if (trimmed.StartsWith("proxy-groups:", StringComparison.Ordinal)) { inGroups = true; continue; }
                if (inGroups && trimmed.StartsWith("- name:", StringComparison.Ordinal))
                {
                    var gName = trimmed[7..].Trim().Trim('"', '\'');
                    if (!string.IsNullOrEmpty(gName)) return gName;
                    break;
                }
            }
        }
        catch { }

        return null;
    }

    private static string CleanFileName(string name)
    {
        var cleaned = Path.GetFileNameWithoutExtension(name).Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? name.Trim() : cleaned;
    }

    private static string BuildConfigYaml(string secret)
    {
        bool enableIpv6 = SettingsService.MeasureIpMode is "IPV6" or "DUAL";
        string ipVersionOverride = enableIpv6 ? "dual" : "ipv4";

        var sb = new StringBuilder(1024);
        sb.AppendLine($"mixed-port: {LocalProxyPort}");
        sb.AppendLine("allow-lan: false");
        sb.AppendLine("bind-address: 127.0.0.1");
        sb.AppendLine("mode: rule");
        sb.AppendLine("log-level: silent");
        sb.AppendLine($"ipv6: {(enableIpv6 ? "true" : "false")}");
        sb.AppendLine("dns:");
        sb.AppendLine("  enable: true");
        sb.AppendLine("  enhanced-mode: redir-host");
        sb.AppendLine($"  ipv6: {(enableIpv6 ? "true" : "false")}");
        sb.AppendLine("  nameserver:");
        sb.AppendLine("    - https://1.1.1.1/dns-query");
        sb.AppendLine("    - https://dns.google/dns-query");
        sb.AppendLine($"external-controller: 127.0.0.1:{LocalApiPort}");
        sb.AppendLine($"secret: \"{secret}\"");
        sb.AppendLine("listeners:");
        for (int w = 0; w < RegionCheckConcurrency; w++)
        {
            sb.AppendLine($"  - name: in_{w}");
            sb.AppendLine("    type: mixed");
            sb.AppendLine($"    port: {LocalProxyPort + 1 + w}");
            sb.AppendLine("    listen: 127.0.0.1");
        }
        sb.AppendLine("proxy-providers:");
        sb.AppendLine("  sub:");
        sb.AppendLine("    type: file");
        sb.AppendLine("    path: ./sub_nodes.yaml");
        sb.AppendLine("    override:");
        sb.AppendLine($"      ip-version: {ipVersionOverride}");
        sb.AppendLine("proxy-groups:");
        sb.AppendLine($"  - name: \"{TestGroupName}\"");
        sb.AppendLine("    type: select");
        sb.AppendLine("    use:");
        sb.AppendLine("      - sub");
        for (int w = 0; w < RegionCheckConcurrency; w++)
        {
            sb.AppendLine($"  - name: \"{TestGroupName}_{w}\"");
            sb.AppendLine("    type: select");
            sb.AppendLine("    use:");
            sb.AppendLine("      - sub");
        }
        sb.AppendLine("rules:");
        for (int w = 0; w < RegionCheckConcurrency; w++)
            sb.AppendLine($"  - IN-NAME,in_{w},{TestGroupName}_{w}");
        sb.AppendLine($"  - MATCH,{TestGroupName}");
        return sb.ToString();
    }

    private async Task<List<string>> WaitAndFetchNodesAsync(HttpClient api, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        var url = $"http://127.0.0.1:{LocalApiPort}/proxies/{Uri.EscapeDataString(TestGroupName)}";
        string lastError = "";

        while (DateTime.UtcNow < deadline)
        {
            if (_proc is { HasExited: true })
            {
                var logs = string.Join("\n", _recentLogs);
                throw new InvalidOperationException($"Mihomo exited unexpectedly (ExitCode={_proc.ExitCode}):\n{logs}".Trim());
            }

            try
            {
                using var resp = await api.GetAsync(url).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                {
                    await using var stream = await resp.Content.ReadAsStreamAsync(CancellationToken.None).ConfigureAwait(false);
                    using var doc = await JsonDocument.ParseAsync(stream).ConfigureAwait(false);
                    var list = new List<string>();
                    if (doc.RootElement.TryGetProperty("all", out var allEl) && allEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in allEl.EnumerateArray())
                        {
                            if (item.ValueKind == JsonValueKind.String && item.GetString() is { } s)
                                list.Add(s);
                        }
                    }
                    return list;
                }
                lastError = $"HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}";
            }
            catch (Exception ex) { lastError = ex.Message; }

            await Task.Delay(50).ConfigureAwait(false);
        }

        var tail = string.Join(" | ", _recentLogs);
        throw new TimeoutException($"Timed out waiting for Mihomo API response. ({lastError}){(string.IsNullOrEmpty(tail) ? "" : $"\nMihomo: {tail}")}");
    }

    public void Dispose() => Stop();
}

/// <summary>ルーター側 Mihomo External Controller との通信。</summary>
public static class RouterApiService
{
    private static readonly string[] TargetGroupOrder =
        ["手动切换", "YouTube", "Google", "AI", "GitHub", "Chat", "Twitter(X)"];

    private static readonly HttpClient SharedClient = new(new SocketsHttpHandler
    {
        UseProxy = false,
        ConnectTimeout = TimeSpan.FromSeconds(3),
        PooledConnectionLifetime = TimeSpan.FromMinutes(2)
    })
    {
        Timeout = TimeSpan.FromSeconds(5)
    };

    public sealed record AssignNodeResult(
        HttpStatusCode StatusCode,
        string ResolvedNode,
        string ErrorBody,
        List<string> GroupNodes);

    public static async Task<List<RouterProxyGroupItem>> FetchProxyGroupsAsync(string baseUrl, string secret)
    {
        using var req = CreateRequest(HttpMethod.Get, $"{baseUrl}/proxies", secret);
        using var resp = await SharedClient.SendAsync(req).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        await using var stream = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream).ConfigureAwait(false);

        var list = new List<(int Order, RouterProxyGroupItem Item)>();
        if (doc.RootElement.TryGetProperty("proxies", out var proxiesObj) && proxiesObj.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in proxiesObj.EnumerateObject())
            {
                var name = prop.Name;
                var obj = prop.Value;
                var type = obj.TryGetProperty("type", out var tProp) ? tProp.GetString() ?? "" : "";
                if (type is not ("Selector" or "URLTest" or "Fallback" or "LoadBalance")) continue;

                int order = FindTargetIndex(name);
                if (order < 0) continue;

                var now = obj.TryGetProperty("now", out var nowProp) ? nowProp.GetString() ?? "" : "";
                var all = new List<string>();
                if (obj.TryGetProperty("all", out var allProp) && allProp.ValueKind == JsonValueKind.Array)
                {
                    foreach (var n in allProp.EnumerateArray())
                    {
                        var s = n.GetString();
                        if (!string.IsNullOrEmpty(s)) all.Add(s);
                    }
                }

                list.Add((order, new RouterProxyGroupItem
                {
                    GroupName = name,
                    GroupType = type,
                    CurrentNode = now,
                    AllNodes = all
                }));
            }
        }

        list.Sort((a, b) => a.Order.CompareTo(b.Order));
        return [.. list.Select(x => x.Item)];
    }

    public static async Task<AssignNodeResult> AssignNodeAsync(string baseUrl, string secret, string groupName, string rawNode)
    {
        var url = $"{baseUrl}/proxies/{Uri.EscapeDataString(groupName)}";
        var groupNodes = new List<string>();
        string targetNode = rawNode;

        using (var getReq = CreateRequest(HttpMethod.Get, url, secret))
        using (var getResp = await SharedClient.SendAsync(getReq).ConfigureAwait(false))
        {
            if (getResp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.NotFound)
                return new AssignNodeResult(getResp.StatusCode, rawNode, "", groupNodes);

            if (getResp.IsSuccessStatusCode)
            {
                await using var stream = await getResp.Content.ReadAsStreamAsync().ConfigureAwait(false);
                using var doc = await JsonDocument.ParseAsync(stream).ConfigureAwait(false);
                if (doc.RootElement.TryGetProperty("all", out var allElem) && allElem.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in allElem.EnumerateArray())
                    {
                        var name = item.GetString();
                        if (!string.IsNullOrEmpty(name)) groupNodes.Add(name);
                    }
                }

                if (groupNodes.Count > 0)
                    targetNode = ResolveBestMatchingNode(groupNodes, rawNode);
            }
        }

        using var putResp = await SendPutNodeAsync(url, secret, targetNode).ConfigureAwait(false);
        if (putResp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.BadRequest)
        {
            var errBody = putResp.StatusCode == HttpStatusCode.BadRequest
                ? await putResp.Content.ReadAsStringAsync().ConfigureAwait(false)
                : "";
            return new AssignNodeResult(putResp.StatusCode, targetNode, errBody, groupNodes);
        }

        putResp.EnsureSuccessStatusCode();
        if (IsGroupMatch(groupName, "手动切换"))
            await EnsureMasterGroupUsesManualAsync(baseUrl, secret, groupName).ConfigureAwait(false);

        return new AssignNodeResult(putResp.StatusCode, targetNode, "", groupNodes);
    }

    public static async Task SwitchGroupNodeAsync(string baseUrl, string secret, string groupName, string nodeName)
    {
        var url = $"{baseUrl}/proxies/{Uri.EscapeDataString(groupName)}";
        using var resp = await SendPutNodeAsync(url, secret, nodeName).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        if (IsGroupMatch(groupName, "手动切换"))
            await EnsureMasterGroupUsesManualAsync(baseUrl, secret, groupName).ConfigureAwait(false);
    }

    private static Task<HttpResponseMessage> SendPutNodeAsync(string url, string secret, string nodeName)
    {
        var req = CreateRequest(HttpMethod.Put, url, secret);
        req.Content = new StringContent(JsonSerializer.Serialize(new { name = nodeName }), Encoding.UTF8, "application/json");
        return SharedClient.SendAsync(req);
    }

    private static bool IsGroupMatch(string name, string target)
        => string.Equals(name, target, StringComparison.OrdinalIgnoreCase) ||
           name.EndsWith(" " + target, StringComparison.OrdinalIgnoreCase);

    private static async Task EnsureMasterGroupUsesManualAsync(string baseUrl, string secret, string manualGroupName)
    {
        try
        {
            using var getReq = CreateRequest(HttpMethod.Get, $"{baseUrl}/proxies", secret);
            using var getResp = await SharedClient.SendAsync(getReq).ConfigureAwait(false);
            if (!getResp.IsSuccessStatusCode) return;

            await using var stream = await getResp.Content.ReadAsStreamAsync().ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream).ConfigureAwait(false);
            if (!doc.RootElement.TryGetProperty("proxies", out var proxiesObj) || proxiesObj.ValueKind != JsonValueKind.Object)
                return;

            foreach (var prop in proxiesObj.EnumerateObject())
            {
                if (!IsGroupMatch(prop.Name, "总模式")) continue;

                var now = prop.Value.TryGetProperty("now", out var nowProp) ? nowProp.GetString() ?? "" : "";
                if (!string.Equals(now, manualGroupName, StringComparison.Ordinal))
                {
                    using var putResp = await SendPutNodeAsync($"{baseUrl}/proxies/{Uri.EscapeDataString(prop.Name)}", secret, manualGroupName).ConfigureAwait(false);
                }
                break;
            }
        }
        catch { }
    }

    private static HttpRequestMessage CreateRequest(HttpMethod method, string url, string secret)
    {
        var req = new HttpRequestMessage(method, url);
        if (!string.IsNullOrEmpty(secret))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        return req;
    }

    private static int FindTargetIndex(string name)
    {
        for (int i = 0; i < TargetGroupOrder.Length; i++)
        {
            if (IsGroupMatch(name, TargetGroupOrder[i]))
                return i;
        }
        return -1;
    }

    private static string ResolveBestMatchingNode(List<string> groupNodes, string rawNode)
    {
        var exact = groupNodes.FirstOrDefault(n => string.Equals(n, rawNode, StringComparison.Ordinal));
        if (exact != null) return exact;

        static string StripProviderSuffix(string s)
        {
            int idx = s.LastIndexOf(" [", StringComparison.Ordinal);
            return idx > 0 && s.EndsWith(']') ? s[..idx].TrimEnd() : s.Trim();
        }

        var strippedExact = groupNodes.FirstOrDefault(n =>
            string.Equals(StripProviderSuffix(n), rawNode, StringComparison.OrdinalIgnoreCase));
        if (strippedExact != null) return strippedExact;

        var prefixOrSuffix = groupNodes
            .Where(n => n.StartsWith(rawNode + " ", StringComparison.OrdinalIgnoreCase) ||
                        n.EndsWith(" " + rawNode, StringComparison.OrdinalIgnoreCase))
            .OrderBy(n => n.Length)
            .FirstOrDefault();
        if (prefixOrSuffix != null) return prefixOrSuffix;

        return groupNodes
            .Where(n => n.Contains(rawNode, StringComparison.OrdinalIgnoreCase))
            .OrderBy(n => n.Length)
            .FirstOrDefault() ?? rawNode;
    }
}