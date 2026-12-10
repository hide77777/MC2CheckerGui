using MC2CheckerGui.Helpers;
using MC2CheckerGui.Services;
using System.Text.Json.Serialization;

namespace MC2CheckerGui.Models;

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
    int SubOrder = 0,
    double? StartupSec = null,
    string Ipv4Host = "-",
    string Ipv6Host = "-",
    double? TrafficMultiplierOverride = null) : ObservableObject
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
    public string Node
    {
        get => _node;
        set
        {
            if (SetField(ref _node, value))
            {
                OnPropertyChanged(nameof(TrafficMultiplier));
                OnPropertyChanged(nameof(TotalMbDisplay));
            }
        }
    }

    private double? _trafficMultiplierOverride = TrafficMultiplierOverride;
    public double? TrafficMultiplierOverride
    {
        get => _trafficMultiplierOverride;
        set
        {
            if (SetField(ref _trafficMultiplierOverride, value))
            {
                OnPropertyChanged(nameof(TrafficMultiplier));
                OnPropertyChanged(nameof(TotalMbDisplay));
            }
        }
    }

    [JsonIgnore]
    public double TrafficMultiplier => _trafficMultiplierOverride ?? RegionMatcher.GetTrafficMultiplier(_node);

    [JsonIgnore]
    public double? BilledTotalMb => _totalMb.HasValue ? _totalMb.Value * TrafficMultiplier : null;

    [JsonIgnore]
    public string TotalMbDisplay
    {
        get
        {
            if (!_totalMb.HasValue) return "-";
            double mult = TrafficMultiplier;
            return RegionMatcher.HasNonUnitMultiplier(mult)
                ? $"{_totalMb.Value:F1} MB ({_totalMb.Value * mult:F1} MB)"
                : $"{_totalMb.Value:F1} MB";
        }
    }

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

    private string _ipv4Host = Ipv4Host;
    public string Ipv4Host { get => _ipv4Host; set => SetField(ref _ipv4Host, value); }

    private double? _ipv4LatencyMs = Ipv4LatencyMs;
    public double? Ipv4LatencyMs { get => _ipv4LatencyMs; set => SetField(ref _ipv4LatencyMs, value); }

    private string _ipv6 = Ipv6;
    public string Ipv6 { get => _ipv6; set => SetField(ref _ipv6, value); }

    private string _ipv6Host = Ipv6Host;
    public string Ipv6Host { get => _ipv6Host; set => SetField(ref _ipv6Host, value); }

    private double? _ipv6LatencyMs = Ipv6LatencyMs;
    public double? Ipv6LatencyMs { get => _ipv6LatencyMs; set => SetField(ref _ipv6LatencyMs, value); }

    private double? _avgSpeed = AvgSpeed;
    public double? AvgSpeed { get => _avgSpeed; set => SetField(ref _avgSpeed, value); }

    private double? _peakSpeed = PeakSpeed;
    public double? PeakSpeed { get => _peakSpeed; set => SetField(ref _peakSpeed, value); }

    private double? _totalMb = TotalMb;
    public double? TotalMb
    {
        get => _totalMb;
        set
        {
            if (SetField(ref _totalMb, value))
                OnPropertyChanged(nameof(TotalMbDisplay));
        }
    }

    private double? _startupSec = StartupSec;
    public double? StartupSec { get => _startupSec; set => SetField(ref _startupSec, value); }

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

