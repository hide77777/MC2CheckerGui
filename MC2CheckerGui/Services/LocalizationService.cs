using System;
using System.Collections;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Windows;

namespace MC2CheckerGui.Services;

/// <summary>FrozenDictionary キャッシュを用いた高速多言語リソース取得サービス。</summary>
public static class LocalizationService
{
    private const string LangDictPrefix = "Resources/Strings.";
    private static FrozenDictionary<string, string> _cache = FrozenDictionary<string, string>.Empty;

    /// <summary>表示言語を切り替え、全キーをメモリキャッシュへ再構築する。</summary>
    public static void SetLanguage(string langCode)
    {
        if (string.IsNullOrWhiteSpace(langCode)) langCode = "ja";

        var mergedDicts = Application.Current.Resources.MergedDictionaries;
        for (int i = mergedDicts.Count - 1; i >= 0; i--)
        {
            var src = mergedDicts[i].Source;
            if (src != null && src.OriginalString.StartsWith(LangDictPrefix, StringComparison.OrdinalIgnoreCase))
            {
                mergedDicts.RemoveAt(i);
            }
        }

        var newDict = new ResourceDictionary
        {
            Source = new Uri($"{LangDictPrefix}{langCode}.xaml", UriKind.Relative)
        };
        mergedDicts.Add(newDict);
        RebuildCache(newDict);
    }

    /// <summary>現在読み込まれている言語辞書からキャッシュを初期化する。</summary>
    public static void EnsureCacheInitialized()
    {
        if (_cache.Count > 0 || Application.Current == null) return;
        foreach (var dict in Application.Current.Resources.MergedDictionaries)
        {
            if (dict.Source != null && dict.Source.OriginalString.StartsWith(LangDictPrefix, StringComparison.OrdinalIgnoreCase))
            {
                RebuildCache(dict);
                return;
            }
        }
    }

    /// <summary>指定キーのローカライズ文字列を O(1) で高速取得する。</summary>
    public static string Get(string key)
    {
        if (_cache.TryGetValue(key, out var cached))
            return cached;

        if (Application.Current?.TryFindResource(key) is string text)
            return text;

        return $"[{key}]";
    }

    /// <summary>書式指定子付きのローカライズ文字列を取得する。</summary>
    public static string Format(string key, params object[] args)
        => string.Format(Get(key), args);

    private static void RebuildCache(ResourceDictionary dict)
    {
        var map = new Dictionary<string, string>(dict.Count, StringComparer.Ordinal);
        foreach (DictionaryEntry entry in dict)
        {
            if (entry.Key is string k && entry.Value is string v)
                map[k] = v;
        }
        _cache = map.ToFrozenDictionary(StringComparer.Ordinal);
    }
}