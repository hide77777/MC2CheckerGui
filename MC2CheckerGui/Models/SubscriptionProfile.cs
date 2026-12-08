using MC2CheckerGui.Services;
using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace MC2CheckerGui.Models;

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

