using MC2CheckerGui.Models;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MC2CheckerGui.Services;

/// <summary>アプリケーション設定・Telegram設定・YAMLキャッシュ・タブ結果・日別ログの永続化管理。</summary>
public static class SettingsService
{
    public static readonly string ToolsDir = Path.Combine(AppContext.BaseDirectory, "tools");
    public static readonly string YamlCacheDir = Path.Combine(AppContext.BaseDirectory, "yaml");
    public static readonly string LogsDir = Path.Combine(AppContext.BaseDirectory, "logs");
    public static readonly string SettingsPath = Path.Combine(AppContext.BaseDirectory, "settings.json");
    public static readonly string TabsSessionPath = Path.Combine(AppContext.BaseDirectory, "tabs_session.json");
    public static readonly string TgSessionPath = Path.Combine(ToolsDir, "tg_session.dat");
    public static readonly string TgConfigPath = Path.Combine(ToolsDir, "tg_config.json");

    /// <summary>UI のリアルタイム数値更新間隔（ミリ秒）。全測定・ダウンロード進捗から参照される。</summary>
    public static int UiUpdateIntervalMs { get; set; } = 500;

    public static int MeasureTimeoutMs { get; set; } = 5000;
    public static int YellowThresholdMs { get; set; } = 400;
    public static int RedThresholdMs { get; set; } = 800;

    /// <summary>測定 IP モード（"IPV4" / "IPV6" / "DUAL"）。全測定処理から参照される。</summary>
    public static string MeasureIpMode { get; set; } = "IPV4";

    public const int LogRetentionDays = 30;

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly JsonSerializerOptions CompactJsonOptions = new() { WriteIndented = false };
    private static readonly JsonSerializerOptions ReadJsonOptions = new() { PropertyNameCaseInsensitive = true };
    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private static readonly object LogLock = new();

    /// <summary>アプリ設定 JSON を読み込む。</summary>
    public static AppSettings? LoadAppSettings()
    {
        try
        {
            if (!File.Exists(SettingsPath)) return null;
            return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(SettingsPath, Encoding.UTF8), ReadJsonOptions);
        }
        catch { return null; }
    }

    /// <summary>アプリ設定 JSON を保存する。</summary>
    public static void SaveAppSettings(AppSettings settings)
    {
        try
        {
            var json = JsonSerializer.Serialize(settings, JsonOptions);
            File.WriteAllText(SettingsPath, json, Utf8NoBom);
        }
        catch { }
    }

    /// <summary>記憶済みの測定結果タブセッションを読み込む。</summary>
    public static TabsSessionData? LoadTabsSession()
    {
        try
        {
            if (!File.Exists(TabsSessionPath)) return null;
            return JsonSerializer.Deserialize<TabsSessionData>(File.ReadAllText(TabsSessionPath, Encoding.UTF8), ReadJsonOptions);
        }
        catch { return null; }
    }

    /// <summary>現在の測定結果タブセッションを自動保存する。</summary>
    public static void SaveTabsSession(TabsSessionData session)
    {
        try
        {
            var json = JsonSerializer.Serialize(session, CompactJsonOptions);
            File.WriteAllText(TabsSessionPath, json, Utf8NoBom);
        }
        catch { }
    }

    /// <summary>単一タブの測定結果をフォーマット識別子付き JSON ファイルとして保存する。</summary>
    public static void SaveResultFile(string filePath, SavedResultFile data)
    {
        data.Format = SavedResultFile.ExpectedFormat;
        data.Version = SavedResultFile.CurrentVersion;
        data.SavedAt = DateTime.Now;
        var json = JsonSerializer.Serialize(data, JsonOptions);
        File.WriteAllText(filePath, json, Utf8NoBom);
    }

    /// <summary>JSON ファイルが正しい MC2Checker 結果フォーマットか検証して読み込む。</summary>
    public static bool TryLoadResultFile(string filePath, out SavedResultFile? result)
    {
        result = null;
        try
        {
            var text = File.ReadAllText(filePath, Encoding.UTF8);
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;

            if (!doc.RootElement.TryGetProperty("Format", out var fmtProp) &&
                !doc.RootElement.TryGetProperty("format", out fmtProp))
                return false;

            if (fmtProp.ValueKind != JsonValueKind.String ||
                !string.Equals(fmtProp.GetString(), SavedResultFile.ExpectedFormat, StringComparison.Ordinal))
                return false;

            if (!doc.RootElement.TryGetProperty("Results", out var resProp) &&
                !doc.RootElement.TryGetProperty("results", out resProp))
                return false;

            if (resProp.ValueKind != JsonValueKind.Array) return false;

            var parsed = JsonSerializer.Deserialize<SavedResultFile>(text, ReadJsonOptions);
            if (parsed == null ||
                !string.Equals(parsed.Format, SavedResultFile.ExpectedFormat, StringComparison.Ordinal) ||
                parsed.Version < 1 ||
                parsed.Results == null)
                return false;

            if (parsed.Results.Any(r => r == null || r.Node == null || r.Status == null))
                return false;

            result = parsed;
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>30日を超えた日別ログファイルを削除し、残りのログファイルを日付昇順で結合して返す。</summary>
    public static string CleanupAndLoadAllLogs(int retentionDays = LogRetentionDays)
    {
        lock (LogLock)
        {
            try
            {
                if (!Directory.Exists(LogsDir)) return string.Empty;

                var cutoffDate = DateTime.Today.AddDays(-retentionDays);
                var validFiles = new List<(DateTime Date, string Path)>();

                foreach (var file in Directory.GetFiles(LogsDir, "*.log"))
                {
                    var name = Path.GetFileNameWithoutExtension(file);
                    if (DateTime.TryParseExact(name, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var fileDate))
                    {
                        if (fileDate.Date < cutoffDate)
                        {
                            try { File.Delete(file); } catch { }
                        }
                        else
                        {
                            validFiles.Add((fileDate.Date, file));
                        }
                    }
                }

                if (validFiles.Count == 0) return string.Empty;

                var sb = new StringBuilder();
                foreach (var (_, path) in validFiles.OrderBy(x => x.Date))
                {
                    try
                    {
                        var content = File.ReadAllText(path, Encoding.UTF8);
                        if (string.IsNullOrEmpty(content)) continue;
                        sb.Append(content);
                        if (!content.EndsWith('\n'))
                            sb.AppendLine();
                    }
                    catch { }
                }

                return sb.ToString();
            }
            catch
            {
                return string.Empty;
            }
        }
    }

    /// <summary>当日日付 (yyyy-MM-dd.log) のログファイルへ1行追記する。</summary>
    public static void AppendDailyLogLine(string line)
    {
        lock (LogLock)
        {
            try
            {
                Directory.CreateDirectory(LogsDir);
                var filePath = Path.Combine(LogsDir, $"{DateTime.Now:yyyy-MM-dd}.log");
                File.AppendAllText(filePath, line + Environment.NewLine, Utf8NoBom);
            }
            catch { }
        }
    }

    /// <summary>当日のログファイル末尾行のサフィックスを更新する（進捗表示の確定用）。</summary>
    public static void ReplaceLastDailyLogLine(string updatedLine)
    {
        lock (LogLock)
        {
            try
            {
                var filePath = Path.Combine(LogsDir, $"{DateTime.Now:yyyy-MM-dd}.log");
                if (!File.Exists(filePath)) return;

                var lines = File.ReadAllLines(filePath, Encoding.UTF8).ToList();
                if (lines.Count > 0)
                {
                    lines[^1] = updatedLine;
                    File.WriteAllLines(filePath, lines, Utf8NoBom);
                }
            }
            catch { }
        }
    }

    /// <summary>保存されているすべてのログファイルを削除する。</summary>
    public static void DeleteAllLogFiles()
    {
        lock (LogLock)
        {
            try
            {
                if (!Directory.Exists(LogsDir)) return;
                foreach (var file in Directory.GetFiles(LogsDir, "*.log"))
                {
                    try { File.Delete(file); } catch { }
                }
            }
            catch { }
        }
    }

    /// <summary>保存済みの Telegram 設定を読み込む。</summary>
    public static TelegramConfig? LoadTelegramConfig()
    {
        try
        {
            if (!File.Exists(TgConfigPath)) return null;
            var saved = JsonSerializer.Deserialize<TelegramConfig>(File.ReadAllText(TgConfigPath, Encoding.UTF8), ReadJsonOptions);
            if (saved != null &&
                !string.IsNullOrWhiteSpace(saved.ApiId) &&
                !string.IsNullOrWhiteSpace(saved.ApiHash) &&
                !string.IsNullOrWhiteSpace(saved.Phone))
            {
                return saved;
            }
        }
        catch { }
        return null;
    }

    /// <summary>Telegram 設定を保存する。</summary>
    public static void SaveTelegramConfig(TelegramConfig config)
    {
        Directory.CreateDirectory(ToolsDir);
        var json = JsonSerializer.Serialize(config, JsonOptions);
        File.WriteAllText(TgConfigPath, json, Utf8NoBom);
    }

    /// <summary>サブスク URL に対応するローカルキャッシュ YAML パスを生成する。</summary>
    public static string GetCachedYamlPath(string subUrl)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(subUrl.Trim()), hash);
        var hex = Convert.ToHexString(hash[..8]).ToLowerInvariant();
        return Path.Combine(YamlCacheDir, $"sub_{hex}.yaml");
    }
}