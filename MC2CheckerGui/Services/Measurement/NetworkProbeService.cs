using System;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MC2CheckerGui.Services.Measurement;

/// <summary>IPv4/IPv6 死活・YouTube 送中判定・Gemini アンロック判定・接続先 IP 検出。</summary>
public static class NetworkProbeService
{
    /// <summary>IPv4 / IPv6 デュアルスタック死活および応答速度を並列判定する。</summary>
    public static async Task<(string Status, double? Ipv4Ms, double? Ipv6Ms, double TotalMb, string Detail, string Ipv4, string Ipv6)>
        CheckNodeDualStackAsync(HttpClient client, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(500, SettingsService.MeasureTimeoutMs)));
        var token = timeoutCts.Token;

        static async Task<(bool Ok, string Ip, double Ms)> ProbeAsync(HttpClient c, string url, CancellationToken token)
        {
            long start = Stopwatch.GetTimestamp();
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                using var resp = await c.SendAsync(req, token).ConfigureAwait(false);
                double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                if (resp.StatusCode == HttpStatusCode.OK)
                {
                    var text = (await resp.Content.ReadAsStringAsync(token).ConfigureAwait(false)).Trim();
                    if (IPAddress.TryParse(text, out _))
                        return (true, text, ms);
                }
            }
            catch { }
            return (false, "-", 0);
        }

        var v4Task = ProbeAsync(client, "http://api4.ipify.org", ct);
        var v6Task = ProbeAsync(client, "http://api6.ipify.org", ct);
        await Task.WhenAll(v4Task, v6Task).ConfigureAwait(false);

        var v4 = v4Task.Result;
        var v6 = v6Task.Result;

        if (v4.Ok && v6.Ok)
            return ("OK", v4.Ms, v6.Ms, 0.004, LocalizationService.Format("Detail_DualOkFmt", v4.Ms, v6.Ms), v4.Ip, v6.Ip);
        if (v4.Ok)
            return ("OK", v4.Ms, null, 0.002, LocalizationService.Format("Detail_DualV4OnlyFmt", v4.Ms), v4.Ip, "-");
        if (v6.Ok)
            return ("OK", null, v6.Ms, 0.002, LocalizationService.Format("Detail_DualV6OnlyFmt", v6.Ms), "-", v6.Ip);

        return ("DEAD", null, null, 0, LocalizationService.Get("Detail_DualDead"), "-", "-");
    }

    /// <summary>YouTube 送中（CN 判定）および認識地域コード（GL）を判定する。</summary>
    public static async Task<(string Status, string GlCode, string Detail, double TotalMb)>
        CheckYouTubeRegionAsync(HttpClient checkClient, string ytRegionUrl, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(500, SettingsService.MeasureTimeoutMs)));
        var token = timeoutCts.Token;

        string unknown = LocalizationService.Get("Detail_Unknown");
        try
        {
            using var resp = await checkClient.GetAsync(ytRegionUrl, ct).ConfigureAwait(false);
            var httpCode = (int)resp.StatusCode;
            var finalUrl = resp.RequestMessage?.RequestUri?.ToString() ?? "";
            var bytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            double totalMb = Math.Round(bytes.Length / 1048576.0, 2);
            var html = Encoding.UTF8.GetString(bytes);

            var glMatch = MeasurementPatterns.YtGlRegex1().Match(html);
            if (!glMatch.Success) glMatch = MeasurementPatterns.YtGlRegex2().Match(html);
            var glCode = glMatch.Success ? glMatch.Groups[1].Value : unknown;

            bool isCn = glCode == "CN"
                || html.Contains("not available in your area", StringComparison.OrdinalIgnoreCase)
                || html.Contains("not available in your country", StringComparison.OrdinalIgnoreCase)
                || html.Contains("YouTube Music is not available", StringComparison.OrdinalIgnoreCase)
                || finalUrl.Contains("unsupported", StringComparison.OrdinalIgnoreCase)
                || httpCode == 403;

            if (isCn) return ("CN", glCode, LocalizationService.Format("Detail_YtCnFmt", glCode), totalMb);
            if (glCode != unknown && httpCode == 200) return ("OK", glCode, LocalizationService.Format("Detail_YtOkFmt", glCode), totalMb);
            return ("CN", glCode, LocalizationService.Format("Detail_YtRestrictedFmt", httpCode, glCode), totalMb);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch
        {
            return ("DEAD", "-", LocalizationService.Get("Detail_ConnTimeout"), 0);
        }
    }

    /// <summary>Gemini の利用可否と認識国コードを判定する。</summary>
    public static async Task<(string Status, string Country, string Detail, double TotalMb)>
        CheckGeminiUnlockAsync(HttpClient checkClient, string geminiUrl, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(500, SettingsService.MeasureTimeoutMs)));
        var token = timeoutCts.Token;

        string unknown = LocalizationService.Get("Detail_Unknown");
        try
        {
            using var resp = await checkClient.GetAsync(geminiUrl, ct).ConfigureAwait(false);
            var httpCode = (int)resp.StatusCode;
            var finalUrl = resp.RequestMessage?.RequestUri?.ToString() ?? "";
            var bytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            double totalMb = Math.Round(bytes.Length / 1048576.0, 2);
            var html = Encoding.UTF8.GetString(bytes);

            var m = MeasurementPatterns.GeminiCountryRegex1().Match(html);
            if (!m.Success) m = MeasurementPatterns.GeminiCountryRegex2().Match(html);
            var country = m.Success ? m.Groups[1].Value : unknown;

            if (finalUrl.Contains("consent.google.com", StringComparison.OrdinalIgnoreCase))
                return ("OK", country, LocalizationService.Format("Detail_GemConsentFmt", country, httpCode), totalMb);

            bool isBlocked = (country != unknown && MeasurementPatterns.GeminiBlockedCountries.Contains(country))
                || finalUrl.Contains("unsupported", StringComparison.OrdinalIgnoreCase)
                || finalUrl.Contains("[google.com/gemini/faq](https://google.com/gemini/faq)", StringComparison.OrdinalIgnoreCase)
                || html.Contains("Gemini isn't currently supported", StringComparison.OrdinalIgnoreCase)
                || html.Contains("isn't available in your country", StringComparison.OrdinalIgnoreCase)
                || html.Contains("not available in your country", StringComparison.OrdinalIgnoreCase)
                || httpCode == 403;

            if (isBlocked) return ("NG", country, LocalizationService.Format("Detail_GemUnsupportedFmt", country, httpCode), totalMb);
            if (httpCode == 200 && country != unknown) return ("OK", country, LocalizationService.Format("Detail_GemUnlockedFmt", country), totalMb);
            return ("NG", country, LocalizationService.Format("Detail_GemUndeterminedFmt", country, httpCode), totalMb);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch
        {
            return ("DEAD", "-", LocalizationService.Get("Detail_ConnTimeout"), 0);
        }
    }

    /// <summary>Mihomo API のアクティブ接続一覧からテスト対象ノードの接続先 IP 情報を検出する。</summary>
    public static async Task<(string IpVersion, string IpAddress)> DetectTestedIpInfoAsync(
        HttpClient apiClient, int localApiPort, string nodeName, CancellationToken ct, bool isDead = false)
    {
        if (isDead) return ("-", "-");
        try
        {
            using var resp = await apiClient.GetAsync($"http://127.0.0.1:{localApiPort}/connections", ct).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
            {
                await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
                if (doc.RootElement.TryGetProperty("connections", out var conns) && conns.ValueKind == JsonValueKind.Array)
                {
                    int len = conns.GetArrayLength();
                    for (int i = len - 1; i >= 0; i--)
                    {
                        var conn = conns[i];
                        bool matched = false;
                        if (conn.TryGetProperty("chains", out var chains) && chains.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var ch in chains.EnumerateArray())
                            {
                                if (string.Equals(ch.GetString(), nodeName, StringComparison.Ordinal))
                                {
                                    matched = true;
                                    break;
                                }
                            }
                        }

                        if (!matched || !conn.TryGetProperty("metadata", out var meta)) continue;

                        string? destIp = meta.TryGetProperty("destinationIP", out var dip) ? dip.GetString() : null;
                        if (string.IsNullOrEmpty(destIp) && meta.TryGetProperty("remoteDestination", out var rdip))
                            destIp = rdip.GetString();

                        if (!string.IsNullOrEmpty(destIp))
                            return (destIp.Contains(':') ? "IPv6" : "IPv4", destIp);
                    }
                }
            }
        }
        catch { }

        string fallbackVer = nodeName.Contains("ipv6", StringComparison.OrdinalIgnoreCase)
            || nodeName.Contains("v6", StringComparison.OrdinalIgnoreCase)
            ? "IPv6" : "IPv4";
        return (fallbackVer, LocalizationService.Get("Detail_ConnClosed"));
    }
}