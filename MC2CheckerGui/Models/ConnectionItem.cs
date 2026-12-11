using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace MC2CheckerGui.Models
{
    public sealed class ConnectionsResponse
    {
        [JsonPropertyName("downloadTotal")]
        public long DownloadTotal { get; set; }

        [JsonPropertyName("uploadTotal")]
        public long UploadTotal { get; set; }

        [JsonPropertyName("memory")]
        public long Memory { get; set; }

        [JsonPropertyName("connections")]
        public List<ConnectionItem> Connections { get; set; } = new();
    }

    public sealed class ConnectionItem : INotifyPropertyChanged
    {
        private double _downloadSpeedBps;
        private double _uploadSpeedBps;
        private long _download;
        private long _upload;
        private bool _isActive = true;

        private string _downloadSpeedText = "0 B/s";
        private string _uploadSpeedText = "0 B/s";
        private string _downloadTotalText = "0 B";
        private string _uploadTotalText = "0 B";
        private string _durationText = "0s";

        private string _hostDisplay = "";
        private string _ruleDisplay = "";
        private string _chainsDisplay = "";
        private string _outboundNodeDisplay = "";
        private string _sourceDisplay = "";
        private string _networkTypeDisplay = "";
        private string _processDisplay = "";
        private string _searchTarget = "";
        private int _sourcePortNum;
        private int _destPortNum;
        private bool _displayInitialized;

        public event PropertyChangedEventHandler? PropertyChanged;

        private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

        [JsonPropertyName("id")]
        public string Id { get; set; } = "";

        [JsonPropertyName("metadata")]
        public ConnectionMetadata Metadata { get; set; } = new();

        [JsonPropertyName("upload")]
        public long Upload
        {
            get => _upload;
            set => _upload = value;
        }

        [JsonPropertyName("download")]
        public long Download
        {
            get => _download;
            set => _download = value;
        }

        [JsonPropertyName("start")]
        public DateTimeOffset Start { get; set; }

        [JsonPropertyName("chains")]
        public List<string> Chains { get; set; } = new();

        [JsonPropertyName("rule")]
        public string Rule { get; set; } = "";

        [JsonPropertyName("rulePayload")]
        public string RulePayload { get; set; } = "";

        [JsonIgnore] public double DownloadSpeedBps => _downloadSpeedBps;
        [JsonIgnore] public double UploadSpeedBps => _uploadSpeedBps;
        [JsonIgnore] public bool IsActive => _isActive;
        [JsonIgnore] public string HostDisplay => _hostDisplay;
        [JsonIgnore] public string RuleDisplay => _ruleDisplay;
        [JsonIgnore] public string ChainsDisplay => _chainsDisplay;
        [JsonIgnore] public string SourceDisplay => _sourceDisplay;
        [JsonIgnore] public string NetworkTypeDisplay => _networkTypeDisplay;
        [JsonIgnore] public string TypeOnlyDisplay => Metadata.Type;
        [JsonIgnore] public string ProcessDisplay => _processDisplay;
        [JsonIgnore] public string RuleNameOnly => Rule;
        [JsonIgnore] public string OutboundNodeDisplay => _outboundNodeDisplay;
        [JsonIgnore] public string SourceIpOnly => string.IsNullOrWhiteSpace(Metadata.SourceIP) ? "Inner" : Metadata.SourceIP;
        [JsonIgnore] public string SourcePortOnly => Metadata.SourcePort;
        [JsonIgnore] public string SniffHostOnly => Metadata.Host;
        [JsonIgnore] public string DestinationIpOnly => Metadata.DestinationIP;
        [JsonIgnore] public string DestinationPortOnly => Metadata.DestinationPort;
        [JsonIgnore] public int SourcePortNum => _sourcePortNum;
        [JsonIgnore] public int DestPortNum => _destPortNum;
        [JsonIgnore] public string SearchTarget => _searchTarget;
        [JsonIgnore] public string DownloadSpeedText => _downloadSpeedText;
        [JsonIgnore] public string UploadSpeedText => _uploadSpeedText;
        [JsonIgnore] public string DownloadTotalText => _downloadTotalText;
        [JsonIgnore] public string UploadTotalText => _uploadTotalText;
        [JsonIgnore] public string DurationText => _durationText;

        /// <summary>新規アイテムの静的表示文字列・検索テキストをワーカースレッド上で一括構築する。</summary>
        public void InitializeStaticDisplay(double downSpeed, double upSpeed, DateTimeOffset now)
        {
            if (!_displayInitialized)
            {
                string host = !string.IsNullOrWhiteSpace(Metadata.Host)
                    ? Metadata.Host
                    : Metadata.DestinationIP;
                if (host.Contains(':') && !host.StartsWith('['))
                    host = $"[{host}]";
                _hostDisplay = string.IsNullOrWhiteSpace(Metadata.DestinationPort)
                    ? host
                    : $"{host}:{Metadata.DestinationPort}";

                string srcIp = string.IsNullOrWhiteSpace(Metadata.SourceIP) ? "Inner" : Metadata.SourceIP;
                _sourceDisplay = string.IsNullOrWhiteSpace(Metadata.SourcePort)
                    ? srcIp
                    : $"{srcIp}:{Metadata.SourcePort}";

                _networkTypeDisplay = string.IsNullOrWhiteSpace(Metadata.Type)
                    ? Metadata.Network.ToUpperInvariant()
                    : $"{Metadata.Network.ToUpperInvariant()} / {Metadata.Type}";

                _processDisplay = string.IsNullOrWhiteSpace(Metadata.ProcessPath)
                    ? ""
                    : Path.GetFileName(Metadata.ProcessPath);

                _sourcePortNum = int.TryParse(Metadata.SourcePort, out var sp) ? sp : 0;
                _destPortNum = int.TryParse(Metadata.DestinationPort, out var dp) ? dp : 0;

                RebuildRoutingStrings();
                _displayInitialized = true;
            }

            _downloadSpeedBps = downSpeed;
            _uploadSpeedBps = upSpeed;
            _downloadSpeedText = FormatBytesPerSec(downSpeed);
            _uploadSpeedText = FormatBytesPerSec(upSpeed);
            _downloadTotalText = FormatBytes(_download);
            _uploadTotalText = FormatBytes(_upload);
            _durationText = FormatDuration(now - Start);
            _isActive = true;
        }

        private void RebuildRoutingStrings()
        {
            _ruleDisplay = string.IsNullOrWhiteSpace(RulePayload)
                ? Rule
                : $"{Rule} ({RulePayload})";

            if (Chains.Count == 0)
            {
                _chainsDisplay = "";
                _outboundNodeDisplay = "";
            }
            else
            {
                _outboundNodeDisplay = Chains[0];
                if (Chains.Count == 1)
                {
                    _chainsDisplay = Chains[0];
                }
                else
                {
                    var reversed = new string[Chains.Count];
                    for (int i = 0; i < Chains.Count; i++)
                        reversed[i] = Chains[Chains.Count - 1 - i];
                    _chainsDisplay = string.Join(" ◎ ", reversed);
                }
            }

            RebuildSearchTarget();
        }

        private void RebuildSearchTarget()
        {
            _searchTarget = string.Join(' ', new[]
            {
                _hostDisplay,
                _ruleDisplay,
                _chainsDisplay,
                _downloadSpeedText,
                _uploadSpeedText,
                _downloadTotalText,
                _uploadTotalText,
                _durationText,
                _networkTypeDisplay,
                Metadata.Type,
                _processDisplay,
                Metadata.ProcessPath,
                Rule,
                _outboundNodeDisplay,
                _sourceDisplay,
                Metadata.Host,
                Metadata.DestinationIP,
                Metadata.DestinationPort
            });
        }

        /// <summary>UI スレッド上で、実際に表示文字列が変わった項目だけ変更通知を発火する。</summary>
        public void ApplyLiveUpdate(
            long download,
            long upload,
            double downSpeed,
            double upSpeed,
            bool isActive,
            DateTimeOffset now,
            bool notifyUi)
        {
            _isActive = isActive;

            if (_download != download)
            {
                _download = download;
                string txt = FormatBytes(download);
                if (!string.Equals(_downloadTotalText, txt, StringComparison.Ordinal))
                {
                    _downloadTotalText = txt;
                    if (notifyUi) OnPropertyChanged(nameof(DownloadTotalText));
                }
            }

            if (_upload != upload)
            {
                _upload = upload;
                string txt = FormatBytes(upload);
                if (!string.Equals(_uploadTotalText, txt, StringComparison.Ordinal))
                {
                    _uploadTotalText = txt;
                    if (notifyUi) OnPropertyChanged(nameof(UploadTotalText));
                }
            }

            _downloadSpeedBps = downSpeed;
            string dlSpd = FormatBytesPerSec(downSpeed);
            if (!string.Equals(_downloadSpeedText, dlSpd, StringComparison.Ordinal))
            {
                _downloadSpeedText = dlSpd;
                if (notifyUi) OnPropertyChanged(nameof(DownloadSpeedText));
            }

            _uploadSpeedBps = upSpeed;
            string ulSpd = FormatBytesPerSec(upSpeed);
            if (!string.Equals(_uploadSpeedText, ulSpd, StringComparison.Ordinal))
            {
                _uploadSpeedText = ulSpd;
                if (notifyUi) OnPropertyChanged(nameof(UploadSpeedText));
            }

            if (isActive)
            {
                string dur = FormatDuration(now - Start);
                if (!string.Equals(_durationText, dur, StringComparison.Ordinal))
                {
                    _durationText = dur;
                    if (notifyUi) OnPropertyChanged(nameof(DurationText));
                }
            }

            RebuildSearchTarget();
        }

        public string ToTsvLine() => string.Join('\t', new[]
        {
            _hostDisplay,
            _ruleDisplay,
            _chainsDisplay,
            _downloadSpeedText,
            _uploadSpeedText,
            _downloadTotalText,
            _uploadTotalText,
            _sourceDisplay,
            _networkTypeDisplay,
            _durationText
        });

        public static string FormatDuration(TimeSpan span)
        {
            if (span.TotalHours >= 1) return $"{(int)span.TotalHours}h {span.Minutes}m";
            if (span.TotalMinutes >= 1) return $"{span.Minutes}m {span.Seconds}s";
            return $"{Math.Max(0, (int)span.TotalSeconds)}s";
        }

        public static string FormatBytes(long bytes)
        {
            string[] units = { "B", "KB", "MB", "GB", "TB" };
            double val = Math.Max(0, bytes);
            int idx = 0;
            while (val >= 1024 && idx < units.Length - 1)
            {
                val /= 1024;
                idx++;
            }
            return idx == 0 ? $"{val:0} {units[idx]}" : $"{val:0.0} {units[idx]}";
        }

        public static string FormatBytesPerSec(double bps)
        {
            if (bps <= 0) return "0 B/s";
            string[] units = { "B/s", "KB/s", "MB/s", "GB/s" };
            double val = bps;
            int idx = 0;
            while (val >= 1024 && idx < units.Length - 1)
            {
                val /= 1024;
                idx++;
            }
            return idx == 0 ? $"{val:0} {units[idx]}" : $"{val:0.0} {units[idx]}";
        }
    }

    public sealed class ConnectionMetadata
    {
        [JsonPropertyName("network")] public string Network { get; set; } = "";
        [JsonPropertyName("type")] public string Type { get; set; } = "";
        [JsonPropertyName("sourceIP")] public string SourceIP { get; set; } = "";
        [JsonPropertyName("destinationIP")] public string DestinationIP { get; set; } = "";
        [JsonPropertyName("sourcePort")] public string SourcePort { get; set; } = "";
        [JsonPropertyName("destinationPort")] public string DestinationPort { get; set; } = "";
        [JsonPropertyName("host")] public string Host { get; set; } = "";
        [JsonPropertyName("processPath")] public string ProcessPath { get; set; } = "";
    }
}