using System;
using System.Buffers;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MC2CheckerGui.Services;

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

    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromMinutes(3)
    };

    private static readonly HttpClient ApiHttp = new()
    {
        Timeout = TimeSpan.FromSeconds(12)
    };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    static ToolDownloadService()
    {
        Http.DefaultRequestHeaders.UserAgent.ParseAdd("MC2CheckerGui/1.0");
        ApiHttp.DefaultRequestHeaders.UserAgent.ParseAdd("MC2CheckerGui/1.0");
    }

    public static string ToolsDir => Path.Combine(AppContext.BaseDirectory, "tools");
    public static string MetadataPath => Path.Combine(ToolsDir, "tools_meta.json");

    public static string? ResolveExecutablePath(string? configuredPath)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            string expanded = Environment.ExpandEnvironmentVariables(configuredPath.Trim());
            if (File.Exists(expanded)) return Path.GetFullPath(expanded);

            string relToBase = Path.Combine(AppContext.BaseDirectory, expanded);
            if (File.Exists(relToBase)) return Path.GetFullPath(relToBase);
        }

        string defaultMihomo = Path.Combine(ToolsDir, "mihomo.exe");
        if (File.Exists(defaultMihomo)) return Path.GetFullPath(defaultMihomo);

        return null;
    }

    public static string? ResolveYtDlpExecutablePath(string? configuredPath)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            string expanded = Environment.ExpandEnvironmentVariables(configuredPath.Trim());
            if (File.Exists(expanded)) return Path.GetFullPath(expanded);

            string relToBase = Path.Combine(AppContext.BaseDirectory, expanded);
            if (File.Exists(relToBase)) return Path.GetFullPath(relToBase);
        }

        string defaultYtDlp = Path.Combine(ToolsDir, "yt-dlp.exe");
        if (File.Exists(defaultYtDlp)) return Path.GetFullPath(defaultYtDlp);

        return null;
    }

    /// <summary>保存済みのツールリリース情報（バージョン・GitHub リリース日）を読み込む。</summary>
    public static ToolsMetadataStore LoadMetadata()
    {
        try
        {
            if (!File.Exists(MetadataPath)) return new ToolsMetadataStore();
            return JsonSerializer.Deserialize<ToolsMetadataStore>(File.ReadAllText(MetadataPath, Encoding.UTF8), JsonOptions)
                   ?? new ToolsMetadataStore();
        }
        catch
        {
            return new ToolsMetadataStore();
        }
    }

    private static void SaveToolMetadata(bool isMihomo, string tagName, DateTime releaseDate)
    {
        try
        {
            Directory.CreateDirectory(ToolsDir);
            var store = LoadMetadata();
            var info = new ToolMetadata { Version = tagName, ReleaseDate = releaseDate };
            if (isMihomo) store.Mihomo = info;
            else store.YtDlp = info;
            File.WriteAllText(MetadataPath, JsonSerializer.Serialize(store, JsonOptions), new UTF8Encoding(false));
        }
        catch { }
    }

    /// <summary>ローカルと最新のリリースを比較して更新があるか判定する。</summary>
    public static bool HasNewerRelease(ToolMetadata? localMeta, string? localExePath, GitHubReleaseInfo? latest)
    {
        if (latest == null) return false;
        if (string.IsNullOrWhiteSpace(localExePath) || !File.Exists(localExePath)) return false;

        if (localMeta != null && !string.IsNullOrWhiteSpace(localMeta.Version))
        {
            var localVer = localMeta.Version.Trim().TrimStart('v', 'V');
            var remoteVer = latest.TagName.Trim().TrimStart('v', 'V');
            return !string.Equals(localVer, remoteVer, StringComparison.OrdinalIgnoreCase);
        }

        // メタデータ未保存（過去DL分）の場合はローカルファイルの更新日時と GitHub リリース日を比較
        var fileTime = File.GetLastWriteTime(localExePath);
        return latest.PublishedAtLocal > fileTime.AddMinutes(5);
    }

    /// <summary>GitHub から最新 mihomo のリリース情報（バージョン・公開日・アセットURL）を取得する。</summary>
    public static async Task<GitHubReleaseInfo> FetchLatestMihomoReleaseAsync(CancellationToken ct = default)
    {
        using var apiResp = await ApiHttp.GetAsync("https://api.github.com/repos/MetaCubeX/mihomo/releases/latest", ct).ConfigureAwait(false);
        apiResp.EnsureSuccessStatusCode();

        await using var stream = await apiResp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);

        string tagName = doc.RootElement.TryGetProperty("tag_name", out var t) ? (t.GetString() ?? "") : "";
        DateTime publishedAt = doc.RootElement.TryGetProperty("published_at", out var p) && p.TryGetDateTimeOffset(out var dto)
            ? dto.ToLocalTime().DateTime
            : DateTime.Now;

        string? downloadUrl = null;
        string? assetName = null;
        if (doc.RootElement.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assets.EnumerateArray())
            {
                string? name = asset.TryGetProperty("name", out var n) ? n.GetString() : null;
                string? url = asset.TryGetProperty("browser_download_url", out var u) ? u.GetString() : null;
                if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(url)) continue;

                if (name.Contains("windows", StringComparison.OrdinalIgnoreCase) &&
                    name.Contains("amd64", StringComparison.OrdinalIgnoreCase) &&
                    !name.Contains("compatible", StringComparison.OrdinalIgnoreCase) &&
                    name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    downloadUrl = url;
                    assetName = name;
                    break;
                }
            }
        }

        return new GitHubReleaseInfo(tagName, publishedAt, downloadUrl, assetName);
    }

    /// <summary>GitHub から最新 yt-dlp のリリース情報（バージョン・公開日・アセットURL）を取得する。</summary>
    public static async Task<GitHubReleaseInfo> FetchLatestYtDlpReleaseAsync(CancellationToken ct = default)
    {
        using var apiResp = await ApiHttp.GetAsync("https://api.github.com/repos/yt-dlp/yt-dlp/releases/latest", ct).ConfigureAwait(false);
        apiResp.EnsureSuccessStatusCode();

        await using var stream = await apiResp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);

        string tagName = doc.RootElement.TryGetProperty("tag_name", out var t) ? (t.GetString() ?? "") : "";
        DateTime publishedAt = doc.RootElement.TryGetProperty("published_at", out var p) && p.TryGetDateTimeOffset(out var dto)
            ? dto.ToLocalTime().DateTime
            : DateTime.Now;

        string downloadUrl = "https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp.exe";
        if (doc.RootElement.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assets.EnumerateArray())
            {
                string? name = asset.TryGetProperty("name", out var n) ? n.GetString() : null;
                string? url = asset.TryGetProperty("browser_download_url", out var u) ? u.GetString() : null;
                if (string.Equals(name, "yt-dlp.exe", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(url))
                {
                    downloadUrl = url;
                    break;
                }
            }
        }

        return new GitHubReleaseInfo(tagName, publishedAt, downloadUrl, "yt-dlp.exe");
    }

    /// <summary>最新の mihomo.exe（Windows amd64）をダウンロードして配置する。</summary>
    public static async Task<string> DownloadLatestMihomoAsync(
        Func<string, Task>? onStatus,
        Func<string, Task>? onLog,
        CancellationToken ct,
        Action<double, double, double>? onProgress = null)
    {
        Directory.CreateDirectory(ToolsDir);
        if (onStatus != null) await onStatus("Downloading mihomo...");
        if (onLog != null) await onLog("Fetching latest mihomo release info...");

        var release = await FetchLatestMihomoReleaseAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(release.AssetUrl) || string.IsNullOrEmpty(release.AssetName))
            throw new InvalidOperationException("mihomo Windows amd64 release asset not found.");

        string tempZip = Path.Combine(ToolsDir, release.AssetName);
        try
        {
            await DownloadFileWithSpeedAsync(release.AssetUrl, tempZip, ct, onProgress).ConfigureAwait(false);
        }
        catch
        {
            try { if (File.Exists(tempZip)) File.Delete(tempZip); } catch { }
            throw;
        }

        string extractDir = Path.Combine(ToolsDir, "_mihomo_extract");
        if (Directory.Exists(extractDir)) Directory.Delete(extractDir, recursive: true);
        ZipFile.ExtractToDirectory(tempZip, extractDir, overwriteFiles: true);

        string? extractedExe = null;
        foreach (string file in Directory.EnumerateFiles(extractDir, "*.exe", SearchOption.AllDirectories))
        {
            extractedExe = file;
            break;
        }

        if (string.IsNullOrEmpty(extractedExe))
            throw new FileNotFoundException("Extracted mihomo executable not found.");

        string destExe = Path.Combine(ToolsDir, "mihomo.exe");
        File.Copy(extractedExe, destExe, overwrite: true);
        try { File.SetLastWriteTime(destExe, release.PublishedAtLocal); } catch { }
        SaveToolMetadata(isMihomo: true, release.TagName, release.PublishedAtLocal);

        try { Directory.Delete(extractDir, recursive: true); } catch { }
        try { File.Delete(tempZip); } catch { }

        return Path.GetFullPath(destExe);
    }

    /// <summary>最新の yt-dlp.exe をダウンロードして配置する。</summary>
    public static async Task<string> DownloadLatestYtDlpAsync(
        Func<string, Task>? onStatus,
        Func<string, Task>? onLog,
        CancellationToken ct,
        Action<double, double, double>? onProgress = null)
    {
        Directory.CreateDirectory(ToolsDir);
        if (onStatus != null) await onStatus("Downloading yt-dlp...");
        if (onLog != null) await onLog("Fetching latest yt-dlp release...");

        var release = await FetchLatestYtDlpReleaseAsync(ct).ConfigureAwait(false);
        string url = release.AssetUrl ?? "https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp.exe";
        string destExe = Path.Combine(ToolsDir, "yt-dlp.exe");
        string tempExe = destExe + ".tmp";

        try
        {
            await DownloadFileWithSpeedAsync(url, tempExe, ct, onProgress).ConfigureAwait(false);
            File.Move(tempExe, destExe, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tempExe)) File.Delete(tempExe); } catch { }
            throw;
        }

        try { File.SetLastWriteTime(destExe, release.PublishedAtLocal); } catch { }
        SaveToolMetadata(isMihomo: false, release.TagName, release.PublishedAtLocal);

        return Path.GetFullPath(destExe);
    }

    private static async Task DownloadFileWithSpeedAsync(
        string url,
        string destPath,
        CancellationToken ct,
        Action<double, double, double>? onProgress)
    {
        using var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        byte[] buffer = ArrayPool<byte>.Shared.Rent(65536);
        long totalBytes = 0;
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
                    double curMbs = (totalBytes - (totalBytes - read)) / (1024.0 * 1024.0) / intervalSec;
                    double avgMbs = (totalBytes / (1024.0 * 1024.0)) / elapsedSec;
                    double mb = totalBytes / (1024.0 * 1024.0);
                    onProgress(curMbs > 0 ? curMbs : avgMbs, mb, elapsedSec);
                    lastReportTs = nowTs;
                }
            }

            if (onProgress != null)
            {
                double totalElapsedSec = Math.Max(Stopwatch.GetElapsedTime(startTs).TotalSeconds, 0.05);
                double mb = totalBytes / (1024.0 * 1024.0);
                onProgress(mb / totalElapsedSec, mb, totalElapsedSec);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}