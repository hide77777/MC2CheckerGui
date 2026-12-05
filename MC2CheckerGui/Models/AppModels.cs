using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace MC2CheckerGui.Models;

/// <summary>Telegram API 接続設定。</summary>
public sealed record TelegramConfig(string ApiId, string ApiHash, string Phone);

/// <summary>アプリケーション永続化設定。</summary>
public sealed class AppSettings
{
    public List<SubscriptionProfile>? Profiles { get; set; }
    public string? ActiveProfileId { get; set; }
    public string? LastSubUrl { get; set; }
    public List<string>? SubUrlHistory { get; set; }
    public string? MihomoPath { get; set; }
    public string? YtDlpPath { get; set; }
    public string? DownloadProxy { get; set; }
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
    public double MiddlePaneHeight { get; set; }
    public double BottomPaneHeight { get; set; }
    public double LogPaneHeight { get; set; }
    public string SelectedTestModeTag { get; set; } = "PING_204";
    public string CustomTargetUrl { get; set; } = "";
    public string NodeFilterText { get; set; } = "";
    public string NodeExcludeText { get; set; } = "×2 ipv6";
    public string ResultFilterText { get; set; } = "";
    public string ResultExcludeText { get; set; } = "";
    public Dictionary<string, double> ResultColumnWidths { get; set; } = new();
    public int UiUpdateIntervalMs { get; set; } = 500;
    /// <summary>測定 IP モード: "IPV4", "IPV6", "DUAL"</summary>
    public string MeasureIpMode { get; set; } = "IPV4";
    public bool ShowSelectedNodesOnly { get; set; }
    public bool ShowIpv4BadgeOnly { get; set; }
    public bool ShowIpv6BadgeOnly { get; set; }
    public string? TgApiId { get; set; }
    public string? TgApiHash { get; set; }
    public string? TgPhone { get; set; }
}

/// <summary>Clash Verge 風カード表示用のサブスクリプションプロファイル。</summary>
public sealed class SubscriptionProfile : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        if (name != null) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }

    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string Url { get; set; } = "";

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
        set { if (SetField(ref _expireUnix, value)) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ExpireText))); }
    }

    private DateTime? _lastUpdated;
    public DateTime? LastUpdated
    {
        get => _lastUpdated;
        set
        {
            if (SetField(ref _lastUpdated, value))
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(LastUpdatedText)));
        }
    }

    private bool _isSelected;
    [JsonIgnore]
    public bool IsSelected
    {
        get => _isSelected;
        set => SetField(ref _isSelected, value);
    }

    /// <summary>このプロファイルで選択されていたノード名のリスト（null は未記憶＝初期全選択）。</summary>
    public List<string>? SelectedNodes { get; set; }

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

    public void RefreshRelativeTime()
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(LastUpdatedText)));

    private static string FormatRelativeTime(DateTime? dt)
    {
        if (!dt.HasValue) return "";
        var diff = DateTime.Now - dt.Value;
        if (diff.TotalSeconds < 60)
            return Services.LocalizationService.Get("Time_JustNow");
        if (diff.TotalMinutes < 60)
            return Services.LocalizationService.Format("Time_MinutesAgoFmt", (int)diff.TotalMinutes);
        if (diff.TotalHours < 24)
            return Services.LocalizationService.Format("Time_HoursAgoFmt", (int)diff.TotalHours);
        return Services.LocalizationService.Format("Time_DaysAgoFmt", (int)diff.TotalDays);
    }

    private void NotifyUsageChanged()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TrafficText)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(UsagePercent)));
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
public sealed class NodeItem : INotifyPropertyChanged
{
    private bool _isSelected;
    private bool _hasIpv4;
    private bool _hasIpv6;

    public bool HasIpv4
    {
        get => _hasIpv4;
        set
        {
            if (_hasIpv4 != value)
            {
                _hasIpv4 = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasIpv4)));
            }
        }
    }

    public bool HasIpv6
    {
        get => _hasIpv6;
        set
        {
            if (_hasIpv6 != value)
            {
                _hasIpv6 = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasIpv6)));
            }
        }
    }

    public NodeItem(int index, string name, bool isSelected)
    {
        Index = index;
        Name = name;
        _isSelected = isSelected;
    }

    public int Index { get; }
    public string Name { get; }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected != value)
            {
                _isSelected = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
            }
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>ルーター側プロキシグループ情報。</summary>
public sealed class RouterProxyGroupItem : INotifyPropertyChanged
{
    private string _currentNode = "";

    public string GroupName { get; set; } = "";
    public string GroupType { get; set; } = "";
    public List<string> AllNodes { get; set; } = new();
    public bool IsSelectable => string.Equals(GroupType, "Selector", StringComparison.OrdinalIgnoreCase);

    public string CurrentNode
    {
        get => _currentNode;
        set
        {
            if (_currentNode != value)
            {
                _currentNode = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CurrentNode)));
            }
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>リアルタイム更新・JSON シリアライズ対応の測定結果モデル。</summary>
public sealed class MeasureResult : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        if (name != null) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }

    private bool _isSelected = true;
    [JsonIgnore]
    public bool IsSelected { get => _isSelected; set => SetField(ref _isSelected, value); }

    [JsonIgnore]
    public bool IsPrimaryRow => SubOrder == 0;

    public int Index { get; set; }
    public int SubOrder { get; set; }

    [JsonIgnore]
    public string IndexText => SubOrder == 0 ? Index.ToString() : "";

    private string _node;
    public string Node { get => _node; set => SetField(ref _node, value); }

    private string _status;
    public string Status { get => _status; set => SetField(ref _status, value); }

    private string _regionCode;
    public string RegionCode { get => _regionCode; set => SetField(ref _regionCode, value); }

    private string _ipv4;
    public string Ipv4 { get => _ipv4; set => SetField(ref _ipv4, value); }

    private double? _ipv4LatencyMs;
    public double? Ipv4LatencyMs { get => _ipv4LatencyMs; set => SetField(ref _ipv4LatencyMs, value); }

    private string _ipv6;
    public string Ipv6 { get => _ipv6; set => SetField(ref _ipv6, value); }

    private double? _ipv6LatencyMs;
    public double? Ipv6LatencyMs { get => _ipv6LatencyMs; set => SetField(ref _ipv6LatencyMs, value); }

    private double? _avgSpeed;
    public double? AvgSpeed { get => _avgSpeed; set => SetField(ref _avgSpeed, value); }

    private double? _peakSpeed;
    public double? PeakSpeed { get => _peakSpeed; set => SetField(ref _peakSpeed, value); }

    private double? _totalMb;
    public double? TotalMb { get => _totalMb; set => SetField(ref _totalMb, value); }

    private string _detail;
    public string Detail { get => _detail; set => SetField(ref _detail, value); }

    [JsonConstructor]
    public MeasureResult(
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
        int SubOrder = 0)
    {
        this.Index = Index;
        _node = Node;
        _status = Status;
        _regionCode = RegionCode;
        _ipv4 = Ipv4;
        _ipv4LatencyMs = Ipv4LatencyMs;
        _ipv6 = Ipv6;
        _ipv6LatencyMs = Ipv6LatencyMs;
        _avgSpeed = AvgSpeed;
        _peakSpeed = PeakSpeed;
        _totalMb = TotalMb;
        _detail = Detail;
        this.SubOrder = SubOrder;
    }
}

/// <summary>Chrome 風タブ 1 件分の測定結果コンテナ。</summary>
public sealed class ResultTabItem : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        if (name != null) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }

    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];

    private string _title = "";
    public string Title
    {
        get => _title;
        set
        {
            if (SetField(ref _title, value))
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ToolTipText)));
        }
    }

    private string _testModeTag = "";
    public string TestModeTag { get => _testModeTag; set => SetField(ref _testModeTag, value); }

    private string _targetUrl = "";
    public string TargetUrl
    {
        get => _targetUrl;
        set
        {
            if (SetField(ref _targetUrl, value))
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ToolTipText)));
        }
    }

    private string _summary = "";
    public string Summary
    {
        get => _summary;
        set
        {
            if (SetField(ref _summary, value))
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ToolTipText)));
        }
    }

    private DateTime _createdAt = DateTime.Now;
    public DateTime CreatedAt
    {
        get => _createdAt;
        set
        {
            if (SetField(ref _createdAt, value))
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ToolTipText)));
        }
    }

    public bool IsDefaultEmpty { get; set; }
    public bool IsSaved { get; set; }

    public ObservableCollection<MeasureResult> Results { get; } = new();

    public string ToolTipText
    {
        get
        {
            var lines = new List<string> { Title };
            if (!IsDefaultEmpty)
            {
                lines.Add($"{CreatedAt:yyyy-MM-dd HH:mm:ss}");
                if (!string.IsNullOrWhiteSpace(TargetUrl)) lines.Add(TargetUrl);
                if (!string.IsNullOrWhiteSpace(Summary)) lines.Add(Summary);
            }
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
    public List<MeasureResult> Results { get; set; } = new();
}

/// <summary>アプリ終了時・次回起動時のタブ状態復元用モデル。</summary>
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
    public List<MeasureResult> Results { get; set; } = new();
}

/// <summary>全タブのセッション保存コンテナ。</summary>
public sealed class TabsSessionData
{
    public string? ActiveTabId { get; set; }
    public List<SavedTabState> Tabs { get; set; } = new();
}