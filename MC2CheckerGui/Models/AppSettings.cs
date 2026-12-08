using System;
using System.Collections.Generic;

namespace MC2CheckerGui.Models;

/// <summary>Telegram API 接続設定。</summary>
public sealed record TelegramConfig(string ApiId, string ApiHash, string Phone);

/// <summary>外部ツール（mihomo / yt-dlp）のローカルバージョン情報。</summary>
public sealed class ToolMetadata
{
    public string? Version { get; set; }
    public DateTime? ReleaseDate { get; set; }
}

/// <summary>外部ツールメタデータの永続化コンテナ。</summary>
public sealed class ToolsMetadataStore
{
    public ToolMetadata? Mihomo { get; set; }
    public ToolMetadata? YtDlp { get; set; }
}

/// <summary>プロキシノード切替 API 用の軽量リクエストボディ。</summary>
public sealed record ProxySwitchPayload(string name);

/// <summary>アプリケーション永続化設定。</summary>
public sealed class AppSettings
{
    public List<SubscriptionProfile>? Profiles { get; set; }
    public string? ActiveProfileId { get; set; }
    public List<string>? SubUrlHistory { get; set; } // 旧バージョン設定の移行読込用
    public string? MihomoPath { get; set; }
    public string? YtDlpPath { get; set; }
    public string? RouterApiUrl { get; set; }
    public string? RouterSecret { get; set; }
    public List<string>? RouterGroupNames { get; set; }
    public string Language { get; set; } = "ja";

    public double WindowWidth { get; set; }
    public double WindowHeight { get; set; }
    public double? WindowLeft { get; set; }
    public double? WindowTop { get; set; }
    public bool IsMaximized { get; set; }

    public double LeftPaneWidth { get; set; }
    public double RightPaneWidth { get; set; }
    public double TopSubWidth { get; set; }
    public double TopStartWidth { get; set; }
    public double TopToolsWidth { get; set; }
    public double MiddlePaneHeight { get; set; }
    public double BottomPaneHeight { get; set; }
    public double LogPaneHeight { get; set; }

    public string SelectedTestModeTag { get; set; } = "PING_204";
    public string CustomTargetUrl { get; set; } = "";
    public string NodeFilterText { get; set; } = "";
    public string NodeExcludeText { get; set; } = "×2 ipv6";
    public string ResultFilterText { get; set; } = "";
    public string ResultExcludeText { get; set; } = "";
    public Dictionary<int, double> ResultColumnWidths { get; set; } = [];

    public int UiUpdateIntervalMs { get; set; } = 500;
    public int MeasureTimeoutMs { get; set; } = 5000;
    public int YellowThresholdMs { get; set; } = 400;
    public int RedThresholdMs { get; set; } = 800;
    public string MeasureIpMode { get; set; } = "IPV4";
    public bool ShowSelectedNodesOnly { get; set; }
    public bool ShowIpv4BadgeOnly { get; set; }
    public bool ShowIpv6BadgeOnly { get; set; }
}

