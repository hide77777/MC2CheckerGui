using MC2CheckerGui.Helpers;
using MC2CheckerGui.Models;
using MC2CheckerGui.Serialization;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using static System.Net.WebRequestMethods;

namespace MC2CheckerGui.Services;

/// <summary>ルーター側 Mihomo External Controller との通信。</summary>
public static class RouterApiService
{
    public static readonly string[] DefaultGroupOrder =
        ["手动切换", "YouTube", "Google", "AI", "GitHub", "Chat", "Twitter(X)"];

    private static readonly Lazy<HttpClient> SharedClient = new(() => new HttpClient(new SocketsHttpHandler
    {
        UseProxy = false,
        ConnectTimeout = TimeSpan.FromSeconds(3),
        PooledConnectionLifetime = TimeSpan.FromMinutes(2)
    })
    {
        Timeout = TimeSpan.FromSeconds(5)
    });

    public sealed record AssignNodeResult(
        HttpStatusCode StatusCode,
        string ResolvedNode,
        string ErrorBody,
        List<string> GroupNodes);

    /// <summary>ルーター上に存在するすべてのプロキシグループ／ポリシーグループを取得する。</summary>
    public static async Task<List<RouterProxyGroupItem>> FetchAllProxyGroupsAsync(string baseUrl, string secret, CancellationToken ct = default)
    {
        using var req = CreateRequest(HttpMethod.Get, $"{baseUrl}/proxies", secret);
        using var resp = await SharedClient.Value.SendAsync(req, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);

        var list = new List<RouterProxyGroupItem>();
        if (doc.RootElement.TryGetProperty("proxies", out var proxiesObj) && proxiesObj.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in proxiesObj.EnumerateObject())
            {
                var obj = prop.Value;
                var type = obj.TryGetProperty("type", out var tProp) ? tProp.GetString() ?? "" : "";
                if (type is not ("Selector" or "URLTest" or "Fallback" or "LoadBalance")) continue;

                var now = obj.TryGetProperty("now", out var nowProp) ? nowProp.GetString() ?? "" : "";
                var all = new List<string>();
                if (obj.TryGetProperty("all", out var allProp) && allProp.ValueKind == JsonValueKind.Array)
                {
                    foreach (var n in allProp.EnumerateArray())
                    {
                        var s = n.GetString();
                        if (string.IsNullOrEmpty(s) || RegionMatcher.IsExcludedInfoNode(s)) continue;
                        all.Add(s);
                    }
                }

                list.Add(new RouterProxyGroupItem
                {
                    GroupName = prop.Name,
                    GroupType = type,
                    CurrentNode = now,
                    AllNodes = all
                });
            }
        }

        return list;
    }

    public static async Task<List<RouterProxyGroupItem>> FetchProxyGroupsAsync(
        string baseUrl,
        string secret,
        IReadOnlyList<string>? targetGroupNames = null,
        CancellationToken ct = default)
    {
        var allGroups = await FetchAllProxyGroupsAsync(baseUrl, secret, ct).ConfigureAwait(false);
        IReadOnlyList<string> targets = targetGroupNames ?? DefaultGroupOrder;

        var result = new List<RouterProxyGroupItem>();
        var added = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var target in targets)
        {
            var matched = allGroups.FirstOrDefault(g => IsGroupMatch(g.GroupName, target));
            if (matched != null && added.Add(matched.GroupName))
                result.Add(matched);
        }

        return result;
    }

    public static async Task<AssignNodeResult> AssignNodeAsync(string baseUrl, string secret, string groupName, string rawNode, CancellationToken ct = default)
    {
        var url = $"{baseUrl}/proxies/{Uri.EscapeDataString(groupName)}";
        var groupNodes = new List<string>();
        string targetNode = rawNode;

        using (var getReq = CreateRequest(HttpMethod.Get, url, secret))
        using (var getResp = await SharedClient.Value.SendAsync(getReq, ct).ConfigureAwait(false))
        {
            if (getResp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.NotFound)
                return new AssignNodeResult(getResp.StatusCode, rawNode, "", groupNodes);

            if (getResp.IsSuccessStatusCode)
            {
                await using var stream = await getResp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
                if (doc.RootElement.TryGetProperty("all", out var allElem) && allElem.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in allElem.EnumerateArray())
                    {
                        var name = item.GetString();
                        if (!string.IsNullOrEmpty(name)) groupNodes.Add(name);
                    }
                }

                if (groupNodes.Count > 0)
                    targetNode = ResolveBestMatchingNode(groupNodes, rawNode);
            }
        }

        using var putResp = await SendPutNodeAsync(url, secret, targetNode, ct).ConfigureAwait(false);
        if (putResp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.BadRequest)
        {
            var errBody = putResp.StatusCode == HttpStatusCode.BadRequest
                ? await putResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false)
                : "";
            return new AssignNodeResult(putResp.StatusCode, targetNode, errBody, groupNodes);
        }

        putResp.EnsureSuccessStatusCode();
        if (IsGroupMatch(groupName, "手动切换"))
            await EnsureMasterGroupUsesManualAsync(baseUrl, secret, groupName, ct).ConfigureAwait(false);

        return new AssignNodeResult(putResp.StatusCode, targetNode, "", groupNodes);
    }

    public static async Task SwitchGroupNodeAsync(string baseUrl, string secret, string groupName, string nodeName, CancellationToken ct = default)
    {
        var url = $"{baseUrl}/proxies/{Uri.EscapeDataString(groupName)}";
        using var resp = await SendPutNodeAsync(url, secret, nodeName, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        if (IsGroupMatch(groupName, "手动切换"))
            await EnsureMasterGroupUsesManualAsync(baseUrl, secret, groupName, ct).ConfigureAwait(false);
    }

    /// <summary>指定グループ（例: 漏网之鱼）の現在選択ノードを取得しつつ DIRECT へ切り替える。元のノード名を返す。</summary>
    public static async Task<string?> SwitchGroupToDirectForTestAsync(string baseUrl, string secret, string targetGroupName, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(baseUrl)) return null;

        var (resolvedGroup, previousNode) = await FindMatchingGroupStateAsync(baseUrl, secret, targetGroupName, ct).ConfigureAwait(false);
        string groupToPut = resolvedGroup ?? targetGroupName;
        if (string.Equals(previousNode, "DIRECT", StringComparison.OrdinalIgnoreCase))
            return previousNode;

        var putUrl = $"{baseUrl}/proxies/{Uri.EscapeDataString(groupToPut)}";
        using var putResp = await SendPutNodeAsync(putUrl, secret, "DIRECT", ct).ConfigureAwait(false);
        putResp.EnsureSuccessStatusCode();
        return previousNode;
    }

    /// <summary>テスト終了・中止後に指定グループを元のノードへ復元する。</summary>
    public static async Task RestoreGroupNodeAsync(string baseUrl, string secret, string targetGroupName, string previousNode, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(previousNode)) return;
        if (string.Equals(previousNode, "DIRECT", StringComparison.OrdinalIgnoreCase)) return;

        string resolvedGroup = targetGroupName;
        try
        {
            var (found, _) = await FindMatchingGroupStateAsync(baseUrl, secret, targetGroupName, ct).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(found)) resolvedGroup = found;
        }
        catch { }

        var putUrl = $"{baseUrl}/proxies/{Uri.EscapeDataString(resolvedGroup)}";
        using var putResp = await SendPutNodeAsync(putUrl, secret, previousNode, ct).ConfigureAwait(false);
        putResp.EnsureSuccessStatusCode();
    }

    /// <summary>指定したノードグループを chains に含むアクティブ接続をすべて切断し、切断件数を返す。</summary>
    public static async Task<int> CloseGroupConnectionsAsync(
        string routerBaseUrl,
        string? routerSecret,
        string groupName,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(routerBaseUrl) || string.IsNullOrWhiteSpace(groupName))
            return 0;

        string baseUrl = routerBaseUrl.Trim().TrimEnd('/');
        string secret = routerSecret?.Trim() ?? "";
        bool alsoCloseMaster = IsGroupMatch(groupName, "手动切换");

        using var getReq = CreateRequest(HttpMethod.Get, $"{baseUrl}/connections", secret);
        using var resp = await SharedClient.Value.SendAsync(getReq, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);

        if (!doc.RootElement.TryGetProperty("connections", out var connArray) ||
            connArray.ValueKind != JsonValueKind.Array)
        {
            return 0;
        }

        var targetIds = new List<string>();
        foreach (var conn in connArray.EnumerateArray())
        {
            if (!conn.TryGetProperty("id", out var idProp) ||
                !conn.TryGetProperty("chains", out var chainsProp) ||
                chainsProp.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            bool matched = false;
            foreach (var hop in chainsProp.EnumerateArray())
            {
                string? hopName = hop.GetString();
                if (string.IsNullOrEmpty(hopName)) continue;

                if (IsGroupMatch(hopName, groupName) ||
                    IsGroupMatch(groupName, hopName) ||
                    (alsoCloseMaster && IsGroupMatch(hopName, "总模式")))
                {
                    matched = true;
                    break;
                }
            }

            if (matched && idProp.GetString() is { Length: > 0 } id)
                targetIds.Add(id);
        }

        if (targetIds.Count == 0) return 0;

        using var sem = new SemaphoreSlim(8);
        int closedCount = 0;

        var tasks = targetIds.Select(async id =>
        {
            await sem.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                using var delReq = CreateRequest(HttpMethod.Delete, $"{baseUrl}/connections/{Uri.EscapeDataString(id)}", secret);
                using var delResp = await SharedClient.Value.SendAsync(delReq, ct).ConfigureAwait(false);
                if (delResp.IsSuccessStatusCode)
                    Interlocked.Increment(ref closedCount);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { }
            finally { sem.Release(); }
        });

        await Task.WhenAll(tasks).ConfigureAwait(false);
        return closedCount;
    }

    public static bool IsGroupMatch(string name, string target)
        => string.Equals(name, target, StringComparison.OrdinalIgnoreCase) ||
           name.EndsWith(" " + target, StringComparison.OrdinalIgnoreCase);

    private static async Task<(string? GroupName, string? CurrentNode)> FindMatchingGroupStateAsync(
        string baseUrl, string secret, string targetGroupName, CancellationToken ct)
    {
        using var getReq = CreateRequest(HttpMethod.Get, $"{baseUrl}/proxies", secret);
        using var getResp = await SharedClient.Value.SendAsync(getReq, ct).ConfigureAwait(false);
        getResp.EnsureSuccessStatusCode();

        await using var stream = await getResp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);

        if (doc.RootElement.TryGetProperty("proxies", out var proxiesObj) && proxiesObj.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in proxiesObj.EnumerateObject())
            {
                if (!IsGroupMatch(prop.Name, targetGroupName)) continue;
                string? now = prop.Value.TryGetProperty("now", out var nowProp) ? nowProp.GetString() : null;
                return (prop.Name, now);
            }
        }
        return (null, null);
    }

    private static async Task<HttpResponseMessage> SendPutNodeAsync(string url, string secret, string nodeName, CancellationToken ct)
    {
        using var req = CreateRequest(HttpMethod.Put, url, secret);
        string json = JsonSerializer.Serialize(new ProxySwitchPayload(nodeName), AppJsonContext.Compact.ProxySwitchPayload);
        req.Content = new StringContent(json, Encoding.UTF8, "application/json");
        return await SharedClient.Value.SendAsync(req, ct).ConfigureAwait(false);
    }

    private static async Task EnsureMasterGroupUsesManualAsync(string baseUrl, string secret, string manualGroupName, CancellationToken ct)
    {
        try
        {
            var (masterName, current) = await FindMatchingGroupStateAsync(baseUrl, secret, "总模式", ct).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(masterName) && !string.Equals(current, manualGroupName, StringComparison.Ordinal))
            {
                using var putResp = await SendPutNodeAsync(
                    $"{baseUrl}/proxies/{Uri.EscapeDataString(masterName)}", secret, manualGroupName, ct).ConfigureAwait(false);
            }
        }
        catch { }
    }

    private static HttpRequestMessage CreateRequest(HttpMethod method, string url, string secret)
    {
        var req = new HttpRequestMessage(method, url);
        if (!string.IsNullOrEmpty(secret))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        return req;
    }

    private static string ResolveBestMatchingNode(List<string> groupNodes, string rawNode)
    {
        var exact = groupNodes.FirstOrDefault(n => string.Equals(n, rawNode, StringComparison.Ordinal));
        if (exact != null) return exact;

        static string StripProviderSuffix(string s)
        {
            int idx = s.LastIndexOf(" [", StringComparison.Ordinal);
            return idx > 0 && s.EndsWith(']') ? s[..idx].TrimEnd() : s.Trim();
        }

        var strippedExact = groupNodes.FirstOrDefault(n =>
            string.Equals(StripProviderSuffix(n), rawNode, StringComparison.OrdinalIgnoreCase));
        if (strippedExact != null) return strippedExact;

        var prefixOrSuffix = groupNodes
            .Where(n => n.StartsWith(rawNode + " ", StringComparison.OrdinalIgnoreCase) ||
                        n.EndsWith(" " + rawNode, StringComparison.OrdinalIgnoreCase))
            .OrderBy(n => n.Length)
            .FirstOrDefault();
        if (prefixOrSuffix != null) return prefixOrSuffix;

        return groupNodes
            .Where(n => n.Contains(rawNode, StringComparison.OrdinalIgnoreCase))
            .OrderBy(n => n.Length)
            .FirstOrDefault() ?? rawNode;
    }

    /// <summary>GET /connections で現在の接続一覧・累計転送量・メモリ使用量を取得する。</summary>
    public static async Task<ConnectionsResponse?> GetConnectionsAsync(
        string baseUrl, string secret, CancellationToken ct = default)
    {
        string url = $"{baseUrl.Trim().TrimEnd('/')}/connections";
        using var req = CreateRequest(HttpMethod.Get, url, secret.Trim());
        using var resp = await SharedClient.Value.SendAsync(req, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await JsonSerializer.DeserializeAsync(
            stream, AppJsonContext.Default.ConnectionsResponse, ct).ConfigureAwait(false);
    }

    /// <summary>DELETE /connections/{id} で指定した単一接続を切断する。</summary>
    public static async Task CloseConnectionAsync(
        string baseUrl, string secret, string connectionId, CancellationToken ct = default)
    {
        string url = $"{baseUrl.Trim().TrimEnd('/')}/connections/{Uri.EscapeDataString(connectionId)}";
        using var req = CreateRequest(HttpMethod.Delete, url, secret.Trim());
        using var resp = await SharedClient.Value.SendAsync(req, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
    }

    /// <summary>DELETE /connections で全アクティブ接続を一括切断する。</summary>
    public static async Task CloseAllConnectionsAsync(
        string baseUrl, string secret, CancellationToken ct = default)
    {
        string url = $"{baseUrl.Trim().TrimEnd('/')}/connections";
        using var req = CreateRequest(HttpMethod.Delete, url, secret.Trim());
        using var resp = await SharedClient.Value.SendAsync(req, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
    }
}

