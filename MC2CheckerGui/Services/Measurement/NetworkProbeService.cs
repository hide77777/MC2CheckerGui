using System;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MC2CheckerGui.Services.Measurement;

/// <summary>IPv4/IPv6 実アクセス先解決・Ping・YouTube 送中判定・Gemini / Antigravity アンロック判定。</summary>
public static class NetworkProbeService
{
    private const int MaxDoHCacheEntries = 2048;

    private static readonly ConcurrentDictionary<string, (string Ipv4, string Ipv6, long Ts)> DoHCache = new(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> AuxiliaryHosts = new[]
    {
        "api4.ipify.org", "api6.ipify.org", "api.ipify.org",
        "ip-api.com", "ipwho.is", "1.1.1.1", "8.8.8.8", "2606:4700:4700::1111"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>対象ノードを通るプロキシ経由 DoH（1.1.1.1 / 8.8.8.8）で、実際のアクセス先サーバーの IPv4 / IPv6 を解決する。</summary>
    public static async Task<(string Ipv4, string Ipv6)> ResolveHostIpsViaProxyAsync(
        HttpClient proxyClient, string? host, string? nodeName, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(host) || host == "-")
            return ("-", "-");

        string cleanHost = host.Trim();
        if (cleanHost.StartsWith('['))
        {
            int closeIdx = cleanHost.IndexOf(']');
            if (closeIdx > 1) cleanHost = cleanHost[1..closeIdx];
        }
        else
        {
            int colonIdx = cleanHost.IndexOf(':');
            if (colonIdx > 0) cleanHost = cleanHost[..colonIdx];
        }

        if (IPAddress.TryParse(cleanHost, out var literalIp))
        {
            return literalIp.AddressFamily == AddressFamily.InterNetworkV6
                ? ("-", literalIp.ToString())
                : (literalIp.ToString(), "-");
        }

        string ipMode = SettingsService.MeasureIpMode;
        bool needV4 = ipMode != "IPV6";
        bool needV6 = ipMode != "IPV4";

        string cacheKey = $"{nodeName ?? ""}|{ipMode}|{cleanHost}";
        if (DoHCache.TryGetValue(cacheKey, out var cached) &&
            Stopwatch.GetElapsedTime(cached.Ts).TotalMinutes < 5)
        {
            return (cached.Ipv4, cached.Ipv6);
        }

        int timeoutMs = Math.Clamp(SettingsService.MeasureTimeoutMs, 1500, 4000);
        Task<string> v4Task = needV4 ? QueryDoHRecordAsync(proxyClient, cleanHost, "A", 1, timeoutMs, ct) : Task.FromResult("-");
        Task<string> v6Task = needV6 ? QueryDoHRecordAsync(proxyClient, cleanHost, "AAAA", 28, timeoutMs, ct) : Task.FromResult("-");
        await Task.WhenAll(v4Task, v6Task).ConfigureAwait(false);

        string v4 = v4Task.Result;
        string v6 = v6Task.Result;

        if (v4 != "-" || v6 != "-")
        {
            if (DoHCache.Count >= MaxDoHCacheEntries)
                DoHCache.Clear();
            DoHCache[cacheKey] = (v4, v6, Stopwatch.GetTimestamp());
        }

        return (v4, v6);
    }

    /// <summary>ノード出口 IP アドレス自体は表示せず、該当ノードの出口国コード（ISO 2文字）のみ取得する。</summary>
    public static async Task<string> LookupNodeExitCountryAsync(HttpClient client, CancellationToken ct)
    {
        int perLookupTimeoutMs = Math.Clamp(SettingsService.MeasureTimeoutMs, 1500, 3500);
        string ipMode = SettingsService.MeasureIpMode;

        if (ipMode == "IPV6")
            return await TryLookupViaCloudflareTraceAsync(client, "http://[2606:4700:4700::1111]/cdn-cgi/trace", perLookupTimeoutMs, ct).ConfigureAwait(false);

        string v4Code = await TryLookupViaCloudflareTraceAsync(client, "http://1.1.1.1/cdn-cgi/trace", perLookupTimeoutMs, ct).ConfigureAwait(false);
        if (v4Code != "-" || ipMode == "IPV4")
            return v4Code;

        return await TryLookupViaCloudflareTraceAsync(client, "http://[2606:4700:4700::1111]/cdn-cgi/trace", perLookupTimeoutMs, ct).ConfigureAwait(false);
    }

    /// <summary>Gstatic Ping モード用：指定 URL の実際のアクセス先 IPv4 / IPv6 を解決し、各アクセス先 IP への応答時間を直接計測する。</summary>
    public static async Task<(string Status, double? Ipv4Ms, double? Ipv6Ms, double TotalMb, string Detail, string Ipv4, string Ipv4Host, string Ipv6, string Ipv6Host)>
        CheckGstaticPingEndpointAsync(HttpClient client, string targetUrl, string nodeName, CancellationToken ct)
    {
        string url = string.IsNullOrWhiteSpace(targetUrl) ? "http://www.gstatic.com/generate_204" : targetUrl.Trim();
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            uri = new Uri("http://www.gstatic.com/generate_204");

        string host = uri.Host;
        string ipMode = SettingsService.MeasureIpMode;
        bool wantV4 = ipMode != "IPV6";
        bool wantV6 = ipMode != "IPV4";

        var (resolvedV4, resolvedV6) = await ResolveHostIpsViaProxyAsync(client, host, nodeName, ct).ConfigureAwait(false);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(500, SettingsService.MeasureTimeoutMs)));
        var token = timeoutCts.Token;

        static async Task<(bool Ok, double Ms, double Mb)> ProbeHttpToIpAsync(
            HttpClient c, Uri baseUri, string ipLiteral, string hostHeader, CancellationToken probeToken)
        {
            if (string.IsNullOrWhiteSpace(ipLiteral) || ipLiteral == "-")
                return (false, 0, 0);

            string reqUrl = string.Equals(baseUri.Scheme, "http", StringComparison.OrdinalIgnoreCase)
                ? $"http://{(ipLiteral.Contains(':') ? $"[{ipLiteral}]" : ipLiteral)}{(baseUri.IsDefaultPort ? "" : $":{baseUri.Port}")}{baseUri.PathAndQuery}"
                : baseUri.ToString();

            long start = Stopwatch.GetTimestamp();
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, reqUrl);
                req.Headers.Host = baseUri.IsDefaultPort ? hostHeader : $"{hostHeader}:{baseUri.Port}";
                using var resp = await c.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, probeToken).ConfigureAwait(false);
                double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                int code = (int)resp.StatusCode;
                if (code is >= 200 and < 400)
                    return (true, ms, 0.001);
            }
            catch { }
            return (false, 0, 0);
        }

        Task<(bool Ok, double Ms, double Mb)> v4Task = wantV4
            ? ProbeHttpToIpAsync(client, uri, resolvedV4, host, token)
            : Task.FromResult((false, 0.0, 0.0));
        Task<(bool Ok, double Ms, double Mb)> v6Task = wantV6
            ? ProbeHttpToIpAsync(client, uri, resolvedV6, host, token)
            : Task.FromResult((false, 0.0, 0.0));

        await Task.WhenAll(v4Task, v6Task).ConfigureAwait(false);
        var v4 = v4Task.Result;
        var v6 = v6Task.Result;

        if (!v4.Ok && !v6.Ok && resolvedV4 == "-" && resolvedV6 == "-")
        {
            long start = Stopwatch.GetTimestamp();
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, uri);
                using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                if ((int)resp.StatusCode is >= 200 and < 400)
                {
                    if (wantV6 && !wantV4)
                        return ("OK", null, ms, 0.001, $"IPv6: {ms:F0}ms", "-", "-", "-", host);
                    return ("OK", ms, null, 0.001, $"IPv4: {ms:F0}ms", "-", host, "-", "-");
                }
            }
            catch { }
        }

        string outV4 = v4.Ok ? resolvedV4 : "-";
        string outV4Host = v4.Ok ? host : "-";
        string outV6 = v6.Ok ? resolvedV6 : "-";
        string outV6Host = v6.Ok ? host : "-";
        double totalMb = Math.Round(v4.Mb + v6.Mb, 3);

        if (ipMode == "IPV4")
        {
            return v4.Ok
                ? ("OK", v4.Ms, null, totalMb, $"IPv4: {v4.Ms:F0}ms", outV4, outV4Host, "-", "-")
                : ("DEAD", null, null, 0, LocalizationService.Get("Detail_ConnTimeout"), "-", "-", "-", "-");
        }
        if (ipMode == "IPV6")
        {
            return v6.Ok
                ? ("OK", null, v6.Ms, totalMb, $"IPv6: {v6.Ms:F0}ms", "-", "-", outV6, outV6Host)
                : ("DEAD", null, null, 0, LocalizationService.Get("Detail_ConnTimeout"), "-", "-", "-", "-");
        }

        if (v4.Ok && v6.Ok)
            return ("OK", v4.Ms, v6.Ms, totalMb, LocalizationService.Format("Detail_DualOkFmt", v4.Ms, v6.Ms), outV4, outV4Host, outV6, outV6Host);
        if (v4.Ok)
            return ("OK", v4.Ms, null, totalMb, LocalizationService.Format("Detail_DualV4OnlyFmt", v4.Ms), outV4, outV4Host, "-", "-");
        if (v6.Ok)
            return ("OK", null, v6.Ms, totalMb, LocalizationService.Format("Detail_DualV6OnlyFmt", v6.Ms), "-", "-", outV6, outV6Host);

        return ("DEAD", null, null, 0, LocalizationService.Get("Detail_DualDead"), "-", "-", "-", "-");
    }

    public static async Task<(string Status, string GlCode, string Detail, double TotalMb, double LatencyMs)>
        CheckYouTubeRegionAsync(HttpClient checkClient, string ytRegionUrl, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(500, SettingsService.MeasureTimeoutMs)));
        var token = timeoutCts.Token;

        string unknown = LocalizationService.Get("Detail_Unknown");
        long startTs = Stopwatch.GetTimestamp();
        try
        {
            using var resp = await checkClient.GetAsync(ytRegionUrl, token).ConfigureAwait(false);
            double latencyMs = Stopwatch.GetElapsedTime(startTs).TotalMilliseconds;
            var httpCode = (int)resp.StatusCode;
            var finalUrl = resp.RequestMessage?.RequestUri?.ToString() ?? "";
            var bytes = await resp.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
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

            if (isCn) return ("CN", glCode, LocalizationService.Format("Detail_YtCnFmt", glCode), totalMb, latencyMs);
            if (glCode != unknown && httpCode == 200) return ("OK", glCode, LocalizationService.Format("Detail_YtOkFmt", glCode), totalMb, latencyMs);
            return ("CN", glCode, LocalizationService.Format("Detail_YtRestrictedFmt", httpCode, glCode), totalMb, latencyMs);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch
        {
            return ("DEAD", "-", LocalizationService.Get("Detail_ConnTimeout"), 0, 0);
        }
    }

    public static async Task<(string Status, string Country, string Detail, double TotalMb, double LatencyMs)>
        CheckGeminiUnlockAsync(HttpClient checkClient, string geminiUrl, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(500, SettingsService.MeasureTimeoutMs)));
        var token = timeoutCts.Token;

        string unknown = LocalizationService.Get("Detail_Unknown");
        long startTs = Stopwatch.GetTimestamp();
        try
        {
            using var resp = await checkClient.GetAsync(geminiUrl, token).ConfigureAwait(false);
            double latencyMs = Stopwatch.GetElapsedTime(startTs).TotalMilliseconds;
            var httpCode = (int)resp.StatusCode;
            var finalUrl = resp.RequestMessage?.RequestUri?.ToString() ?? "";
            var bytes = await resp.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
            double totalMb = Math.Round(bytes.Length / 1048576.0, 2);
            var html = Encoding.UTF8.GetString(bytes);

            var m = MeasurementPatterns.GeminiCountryRegex1().Match(html);
            if (!m.Success) m = MeasurementPatterns.GeminiCountryRegex2().Match(html);
            var country = m.Success ? m.Groups[1].Value : unknown;

            if (finalUrl.Contains("consent.google.com", StringComparison.OrdinalIgnoreCase))
                return ("OK", country, LocalizationService.Format("Detail_GemConsentFmt", country, httpCode), totalMb, latencyMs);

            bool isBlocked = (country != unknown && MeasurementPatterns.GeminiBlockedCountries.Contains(country))
                || finalUrl.Contains("unsupported", StringComparison.OrdinalIgnoreCase)
                || finalUrl.Contains("google.com/gemini/faq", StringComparison.OrdinalIgnoreCase)
                || html.Contains("Gemini isn't currently supported", StringComparison.OrdinalIgnoreCase)
                || html.Contains("isn't available in your country", StringComparison.OrdinalIgnoreCase)
                || html.Contains("not available in your country", StringComparison.OrdinalIgnoreCase)
                || httpCode == 403;

            if (isBlocked) return ("NG", country, LocalizationService.Format("Detail_GemUnsupportedFmt", country, httpCode), totalMb, latencyMs);
            if (httpCode == 200 && country != unknown) return ("OK", country, LocalizationService.Format("Detail_GemUnlockedFmt", country), totalMb, latencyMs);
            return ("NG", country, LocalizationService.Format("Detail_GemUndeterminedFmt", country, httpCode), totalMb, latencyMs);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch
        {
            return ("DEAD", "-", LocalizationService.Get("Detail_ConnTimeout"), 0, 0);
        }
    }

    public static async Task<(string Status, string Country, string Detail, double TotalMb, double LatencyMs)>
        CheckAntigravityUnlockAsync(HttpClient checkClient, string antigravityUrl, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(500, SettingsService.MeasureTimeoutMs)));
        var token = timeoutCts.Token;

        string unknown = LocalizationService.Get("Detail_Unknown");

        static async Task<(bool Reachable, int HttpCode, string FinalUrl, string Html, double Mb, double Ms)>
            FetchPageAsync(HttpClient c, string url, CancellationToken t)
        {
            long startTs = Stopwatch.GetTimestamp();
            try
            {
                using var resp = await c.GetAsync(url, t).ConfigureAwait(false);
                double ms = Stopwatch.GetElapsedTime(startTs).TotalMilliseconds;
                var bytes = await resp.Content.ReadAsByteArrayAsync(t).ConfigureAwait(false);
                return (true, (int)resp.StatusCode, resp.RequestMessage?.RequestUri?.ToString() ?? "",
                    Encoding.UTF8.GetString(bytes), Math.Round(bytes.Length / 1048576.0, 2), ms);
            }
            catch (OperationCanceledException) when (!t.IsCancellationRequested) { throw; }
            catch
            {
                return (false, 0, "", "", 0, 0);
            }
        }

        static async Task<(bool Reachable, int HttpCode, string Body)>
            ProbeApiAsync(HttpClient c, CancellationToken t)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, "https://daily-cloudcode-pa.googleapis.com/");
                using var resp = await c.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, t).ConfigureAwait(false);
                string body = "";
                if ((int)resp.StatusCode == 403)
                    body = await resp.Content.ReadAsStringAsync(t).ConfigureAwait(false);
                return (true, (int)resp.StatusCode, body);
            }
            catch (OperationCanceledException) when (!t.IsCancellationRequested) { throw; }
            catch
            {
                return (false, 0, "");
            }
        }

        try
        {
            var agTask = FetchPageAsync(checkClient, antigravityUrl, token);
            var apiTask = ProbeApiAsync(checkClient, token);
            var geoTask = FetchPageAsync(checkClient, "https://gemini.google.com/", token);
            await Task.WhenAll(agTask, apiTask, geoTask).ConfigureAwait(false);

            var ag = agTask.Result;
            var api = apiTask.Result;
            var geo = geoTask.Result;
            double totalMb = Math.Round(ag.Mb + geo.Mb, 2);

            if (!ag.Reachable)
                return ("DEAD", "-", LocalizationService.Get("Detail_ConnTimeout"), totalMb, 0);

            var m = MeasurementPatterns.GeminiCountryRegex1().Match(geo.Html);
            if (!m.Success) m = MeasurementPatterns.GeminiCountryRegex2().Match(geo.Html);
            string country = m.Success ? m.Groups[1].Value : unknown;

            bool apiLocationBlocked = api.HttpCode == 403 &&
                api.Body.Contains("UNSUPPORTED_LOCATION", StringComparison.OrdinalIgnoreCase);

            bool isBlocked = (country != unknown && MeasurementPatterns.GeminiBlockedCountries.Contains(country))
                || apiLocationBlocked
                || ag.FinalUrl.Contains("unsupported", StringComparison.OrdinalIgnoreCase)
                || ag.Html.Contains("not available in your country", StringComparison.OrdinalIgnoreCase)
                || ag.Html.Contains("not currently available in your location", StringComparison.OrdinalIgnoreCase)
                || ag.HttpCode == 403;

            if (isBlocked)
                return ("NG", country, LocalizationService.Format("Detail_AgUnsupportedFmt", country, ag.HttpCode), totalMb, ag.Ms);

            if (!api.Reachable)
                return ("NG", country, LocalizationService.Format("Detail_AgApiFailFmt", country, api.HttpCode), totalMb, ag.Ms);

            if (ag.HttpCode is >= 200 and < 400 && country != unknown)
                return ("OK", country, LocalizationService.Format("Detail_AgOkFmt", country), totalMb, ag.Ms);

            if (ag.HttpCode is >= 200 and < 400 && geo.FinalUrl.Contains("consent.google.com", StringComparison.OrdinalIgnoreCase))
                return ("OK", country, LocalizationService.Format("Detail_AgConsentFmt", country), totalMb, ag.Ms);

            return ("NG", country, LocalizationService.Format("Detail_AgUndeterminedFmt", country, ag.HttpCode), totalMb, ag.Ms);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch
        {
            return ("DEAD", "-", LocalizationService.Get("Detail_ConnTimeout"), 0, 0);
        }
    }

    /// <summary>Mihomo /connections と対象ノード経由 DoH から実際のアクセス先 IP とドメインを取得する（中継 IP や補助通信は除外）。</summary>
    public static async Task<(string IpVersion, string IpAddress, string Host)> DetectTestedIpInfoAsync(
        HttpClient? apiClient,
        int localApiPort,
        string nodeName,
        CancellationToken ct,
        bool isDead = false,
        HttpClient? proxyClient = null,
        string? expectedHost = null)
    {
        if (isDead) return ("-", "-", "-");

        string cleanExpectedHost = !string.IsNullOrWhiteSpace(expectedHost) && expectedHost != "-"
            ? expectedHost.Trim()
            : "";

        string foundHost = "";
        string foundDestIp = "";

        if (apiClient != null && localApiPort > 0 && !string.IsNullOrEmpty(nodeName))
        {
            try
            {
                using var resp = await apiClient.GetAsync($"http://127.0.0.1:{localApiPort}/connections", ct).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                {
                    await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
                    if (doc.RootElement.TryGetProperty("connections", out var conns) && conns.ValueKind == JsonValueKind.Array)
                    {
                        for (int i = conns.GetArrayLength() - 1; i >= 0; i--)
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

                            string host = meta.TryGetProperty("host", out var hostProp) ? (hostProp.GetString() ?? "").Trim() : "";
                            if (IPAddress.TryParse(host, out _)) host = "";
                            if (!string.IsNullOrEmpty(host) && AuxiliaryHosts.Contains(host))
                                continue;

                            string? destIp = meta.TryGetProperty("destinationIP", out var dip) ? dip.GetString()?.Trim() : null;
                            if (!string.IsNullOrEmpty(destIp) && AuxiliaryHosts.Contains(destIp))
                                continue;

                            if (!string.IsNullOrEmpty(cleanExpectedHost))
                            {
                                if (!string.Equals(host, cleanExpectedHost, StringComparison.OrdinalIgnoreCase))
                                {
                                    if (string.IsNullOrEmpty(foundHost) && !string.IsNullOrEmpty(host))
                                    {
                                        foundHost = host;
                                        foundDestIp = destIp ?? "";
                                    }
                                    continue;
                                }
                            }

                            if (!string.IsNullOrEmpty(destIp) || !string.IsNullOrEmpty(host))
                            {
                                foundHost = !string.IsNullOrEmpty(host) ? host : cleanExpectedHost;
                                foundDestIp = destIp ?? "";
                                break;
                            }
                        }
                    }
                }
            }
            catch { }
        }

        string resolvedHost = !string.IsNullOrEmpty(foundHost) ? foundHost : cleanExpectedHost;
        if (string.IsNullOrEmpty(resolvedHost)) resolvedHost = "-";

        if (!string.IsNullOrEmpty(foundDestIp) && IPAddress.TryParse(foundDestIp, out var parsedDest))
        {
            string ver = parsedDest.AddressFamily == AddressFamily.InterNetworkV6 ? "IPv6" : "IPv4";
            return (ver, parsedDest.ToString(), resolvedHost);
        }

        if (proxyClient != null && resolvedHost != "-")
        {
            var (v4, v6) = await ResolveHostIpsViaProxyAsync(proxyClient, resolvedHost, nodeName, ct).ConfigureAwait(false);
            string ipMode = SettingsService.MeasureIpMode;
            if (ipMode == "IPV6" && v6 != "-") return ("IPv6", v6, resolvedHost);
            if (v4 != "-") return ("IPv4", v4, resolvedHost);
            if (v6 != "-") return ("IPv6", v6, resolvedHost);
        }

        string fallbackVer = SettingsService.MeasureIpMode == "IPV6" ? "IPv6" : "IPv4";
        return (fallbackVer, "-", resolvedHost);
    }

    private static async Task<string> QueryDoHRecordAsync(
        HttpClient proxyClient, string host, string rrType, int expectedType, int timeoutMs, CancellationToken ct)
    {
        string encoded = Uri.EscapeDataString(host);
        string[] endpoints =
        [
            $"https://1.1.1.1/dns-query?name={encoded}&type={rrType}",
            $"https://8.8.8.8/dns-query?name={encoded}&type={rrType}"
        ];

        foreach (var url in endpoints)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromMilliseconds(timeoutMs));
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/dns-json"));
                using var resp = await proxyClient.SendAsync(req, cts.Token).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) continue;

                await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
                using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cts.Token).ConfigureAwait(false);
                if (doc.RootElement.TryGetProperty("Answer", out var answers) && answers.ValueKind == JsonValueKind.Array)
                {
                    foreach (var ans in answers.EnumerateArray())
                    {
                        int t = ans.TryGetProperty("type", out var tp) && tp.TryGetInt32(out int tv) ? tv : 0;
                        if (t != expectedType) continue;

                        string? data = ans.TryGetProperty("data", out var dp) ? dp.GetString()?.Trim() : null;
                        if (!string.IsNullOrEmpty(data) && IPAddress.TryParse(data, out var parsed))
                        {
                            bool isV6 = parsed.AddressFamily == AddressFamily.InterNetworkV6;
                            if ((expectedType == 28 && isV6) || (expectedType == 1 && !isV6))
                                return parsed.ToString();
                        }
                    }
                }
                return "-";
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { }
        }
        return "-";
    }

    private static async Task<string> TryLookupViaCloudflareTraceAsync(HttpClient client, string traceUrl, int timeoutMs, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromMilliseconds(timeoutMs));
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, traceUrl);
            using var resp = await client.SendAsync(req, cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return "-";

            string text = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            using var reader = new StringReader(text);
            while (reader.ReadLine() is { } line)
            {
                if (line.StartsWith("loc=", StringComparison.OrdinalIgnoreCase))
                    return NormalizeCountryCode(line[4..]);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { }
        return "-";
    }

    private static string NormalizeCountryCode(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "-";
        string code = raw.Trim().ToUpperInvariant();
        if (code.Length is < 2 or > 3 || code is "XX" or "T1") return "-";
        for (int i = 0; i < code.Length; i++)
        {
            if (code[i] is < 'A' or > 'Z') return "-";
        }
        return code;
    }
}

