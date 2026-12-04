using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using MC2CheckerGui.Models;

namespace MC2CheckerGui.Services;

/// <summary>ルーター側 Mihomo External Controller との通信（単一 HttpClient 再利用）。</summary>
public static class RouterApiService
{
    private static readonly string[] TargetGroupOrder =
        ["总模式", "YouTube", "Google", "AI", "GitHub", "Chat", "Twitter(X)"];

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

    /// <summary>ルーターから主要プロキシグループ一覧を取得する。</summary>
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
        return list.Select(x => x.Item).ToList();
    }

    /// <summary>ルーター側の指定グループにノード名を自動解決して割り当てる。</summary>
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
                {
                    targetNode = groupNodes.FirstOrDefault(n => string.Equals(n, rawNode, StringComparison.Ordinal))
                        ?? groupNodes.FirstOrDefault(n => n.EndsWith(rawNode, StringComparison.Ordinal))
                        ?? groupNodes.FirstOrDefault(n => n.Contains(rawNode, StringComparison.OrdinalIgnoreCase))
                        ?? rawNode;
                }
            }
        }

        using var putReq = CreateRequest(HttpMethod.Put, url, secret);
        putReq.Content = new StringContent(JsonSerializer.Serialize(new { name = targetNode }), Encoding.UTF8, "application/json");
        using var putResp = await SharedClient.SendAsync(putReq).ConfigureAwait(false);

        if (putResp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.BadRequest)
        {
            var errBody = putResp.StatusCode == HttpStatusCode.BadRequest
                ? await putResp.Content.ReadAsStringAsync().ConfigureAwait(false)
                : "";
            return new AssignNodeResult(putResp.StatusCode, targetNode, errBody, groupNodes);
        }

        putResp.EnsureSuccessStatusCode();
        return new AssignNodeResult(putResp.StatusCode, targetNode, "", groupNodes);
    }

    /// <summary>コンボボックス選択からルーターグループのノードを直接切り替える。</summary>
    public static async Task SwitchGroupNodeAsync(string baseUrl, string secret, string groupName, string nodeName)
    {
        var url = $"{baseUrl}/proxies/{Uri.EscapeDataString(groupName)}";
        using var req = CreateRequest(HttpMethod.Put, url, secret);
        req.Content = new StringContent(JsonSerializer.Serialize(new { name = nodeName }), Encoding.UTF8, "application/json");
        using var resp = await SharedClient.SendAsync(req).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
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
            var t = TargetGroupOrder[i];
            if (string.Equals(name, t, StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith(" " + t, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }
        return -1;
    }
}