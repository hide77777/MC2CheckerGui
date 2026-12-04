using System;
using System.Linq;
using System.Windows;

namespace MC2CheckerGui.Services
{
    public static class LocalizationService
    {
        private const string LangDictPrefix = "Resources/Strings.";

        /// <summary>
        /// 言語を切り替える（例: "en", "ja", "zh"）
        /// </summary>
        public static void SetLanguage(string langCode)
        {
            var mergedDicts = Application.Current.Resources.MergedDictionaries;

            // 既存の言語辞書（ベースとなる en 以外）を削除
            var oldDict = mergedDicts.FirstOrDefault(d =>
                d.Source != null &&
                d.Source.OriginalString.StartsWith(LangDictPrefix, StringComparison.OrdinalIgnoreCase) &&
                !d.Source.OriginalString.Equals("Resources/Strings.en.xaml", StringComparison.OrdinalIgnoreCase));

            if (oldDict != null)
            {
                mergedDicts.Remove(oldDict);
            }

            // 英語以外が指定された場合は上書き辞書を追加（後ろに追加すると優先される）
            if (!string.Equals(langCode, "en", StringComparison.OrdinalIgnoreCase))
            {
                var newDict = new ResourceDictionary
                {
                    Source = new Uri($"Resources/Strings.{langCode}.xaml", UriKind.Relative)
                };
                mergedDicts.Add(newDict);
            }
        }

        /// <summary>
        /// C# コードから現在の言語の文字列を取得する
        /// </summary>
        public static string Get(string key)
        {
            if (Application.Current.TryFindResource(key) is string text)
            {
                return text;
            }
            return $"[{key}]"; // キー未定義時の目印
        }

        /// <summary>
        /// 書式指定子（{0}, {1}...）付きの文字列を取得する
        /// </summary>
        public static string Format(string key, params object[] args)
        {
            return string.Format(Get(key), args);
        }
    }
}