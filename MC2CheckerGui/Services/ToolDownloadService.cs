using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MC2CheckerGui.Services;

/// <summary>mihomo.exe と yt-dlp.exe の配置解決および最新リリース取得。</summary>
public static class ToolDownloadService
{
    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromMinutes(3)
    };

    static ToolDownloadService()
    {
        Http.DefaultRequestHeaders.UserAgent.ParseAdd("MC2CheckerGui/1.0");
    }

    public static string ToolsDir => Path.Combine(AppContext.BaseDirectory, "tools");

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

        using var apiResp = await Http.GetAsync("https://api.github.com/repos/MetaCubeX/mihomo/releases/latest", ct).ConfigureAwait(false);
        apiResp.EnsureSuccessStatusCode();

        await using var stream = await apiResp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);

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

        if (string.IsNullOrEmpty(downloadUrl) || string.IsNullOrEmpty(assetName))
            throw new InvalidOperationException("mihomo Windows amd64 release asset not found.");

        string tempZip = Path.Combine(ToolsDir, assetName);
        await DownloadFileWithSpeedAsync(downloadUrl, tempZip, ct, onProgress).ConfigureAwait(false);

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

        try { Directory.Delete(extractDir, recursive: true); } catch { }
        try { File.Delete(tempZip); } catch { }

        return Path.GetFullPath(destExe);
    }

    //// <summary>最新の yt-dlp.exe をダウンロードして配置する。</summary>
    public static async Task<string> DownloadLatestYtDlpAsync(
        Func<string, Task>? onStatus,
        Func<string, Task>? onLog,
        CancellationToken ct,
        Action<double, double, double>? onProgress = null)
    {
        Directory.CreateDirectory(ToolsDir);
        if (onStatus != null) await onStatus("Downloading yt-dlp...");
        if (onLog != null) await onLog("Fetching latest yt-dlp release...");

        const string url = "https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp.exe";
        string destExe = Path.Combine(ToolsDir, "yt-dlp.exe");
        await DownloadFileWithSpeedAsync(url, destExe, ct, onProgress).ConfigureAwait(false);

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

        byte[] buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(65536);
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
                if (onProgress != null && sinceLastMs >= 150)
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
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}