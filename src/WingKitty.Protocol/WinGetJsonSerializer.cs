using System.Text.Json;
using System.Text.Json.Serialization;
using WingKitty.Protocol.Models;

namespace WingKitty.Protocol;

/// <summary>
/// Source-generated System.Text.Json metadata for the native C++ <c>winget.exe</c> REST protocol:
/// PascalCase property names (default naming policy = null) and omission of null properties.
/// </summary>
[JsonSourceGenerationOptions(
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    PropertyNameCaseInsensitive = true,
    WriteIndented = false)]
[JsonSerializable(typeof(InformationResponse))]
[JsonSerializable(typeof(ManifestSearchRequest))]
[JsonSerializable(typeof(ManifestSearchResponse))]
[JsonSerializable(typeof(PackageManifestResponse))]
[JsonSerializable(typeof(PackageManifestData))]
[JsonSerializable(typeof(ManifestVersion))]
[JsonSerializable(typeof(WinGetError))]
[JsonSerializable(typeof(IReadOnlyList<WinGetError>))]
public sealed partial class WinGetJsonContext : JsonSerializerContext;

/// <summary>
/// Strict source-generated JSON serializer required by <c>winget.exe</c> REST clients.
/// </summary>
public static class WinGetJsonSerializer
{
    public static JsonSerializerOptions Options => WinGetJsonContext.Default.Options;

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);

    public static T? Deserialize<T>(string json) => JsonSerializer.Deserialize<T>(json, Options);
}
