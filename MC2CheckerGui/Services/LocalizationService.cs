using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Windows;

namespace MC2CheckerGui.Services;

/// <summary>日・英・中の全リソースを管理し、O(1) 参照と DynamicResource 更新を提供する。</summary>
public static class LocalizationService
{
    public static string CurrentLanguage { get; private set; } = "ja";

    private static FrozenDictionary<string, string> _cache = FrozenDictionary<string, string>.Empty;
    private static ResourceDictionary? _activeDict;

    /// <summary>言語を切り替え、メモリキャッシュと Application.Resources を即時更新する。</summary>
    public static void SetLanguage(string? langCode)
    {
        string normalized = langCode?.ToLowerInvariant() switch
        {
            "en" => "en",
            "zh" => "zh",
            _ => "ja"
        };

        // 同一言語でキャッシュ・リソースともに適用済みなら再構築をスキップ
        if (_cache.Count > 0 && CurrentLanguage == normalized &&
            (Application.Current == null || _activeDict != null))
        {
            return;
        }

        CurrentLanguage = normalized;

        var map = new Dictionary<string, string>(Entries.Length, StringComparer.Ordinal);
        var resDict = new ResourceDictionary();

        for (int i = 0; i < Entries.Length; i++)
        {
            var (key, ja, en, zh) = Entries[i];
            string val = normalized switch
            {
                "en" => en,
                "zh" => zh,
                _ => ja
            };
            map[key] = val;
            resDict[key] = val;
        }

        _cache = map.ToFrozenDictionary(StringComparer.Ordinal);

        if (Application.Current != null)
        {
            var merged = Application.Current.Resources.MergedDictionaries;
            if (_activeDict != null)
                merged.Remove(_activeDict);
            merged.Add(resDict);
            _activeDict = resDict;
        }
        else
        {
            _activeDict = null;
        }
    }

    /// <summary>指定キーのローカライズ文字列を O(1) で取得する。</summary>
    public static string Get(string key)
    {
        if (_cache.Count == 0) SetLanguage(CurrentLanguage);
        return _cache.TryGetValue(key, out var val) ? val : $"[{key}]";
    }

    /// <summary>書式指定子付きのローカライズ文字列を取得する。</summary>
    public static string Format(string key, params object[] args)
        => string.Format(Get(key), args);

    /// <summary>カスタムダイアログ用の標準ボタン表記を返す。</summary>
    public static (string Yes, string No, string Cancel) GetDialogButtons() => CurrentLanguage switch
    {
        "en" => ("Yes(Y)", "No(N)", "Cancel(C)"),
        "zh" => ("是(Y)", "否(N)", "取消(C)"),
        _ => ("はい(Y)", "いいえ(N)", "キャンセル(C)")
    };

    /// <summary>複数タブ閉じる確認用の「すべていいえ」ボタン表記を返す。</summary>
    public static string GetNoToAllButton() => CurrentLanguage switch
    {
        "en" => "No to All(L)",
        "zh" => "全部否(L)",
        _ => "すべていいえ(L)"
    };

    // =========================================================================
    // 機能順・全言語統合テーブル (Key, 日本語, English, 简体中文)
    // =========================================================================
    private static readonly (string Key, string Ja, string En, string Zh)[] Entries =
    [
        // --- 1. ウィンドウ・グループ枠 ---
        ("App_Title", "MC2 Checker - a General Node checker by HideToshi", "MC2 Checker - a General Node checker by HideToshi", "MC2 Checker - a General Node checker by HideToshi"),
        ("Group_Subscribe", "プロファイル", "Profile", "配置文件"),
        ("Group_Start", "スピードテスト", "Speed Test", "速度测试"),
        ("Group_Tools", "ツール", "Tools", "组件工具"),
        ("Group_NodeList", "ノード一覧", "Nodes", "节点列表"),
        ("Group_RouterGroups", "MC2 ノードグループ", "MC2 Node Groups", "MC2 策略组"),

        // --- 2. ラベル・入力・フィルタ ---
        ("Label_Profile", "プロファイル:", "Profile:", "订阅地址:"),
        ("Label_TestMode", "測定モード:", "Mode:", "测试模式:"),
        ("Label_TestUrl", "Test URL:", "Test URL:", "测试 URL:"),
        ("Label_MihomoPath", "Mihomo:", "Mihomo:", "Mihomo:"),
        ("Label_Filter", "絞込:", "Filter:", "筛选:"),
        ("Label_Exclude", "除外:", "Exclude:", "排除:"),
        ("Label_SelectedCountInit", "選択: 0 / 0", "Selected: 0 / 0", "已选: 0 / 0"),
        ("Label_SelectedCountFmt", "選択: {0} / {1}", "Selected: {0} / {1}", "已选: {0} / {1}"),
        ("Label_RouterStatusInit", "未取得", "Not fetched", "未获取"),
        ("Label_RouterApi", "ルーター API:", "Router API:", "路由器 API:"),
        ("Label_Secret", "Secret:", "Secret:", "Secret:"),
        ("Label_UpdateInterval", "更新間隔:", "Refresh:", "刷新:"),
        ("Label_Timeout", "タイムアウト:", "Timeout:", "超时:"),
        ("Label_YellowThreshold", "警告:", "Yellow:", "黄色阈值:"),
        ("Label_RedThreshold", "遅延:", "Red:", "红色阈值:"),
        ("Label_Concurrency", "並列:", "Parallel:", "并发:"),
        ("Label_FilterShowingFmt", "表示: {0} / {1}", "Showing: {0} / {1}", "显示: {0} / {1}"),
        ("Chk_ShowSelectedOnly", "選択中のみ", "Selected only", "仅看已选"),
        ("Radio_MeasureIpv4", "IPv4", "IPv4", "IPv4"),
        ("Radio_MeasureIpv6", "IPv6", "IPv6", "IPv6"),
        ("Radio_MeasureDual", "IPv4+IPv6", "IPv4+IPv6", "IPv4+IPv6"),
        ("Tool_NotFetched", "未取得", "Not installed", "未获取"),
        ("Time_JustNow", "たった今", "Just now", "刚刚"),
        ("Time_MinutesAgoFmt", "{0}分前", "{0}m ago", "{0}分钟前"),
        ("Time_HoursAgoFmt", "{0}時間前", "{0}h ago", "{0}小时前"),
        ("Time_DaysAgoFmt", "{0}日前", "{0}d ago", "{0}天前"),

        // --- 3. ボタン・共通タイトル ---
        ("Btn_Import", "読込", "Import", "导入"),
        ("Btn_Update", "更新", "Update", "更新"),
        ("Btn_Add", "追加", "Add", "添加"),
        ("Btn_Delete", "削除", "Delete", "删除"),
        ("Btn_Browse", "参照...", "Browse...", "浏览..."),
        ("Btn_Start", "開始", "Start", "开始"),
        ("Btn_Stop", "中止", "Cancel", "取消"),
        ("Btn_All", "全選択", "All", "全选"),
        ("Btn_None", "全解除", "None", "清空"),
        ("Btn_Split", "分割", "Split", "分屏"),
        ("Btn_Clear", "クリア", "Clear", "清除"),
        ("Btn_LoadResults", "結果読込", "Load", "导入结果"),
        ("Title_Info", "情報", "Info", "提示"),
        ("Title_Warning", "警告", "Warning", "警告"),
        ("Title_Error", "エラー", "Error", "错误"),
        ("Title_Confirm", "確認", "Confirm", "确认"),

        // --- 4. テストモード（全言語で英語表記に統一） ---
        ("Mode_Ping204", "Gstatic Ping (204)", "Gstatic Ping (204)", "Gstatic Ping (204)"),
        ("Mode_GoogleSpeed", "Google Speed Test", "Google Speed Test", "Google Speed Test"),
        ("Mode_YtRegion", "YouTube Region", "YouTube Region", "YouTube Region"),
        ("Mode_YtBoth", "YouTube Speed Test", "YouTube Speed Test", "YouTube Speed Test"),
        ("Mode_Gemini", "Gemini Unlock", "Gemini Unlock", "Gemini Unlock"),
        ("Mode_Antigravity", "Antigravity Unlock", "Antigravity Unlock", "Antigravity Unlock"),
        ("Mode_GitHub", "GitHub Speed Test", "GitHub Speed Test", "GitHub Speed Test"),
        ("Mode_Twitter", "Twitter(X) Speed Test", "Twitter(X) Speed Test", "Twitter(X) Speed Test"),
        ("Mode_Telegram", "Telegram Speed Test", "Telegram Speed Test", "Telegram Speed Test"),
        ("Mode_Cloudflare", "Cloudflare Speed Test", "Cloudflare Speed Test", "Cloudflare Speed Test"),
        ("Mode_CustomUrl", "Custom Speed Test", "Custom Speed Test", "Custom Speed Test"),

        // --- 5. ツールチップ ---
        ("Tip_SplitView", "結果一覧を左右に分割して比較表示します", "Split results side-by-side for comparison", "左右分屏对比测试结果"),
        ("Tip_CloseTab", "タブを閉じる（中クリックでも可）", "Close tab (or middle-click)", "关闭标签页（支持中键点击）"),
        ("Tip_LoadResults", "保存済みの結果 JSON を新しいタブで開く", "Open saved result JSON in a new tab", "在新标签页中打开已保存的 JSON 结果"),
        ("Tip_SplitterHorizontal", "ドラッグして左右の幅を調整", "Drag to resize width", "拖动调整左右宽度"),
        ("Tip_SplitterVertical", "ドラッグして上下の高さを調整", "Drag to resize height", "拖动调整上下高度"),
        ("Tip_ResultFilter", "全列から絞り込み（スペース区切りで AND）", "Filter across columns (space for AND)", "全列筛选（空格分隔为 AND）"),
        ("Tip_ClearFilter", "絞込をクリア", "Clear filter", "清除筛选"),
        ("Tip_ResultExclude", "キーワードを含む行を除外（スペース区切りで OR）", "Exclude matching rows (space for OR)", "排除包含关键词的行（空格分隔为 OR）"),
        ("Tip_ClearExclude", "除外条件をクリア", "Clear exclude filter", "清除排除条件"),
        ("Tip_RouterApiUrl", "ルーター Mihomo 外部コントローラー URL", "Router Mihomo External Controller URL", "路由器 Mihomo 外部控制器 URL"),
        ("Tip_RouterSecret", "API Secret（未設定なら空欄）", "API Secret (optional)", "API Secret（未设置留空）"),
        ("Tip_AddRouterGroup", "MC2 のノードグループ / ポリシーグループを追加", "Add MC2 node/policy group", "添加 MC2 节点组 / 策略组"),
        ("Tip_RemoveRouterGroup", "このグループを表示から削除", "Remove this group from list", "从列表中移除此策略组"),
        ("Tip_UpdateMihomo", "GitHub から最新の mihomo.exe を取得", "Update mihomo.exe from GitHub", "从 GitHub 更新最新版 mihomo.exe"),

        // --- 6. コンテキストメニュー・タブ操作 ---
        ("Menu_Update", "更新", "Update", "更新"),
        ("Menu_Delete", "削除", "Delete", "删除"),
        ("Menu_SetManual", "手动切换 に割り当て", "Assign to 手动切换", "指定到 手动切换"),
        ("Menu_SetYouTube", "YouTube に割り当て", "Assign to YouTube", "指定到 YouTube"),
        ("Menu_SetGoogle", "Google に割り当て", "Assign to Google", "指定到 Google"),
        ("Menu_SetAI", "AI に割り当て", "Assign to AI", "指定到 AI"),
        ("Menu_SetGitHub", "GitHub に割り当て", "Assign to GitHub", "指定到 GitHub"),
        ("Menu_SetChat", "Chat に割り当て", "Assign to Chat", "指定到 Chat"),
        ("Menu_SetTwitter", "Twitter(X) に割り当て", "Assign to Twitter(X)", "指定到 Twitter(X)"),
        ("Menu_Copy", "コピー", "Copy", "复制"),
        ("Menu_CopyAll", "全てコピー", "Copy All", "复制全部"),
        ("Tab_DefaultTitle", "測定結果", "Results", "测试结果"),
        ("Menu_TabClose", "閉じる", "Close", "关闭"),
        ("Menu_TabCloseOthers", "他のタブを閉じる", "Close Others", "关闭其他标签页"),
        ("Menu_TabCloseToRight", "右側のタブを閉じる", "Close to the Right", "关闭右侧标签页"),

        // --- 7. DataGrid 列見出し・サブ行 ---
        ("Col_NodeName", "ノード名", "Node", "节点名称"),
        ("Col_Status", "判定", "Status", "状态"),
        ("Col_Region", "地域", "Region", "地区"),
        ("Col_Average", "平均速度", "Average", "平均速度"),
        ("Col_Peak", "最高速度", "Peak", "峰值速度"),
        ("Col_Received", "通信量", "Data", "流量"),
        ("Col_IPv4", "IPv4", "IPv4", "IPv4"),
        ("Col_IPv6", "IPv6", "IPv6", "IPv6"),
        ("Col_Response", "応答", "Latency", "延迟"),
        ("Col_Startup", "初回受信", "Startup", "首包耗时"),
        ("Col_Details", "詳細", "Details", "详情"),
        ("Row_TwitterImg", "└ 画像 (pbs.twimg.com)", "└ Image (pbs.twimg.com)", "└ 图片 (pbs.twimg.com)"),
        ("Row_TwitterVid", "└ 動画 (video.twimg.com)", "└ Video (video.twimg.com)", "└ 视频 (video.twimg.com)"),

        // --- 8. ステータスバー・集計サマリー ---
        ("Status_Init", "プロファイルを読み込んでください", "Load a profile to begin", "请先导入配置文件"),
        ("Status_Ready", "完了", "Ready", "完成"),
        ("Status_Cancelling", "中止処理中...", "Cancelling...", "正在取消..."),
        ("Status_Cancelled", "中止しました", "Cancelled", "已取消"),
        ("Status_RowCancelled", "中止", "Cancelled", "已取消"),
        ("Status_Measuring", "計測中...", "Testing...", "测速中..."),
        ("Status_Waiting", "待機中", "Waiting", "等待中"),
        ("Status_ErrorExit", "エラー終了", "Finished with error", "异常结束"),
        ("Status_LoadError", "読込エラー", "Load error", "加载失败"),
        ("Status_ToolError", "ツール取得エラー", "Tool download error", "组件下载失败"),
        ("Status_TgSetupCancelled", "Telegram 設定をキャンセルしました", "Telegram setup cancelled", "已取消 Telegram 配置"),
        ("Status_LoadingLocalYaml", "ローカル YAML を読込中...", "Loading cached YAML...", "正在读取本地 YAML..."),
        ("Status_UpdatingSub", "サブスクを更新中...", "Updating subscription...", "正在更新订阅..."),
        ("Status_StartingMihomo", "Mihomo を起動中...", "Starting Mihomo...", "正在启动 Mihomo..."),
        ("Status_LoadedFmt", "読込完了 [{0}] ({1} 件)", "Loaded [{0}] ({1} nodes)", "加载完成 [{0}] ({1} 节点)"),
        ("Status_ParallelPing", "並列疎通チェック ({0}/{1})", "Parallel ping ({0}/{1})", "并发连通检测 ({0}/{1})"),
        ("Status_ParallelCheck", "並列判定中 ({0}/{1})", "Parallel check ({0}/{1})", "并发检测中 ({0}/{1})"),
        ("Status_TestingNode", "測定中 ({0}/{1}): {2}", "Testing ({0}/{1}): {2}", "测试中 ({0}/{1}): {2}"),
        ("Status_YtSpeedNode", "[速度] ({0}/{1}): {2}", "[Speed] ({0}/{1}): {2}", "[测速] ({0}/{1}): {2}"),
        ("Status_GoogleNode", "Google 計測 ({0}/{1}): {2}", "Google ({0}/{1}): {2}", "Google 测速 ({0}/{1}): {2}"),
        ("Status_TwitterNode", "Twitter 計測 ({0}/{1}): {2}", "Twitter ({0}/{1}): {2}", "Twitter 测速 ({0}/{1}): {2}"),
        ("Status_MihomoUpdated", "mihomo.exe を更新しました", "mihomo.exe updated", "mihomo.exe 已更新"),
        ("Status_ResultSavedFmt", "保存完了: {0}", "Saved: {0}", "已保存: {0}"),
        ("Status_ResultLoadedFmt", "読込完了: {0} ({1} 件)", "Loaded: {0} ({1} rows)", "已导入: {0} ({1} 条)"),
        ("Status_RouterNoUrl", "API URL 未入力", "API URL empty", "未填写 API URL"),
        ("Status_RouterFetching", "取得中...", "Fetching...", "获取中..."),
        ("Status_RouterFetched", "取得完了 ({0} グループ)", "Fetched ({0} groups)", "已获取 ({0} 组)"),
        ("Status_RouterFetchFailFmt", "取得失敗: {0}", "Fetch failed: {0}", "获取失败: {0}"),
        ("Status_RouterSwitchedFmt", "切替済: [{0}] -> {1}", "Switched: [{0}] -> {1}", "已切换: [{0}] -> {1}"),
        ("Status_RouterSwitchFailFmt", "切替失敗: {0}", "Switch failed: {0}", "切换失败: {0}"),
        ("Status_RouterAssignDoneFmt", "ルーター切替 [{0}]: {1} -> {2}", "Router [{0}]: {1} -> {2}", "路由器切换 [{0}]: {1} -> {2}"),
        ("Status_ClosedConnSuffixFmt", " (接続切断: {0}件)", " (Closed: {0})", " (断开连接: {0}条)"),
        ("Source_LocalYaml", "ローカル", "Cached", "本地缓存"),
        ("Source_Updated", "更新", "Updated", "已更新"),
        ("Source_Downloaded", "新規", "New", "新下载"),
        ("Summary_PingFmt", "OK: {0} / DEAD: {1}", "OK: {0} / DEAD: {1}", "可用: {0} / 失效: {1}"),
        ("Summary_RegionFmt", "OK: {0} / CN: {1} / DEAD: {2}", "OK: {0} / CN: {1} / DEAD: {2}", "OK: {0} / 送中: {1} / 失效: {2}"),
        ("Summary_GeminiFmt", "OK: {0} / NG: {1} / DEAD: {2}", "OK: {0} / NG: {1} / DEAD: {2}", "OK: {0} / NG: {1} / 失效: {2}"),
        ("Summary_SpeedFmt", "成功: {0} / 失敗: {1}", "OK: {0} / Failed: {1}", "成功: {0} / 失败: {1}"),

        // --- 9. 測定ステージ・詳細結果 ---
        ("Stage_YtStarting", "YouTube 解析中...", "Starting YouTube...", "启动 YouTube 解析..."),
        ("Stage_YtConnecting", "YouTube 接続中...", "Connecting YouTube...", "连接 YouTube..."),
        ("Stage_YtFetchingPage", "動画ページ取得中...", "Fetching video page...", "获取视频页面..."),
        ("Stage_YtFetchingApi", "API 情報取得中...", "Fetching player API...", "获取播放器 API..."),
        ("Stage_YtFetchingM3u8", "ストリーム取得中...", "Fetching stream info...", "获取流媒体信息..."),
        ("Stage_YtFormatFmt", "形式確定 ({0}) / 接続中...", "Format ({0}) / Connecting...", "选定格式 ({0}) / 连接中..."),
        ("Stage_YtConnectingCdn", "動画 CDN 接続中...", "Connecting video CDN...", "连接视频 CDN..."),
        ("Stage_YtReceivingFmt", "受信中 {0:F1}MB", "Receiving {0:F1}MB", "接收中 {0:F1}MB"),
        ("Stage_DirectDownloading", "ダウンロード計測中...", "Downloading...", "下载测速中..."),
        ("Stage_TwConnecting", "x.com 接続中...", "Connecting x.com...", "连接 x.com..."),
        ("Stage_TwSiteDone", "x.com 完了", "x.com done", "x.com 完成"),
        ("Stage_TwMeasuringImg", "画像 CDN 計測中...", "Testing image CDN...", "测量图片 CDN..."),
        ("Stage_TwImgDone", "画像 CDN 完了", "Image CDN done", "图片 CDN 完成"),
        ("Stage_TwMeasuringVid", "動画 CDN 計測中...", "Testing video CDN...", "测量视频 CDN..."),
        ("Stage_TgConnecting", "Telegram 接続中...", "Connecting Telegram...", "连接 Telegram..."),
        ("Stage_GoogleMeasuring", "Google CDN 計測中...", "Testing Google CDN...", "测量 Google CDN..."),
        ("Status_TgSocksConnectingFmt", "SOCKS5 接続中 ({0}:{1})...", "Connecting SOCKS5 ({0}:{1})...", "连接 SOCKS5 ({0}:{1})..."),
        ("Status_TgHandshakeFmt", "接続済 ({0}) / ハンドシェイク中...", "Connected ({0}) / Handshaking...", "已连接 ({0}) / MTProto 握手中..."),
        ("Status_TgCheckingLogin", "ログイン確認中...", "Checking login...", "检查登录状态..."),
        ("Status_TgFetchingMsgFmt", "メッセージ取得中 ({0}/{1})...", "Fetching message ({0}/{1})...", "获取消息 ({0}/{1})..."),
        ("Detail_DualOkFmt", "v4: {0:F0} ms / v6: {1:F0} ms", "v4: {0:F0} ms / v6: {1:F0} ms", "v4: {0:F0} ms / v6: {1:F0} ms"),
        ("Detail_DualV4OnlyFmt", "v4: {0:F0} ms (v6不可)", "v4: {0:F0} ms (no v6)", "v4: {0:F0} ms (无v6)"),
        ("Detail_DualV6OnlyFmt", "v6: {0:F0} ms (v4不可)", "v6: {0:F0} ms (no v4)", "v6: {0:F0} ms (无v4)"),
        ("Detail_DualDead", "IPv4 / IPv6 応答なし", "No IPv4 / IPv6 response", "IPv4 / IPv6 均无响应"),
        ("Detail_GoogleSpeedFmt", "TTFB {0:F0}ms | DL {1:F2}s ({2})", "TTFB {0:F0}ms | DL {1:F2}s ({2})", "首包 {0:F0}ms | 下载 {1:F2}s ({2})"),
        ("Detail_TrafficWithActualFmt", "{0}、実際は{1}", "{0}, actual {1}", "{0}，实际 {1}"),
        ("Detail_ConnTimeout", "接続不可 / タイムアウト", "Unreachable / Timeout", "无法连接 / 超时"),
        ("Detail_Unknown", "不明", "Unknown", "未知"),
        ("Detail_YtCnFmt", "送中 (GL={0})", "Blocked / CN (GL={0})", "送中 (GL={0})"),
        ("Detail_YtOkFmt", "地域 = {0}", "Region = {0}", "地区 = {0}"),
        ("Detail_YtRestrictedFmt", "制限 / HTTP {0} / GL={1}", "Restricted / HTTP {0} / GL={1}", "受限 / HTTP {0} / GL={1}"),
        ("Detail_GemConsentFmt", "同意画面 (地域: {0} / HTTP {1})", "Consent page (Region: {0} / HTTP {1})", "同意页 (地区: {0} / HTTP {1})"),
        ("Detail_GemUnsupportedFmt", "非対応地域 (地域: {0} / HTTP {1})", "Unsupported (Region: {0} / HTTP {1})", "不支持地区 (地区: {0} / HTTP {1})"),
        ("Detail_GemUnlockedFmt", "利用可能 (地域: {0})", "Unlocked (Region: {0})", "已解锁 (地区: {0})"),
        ("Detail_GemUndeterminedFmt", "判定不可 (地域: {0} / HTTP {1})", "Undetermined (Region: {0} / HTTP {1})", "无法判定 (地区: {0} / HTTP {1})"),
        ("Detail_AgOkFmt", "到達OK (地域: {0})", "Reachable (Region: {0})", "可访问 (地区: {0})"),
        ("Detail_AgConsentFmt", "到達OK / 同意画面 (地域: {0})", "Reachable / Consent (Region: {0})", "可访问 / 同意页 (地区: {0})"),
        ("Detail_AgUnsupportedFmt", "非対応地域 (地域: {0} / HTTP {1})", "Unsupported (Region: {0} / HTTP {1})", "不支持地区 (地区: {0} / HTTP {1})"),
        ("Detail_AgApiFailFmt", "API到達不可 (地域: {0} / API HTTP {1})", "API unreachable (Region: {0} / API HTTP {1})", "API 不可达 (地区: {0} / API HTTP {1})"),
        ("Detail_AgUndeterminedFmt", "判定不可 (地域: {0} / HTTP {1})", "Undetermined (Region: {0} / HTTP {1})", "无法判定 (地区: {0} / HTTP {1})"),
        ("Detail_DirectTimeout", "タイムアウト / 応答不良", "Timeout / Poor response", "超时 / 响应异常"),
        ("Detail_TwSiteOkFmt", "[サイト] x.com (HTTP {0}) / TTFB {1:F0}ms", "[Site] x.com (HTTP {0}) / TTFB {1:F0}ms", "[网页] x.com (HTTP {0}) / 首包 {1:F0}ms"),
        ("Detail_TwSiteNgFmt", "[サイト] HTTP {0} / 制限", "[Site] HTTP {0} / Restricted", "[网页] HTTP {0} / 受限"),
        ("Detail_TwImgOkFmt", "[画像] 3並列 / TTFB {0:F0}ms / DL {1:F2}s", "[Image] 3-conn / TTFB {0:F0}ms / DL {1:F2}s", "[图片] 3并发 / 首包 {0:F0}ms / 下载 {1:F2}s"),
        ("Detail_TwVidOkFmt", "[動画] 3並列 / TTFB {0:F0}ms / DL {1:F2}s", "[Video] 3-conn / TTFB {0:F0}ms / DL {1:F2}s", "[视频] 3并发 / 首包 {0:F0}ms / 下载 {1:F2}s"),
        ("Detail_TgUrlInvalid", "URL形式不正 (例: https://t.me/channel/123)", "Invalid URL (e.g. https://t.me/channel/123)", "URL格式错误 (例: https://t.me/channel/123)"),
        ("Detail_TgNoMedia", "メッセージに動画・ファイルがありません", "No media found in message", "消息中无视频或文件"),
        ("Detail_TgRecvTimeout", "受信タイムアウト", "Receive timeout", "接收数据超时"),
        ("Detail_TgConnTimeout", "接続タイムアウト", "Connection timeout", "连接超时"),
        ("Detail_TgMtprotoErrFmt", "MTProtoエラー: {0}", "MTProto error: {0}", "MTProto错误: {0}"),

        // --- 10. ログメッセージ ---
        ("Log_ToolErrorFmt", "ツール取得エラー: {0}", "Tool download error: {0}", "组件下载失败: {0}"),
        ("Log_AutoDownloadMihomo", "mihomo.exe を GitHub から自動取得します...", "Downloading mihomo.exe from GitHub...", "正在从 GitHub 自动下载 mihomo.exe..."),
        ("Log_DownloadingToolFmt", "{0} をダウンロード中: ", "Downloading {0}: ", "正在下载 {0}: "),
        ("Log_DownloadToolDoneFmt", "完了 ({0:F1} MB)", "Done ({0:F1} MB)", "完成 ({0:F1} MB)"),
        ("Log_MihomoUpdated", "mihomo.exe を最新へ更新しました", "Updated mihomo.exe to latest", "已更新 mihomo.exe 至最新版"),
        ("Log_LocalYamlLoaded", "キャッシュ YAML 読込: {0} ({1:F1} KB / {2})", "Loaded cached YAML: {0} ({1:F1} KB / {2})", "已加载缓存 YAML: {0} ({1:F1} KB / {2})"),
        ("Log_DownloadSubscription", "サブスク取得中: {0}", "Downloading subscription: {0}", "正在下载订阅: {0}"),
        ("Log_SubscriptionDownloaded", "サブスク保存完了: {0} ({1:F1} KB)", "Saved subscription: {0} ({1:F1} KB)", "已保存订阅: {0} ({1:F1} KB)"),
        ("Log_NodesLoaded", "ノード読込 [{0}]: 有効 {1} 件 (除外 {2} 件)", "Loaded [{0}]: {1} valid ({2} excluded)", "节点加载完成 [{0}]: 有效 {1} 个 (排除 {2} 个)"),
        ("Log_SubLoadErrorFmt", "サブスク読込エラー: {0}", "Subscription error: {0}", "订阅加载错误: {0}"),
        ("Log_TestStartedFmt", "測定開始 [{0}]: {1} 件", "Started [{0}]: {1} nodes", "开始测试 [{0}]: {1} 个节点"),
        ("Log_ParallelRunningFmt", "並列判定中 ({0}スレッド): {1} ...", "Running parallel check ({0} threads): {1} ...", "并发检测中 ({0}并发): {1} ..."),
        ("Log_SwitchFailedFmt", "ノード切替失敗: {0}", "Switch failed: {0}", "节点切换失败: {0}"),
        ("Log_ParallelDoneFmt", "並列判定完了: {0} 件", "Parallel check done: {0} nodes", "并发检测完成: {0} 个节点"),
        ("Log_AllTestsDone", "すべての測定が完了しました", "All tests completed", "所有测试已完成"),
        ("Log_CancelledByUser", "測定を中止しました", "Cancelled by user", "已取消测试"),
        ("Log_TgSetupCancelled", "Telegram 設定をキャンセルしました", "Telegram setup cancelled", "已取消 Telegram 配置"),
        ("Log_ExecErrorFmt", "実行エラー: {0}", "Execution error: {0}", "执行错误: {0}"),
        ("Log_TotalTrafficMbFmt", "{0} (通信量: {1:F1} MB)", "{0} (Data: {1:F1} MB)", "{0} (流量: {1:F1} MB)"),
        ("Log_TotalTrafficGbFmt", "{0} (通信量: {1:F1} MB / {2:F2} GB)", "{0} (Data: {1:F1} MB / {2:F2} GB)", "{0} (流量: {1:F1} MB / {2:F2} GB)"),
        ("Log_SpeedDoneFmt", "完了 (平均 {0:F2} MB/s / {1:F1} MB)", "Done (Avg {0:F2} MB/s / {1:F1} MB)", "完成 (平均 {0:F2} MB/s / {1:F1} MB)"),
        ("Log_GoogleProbing", "Google 応答 & IP 判定中...", "Probing Google & IP...", "检测 Google 响应与 IP..."),
        ("Log_TwitterProbing", "X サイト・画像・動画 CDN 計測中...", "Probing X site, image & video CDN...", "检测 X 网页、图片与视频 CDN..."),
        ("Log_ResultSavedFmt", "結果を保存しました: {0} ({1} 件)", "Saved results: {0} ({1} rows)", "已保存结果: {0} ({1} 条)"),
        ("Log_ResultSaveErrFmt", "保存エラー: {0}", "Save error: {0}", "保存失败: {0}"),
        ("Log_ResultLoadedFmt", "結果を読み込みました: {0} ({1} 件)", "Loaded results: {0} ({1} rows)", "已导入结果: {0} ({1} 条)"),
        ("Log_ResultLoadErrFmt", "読込エラー (形式不正): {0}", "Load error (invalid format): {0}", "导入失败 (格式错误): {0}"),
        ("Log_RouterAssignFmt", "ルーター変更 [{0}]: {1} -> {2}", "Router [{0}]: {1} -> {2}", "路由器切换 [{0}]: {1} -> {2}"),
        ("Log_RouterAssignErrFmt", "ルーター切替エラー [{0}]: {1}", "Router error [{0}]: {1}", "路由器切换错误 [{0}]: {1}"),
        ("Log_RouterGroupSwitchFmt", "グループ切替: [{0}] -> {1}", "Group switched: [{0}] -> {1}", "策略组切换: [{0}] -> {1}"),
        ("Log_TgConfigSavedFmt", "Telegram 設定保存: {0}", "Telegram config saved: {0}", "已保存 Telegram 配置: {0}"),
        ("Log_TgConfigSaveErrFmt", "Telegram 設定保存エラー: {0}", "Telegram config error: {0}", "Telegram 配置保存失败: {0}"),

        // --- 11. ダイアログ ---
        ("Dlg_AbortConfirm", "測定を中止しますか？", "Stop the running test?", "确定要中止当前测试吗？"),
        ("Dlg_MissingSubUrl", "プロファイル URL を入力してください。", "Enter a profile URL.", "请输入配置文件 URL。"),
        ("Dlg_NoSubLoaded", "先にプロファイルを読み込んでください。", "Load a profile first.", "请先导入配置文件。"),
        ("Dlg_NoNodeSelected", "ノードを 1 件以上選択してください。", "Select at least 1 node.", "请至少选择 1 个节点。"),
        ("Dlg_MissingTargetUrl", "テスト URL を入力してください。", "Enter a target URL.", "请输入测试 URL。"),
        ("Dlg_SelectMihomo", "mihomo.exe を選択", "Select mihomo.exe", "选择 mihomo.exe"),
        ("Dlg_ExeFilter", "実行ファイル (*.exe)|*.exe|すべて (*.*)|*.*", "Executable (*.exe)|*.exe|All files (*.*)|*.*", "可执行文件 (*.exe)|*.exe|所有文件 (*.*)|*.*"),
        ("Dlg_ClearLogTitle", "ログのクリア", "Clear Logs", "清除日志"),
        ("Dlg_ClearLogConfirm", "すべてのログを削除しますか？", "Clear all logs?", "确定要清除所有日志吗？"),
        ("Dlg_TabMeasuringCannotClose", "測定中のタブは閉じられません。先に中止してください。", "Cannot close or clear a running tab. Stop the test first.", "测试中的标签页无法关闭或清除，请先停止测试。"),
        ("Dlg_CloseTabSaveTitle", "結果の保存", "Save Results", "保存结果"),
        ("Dlg_CloseTabSavePromptFmt", "タブ「{0}」を閉じる前に結果を保存しますか？", "Save results in \"{0}\" before closing?", "关闭标签页“{0}”前是否保存结果？"),
        ("Dlg_SaveResultTitle", "測定結果を保存 (JSON)", "Save Results (JSON)", "保存测试结果 (JSON)"),
        ("Dlg_LoadResultTitle", "測定結果を読込 (JSON)", "Load Results (JSON)", "导入测试结果 (JSON)"),
        ("Dlg_JsonFilter", "JSON ファイル (*.json)|*.json", "JSON file (*.json)|*.json", "JSON 文件 (*.json)|*.json"),
        ("Dlg_InvalidResultFormat", "MC2 Checker 形式の正しい JSON ファイルを選択してください。", "Invalid file format. Select a valid MC2 Checker JSON file.", "格式错误，请选择由 MC2 Checker 保存的 JSON 文件。"),
        ("Dlg_SelectRowRightClick", "ノード行を右クリックして選択してください。", "Right-click a node row first.", "请先右键点击节点行。"),
        ("Dlg_MissingRouterUrl", "ルーター API URL を入力してください。", "Enter the Router API URL.", "请输入路由器 API URL。"),
        ("Dlg_RouterAuth401", "認証エラー (401) です。Secret を確認してください。", "Authentication failed (401). Check the router Secret.", "认证失败 (401)，请检查路由器 Secret。"),
        ("Dlg_RouterGroupNotFoundFmt", "ルーターにグループ [{0}] が見つかりません。", "Group [{0}] not found on router.", "路由器中不存在策略组 [{0}]。"),
        ("Dlg_RouterNodeNotFoundFmt", "ルーターのグループ [{0}] にノードが見つかりません。\n\n選択: {1}\n詳細: {2}{3}", "Node not found in router group [{0}].\n\nSelected: {1}\nDetail: {2}{3}", "路由器策略组 [{0}] 中未找到该节点。\n\n已选: {1}\n详情: {2}{3}"),
        ("Dlg_RouterNodeSampleHeaderFmt", "\n\n【[{0}] 内のノード例（全{1}件）】\n• ", "\n\n[Sample nodes in [{0}] ({1} total)]\n• ", "\n\n【[{0}] 内节点示例（共 {1} 个）】\n• "),
        ("Dlg_RouterConnErrFmt", "ルーター接続エラー:\n{0}", "Router connection failed:\n{0}", "路由器连接失败:\n{0}"),
        ("Dlg_AddRouterGroupTitle", "MC2 グループの追加", "Add MC2 Group", "添加 MC2 策略组"),
        ("Dlg_AddRouterGroupPrompt", "追加するノードグループ / ポリシーグループを選択してください:", "Select node/policy groups to add:", "请选择要添加的节点组 / 策略组:"),
        ("Dlg_NoMoreRouterGroups", "追加できる未表示のグループはありません。", "No additional groups available to add.", "没有可添加的其他策略组。"),

        // --- 12. Telegram 初期設定・認証 ---
        ("Tg_SetupTitle", "Telegram 初期設定", "Telegram Setup", "Telegram 初始配置"),
        ("Tg_ApiIdLabel", "API ID (数字):", "API ID (numbers):", "API ID (数字):"),
        ("Tg_ApiIdHint", "my.telegram.org で取得した api_id", "api_id from my.telegram.org", "从 my.telegram.org 获取的 api_id"),
        ("Tg_ApiHashLabel", "API Hash (32桁):", "API Hash (32 chars):", "API Hash (32位):"),
        ("Tg_ApiHashHint", "my.telegram.org で取得した api_hash", "api_hash from my.telegram.org", "从 my.telegram.org 获取的 api_hash"),
        ("Tg_PhoneLabel", "電話番号 (国番号付き):", "Phone (with country code):", "手机号 (带国际区号):"),
        ("Tg_PhoneHint", "例: +819012345678 / +8613800138000", "e.g. +819012345678 / +8613800138000", "例: +8613800138000 / +819012345678"),
        ("Tg_BtnCancel", "キャンセル", "Cancel", "取消"),
        ("Tg_BtnSaveStart", "保存して開始", "Save & Start", "保存并开始"),
        ("Tg_FillAllFields", "3 項目すべて入力してください。", "Please fill in all 3 fields.", "请填写全部 3 项信息。"),
        ("Tg_CodeTitle", "Telegram 認証コード", "Telegram Verification Code", "Telegram 验证码"),
        ("Tg_CodePrompt", "Telegram に届いた認証コードを入力:", "Enter the verification code sent to Telegram:", "请输入 Telegram 收到的验证码:"),
        ("Tg_2faTitle", "Telegram 2段階認証", "Telegram 2FA", "Telegram 两步验证"),
        ("Tg_2faPrompt", "2段階認証パスワードを入力:", "Enter your 2FA password:", "请输入两步验证密码:"),

        // --- 13. YouTube Cookie 自動更新・アプリ内ログイン ---
        ("YtCookie_PromptTitle", "YouTube Cookie の更新", "Refresh YouTube Cookies", "更新 YouTube Cookie"),
        ("YtCookie_PromptMsg", "YouTube の Bot 判定を回避するため、アプリ内ブラウザで YouTube にログインして最新の Cookie を取得しますか？\n\n※セキュリティ上、普段使いではないサブアカウントでのログインを推奨します。", "YouTube bot verification was triggered. Open the built-in browser to sign in to YouTube and refresh cookies?\n\n* Using a secondary/throwaway Google account is recommended.", "检测到 YouTube 人机验证。是否打开内置浏览器登录 YouTube 以获取最新 Cookie？\n\n※ 出于安全考虑，建议使用非主力测试账号登录。"),
        ("YtCookie_WinTitle", "YouTube ログイン (Cookie 取得)", "YouTube Sign-In (Acquire Cookies)", "YouTube 登录 (获取 Cookie)"),
        ("YtCookie_Guide", "下の画面で YouTube にログイン後「Cookie を保存して続行」をクリックしてください。Google パスワードマネージャーを使う場合は「既定ブラウザ (Chrome) で開く」→ 拡張機能で書き出したファイルを「cookies.txt をインポート」できます。", "Sign in to YouTube below, then click \"Save Cookies & Continue\". To use Google Password Manager, click \"Open in Default Browser (Chrome)\" and then \"Import cookies.txt\".", "请在下方登录 YouTube 后点击“保存 Cookie 并继续”。如需使用 Google 密码管理器，可点击“在默认浏览器 (Chrome) 中打开”，再用扩展导出后点击“导入 cookies.txt”。"),
        ("YtCookie_StatusLoading", "ブラウザを初期化中...", "Initializing browser...", "正在初始化浏览器..."),
        ("YtCookie_StatusWaitingLogin", "ログイン待機中... 右上の「ログイン」または下のボタンからサインインしてください", "Waiting for sign-in... Click Sign in on YouTube or use the button below.", "等待登录... 请在页面右上角或点击下方按钮登录"),
        ("YtCookie_StatusLoggedIn", "✓ ログインを検出しました。「Cookie を保存して続行」をクリックしてください", "✓ Sign-in detected. Click \"Save Cookies & Continue\".", "✓ 已检测到登录状态，请点击“保存 Cookie 并继续”"),
        ("YtCookie_StatusBrowserOpened", "既定ブラウザで YouTube を開きました。Cookie を書き出した後「cookies.txt をインポート」を押してください", "Opened YouTube in your default browser. After exporting cookies, click \"Import cookies.txt\".", "已在默认浏览器打开 YouTube，导出后请点击“导入 cookies.txt”"),
        ("YtCookie_BtnSignIn", "ログインページを開く", "Open Sign-In Page", "打开登录页面"),
        ("YtCookie_BtnOpenBrowser", "既定ブラウザ (Chrome) で開く", "Open in Browser (Chrome)", "在默认浏览器 (Chrome) 中打开"),
        ("YtCookie_TipOpenBrowser", "普段お使いのブラウザ（Google パスワードマネージャー利用可）で YouTube を開きます", "Open YouTube in your default browser where Google Password Manager is available", "在默认浏览器中打开 YouTube（可使用 Google 密码管理器）"),
        ("YtCookie_BtnImportFile", "cookies.txt をインポート", "Import cookies.txt", "导入 cookies.txt"),
        ("YtCookie_TipImportFile", "Chrome 拡張（Get cookies.txt LOCALLY 等）で書き出した Netscape 形式の cookies.txt を取り込みます", "Import a Netscape-format cookies.txt exported from a Chrome extension (e.g., Get cookies.txt LOCALLY)", "导入 Chrome 扩展（如 Get cookies.txt LOCALLY）导出的 Netscape 格式 cookies.txt"),
        ("YtCookie_ImportDlgTitle", "YouTube cookies.txt を選択", "Select YouTube cookies.txt", "选择 YouTube cookies.txt"),
        ("YtCookie_ImportFilter", "Cookie ファイル (*.txt)|*.txt|すべて (*.*)|*.*", "Cookie files (*.txt)|*.txt|All files (*.*)|*.*", "Cookie 文件 (*.txt)|*.txt|所有文件 (*.*)|*.*"),
        ("YtCookie_ImportInvalid", "有効な Netscape 形式の YouTube Cookie が見つかりませんでした。", "No valid Netscape-format YouTube cookies were found in the selected file.", "所选文件中未找到有效的 Netscape 格式 YouTube Cookie。"),
        ("YtCookie_BtnSave", "Cookie を保存して続行", "Save Cookies & Continue", "保存 Cookie 并继续"),
        ("YtCookie_NotLoggedInConfirm", "YouTube へのログイン Cookie がまだ検出されていません。このまま保存しますか？", "YouTube login cookies have not been detected yet. Save anyway?", "尚未检测到 YouTube 登录 Cookie，仍要继续保存吗？"),
        ("YtCookie_SaveFailed", "Cookie の取得に失敗しました。ページ読み込み完了後にもう一度お試しください。", "Failed to export cookies. Wait for the page to finish loading and try again.", "导出 Cookie 失败，请等待页面加载完成后重试。"),
        ("YtCookie_InitFailed", "ブラウザの初期化に失敗しました", "Failed to initialize browser", "浏览器初始化失败"),
        ("YtCookie_NoRuntime", "Microsoft Edge WebView2 Runtime が見つかりません。Microsoft 公式サイトから WebView2 Runtime をインストールしてください。", "Microsoft Edge WebView2 Runtime was not found. Please install WebView2 Runtime from Microsoft.", "未找到 Microsoft Edge WebView2 Runtime，请先安装 WebView2 运行时。"),

        // --- 14. 数値フィルタ ---
        ("Label_MetricMin", "下限:", "Min:", "下限:"),
        ("Label_MetricMax", "上限:", "Max:", "上限:"),
        ("FilterMetric_AvgSpeed", "平均速度", "Avg Speed", "平均速度"),
        ("FilterMetric_PeakSpeed", "最大速度", "Peak Speed", "峰值速度"),
        ("FilterMetric_Ipv4Latency", "応答速度（v4）", "Latency (v4)", "响应速度 (v4)"),
        ("FilterMetric_Ipv6Latency", "応答速度（v6）", "Latency (v6)", "响应速度 (v6)"),
        ("Tip_MetricFilter", "数値フィルタの対象項目を選択", "Select the metric to filter by", "选择数值筛选项目"),
        ("Tip_MetricThreshold", "入力した数値以上の結果のみ表示（空欄で解除）", "Show only results >= this value (leave empty to disable)", "仅显示大于等于此数值的结果（留空不限制）"),
        ("Tip_MetricThresholdMax", "入力した数値以下の結果のみ表示（空欄で解除）", "Show only results <= this value (leave empty to disable)", "仅显示小于等于此数值的结果（留空不限制）"),
        ("Tip_ClearMetricFilter", "数値フィルタをクリア", "Clear numeric filter", "清除数值筛选"),
        ("Tip_Concurrency", "並列判定モード（Ping / 送中 / 解鎖）の同時実行スレッド数（最大48・再起動不要）", "Concurrent threads for parallel checks (Ping / Region / Unlock, up to 48, no restart needed)", "并发检测模式（Ping / 区域 / 解锁）的同时线程数（最高48，即时生效）"),

        // --- 15. コネクションタブ・列カスタマイズ ---
        ("Tab_SpeedTest", "スピードテスト", "Speed Test", "速度测试"),
        ("Tab_Connections", "コネクション", "Connections", "连接"),
        ("Conn_FilterActiveFmt", "アクティブ {0}", "Active {0}", "活跃 {0}"),
        ("Conn_FilterClosedFmt", "クローズ {0}", "Closed {0}", "已关闭 {0}"),
        ("Conn_FilterAllFmt", "全て {0}", "All {0}", "全部 {0}"),
        ("Conn_IpAll", "全て", "All", "全部"),
        ("Conn_SearchTip", "検索 | Regex (ホスト / ルール / 代理チェーン / 送信元)", "Search | Regex (Host / Rule / Chains / Source)", "搜索 | Regex (主机 / 规则 / 代理链 / 源地址)"),
        ("Conn_OpenMc2", "MC2を開く", "Open MC2", "打开 MC2"),
        ("Conn_OpenMc2Tip", "ブラウザで MC2 (Zashboard) を開く", "Open MC2 (Zashboard) in browser", "在浏览器中打开 MC2 (Zashboard)"),
        ("Conn_SettingsBtn", "設定", "Setting", "设置"),
        ("Conn_SettingsTip", "コネクション列の表示設定", "Connection column settings", "连接列显示设置"),
        ("Conn_Pause", "一時停止", "Pause", "暂停"),
        ("Conn_Resume", "再開", "Resume", "继续"),
        ("Conn_CloseSelected", "選択切断", "Close Selected", "断开所选"),
        ("Conn_CloseAll", "全切断", "Close All", "断开全部"),
        ("Conn_CloseSingleTip", "この接続を切断", "Close this connection", "断开此连接"),
        ("Conn_Col_Host", "ホスト", "Host", "主机"),
        ("Conn_Col_Close", "切断", "Close", "关闭"),
        ("Conn_Col_RuleDest", "ルール / 宛先", "Rule / Dest", "规则 / 目标"),
        ("Conn_Col_Chains", "代理チェーン", "Chains", "代理链"),
        ("Conn_Col_DlSpeed", "DL速度", "DL speed", "下载速度"),
        ("Conn_Col_UlSpeed", "UL速度", "UL speed", "上传速度"),
        ("Conn_Col_DlTotal", "DL量", "DL", "下载"),
        ("Conn_Col_UlTotal", "UL量", "UL", "上传"),
        ("Conn_Col_Duration", "接続時間", "Connect time", "连接时间"),
        ("Conn_Col_Protocol", "プロトコル", "Protocol", "协议"),
        ("Conn_Col_Type", "タイプ", "Type", "类型"),
        ("Conn_Col_Process", "プロセス", "Process", "进程"),
        ("Conn_Col_RuleOnly", "ルール", "Rule", "规则"),
        ("Conn_Col_Outbound", "出站ノード", "Outbound", "出站节点"),
        ("Conn_Col_SourceIp", "送信元IP", "Source IP", "源IP"),
        ("Conn_Col_SourcePort", "送信元ポート", "Source port", "源端口"),
        ("Conn_Col_SourceFull", "送信元", "Source", "源地址"),
        ("Conn_Col_SniffHost", "スニッフホスト", "Sniff host", "嗅探主机"),
        ("Conn_Col_DestIp", "遠端アドレス", "Remote address", "远端地址"),
        ("Conn_Col_DestPort", "遠端ポート", "Remote port", "远端端口"),
        ("Conn_Menu_CopyRows", "選択行をコピー (Ctrl+C)", "Copy Selected Rows (Ctrl+C)", "复制所选行 (Ctrl+C)"),
        ("Conn_Menu_CopyHosts", "選択したホストのみコピー", "Copy Selected Hosts Only", "仅复制所选主机"),
        ("Conn_Menu_SelectAll", "すべて選択 (Ctrl+A)", "Select All (Ctrl+A)", "全选 (Ctrl+A)"),
        ("Conn_Menu_CloseSelected", "選択した接続を切断", "Close Selected Connections", "断开所选连接"),
        ("Conn_Menu_AutoFitColumn", "列サイズを自動調整", "Auto-fit Column Width", "自动调整列宽"),
        ("Conn_Menu_AutoFitAllColumns", "全列サイズを自動調整", "Auto-fit All Column Widths", "自动调整所有列宽"),
        ("Conn_SummaryInit", "接続: 0", "Connections: 0", "连接: 0"),
        ("Conn_SummaryNoUrl", "ルーター API URL が未設定です", "Router API URL is not set", "未设置路由器 API URL"),
        ("Conn_SummaryErrFmt", "取得エラー: {0}", "Fetch error: {0}", "获取错误: {0}"),
        ("Conn_SummaryFmt", "接続: {0}  |  ↓ {1}  ↑ {2}  |  累計 ↓ {3}  ↑ {4}  |  メモリ: {5}", "Connections: {0}  |  ↓ {1}  ↑ {2}  |  Total ↓ {3}  ↑ {4}  |  Memory: {5}", "连接: {0}  |  ↓ {1}  ↑ {2}  |  累计 ↓ {3}  ↑ {4}  |  内存: {5}"),
        ("Conn_StatusCopiedFmt", "クリップボードに {0} 件コピーしました", "Copied {0} rows to clipboard", "已复制 {0} 条到剪贴板"),
        ("Conn_LogCloseErrFmt", "接続切断エラー ({0}): {1}", "Close connection error ({0}): {1}", "断开连接错误 ({0}): {1}"),
        ("Conn_LogCloseAllErrFmt", "全接続切断エラー: {0}", "Close all connections error: {0}", "断开全部连接错误: {0}"),
        ("Conn_Dlg_Title", "コネクション設定", "Connection Settings", "连接设置"),
        ("Conn_Dlg_CustomCols", "テーブル列のカスタマイズ", "Customize Table Columns", "自定义表格列"),
        ("Conn_Dlg_Hint", "ドラッグ＆ドロップで並び替え・追加・削除（または + / × ボタン）", "Drag & drop to reorder, add, or remove (or click + / ×)", "拖放以排序、添加或移除（也可点击 + / × 按钮）"),
        ("Conn_Dlg_Enabled", "アクティブ", "Active", "已启用"),
        ("Conn_Dlg_Available", "利用可能", "Available", "可用"),
        ("Conn_Dlg_Reset", "既定に戻す", "Reset", "恢复默认"),
        ("Conn_Dlg_Save", "保存", "Save", "保存"),
        ("Conn_IpFilterBtn", "IPフィルタ", "IP Filter", "IP 筛选"),
        ("Conn_IpFilterBtnFmt", "IPフィルタ ({0})", "IP Filter ({0})", "IP 筛选 ({0})"),
        ("Conn_IpFilterTip", "接続中の IP アドレス（IPv4 / IPv6）で絞り込み", "Filter connections by IP address (IPv4 / IPv6)", "按已连接的 IP 地址 (IPv4 / IPv6) 筛选"),
        ("Conn_IpDlg_Title", "IPフィルタ", "IP Filter", "IP 筛选"),
        ("Conn_IpDlg_Prompt", "表示する IP アドレスを選択してください（IPv4 / IPv6 複数選択可）:", "Select IP addresses to display (multiple IPv4 / IPv6 allowed):", "请选择要显示的 IP 地址（支持多选 IPv4 / IPv6）:"),
        ("Conn_IpDlg_Confirm", "確定", "Confirm", "确定")
    ];
}