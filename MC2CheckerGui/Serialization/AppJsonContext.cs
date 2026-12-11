using MC2CheckerGui.Models;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MC2CheckerGui.Serialization;

/// <summary>リフレクションを排除し起動・シリアライズを高速化する JSON Source Generator コンテキスト。</summary>
[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(AppSettings))]
[JsonSerializable(typeof(TabsSessionData))]
[JsonSerializable(typeof(SavedResultFile))]
[JsonSerializable(typeof(TelegramConfig))]
[JsonSerializable(typeof(ToolsMetadataStore))]
[JsonSerializable(typeof(ProxySwitchPayload))]
[JsonSerializable(typeof(MC2CheckerGui.Models.ConnectionsResponse))]
internal sealed partial class AppJsonContext : JsonSerializerContext
{
    public static AppJsonContext Compact => Default;

    public static AppJsonContext Pretty { get; } = new(new JsonSerializerOptions
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    });
}

