using System.Text.Json;
using System.Text.Json.Serialization;

namespace TrafficScope.Core;

/// <summary>
/// Source-generated JSON metadata for the app's own files (settings, favourites, proxy backups) and for indenting
/// JSON in the inspector. Same output as the reflection serializer with default options, but safe when the
/// published app is trimmed.
/// </summary>
[JsonSerializable(typeof(AppSettings))]
[JsonSerializable(typeof(List<AppEntry>))]
[JsonSerializable(typeof(List<SystemProxy.MacProxy>))]
[JsonSerializable(typeof(Dictionary<string, string?>))]
[JsonSerializable(typeof(JsonElement))]
internal sealed partial class CoreJsonContext : JsonSerializerContext;

internal static class CoreJson
{
    /// <summary>Default options (PascalCase, compact).</summary>
    public static readonly CoreJsonContext Compact = new(new JsonSerializerOptions());
    /// <summary>Default options, indented.</summary>
    public static readonly CoreJsonContext Indented = new(new JsonSerializerOptions { WriteIndented = true });

    /// <summary>A JSON value written indented, exactly as <c>JsonSerializer.Serialize(element, new() { WriteIndented = true })</c>.</summary>
    public static string Indent(JsonElement element) => JsonSerializer.Serialize(element, Indented.JsonElement);
}
