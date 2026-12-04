using System;
using System.Collections.Generic;
using System.ComponentModel;

namespace MC2CheckerGui.Models;

public sealed record TelegramConfig(string ApiId, string ApiHash, string Phone);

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
    public double LeftPaneWidth { get; set; } = 0;
    public double RightPaneWidth { get; set; } = 0;

    public double MiddlePaneHeight { get; set; } = 0;
    public double BottomPaneHeight { get; set; } = 0;
    public double LogPaneHeight { get; set; } = 0;
    public string SelectedTestModeTag { get; set; } = "PING_204";
    public string CustomTargetUrl { get; set; } = "";
    public string NodeFilterText { get; set; } = "";
    public string NodeExcludeText { get; set; } = "";
    public string ResultFilterText { get; set; } = "";
    public string ResultExcludeText { get; set; } = "";
    public Dictionary<string, double> ResultColumnWidths { get; set; } = new();

    public string? TgApiId { get; set; }
    public string? TgApiHash { get; set; }
    public string? TgPhone { get; set; }
}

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

public sealed record MeasureResult(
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
    string Detail);