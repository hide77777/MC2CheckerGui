using MC2CheckerGui.Models;
using MC2CheckerGui.Serialization;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace MC2CheckerGui.Services;

/// <summary>サブスクリプション取得結果。</summary>
public sealed record SubscriptionDownloadResult(
    byte[] Content,
    string? ProfileName,
    long UploadBytes,
    long DownloadBytes,
    long TotalBytes,
    long ExpireUnix);

/// <summary>測定用ローカル Mihomo プロセスのライフサイクル・設定生成・API 制御。</summary>
public sealed partial class LocalMihomoService : IDisposable
{
    public const int LocalApiPort = 19090;
    public const int LocalProxyPort = 17890;
    public const int MaxCheckConcurrency = 48;
    public const int DefaultCheckConcurrency = 12;
    public const string TestGroupName = "TEST_GROUP";

    private const double ConnectTimeoutSeconds = 3.0;
    private const string BrowserUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";
    private const string RuntimeCacheDirName = "runtime_cache";

    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private static readonly Lazy<HttpClient> SubscriptionHttp = new(() =>
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = true,
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2)
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(25) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("clash-verge/v1.7.7");
        return client;
    });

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
        using var resp = await SubscriptionHttp.Value.GetAsync(url, ct).ConfigureAwait(false);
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

    public async Task<List<string>> StartAndFetchNodesAsync(
        string mihomoPath,
        byte[] subBytes,
        TimeSpan timeout,
        CancellationToken ct = default)
    {
        Stop();
        KillOrphanedLocalMihomo(mihomoPath);
        await Task.Delay(50, ct).ConfigureAwait(false);

        while (_recentLogs.TryDequeue(out _)) { }
        _sessionSecret = Guid.NewGuid().ToString("N");

        var fullExePath = Path.GetFullPath(mihomoPath);
        var baseDir = Path.GetDirectoryName(fullExePath);
        _workDir = string.IsNullOrEmpty(baseDir)
            ? Path.Combine(SettingsService.ToolsDir, RuntimeCacheDirName)
            : Path.Combine(baseDir, RuntimeCacheDirName);
        Directory.CreateDirectory(_workDir);

        await File.WriteAllBytesAsync(Path.Combine(_workDir, "sub_nodes.yaml"), subBytes, ct).ConfigureAwait(false);

        var configFile = Path.Combine(_workDir, "config.yaml");
        await File.WriteAllTextAsync(configFile, BuildConfigYaml(_sessionSecret), Utf8NoBom, ct).ConfigureAwait(false);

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

        try
        {
            using var api = CreateApiClient();
            return await WaitAndFetchNodesAsync(api, timeout, ct).ConfigureAwait(false);
        }
        catch
        {
            Stop();
            throw;
        }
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
        string json = JsonSerializer.Serialize(new ProxySwitchPayload(nodeName), AppJsonContext.Compact.ProxySwitchPayload);
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var resp = await api.PutAsync(url, content, ct).ConfigureAwait(false);
        return resp.IsSuccessStatusCode;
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
        for (int w = 0; w < MaxCheckConcurrency; w++)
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
        for (int w = 0; w < MaxCheckConcurrency; w++)
        {
            sb.AppendLine($"  - name: \"{TestGroupName}_{w}\"");
            sb.AppendLine("    type: select");
            sb.AppendLine("    use:");
            sb.AppendLine("      - sub");
        }
        sb.AppendLine("rules:");
        for (int w = 0; w < MaxCheckConcurrency; w++)
            sb.AppendLine($"  - IN-NAME,in_{w},{TestGroupName}_{w}");
        sb.AppendLine($"  - MATCH,{TestGroupName}");
        return sb.ToString();
    }

    private async Task<List<string>> WaitAndFetchNodesAsync(HttpClient api, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timeout;
        var url = $"http://127.0.0.1:{LocalApiPort}/proxies/{Uri.EscapeDataString(TestGroupName)}";
        string lastError = "";

        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();

            if (_proc is { HasExited: true })
            {
                var logs = string.Join("\n", _recentLogs);
                throw new InvalidOperationException($"Mihomo exited unexpectedly (ExitCode={_proc.ExitCode}):\n{logs}".Trim());
            }

            try
            {
                using var resp = await api.GetAsync(url, ct).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                {
                    await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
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
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { lastError = ex.Message; }

            await Task.Delay(50, ct).ConfigureAwait(false);
        }

        var tail = string.Join(" | ", _recentLogs);
        throw new TimeoutException($"Timed out waiting for Mihomo API response. ({lastError}){(string.IsNullOrEmpty(tail) ? "" : $"\nMihomo: {tail}")}");
    }

    public void Dispose() => Stop();
}

