using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MC2CheckerGui.Services;

/// <summary>測定用ローカル Mihomo プロセスのライフサイクル・設定生成・API制御。</summary>
public sealed class LocalMihomoService : IDisposable
{
    public const int LocalApiPort = 19090;
    public const int LocalProxyPort = 17890;
    public const int RegionCheckConcurrency = 12;
    public const string TestGroupName = "TEST_GROUP";
    private const string LocalSecret = "mc2check";
    private const double ConnectTimeoutSeconds = 3.0;
    private const string BrowserUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    private Process? _proc;
    private string? _workDir;

    public bool IsRunning => _proc is { HasExited: false };

    /// <summary>サブスクリプション YAML をダウンロードする。</summary>
    public static async Task<byte[]> DownloadSubscriptionAsync(string url)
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

        using var resp = await client.GetAsync(url).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
    }

    /// <summary>一時作業ディレクトリに config.yaml を生成して Mihomo を起動し、ノード一覧を取得する。</summary>
    public async Task<List<string>> StartAndFetchNodesAsync(string mihomoPath, byte[] subBytes, TimeSpan timeout)
    {
        Stop();

        _workDir = Path.Combine(Path.GetTempPath(), $"mc2_checker_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_workDir);

        await File.WriteAllBytesAsync(Path.Combine(_workDir, "sub_nodes.yaml"), subBytes).ConfigureAwait(false);

        var configFile = Path.Combine(_workDir, "config.yaml");
        await File.WriteAllTextAsync(configFile, BuildConfigYaml(), new UTF8Encoding(false)).ConfigureAwait(false);

        var psi = new ProcessStartInfo
        {
            FileName = mihomoPath,
            Arguments = $"-d \"{_workDir}\" -f \"{configFile}\"",
            WorkingDirectory = _workDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        _proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start mihomo.exe.");

        using var api = CreateApiClient();
        return await WaitAndFetchNodesAsync(api, timeout).ConfigureAwait(false);
    }

    /// <summary>ローカル Mihomo プロセスを停止し一時ディレクトリを削除する。</summary>
    public void Stop()
    {
        if (_proc != null)
        {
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

        if (!string.IsNullOrEmpty(_workDir) && Directory.Exists(_workDir))
        {
            try { Directory.Delete(_workDir, recursive: true); } catch { }
            _workDir = null;
        }
    }

    /// <summary>ローカル Mihomo API 用 HttpClient を生成する。</summary>
    public static HttpClient CreateApiClient()
    {
        var handler = new SocketsHttpHandler { UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(3) };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", LocalSecret);
        return client;
    }

    /// <summary>ローカル Mihomo プロキシ経由の HttpClient を生成する。</summary>
    public static HttpClient CreateProxyHttpClient(double timeoutSeconds, int proxyPort = LocalProxyPort)
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = true,
            Proxy = new WebProxy($"[http://127.0.0.1](http://127.0.0.1):{proxyPort}"),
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

    /// <summary>指定グループのアクティブノードを切り替える。</summary>
    public static async Task<bool> SwitchNodeAsync(HttpClient api, string groupName, string nodeName, CancellationToken ct)
    {
        var url = $"[http://127.0.0.1](http://127.0.0.1):{LocalApiPort}/proxies/{Uri.EscapeDataString(groupName)}";
        var payload = JsonSerializer.Serialize(new { name = nodeName });
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var resp = await api.PutAsync(url, content, ct).ConfigureAwait(false);
        return resp.IsSuccessStatusCode;
    }

    private static string BuildConfigYaml()
    {
        var sb = new StringBuilder(1024);
        sb.AppendLine($"mixed-port: {LocalProxyPort}");
        sb.AppendLine("allow-lan: false");
        sb.AppendLine("bind-address: 127.0.0.1");
        sb.AppendLine("mode: rule");
        sb.AppendLine("log-level: warning");
        sb.AppendLine("ipv6: true");
        sb.AppendLine("dns:");
        sb.AppendLine("  enable: true");
        sb.AppendLine("  ipv6: true");
        sb.AppendLine("  nameserver:");
        sb.AppendLine("    - 223.5.5.5");
        sb.AppendLine("    - 119.29.29.29");
        sb.AppendLine($"external-controller: 127.0.0.1:{LocalApiPort}");
        sb.AppendLine($"secret: \"{LocalSecret}\"");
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
        sb.AppendLine("      ip-version: ipv6-prefer");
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
        {
            sb.AppendLine($"  - IN-NAME,in_{w},{TestGroupName}_{w}");
        }
        sb.AppendLine($"  - MATCH,{TestGroupName}");
        return sb.ToString();
    }

    private async Task<List<string>> WaitAndFetchNodesAsync(HttpClient api, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        var url = $"[http://127.0.0.1](http://127.0.0.1):{LocalApiPort}/proxies/{Uri.EscapeDataString(TestGroupName)}";

        while (DateTime.UtcNow < deadline)
        {
            if (_proc is { HasExited: true })
            {
                var err = await _proc.StandardError.ReadToEndAsync().ConfigureAwait(false);
                var outText = await _proc.StandardOutput.ReadToEndAsync().ConfigureAwait(false);
                throw new InvalidOperationException($"Mihomo exited unexpectedly:\n{err}\n{outText}".Trim());
            }

            try
            {
                using var resp = await api.GetAsync(url).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                {
                    await using var stream = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false);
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
            }
            catch { }

            await Task.Delay(200).ConfigureAwait(false);
        }

        throw new TimeoutException("Timed out waiting for Mihomo API response.");
    }

    public void Dispose() => Stop();
}