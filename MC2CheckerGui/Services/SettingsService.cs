using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MC2CheckerGui.Models;

namespace MC2CheckerGui.Services;

/// <summary>アプリケーション設定・Telegram設定・YAMLキャッシュの永続化管理。</summary>
public static class SettingsService
{
    public static readonly string ToolsDir = Path.Combine(AppContext.BaseDirectory, "tools");
    public static readonly string YamlCacheDir = Path.Combine(AppContext.BaseDirectory, "yaml");
    public static readonly string SettingsPath = Path.Combine(AppContext.BaseDirectory, "settings.json");
    public static readonly string TgSessionPath = Path.Combine(ToolsDir, "tg_session.dat");
    public static readonly string TgConfigPath = Path.Combine(ToolsDir, "tg_config.json");

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    /// <summary>アプリ設定 JSON を読み込む。</summary>
    public static AppSettings? LoadAppSettings()
    {
        try
        {
            if (!File.Exists(SettingsPath)) return null;
            return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(SettingsPath, Encoding.UTF8));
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

    /// <summary>保存済みの Telegram 設定を読み込む。</summary>
    public static TelegramConfig? LoadTelegramConfig()
    {
        try
        {
            if (!File.Exists(TgConfigPath)) return null;
            var saved = JsonSerializer.Deserialize<TelegramConfig>(File.ReadAllText(TgConfigPath, Encoding.UTF8));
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