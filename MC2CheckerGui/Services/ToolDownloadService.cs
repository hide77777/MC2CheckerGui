using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MC2CheckerGui.Services;

/// <summary>mihomo.exe / yt-dlp.exe のパス解決および GitHub からのストリーミング更新。</summary>
public static class ToolDownloadService
{
    private static readonly HttpClient GitHubClient = CreateGitHubHttpClient();

    private static HttpClient CreateGitHubHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = true,
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2)
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(3) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("MC2CheckerGui/1.0");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    /// <summary>入力パス・アプリ直下・tools フォルダ・PATH 環境変数から実行ファイルを解決する。</summary>
    public static string? ResolveExecutablePath(string inputPath)
    {
        if (string.IsNullOrWhiteSpace(inputPath)) return null;
        if (File.Exists(inputPath)) return Path.GetFullPath(inputPath);

        var inBaseDir = Path.Combine(AppContext.BaseDirectory, inputPath);
        if (File.Exists(inBaseDir)) return inBaseDir;

        var fileNameOnly = Path.GetFileName(inputPath);
        var inToolsDir = Path.Combine(SettingsService.ToolsDir, fileNameOnly);
        if (File.Exists(inToolsDir)) return inToolsDir;

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathEnv))
        {
            foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    var candidate = Path.Combine(dir.Trim(), fileNameOnly);
                    if (File.Exists(candidate)) return candidate;
                }
                catch { }
            }
        }
        return null;
    }

    /// <summary>最新の mihomo.exe を GitHub Release からストリーミング取得する。</summary>
    public static async Task<string> DownloadLatestMihomoAsync(
        Action<string> onStatus,
        Action<string> onLog,
        CancellationToken ct)
    {
        Directory.CreateDirectory(SettingsService.ToolsDir);
        var destExe = Path.Combine(SettingsService.ToolsDir, "mihomo.exe");

        onStatus("Fetching latest mihomo info from GitHub...");
        onLog("Checking latest release on GitHub (MetaCubeX/mihomo)...");

        using var apiResp = await GitHubClient.GetAsync("[https://api.github.com/repos/MetaCubeX/mihomo/releases/latest](https://api.github.com/repos/MetaCubeX/mihomo/releases/latest)", ct).ConfigureAwait(false);
        apiResp.EnsureSuccessStatusCode();

        await using var jsonStream = await apiResp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(jsonStream, cancellationToken: ct).ConfigureAwait(false);
        var tag = doc.RootElement.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString() ?? "unknown" : "unknown";

        string? assetName = null;
        string? downloadUrl = null;
        if (doc.RootElement.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assetsEl.EnumerateArray())
            {
                var name = asset.GetProperty("name").GetString() ?? "";
                if (name.StartsWith("mihomo-windows-amd64-v", StringComparison.OrdinalIgnoreCase) &&
                    name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    assetName = name;
                    downloadUrl = asset.GetProperty("browser_download_url").GetString();
                    break;
                }
                if (downloadUrl == null &&
                    name.Contains("windows-amd64", StringComparison.OrdinalIgnoreCase) &&
                    name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) &&
                    !name.Contains("compatible", StringComparison.OrdinalIgnoreCase))
                {
                    assetName = name;
                    downloadUrl = asset.GetProperty("browser_download_url").GetString();
                }
            }
        }

        if (string.IsNullOrEmpty(downloadUrl))
            throw new InvalidOperationException("Windows 64bit ZIP asset for mihomo not found.");

        onStatus($"Downloading mihomo {tag}...");
        onLog($"Downloading: {assetName} ({tag})");

        var tempZip = Path.Combine(Path.GetTempPath(), $"mihomo_{Guid.NewGuid():N}.zip");
        try
        {
            await DownloadFileStreamAsync(downloadUrl, tempZip, ct).ConfigureAwait(false);
            using var archive = ZipFile.OpenRead(tempZip);
            var exeEntry = archive.Entries.FirstOrDefault(e => e.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException("No .exe found inside downloaded ZIP.");

            var tempExe = destExe + ".tmp";
            exeEntry.ExtractToFile(tempExe, overwrite: true);
            File.Move(tempExe, destExe, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tempZip)) File.Delete(tempZip); } catch { }
        }

        onLog($"Saved mihomo.exe ({tag}): {destExe}");
        return destExe;
    }

    /// <summary>最新の yt-dlp.exe を GitHub Release からストリーミング取得する。</summary>
    public static async Task<string> DownloadLatestYtDlpAsync(
        Action<string> onStatus,
        Action<string> onLog,
        CancellationToken ct)
    {
        Directory.CreateDirectory(SettingsService.ToolsDir);
        var destExe = Path.Combine(SettingsService.ToolsDir, "yt-dlp.exe");

        onStatus("Fetching latest yt-dlp info from GitHub...");
        onLog("Checking latest release on GitHub (yt-dlp/yt-dlp)...");

        using var apiResp = await GitHubClient.GetAsync("[https://api.github.com/repos/yt-dlp/yt-dlp/releases/latest](https://api.github.com/repos/yt-dlp/yt-dlp/releases/latest)", ct).ConfigureAwait(false);
        apiResp.EnsureSuccessStatusCode();

        await using var jsonStream = await apiResp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(jsonStream, cancellationToken: ct).ConfigureAwait(false);
        var tag = doc.RootElement.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString() ?? "unknown" : "unknown";

        string? downloadUrl = null;
        if (doc.RootElement.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assetsEl.EnumerateArray())
            {
                var name = asset.GetProperty("name").GetString() ?? "";
                if (name.Equals("yt-dlp.exe", StringComparison.OrdinalIgnoreCase))
                {
                    downloadUrl = asset.GetProperty("browser_download_url").GetString();
                    break;
                }
            }
        }

        downloadUrl ??= "[https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp.exe](https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp.exe)";

        onStatus($"Downloading yt-dlp {tag}...");
        onLog($"Downloading: yt-dlp.exe ({tag})");

        var tempExe = destExe + ".tmp";
        long bytes = await DownloadFileStreamAsync(downloadUrl, tempExe, ct).ConfigureAwait(false);
        File.Move(tempExe, destExe, overwrite: true);

        onLog($"Saved yt-dlp.exe ({tag}): {destExe} ({bytes / 1048576.0:F1} MB)");
        return destExe;
    }

    private static async Task<long> DownloadFileStreamAsync(string url, string destPath, CancellationToken ct)
    {
        using var resp = await GitHubClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var dst = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        await src.CopyToAsync(dst, 81920, ct).ConfigureAwait(false);
        return dst.Length;
    }
}