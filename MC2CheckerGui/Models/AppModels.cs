using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace MC2CheckerGui.Models;

/// <summary>Telegram API 接続設定。</summary>
public sealed record TelegramConfig(string ApiId, string ApiHash, string Phone);

/// <summary>アプリケーション永続化設定。</summary>
public sealed class AppSettings
{
    public string? LastSubUrl { get; set; }
    public List<string>? SubUrlHistory { get; set; }
    public string? MihomoPath { get; set; }
    public string? YtDlpPath { get; set; }
    public string? DownloadProxy { get; set; }
    public string? RouterApiUrl { get; set; }
    public string? RouterSecret { get; set; }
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
    public string? TgApiId { get; set; }
    public string? TgApiHash { get; set; }
    public string? TgPhone { get; set; }
}

/// <summary>選択対象ノード項目。</summary>
public sealed class NodeItem : INotifyPropertyChanged
{
    private bool _isSelected;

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

/// <summary>リアルタイム更新対応の測定結果モデル。</summary>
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

    public int Index { get; }
    public int SubOrder { get; }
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