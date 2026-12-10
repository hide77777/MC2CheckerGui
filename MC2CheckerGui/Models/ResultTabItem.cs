using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Text.Json.Serialization;

namespace MC2CheckerGui.Models;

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

    public string FilterText { get; set; } = "";
    public string ExcludeText { get; set; } = "";
    public string SpeedFilterKey { get; set; } = "AVG_SPEED";
    public string SpeedFilterMin { get; set; } = "";
    public string LatencyFilterKey { get; set; } = "IPV4_LATENCY";
    public string LatencyFilterMax { get; set; } = "";
    public int PaneIndex { get; set; } // 0 = 左ペイン, 1 = 右ペイン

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
    public string FilterText { get; set; } = "";
    public string ExcludeText { get; set; } = "";
    public string SpeedFilterKey { get; set; } = "AVG_SPEED";
    public string SpeedFilterMin { get; set; } = "";
    public string LatencyFilterKey { get; set; } = "IPV4_LATENCY";
    public string LatencyFilterMax { get; set; } = "";
    public int PaneIndex { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.Now;
    public bool IsDefaultEmpty { get; set; }
    public bool IsSaved { get; set; }
    public List<MeasureResult> Results { get; set; } = [];
}

/// <summary>全タブのセッション保存コンテナ。</summary>
public sealed class TabsSessionData
{
    public string? ActiveTabId { get; set; }
    public string? RightActiveTabId { get; set; }
    public bool IsSplitView { get; set; }
    public List<SavedTabState> Tabs { get; set; } = [];
}

