using MC2CheckerGui.Models;
using MC2CheckerGui.Serialization;
using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace MC2CheckerGui.Services;

/// <summary>アプリケーション設定・タブセッション・保存結果・Telegram 設定の永続化管理（SourceGen JSON）。</summary>
public static class SettingsService
{
    public static readonly string ToolsDir = Path.Combine(AppContext.BaseDirectory, "tools");
    public static readonly string YamlCacheDir = Path.Combine(AppContext.BaseDirectory, "yaml");
    public static readonly string LogsDir = Path.Combine(AppContext.BaseDirectory, "logs");
    public static readonly string SettingsPath = Path.Combine(AppContext.BaseDirectory, "settings.json");
    public static readonly string TabsSessionPath = Path.Combine(AppContext.BaseDirectory, "tabs_session.json");
    public static readonly string TgConfigPath = Path.Combine(ToolsDir, "tg_config.json");

    public static int UiUpdateIntervalMs { get; set; } = 500;
    public static int MeasureTimeoutMs { get; set; } = 5000;
    public static int YellowThresholdMs { get; set; } = 400;
    public static int RedThresholdMs { get; set; } = 800;
    public static int ParallelConcurrency { get; set; } = 12;
    public static string MeasureIpMode { get; set; } = "IPV4";

    private static readonly UTF8Encoding Utf8NoBom = new(false);

    private static T? LoadJson<T>(string path, JsonTypeInfo<T> typeInfo) where T : class
    {
        try
        {
            if (!File.Exists(path)) return null;
            using var fs = File.OpenRead(path);
            return JsonSerializer.Deserialize(fs, typeInfo);
        }
        catch { return null; }
    }

    private static void SaveJson<T>(string path, T data, JsonTypeInfo<T> typeInfo)
    {
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(path, JsonSerializer.Serialize(data, typeInfo), Utf8NoBom);
        }
        catch { }
    }

    public static AppSettings? LoadAppSettings()
        => LoadJson(SettingsPath, AppJsonContext.Compact.AppSettings);

    public static void SaveAppSettings(AppSettings settings)
        => SaveJson(SettingsPath, settings, AppJsonContext.Pretty.AppSettings);

    public static TabsSessionData? LoadTabsSession()
        => LoadJson(TabsSessionPath, AppJsonContext.Compact.TabsSessionData);

    public static void SaveTabsSession(TabsSessionData session)
        => SaveJson(TabsSessionPath, session, AppJsonContext.Compact.TabsSessionData);

    public static void SaveResultFile(string filePath, SavedResultFile data)
    {
        data.Format = SavedResultFile.ExpectedFormat;
        data.Version = SavedResultFile.CurrentVersion;
        data.SavedAt = DateTime.Now;
        File.WriteAllText(filePath, JsonSerializer.Serialize(data, AppJsonContext.Pretty.SavedResultFile), Utf8NoBom);
    }

    public static bool TryLoadResultFile(string filePath, out SavedResultFile? result)
    {
        result = null;
        try
        {
            var text = File.ReadAllText(filePath, Encoding.UTF8);
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;

            if ((!doc.RootElement.TryGetProperty("Format", out var fmtProp) &&
                 !doc.RootElement.TryGetProperty("format", out fmtProp)) ||
                fmtProp.ValueKind != JsonValueKind.String ||
                !string.Equals(fmtProp.GetString(), SavedResultFile.ExpectedFormat, StringComparison.Ordinal))
                return false;

            if ((!doc.RootElement.TryGetProperty("Results", out var resProp) &&
                 !doc.RootElement.TryGetProperty("results", out resProp)) ||
                resProp.ValueKind != JsonValueKind.Array)
                return false;

            var parsed = JsonSerializer.Deserialize(text, AppJsonContext.Compact.SavedResultFile);
            if (parsed == null ||
                !string.Equals(parsed.Format, SavedResultFile.ExpectedFormat, StringComparison.Ordinal) ||
                parsed.Version < 1 ||
                parsed.Results == null ||
                parsed.Results.Any(r => r == null || r.Node == null || r.Status == null))
                return false;

            result = parsed;
            return true;
        }
        catch { return false; }
    }

    public static TelegramConfig? LoadTelegramConfig()
    {
        var saved = LoadJson(TgConfigPath, AppJsonContext.Compact.TelegramConfig);
        return saved != null &&
               !string.IsNullOrWhiteSpace(saved.ApiId) &&
               !string.IsNullOrWhiteSpace(saved.ApiHash) &&
               !string.IsNullOrWhiteSpace(saved.Phone)
            ? saved
            : null;
    }

    public static void SaveTelegramConfig(TelegramConfig config)
        => SaveJson(TgConfigPath, config, AppJsonContext.Pretty.TelegramConfig);

    public static string GetCachedYamlPath(string subUrl)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(subUrl.Trim()), hash);
        var hex = Convert.ToHexString(hash[..8]).ToLowerInvariant();
        return Path.Combine(YamlCacheDir, $"sub_{hex}.yaml");
    }
}

