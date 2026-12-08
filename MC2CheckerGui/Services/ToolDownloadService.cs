using MC2CheckerGui.Models;
using MC2CheckerGui.Serialization;
using System;
using System.Buffers;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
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

    private static readonly Lazy<HttpClient> DownloadHttp = new(() => CreateClient(TimeSpan.FromMinutes(3)));
    private static readonly Lazy<HttpClient> ApiHttp = new(() => CreateClient(TimeSpan.FromSeconds(12)));
    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private static readonly Lock MetadataLock = new();

    public static string MetadataPath => Path.Combine(SettingsService.ToolsDir, "tools_meta.json");

    private static HttpClient CreateClient(TimeSpan timeout)
    {
        var handler = new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(2) };
        var client = new HttpClient(handler) { Timeout = timeout };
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
        lock (MetadataLock)
        {
            return LoadMetadataUnsafe();
        }
    }

    private static ToolsMetadataStore LoadMetadataUnsafe()
    {
        try
        {
            if (!File.Exists(MetadataPath)) return new ToolsMetadataStore();
            using var fs = File.OpenRead(MetadataPath);
            return JsonSerializer.Deserialize(fs, AppJsonContext.Compact.ToolsMetadataStore) ?? new ToolsMetadataStore();
        }
        catch { return new ToolsMetadataStore(); }
    }

    private static void SaveToolMetadata(bool isMihomo, string tagName, DateTime releaseDate)
    {
        lock (MetadataLock)
        {
            try
            {
                Directory.CreateDirectory(SettingsService.ToolsDir);
                var store = LoadMetadataUnsafe();
                var info = new ToolMetadata { Version = tagName, ReleaseDate = releaseDate };
                if (isMihomo) store.Mihomo = info;
                else store.YtDlp = info;
                File.WriteAllText(
                    MetadataPath,
                    JsonSerializer.Serialize(store, AppJsonContext.Pretty.ToolsMetadataStore),
                    Utf8NoBom);
            }
            catch { }
        }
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
        using var resp = await ApiHttp.Value.GetAsync(apiUrl, ct).ConfigureAwait(false);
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
        using var resp = await DownloadHttp.Value.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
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

