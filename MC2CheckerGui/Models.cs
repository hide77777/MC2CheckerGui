using MC2CheckerGui.Services;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace MC2CheckerGui.Models;

/// <summary>変更通知の共通基底クラス。</summary>
public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    protected void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

/// <summary>Telegram API 接続設定。</summary>
public sealed record TelegramConfig(string ApiId, string ApiHash, string Phone);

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

/// <summary>サブスクリプションプロファイルカード用モデル。</summary>
public sealed class SubscriptionProfile : ObservableObject
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string Url { get; set; } = "";
    public List<string>? SelectedNodes { get; set; }

    private string _name = "Profile";
    public string Name { get => _name; set => SetField(ref _name, value); }

    private long _uploadBytes;
    public long UploadBytes
    {
        get => _uploadBytes;
        set { if (SetField(ref _uploadBytes, value)) NotifyUsageChanged(); }
    }

    private long _downloadBytes;
    public long DownloadBytes
    {
        get => _downloadBytes;
        set { if (SetField(ref _downloadBytes, value)) NotifyUsageChanged(); }
    }

    private long _totalBytes;
    public long TotalBytes
    {
        get => _totalBytes;
        set { if (SetField(ref _totalBytes, value)) NotifyUsageChanged(); }
    }

    private long _expireUnix;
    public long ExpireUnix
    {
        get => _expireUnix;
        set { if (SetField(ref _expireUnix, value)) OnPropertyChanged(nameof(ExpireText)); }
    }

    private DateTime? _lastUpdated;
    public DateTime? LastUpdated
    {
        get => _lastUpdated;
        set { if (SetField(ref _lastUpdated, value)) OnPropertyChanged(nameof(LastUpdatedText)); }
    }

    private bool _isSelected;
    [JsonIgnore]
    public bool IsSelected { get => _isSelected; set => SetField(ref _isSelected, value); }

    private bool _isUpdating;
    [JsonIgnore]
    public bool IsUpdating { get => _isUpdating; set => SetField(ref _isUpdating, value); }

    [JsonIgnore]
    public string TrafficText => TotalBytes > 0
        ? $"{FormatBytes(UploadBytes + DownloadBytes)} / {FormatBytes(TotalBytes)}"
        : "-";

    [JsonIgnore]
    public double UsagePercent => TotalBytes > 0
        ? Math.Clamp((double)(UploadBytes + DownloadBytes) / TotalBytes * 100.0, 0.0, 100.0)
        : 0.0;

    [JsonIgnore]
    public string ExpireText => ExpireUnix > 0
        ? DateTimeOffset.FromUnixTimeSeconds(ExpireUnix).ToLocalTime().ToString("yyyy-MM-dd")
        : "-";

    [JsonIgnore]
    public string LastUpdatedText => FormatRelativeTime(LastUpdated);

    public void RefreshRelativeTime() => OnPropertyChanged(nameof(LastUpdatedText));

    private void NotifyUsageChanged()
    {
        OnPropertyChanged(nameof(TrafficText));
        OnPropertyChanged(nameof(UsagePercent));
    }

    private static string FormatRelativeTime(DateTime? dt)
    {
        if (!dt.HasValue) return "";
        var diff = DateTime.Now - dt.Value;
        if (diff.TotalSeconds < 60) return LocalizationService.Get("Time_JustNow");
        if (diff.TotalMinutes < 60) return LocalizationService.Format("Time_MinutesAgoFmt", (int)diff.TotalMinutes);
        if (diff.TotalHours < 24) return LocalizationService.Format("Time_HoursAgoFmt", (int)diff.TotalHours);
        return LocalizationService.Format("Time_DaysAgoFmt", (int)diff.TotalDays);
    }

    private static string FormatBytes(long bytes)
    {
        const double tb = 1024.0 * 1024 * 1024 * 1024;
        const double gb = 1024.0 * 1024 * 1024;
        const double mb = 1024.0 * 1024;
        if (bytes >= tb) return $"{bytes / tb:F2}TB";
        if (bytes >= gb) return $"{bytes / gb:F0}GB";
        return $"{bytes / mb:F0}MB";
    }
}

/// <summary>選択対象ノード項目。</summary>
public sealed class NodeItem(int index, string name, bool isSelected) : ObservableObject
{
    private bool _isSelected = isSelected;
    private bool _hasIpv4;
    private bool _hasIpv6;

    public int Index { get; } = index;
    public string Name { get; } = name;
    public bool IsSelected { get => _isSelected; set => SetField(ref _isSelected, value); }
    public bool HasIpv4 { get => _hasIpv4; set => SetField(ref _hasIpv4, value); }
    public bool HasIpv6 { get => _hasIpv6; set => SetField(ref _hasIpv6, value); }
}

/// <summary>ルーター側プロキシグループ情報。</summary>
public sealed class RouterProxyGroupItem : ObservableObject
{
    private string _currentNode = "";

    public string GroupName { get; set; } = "";
    public string GroupType { get; set; } = "";
    public List<string> AllNodes { get; set; } = [];
    public bool IsSelectable => string.Equals(GroupType, "Selector", StringComparison.OrdinalIgnoreCase);
    public string CurrentNode { get => _currentNode; set => SetField(ref _currentNode, value); }
}

/// <summary>リアルタイム更新・JSON シリアライズ対応の測定結果モデル。</summary>
[method: JsonConstructor]
public sealed class MeasureResult(
    int Index,
    string Node,
    string Status,
    string RegionCode,
    string Ipv4,
    double? Ipv4LatencyMs,
    string Ipv6,
    double? Ipv6LatencyMs,
    double? AvgSpeed,
    double? PeakSpeed,
    double? TotalMb,
    string Detail,
    int SubOrder = 0) : ObservableObject
{
    private bool _isSelected = true;
    [JsonIgnore]
    public bool IsSelected { get => _isSelected; set => SetField(ref _isSelected, value); }

    [JsonIgnore]
    public bool IsPrimaryRow => SubOrder == 0;

    public int Index { get; set; } = Index;
    public int SubOrder { get; set; } = SubOrder;

    [JsonIgnore]
    public string IndexText => SubOrder == 0 ? Index.ToString() : "";

    private string _node = Node;
    public string Node { get => _node; set => SetField(ref _node, value); }

    private string _status = Status;
    public string Status
    {
        get => _status;
        set
        {
            if (SetField(ref _status, value))
                OnPropertyChanged(nameof(StatusKind));
        }
    }

    /// <summary>UI 色分け用の正規化ステータス種別（言語非依存）。</summary>
    [JsonIgnore]
    public string StatusKind => _status switch
    {
        "OK" or "CN" or "NG" or "DEAD" => _status,
        _ when _status == LocalizationService.Get("Status_Measuring") => "TESTING",
        _ => "OTHER"
    };

    private string _regionCode = RegionCode;
    public string RegionCode { get => _regionCode; set => SetField(ref _regionCode, value); }

    private string _ipv4 = Ipv4;
    public string Ipv4 { get => _ipv4; set => SetField(ref _ipv4, value); }

    private double? _ipv4LatencyMs = Ipv4LatencyMs;
    public double? Ipv4LatencyMs { get => _ipv4LatencyMs; set => SetField(ref _ipv4LatencyMs, value); }

    private string _ipv6 = Ipv6;
    public string Ipv6 { get => _ipv6; set => SetField(ref _ipv6, value); }

    private double? _ipv6LatencyMs = Ipv6LatencyMs;
    public double? Ipv6LatencyMs { get => _ipv6LatencyMs; set => SetField(ref _ipv6LatencyMs, value); }

    private double? _avgSpeed = AvgSpeed;
    public double? AvgSpeed { get => _avgSpeed; set => SetField(ref _avgSpeed, value); }

    private double? _peakSpeed = PeakSpeed;
    public double? PeakSpeed { get => _peakSpeed; set => SetField(ref _peakSpeed, value); }

    private double? _totalMb = TotalMb;
    public double? TotalMb { get => _totalMb; set => SetField(ref _totalMb, value); }

    private string _detail = Detail;
    public string Detail
    {
        get => _detail;
        set
        {
            if (SetField(ref _detail, value))
                OnPropertyChanged(nameof(IsCancelledRow));
        }
    }

    [JsonIgnore]
    public bool IsCancelledRow => _detail == LocalizationService.Get("Status_RowCancelled");
}

/// <summary>測定結果タブ 1 件分のコンテナ。</summary>
public sealed class ResultTabItem : ObservableObject
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];

    private string _title = "";
    public string Title
    {
        get => _title;
        set { if (SetField(ref _title, value)) OnPropertyChanged(nameof(ToolTipText)); }
    }

    private string _testModeTag = "";
    public string TestModeTag { get => _testModeTag; set => SetField(ref _testModeTag, value); }

    private string _targetUrl = "";
    public string TargetUrl
    {
        get => _targetUrl;
        set { if (SetField(ref _targetUrl, value)) OnPropertyChanged(nameof(ToolTipText)); }
    }

    private string _summary = "";
    public string Summary
    {
        get => _summary;
        set { if (SetField(ref _summary, value)) OnPropertyChanged(nameof(ToolTipText)); }
    }

    private DateTime _createdAt = DateTime.Now;
    public DateTime CreatedAt
    {
        get => _createdAt;
        set { if (SetField(ref _createdAt, value)) OnPropertyChanged(nameof(ToolTipText)); }
    }

    public bool IsDefaultEmpty { get; set; }
    public bool IsSaved { get; set; }
    public ObservableCollection<MeasureResult> Results { get; } = [];

    [JsonIgnore]
    public string ToolTipText
    {
        get
        {
            if (IsDefaultEmpty) return Title;
            var lines = new List<string>(4) { Title, $"{CreatedAt:yyyy-MM-dd HH:mm:ss}" };
            if (!string.IsNullOrWhiteSpace(TargetUrl)) lines.Add(TargetUrl);
            if (!string.IsNullOrWhiteSpace(Summary)) lines.Add(Summary);
            return string.Join(Environment.NewLine, lines);
        }
    }
}

/// <summary>JSON 保存・読み込み用の検証ヘッダー付きファイルモデル。</summary>
public sealed class SavedResultFile
{
    public const string ExpectedFormat = "MC2CheckerResult";
    public const int CurrentVersion = 1;

    public string Format { get; set; } = ExpectedFormat;
    public int Version { get; set; } = CurrentVersion;
    public string Title { get; set; } = "";
    public string TestModeTag { get; set; } = "";
    public string TargetUrl { get; set; } = "";
    public string Summary { get; set; } = "";
    public DateTime SavedAt { get; set; } = DateTime.Now;
    public List<MeasureResult> Results { get; set; } = [];
}

/// <summary>終了時・起動時のタブ状態復元用モデル。</summary>
public sealed class SavedTabState
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string TestModeTag { get; set; } = "";
    public string TargetUrl { get; set; } = "";
    public string Summary { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.Now;
    public bool IsDefaultEmpty { get; set; }
    public bool IsSaved { get; set; }
    public List<MeasureResult> Results { get; set; } = [];
}

/// <summary>全タブのセッション保存コンテナ。</summary>
public sealed class TabsSessionData
{
    public string? ActiveTabId { get; set; }
    public List<SavedTabState> Tabs { get; set; } = [];
}