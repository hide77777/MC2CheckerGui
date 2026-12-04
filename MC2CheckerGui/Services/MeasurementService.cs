using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using TL;
using WTelegram;

namespace MC2CheckerGui.Services;

public static class MeasurementService
{
    public const double BurstDurationSeconds = 5.0;
    public const double DirectMaxTimeSeconds = 12.0;
    public const double YtMaxDurationSeconds = 5.0;
    public const long YtTargetMaxBytes = 55L * 1024 * 1024;

    private static readonly Regex TgLinkRegex = new(@"t\.me/([A-Za-z0-9_]+)/(\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly HashSet<string> GeminiBlockedCountries = new(StringComparer.OrdinalIgnoreCase)
    {
        "CHN", "CN", "HKG", "HK", "MAC", "MO",
        "RUS", "RU", "BLR", "BY", "PRK", "KP",
        "IRN", "IR", "SYR", "SY", "CUB", "CU"
    };

    private static readonly Regex GlRegex1 = new(
        @"""INNERTUBE_CONTEXT_GL""\s*:\s*""([A-Z]{2})""",
        RegexOptions.Compiled);

    private static readonly Regex GlRegex2 = new(
        @"""gl""\s*:\s*""([A-Z]{2})""",
        RegexOptions.Compiled);

    private static readonly Regex GeminiCountryRegex1 = new(
        @",2,1,200,""([A-Z]{2,3})""",
        RegexOptions.Compiled);

    private static readonly Regex GeminiCountryRegex2 = new(
        @"""countryCode""\s*:\s*""([A-Z]{2,3})""",
        RegexOptions.Compiled);

    // === 0. IPv4 / IPv6 デュアルスタック死活＆応答速度判定 ===
    public static async Task<(string Status, double? Ipv4Ms, double? Ipv6Ms, double TotalMb, string Detail, string Ipv4, string Ipv6)>
        CheckNodeDualStackAsync(HttpClient client, CancellationToken ct)
    {
        const string urlV4 = "http://api4.ipify.org";
        const string urlV6 = "http://api6.ipify.org";

        static async Task<(bool Ok, string Ip, double Ms)> ProbeAsync(HttpClient c, string url, CancellationToken token)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                using var resp = await c.SendAsync(req, token);
                sw.Stop();
                if ((int)resp.StatusCode == 200)
                {
                    var text = (await resp.Content.ReadAsStringAsync(token)).Trim();
                    if (IPAddress.TryParse(text, out _))
                    {
                        return (true, text, sw.Elapsed.TotalMilliseconds);
                    }
                }
            }
            catch
            {
                // 片側プロトコル非対応・タイムアウト時は失敗扱い
            }
            return (false, "-", 0);
        }

        var v4Task = ProbeAsync(client, urlV4, ct);
        var v6Task = ProbeAsync(client, urlV6, ct);
        await Task.WhenAll(v4Task, v6Task);

        var v4 = await v4Task;
        var v6 = await v6Task;

        if (v4.Ok && v6.Ok)
        {
            return ("OK", v4.Ms, v6.Ms, 0.004,
                $"v4: {v4.Ms:F0} ms / v6: {v6.Ms:F0} ms",
                v4.Ip,
                v6.Ip);
        }
        if (v4.Ok)
        {
            return ("OK", v4.Ms, null, 0.002,
                $"v4応答 {v4.Ms:F0} ms (v6不可)",
                v4.Ip,
                "-");
        }
        if (v6.Ok)
        {
            return ("OK", null, v6.Ms, 0.002,
                $"v6応答 {v6.Ms:F0} ms (v4不可)",
                "-",
                v6.Ip);
        }

        return ("DEAD", null, null, 0, "IPv4 / IPv6 ともに応答なし", "-", "-");
    }

    /// <summary>
    /// Google全般（Google検索、Gmail、Gemini、Google CDN）への総合アクセス速度と応答性を計測
    /// </summary>
    private static async Task<(long AvgLatencyMs, double SpeedMbps, string Detail)> MeasureGoogleSpeedAsync(
        HttpClient client,
        string primaryUrl,
        CancellationToken ct)
    {
        // 計測対象とするGoogle主要サービス群（1つ目はUIのテキストボックスURLを使用）
        var targets = new[]
        {
        string.IsNullOrWhiteSpace(primaryUrl) ? "https://www.google.com/" : primaryUrl.Trim(),
        "https://mail.google.com/",
        "https://gemini.google.com/app",
        "https://www.gstatic.com/generate_204"
    };

        var latencies = new List<long>();
        long totalBytes = 0;
        long totalTransferMs = 0;

        foreach (var url in targets.Distinct())
        {
            try
            {
                var sw = Stopwatch.StartNew();
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                using var res = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);

                // 最初の応答（TTFB）を記録
                long ttfb = sw.ElapsedMilliseconds;
                latencies.Add(ttfb);

                // レスポンスボディがある場合は転送速度も加算
                byte[] data = await res.Content.ReadAsByteArrayAsync(ct);
                sw.Stop();

                if (data.Length > 0)
                {
                    totalBytes += data.Length;
                    totalTransferMs += Math.Max(sw.ElapsedMilliseconds, 1);
                }
            }
            catch
            {
                // 個別サービスのタイムアウト・到達不可はスキップして他の計測を継続
            }
        }

        if (latencies.Count == 0)
        {
            return (-1, 0, "Timeout / Unreachable");
        }

        long avgLatency = (long)latencies.Average();
        double speedMbps = totalTransferMs > 0
            ? Math.Round((totalBytes * 8.0 / 1_000_000.0) / (totalTransferMs / 1000.0), 2)
            : 0;

        string detail = $"{latencies.Count}/{targets.Length} OK (Avg {avgLatency}ms)";
        return (avgLatency, speedMbps, detail);
    }

    // === 1. YouTube 送中判定 ===
    public static async Task<(string Status, string GlCode, string Detail, double TotalMb)>
        CheckYouTubeRegionAsync(HttpClient checkClient, string ytRegionUrl, CancellationToken ct)
    {
        try
        {
            using var resp = await checkClient.GetAsync(ytRegionUrl, ct);
            var httpCode = (int)resp.StatusCode;
            var finalUrl = resp.RequestMessage?.RequestUri?.ToString() ?? "";
            var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
            double totalMb = Math.Round(bytes.Length / 1048576.0, 2);
            var html = Encoding.UTF8.GetString(bytes);

            var glMatch = GlRegex1.Match(html);
            if (!glMatch.Success) glMatch = GlRegex2.Match(html);
            var glCode = glMatch.Success ? glMatch.Groups[1].Value : "不明";

            var isCn = glCode == "CN"
                || html.Contains("not available in your area", StringComparison.OrdinalIgnoreCase)
                || html.Contains("not available in your country", StringComparison.OrdinalIgnoreCase)
                || html.Contains("YouTube Music is not available", StringComparison.OrdinalIgnoreCase)
                || finalUrl.Contains("unsupported", StringComparison.OrdinalIgnoreCase)
                || httpCode == 403;

            if (isCn) return ("CN", glCode, $"送中確定 (GL={glCode})", totalMb);
            if (glCode != "不明" && httpCode == 200) return ("OK", glCode, $"地域 = {glCode}", totalMb);
            return ("CN", glCode, $"制限 / HTTP {httpCode} / GL={glCode}", totalMb);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return ("DEAD", "-", "接続不可 / タイムアウト", 0);
        }
    }

    // === 2. Gemini アンロック判定 ===
    public static async Task<(string Status, string Country, string Detail, double TotalMb)>
        CheckGeminiUnlockAsync(HttpClient checkClient, string geminiUrl, CancellationToken ct)
    {
        try
        {
            using var resp = await checkClient.GetAsync(geminiUrl, ct);
            var httpCode = (int)resp.StatusCode;
            var finalUrl = resp.RequestMessage?.RequestUri?.ToString() ?? "";
            var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
            double totalMb = Math.Round(bytes.Length / 1048576.0, 2);
            var html = Encoding.UTF8.GetString(bytes);

            var m = GeminiCountryRegex1.Match(html);
            if (!m.Success) m = GeminiCountryRegex2.Match(html);
            var country = m.Success ? m.Groups[1].Value : "不明";

            if (finalUrl.Contains("consent.google.com", StringComparison.OrdinalIgnoreCase))
            {
                return ("OK", country, $"同意画面リダイレクト (地域: {country} / HTTP {httpCode})", totalMb);
            }

            bool isBlockedCountry = country != "不明" && GeminiBlockedCountries.Contains(country);
            bool isUnsupportedPage =
                finalUrl.Contains("unsupported", StringComparison.OrdinalIgnoreCase) ||
                finalUrl.Contains("google.com/gemini/faq", StringComparison.OrdinalIgnoreCase) ||
                html.Contains("Gemini isn't currently supported", StringComparison.OrdinalIgnoreCase) ||
                html.Contains("isn't available in your country", StringComparison.OrdinalIgnoreCase) ||
                html.Contains("not available in your country", StringComparison.OrdinalIgnoreCase);

            if (isBlockedCountry || isUnsupportedPage || httpCode == 403)
            {
                return ("NG", country, $"非対応地域 (地域: {country} / HTTP {httpCode})", totalMb);
            }

            if (httpCode == 200 && country != "不明")
            {
                return ("OK", country, $"アンロック済 (地域: {country})", totalMb);
            }

            return ("NG", country, $"判定不可 (地域: {country} / HTTP {httpCode})", totalMb);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return ("DEAD", "-", "接続不可 / タイムアウト", 0);
        }
    }

    // === 3. 直接ダウンロード速度計測 (GitHub / Cloudflare / Gemini速度 / カスタムURL) ===
    public static async Task<(bool Ok, double AvgMbs, double PeakMbs, double TotalMb, double LatencySec, double DlTimeSec, string ErrorDetail, string IpVersion, string IpAddress)>
        MeasureDirectDownloadAsync(
            HttpClient client,
            HttpClient apiClient,
            int localApiPort,
            string nodeName,
            string url,
            long maxBytes,
            CancellationToken ct,
            Action<double, double>? onProgress = null)
    {
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linkedCts.CancelAfter(TimeSpan.FromSeconds(DirectMaxTimeSeconds));
        var token = linkedCts.Token;

        var swTotal = Stopwatch.StartNew();
        Stopwatch? swDl = null;
        long totalBytes = 0;
        long prevBytes = 0;
        double prevSec = 0;
        double peakMbs = 0;
        double latencySec = 0;
        string ipVer = "IPv4";
        string ipAddr = "接続終了済";

        Task<(string IpVersion, string IpAddress)>? ipTask = null;

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Range = new RangeHeaderValue(0, maxBytes - 1);

            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, token);
            if (resp.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.PartialContent))
            {
                return (false, 0, 0, 0, 0, 0, $"HTTP {(int)resp.StatusCode}", "-", "-");
            }

            // ストリーム受信を待たせないよう、バックグラウンドで並行して IP を取得
            ipTask = Task.Run(() => DetectTestedIpInfoAsync(apiClient, localApiPort, nodeName, token), token);

            latencySec = swTotal.Elapsed.TotalSeconds;
            swDl = Stopwatch.StartNew();

            await using var stream = await resp.Content.ReadAsStreamAsync(token);
            var buffer = new byte[65536];

            while (totalBytes < maxBytes)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), token);
                if (read <= 0) break;

                totalBytes += read;
                double curSec = swDl.Elapsed.TotalSeconds;
                double dt = curSec - prevSec;
                if (dt >= 0.15)
                {
                    long db = totalBytes - prevBytes;
                    if (db > 0)
                    {
                        double sample = (db / dt) / 1048576.0;
                        if (sample > peakMbs) peakMbs = sample;

                        double curMb = totalBytes / 1048576.0;
                        onProgress?.Invoke(sample, curMb);
                    }
                    prevBytes = totalBytes;
                    prevSec = curSec;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch { }

        if (totalBytes > 102400 && swDl != null)
        {
            if (ipTask != null) (ipVer, ipAddr) = await ipTask;
            double dlSec = Math.Max(swDl.Elapsed.TotalSeconds, 0.05);
            double avgMbs = Math.Round((totalBytes / dlSec) / 1048576.0, 2);
            double peakOut = Math.Round(Math.Max(peakMbs, avgMbs), 2);
            double totalMb = Math.Round(totalBytes / 1048576.0, 1);
            return (true, avgMbs, peakOut, totalMb, Math.Round(latencySec, 2), Math.Round(dlSec, 2), "", ipVer, ipAddr);
        }

        return (false, 0, 0, 0, 0, 0, "タイムアウト / 応答不良", "-", "-");
    }

    // === 4. YouTube (yt-dlp) 5秒間バースト速度計測 ===
    // === 4. YouTube (yt-dlp) 5秒間バースト速度計測 ===
    public static async Task<(bool Ok, double AvgMbs, double PeakMbs, double TotalMb)>
        MeasureYtDlpBurstAsync(
            string ytdlpPath,
            int localProxyPort,
            string videoUrl,
            CancellationToken ct,
            Action<double, double, double>? onProgress = null)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ytdlpPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        psi.ArgumentList.Add("--no-playlist");
        psi.ArgumentList.Add("--no-part");
        psi.ArgumentList.Add("--no-cache-dir");
        psi.ArgumentList.Add("--newline");
        psi.ArgumentList.Add("-N");
        psi.ArgumentList.Add("4");
        psi.ArgumentList.Add("--proxy");
        psi.ArgumentList.Add($"http://127.0.0.1:{localProxyPort}");
        psi.ArgumentList.Add("--socket-timeout");
        psi.ArgumentList.Add("5");
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add("-");
        psi.ArgumentList.Add(videoUrl);

        using var proc = new Process { StartInfo = psi };
        try
        {
            if (!proc.Start()) return (false, 0, 0, 0);
        }
        catch
        {
            return (false, 0, 0, 0);
        }

        long totalBytes = 0;
        var drainTask = Task.Run(async () =>
        {
            var buf = new byte[65536];
            var stream = proc.StandardOutput.BaseStream;
            while (true)
            {
                int read = await stream.ReadAsync(buf, 0, buf.Length, ct);
                if (read <= 0) break;
                Interlocked.Add(ref totalBytes, read);
            }
        }, ct);

        double reportedPeakMbs = 0;
        var progressRegex = new Regex(
            @"at\s+(?<speed>[0-9.]+)\s*(?<unit>[KMG]i?B)/s",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        var stderrTask = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    var line = await proc.StandardError.ReadLineAsync(ct);
                    if (line == null) break;
                    var m = progressRegex.Match(line);
                    if (m.Success && double.TryParse(m.Groups["speed"].Value, System.Globalization.CultureInfo.InvariantCulture, out double val))
                    {
                        var unit = m.Groups["unit"].Value.ToUpperInvariant();
                        double mbs = unit switch
                        {
                            "GIB" or "GB" => val * 1024.0,
                            "MIB" or "MB" => val,
                            "KIB" or "KB" => val / 1024.0,
                            _ => 0
                        };
                        if (mbs > reportedPeakMbs) reportedPeakMbs = mbs;
                    }
                }
            }
            catch { }
        }, ct);

        var totalSw = Stopwatch.StartNew();
        Stopwatch? dlSw = null;
        long prevBytes = 0;
        double prevTime = 0;
        double measuredPeakMbs = 0;

        try
        {
            while (!proc.HasExited)
            {
                ct.ThrowIfCancellationRequested();
                await Task.Delay(100, ct);

                long curBytes = Interlocked.Read(ref totalBytes);

                if (dlSw == null)
                {
                    if (curBytes > 0)
                    {
                        dlSw = Stopwatch.StartNew();
                        prevBytes = curBytes;
                        prevTime = 0;
                    }
                    else if (totalSw.Elapsed.TotalSeconds >= 6.0)
                    {
                        break;
                    }
                    continue;
                }

                double elapsed = dlSw.Elapsed.TotalSeconds;
                double dt = elapsed - prevTime;
                if (dt >= 0.2)
                {
                    long deltaBytes = curBytes - prevBytes;
                    if (deltaBytes > 0)
                    {
                        double instantMbs = (deltaBytes / 1048576.0) / dt;
                        if (instantMbs > measuredPeakMbs) measuredPeakMbs = instantMbs;

                        double curMb = curBytes / 1048576.0;
                        onProgress?.Invoke(instantMbs, curMb, elapsed);
                    }
                    prevBytes = curBytes;
                    prevTime = elapsed;
                }

                if (curBytes >= YtTargetMaxBytes || elapsed >= YtMaxDurationSeconds)
                {
                    break;
                }
            }
        }
        finally
        {
            if (!proc.HasExited)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
            }
        }

        try { await Task.WhenAll(drainTask, stderrTask); } catch { }

        long finalBytes = Interlocked.Read(ref totalBytes);
        double finalSec = dlSw?.Elapsed.TotalSeconds ?? 0;

        if (finalBytes < 10240 || finalSec <= 0.05)
        {
            return (false, 0, 0, 0);
        }

        double totalMb = finalBytes / 1048576.0;
        double avgMbs = totalMb / finalSec;
        double peakMbs = Math.Max(measuredPeakMbs, reportedPeakMbs);
        if (peakMbs < avgMbs) peakMbs = avgMbs;

        return (true, avgMbs, peakMbs, totalMb);
    }

    // === 5. Telegram (MTProto) 実メディア 5秒間バースト速度計測 ===
    public static async Task<(bool Ok, double AvgMbs, double PeakMbs, double TotalMb, double LatencySec, int DcId, string ErrorDetail)>
        MeasureTelegramMediaAsync(
            string apiId,
            string apiHash,
            string phone,
            string messageUrl,
            string toolsDir,
            string tgSessionPath,
            int localProxyPort,
            Func<string, string, string?> promptCallback,
            CancellationToken ct,
            Action<string>? onStatus = null)
    {
        var linkMatch = TgLinkRegex.Match(messageUrl);
        if (!linkMatch.Success)
        {
            return (false, 0, 0, 0, 0, 0, "URL形式エラー (例: https://t.me/チャンネル名/メッセージID)");
        }

        string channelUsername = linkMatch.Groups[1].Value;
        int messageId = int.Parse(linkMatch.Groups[2].Value);

        Directory.CreateDirectory(toolsDir);
        Helpers.Log = (_, _) => { };

        string? ConfigProvider(string what) => what switch
        {
            "api_id" => apiId,
            "api_hash" => apiHash,
            "phone_number" => phone,
            "session_pathname" => tgSessionPath,
            "verification_code" => promptCallback("Telegram 認証コード", "Telegram アプリに届いた認証コードを入力してください:"),
            "password" => promptCallback("Telegram 2段階認証", "2段階認証パスワードを入力してください:"),
            _ => null
        };

        using var client = new Client(ConfigProvider);
        client.TcpHandler = async (host, port) =>
        {
            try
            {
                onStatus?.Invoke($"SOCKS5接続中 ({host}:{port})...");
                var tcp = await ConnectSocks5Async("127.0.0.1", localProxyPort, host, port, ct);
                onStatus?.Invoke($"接続完了 ({host}) / MTProtoハンドシェイク中...");
                return tcp;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && !host.Contains(':'))
            {
                string? ipv6Host = MapTelegramIpv4ToIpv6(host);
                if (!string.IsNullOrEmpty(ipv6Host))
                {
                    onStatus?.Invoke($"IPv4接続失敗 ({ex.Message}) → IPv6に接続中 ([{ipv6Host}]:{port})...");
                    var tcp6 = await ConnectSocks5Async("127.0.0.1", localProxyPort, ipv6Host, port, ct);
                    onStatus?.Invoke($"IPv6接続完了 ([{ipv6Host}]) / MTProtoハンドシェイク中...");
                    return tcp6;
                }
                throw;
            }
        };

        var swConnect = Stopwatch.StartNew();
        try
        {
            using var loginCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            loginCts.CancelAfter(TimeSpan.FromSeconds(4));

            onStatus?.Invoke("Telegramログイン確認中...");
            await client.LoginUserIfNeeded().WaitAsync(loginCts.Token);

            double latencySec = Math.Round(swConnect.Elapsed.TotalSeconds, 2);

            onStatus?.Invoke($"メッセージ取得中 ({channelUsername}/{messageId})...");
            var resolved = await client.Contacts_ResolveUsername(channelUsername).WaitAsync(loginCts.Token);
            if (resolved.Chat is not TL.Channel channel)
            {
                return (false, 0, 0, 0, 0, 0, "公開チャンネルが見つかりません");
            }

            var msgBase = await client.Channels_GetMessages(channel, new InputMessageID { id = messageId }).WaitAsync(loginCts.Token);
            var msg = msgBase.Messages.OfType<Message>().FirstOrDefault();
            if (msg?.media is not MessageMediaDocument { document: TL.Document doc })
            {
                return (false, 0, 0, 0, 0, 0, "指定メッセージに動画・ファイルが含まれていません");
            }

            using var burstStream = new BurstMeasureStream(BurstDurationSeconds, ct);
            try
            {
                onStatus?.Invoke($"ダウンロード開始 (DC{doc.dc_id})...");
                await client.DownloadFileAsync(doc, burstStream);
            }
            catch (BurstCompletedException)
            {
                // 5秒経過による正常打ち切り
            }

            if (burstStream.TotalBytes > 102400)
            {
                double elapsed = Math.Max(burstStream.ElapsedSeconds, 0.2);
                double avgMbs = Math.Round((burstStream.TotalBytes / elapsed) / 1048576.0, 2);
                double peakMbs = Math.Round(Math.Max(burstStream.PeakMbs, avgMbs), 2);
                double totalMb = Math.Round(burstStream.TotalBytes / 1048576.0, 1);
                return (true, avgMbs, peakMbs, totalMb, latencySec, doc.dc_id, "");
            }

            return (false, 0, 0, 0, 0, doc.dc_id, "データ受信タイムアウト");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return (false, 0, 0, 0, 0, 0, "接続タイムアウト (IPv6非対応または応答なし)");
        }
        catch (Exception ex)
        {
            return (false, 0, 0, 0, 0, 0, $"MTProtoエラー: {ex.Message}");
        }
    }

    // === Mihomo API 経由での接続先 IP 検出 ===
    public static async Task<(string IpVersion, string IpAddress)> DetectTestedIpInfoAsync(
        HttpClient apiClient, int localApiPort, string nodeName, CancellationToken ct, bool isDead = false)
    {
        if (isDead) return ("-", "-");
        try
        {
            using var resp = await apiClient.GetAsync($"http://127.0.0.1:{localApiPort}/connections", ct);
            if (resp.IsSuccessStatusCode)
            {
                var json = await resp.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("connections", out var conns) && conns.ValueKind == JsonValueKind.Array)
                {
                    foreach (var conn in conns.EnumerateArray().Reverse())
                    {
                        bool matchedNode = false;
                        if (conn.TryGetProperty("chains", out var chains) && chains.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var ch in chains.EnumerateArray())
                            {
                                if (string.Equals(ch.GetString(), nodeName, StringComparison.Ordinal))
                                {
                                    matchedNode = true;
                                    break;
                                }
                            }
                        }

                        if (!matchedNode) continue;

                        if (conn.TryGetProperty("metadata", out var meta))
                        {
                            string? destIp = null;
                            if (meta.TryGetProperty("destinationIP", out var dip)) destIp = dip.GetString();
                            if (string.IsNullOrEmpty(destIp) && meta.TryGetProperty("remoteDestination", out var rdip)) destIp = rdip.GetString();

                            if (!string.IsNullOrEmpty(destIp))
                            {
                                string ver = destIp.Contains(':') ? "IPv6" : "IPv4";
                                return (ver, destIp);
                            }
                        }
                    }
                }
            }
        }
        catch { }

        string fallbackVer = nodeName.Contains("ipv6", StringComparison.OrdinalIgnoreCase) || nodeName.Contains("v6", StringComparison.OrdinalIgnoreCase)
            ? "IPv6"
            : "IPv4";
        return (fallbackVer, "接続終了済");
    }

    private static string? MapTelegramIpv4ToIpv6(string ipv4Host) => ipv4Host switch
    {
        "149.154.175.50" or "149.154.175.53" => "2001:b28:f23d:f001::a",
        "149.154.167.50" or "149.154.167.51" or "149.154.167.41" => "2001:67c:4e8:f002::a",
        "149.154.175.100" => "2001:b28:f23d:f003::a",
        "149.154.167.91" or "149.154.167.92" => "2001:67c:4e8:f004::a",
        "91.108.56.130" or "91.108.56.100" or "91.108.56.149" => "2001:b28:f23f:f005::a",
        _ => null
    };

    private static async Task<TcpClient> ConnectSocks5Async(string proxyHost, int proxyPort, string targetHost, int targetPort, CancellationToken ct)
    {
        using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        connectCts.CancelAfter(TimeSpan.FromSeconds(3));
        var token = connectCts.Token;

        var tcp = new TcpClient();
        try
        {
            await tcp.ConnectAsync(proxyHost, proxyPort, token);
            var stream = tcp.GetStream();

            await stream.WriteAsync(new byte[] { 0x05, 0x01, 0x00 }, token);
            var greet = new byte[2];
            await stream.ReadExactlyAsync(greet, token);
            if (greet[0] != 0x05 || greet[1] != 0x00) throw new IOException("SOCKS5 認証失敗");

            var hostBytes = Encoding.UTF8.GetBytes(targetHost);
            var req = new byte[4 + 1 + hostBytes.Length + 2];
            req[0] = 0x05; req[1] = 0x01; req[2] = 0x00; req[3] = 0x03;
            req[4] = (byte)hostBytes.Length;
            Buffer.BlockCopy(hostBytes, 0, req, 5, hostBytes.Length);
            req[^2] = (byte)(targetPort >> 8);
            req[^1] = (byte)(targetPort & 0xFF);

            await stream.WriteAsync(req, token);

            var resp = new byte[10];
            await stream.ReadExactlyAsync(resp.AsMemory(0, 4), token);
            if (resp[1] != 0x00) throw new IOException($"SOCKS5 接続拒否 (0x{resp[1]:X2})");

            int addrLen = resp[3] switch { 0x01 => 4, 0x04 => 16, _ => 0 };
            if (resp[3] == 0x03)
            {
                var lenBuf = new byte[1];
                await stream.ReadExactlyAsync(lenBuf, token);
                addrLen = lenBuf[0];
            }
            if (addrLen + 2 > 0)
            {
                var discard = new byte[addrLen + 2];
                await stream.ReadExactlyAsync(discard, token);
            }
            return tcp;
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    private sealed class BurstCompletedException : Exception { }

    private sealed class BurstMeasureStream : Stream
    {
        private readonly double _durationSec;
        private readonly CancellationToken _ct;
        private readonly Stopwatch _sw = new();
        private long _prevBytes;
        private double _prevSec;

        public long TotalBytes { get; private set; }
        public double PeakMbs { get; private set; }
        public double ElapsedSeconds => _sw.Elapsed.TotalSeconds;

        public BurstMeasureStream(double durationSec, CancellationToken ct)
        {
            _durationSec = durationSec;
            _ct = ct;
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            _ct.ThrowIfCancellationRequested();
            if (!_sw.IsRunning) _sw.Start();

            TotalBytes += count;
            double curSec = _sw.Elapsed.TotalSeconds;
            double dt = curSec - _prevSec;
            if (dt >= 0.15)
            {
                long db = TotalBytes - _prevBytes;
                if (db > 0)
                {
                    double sample = (db / dt) / 1048576.0;
                    if (sample > PeakMbs) PeakMbs = sample;
                }
                _prevBytes = TotalBytes;
                _prevSec = curSec;
            }

            if (curSec >= _durationSec) throw new BurstCompletedException();
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => TotalBytes;
        public override long Position { get => TotalBytes; set { } }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) { }
    }
}