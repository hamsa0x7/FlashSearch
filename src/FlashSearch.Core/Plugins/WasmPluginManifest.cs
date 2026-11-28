using System.Text.Json.Serialization;

namespace FlashSearch.Core.Plugins;

/// <summary>
/// Public manifest contract for a local FlashSearch WebAssembly plugin.
/// </summary>
public sealed record WasmPluginManifest
{
    [JsonPropertyName("apiVersion")]
    public int ApiVersion { get; init; }

    [JsonPropertyName("id")]
    public string Id { get; init; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; init; } = string.Empty;

    [JsonPropertyName("version")]
    public string Version { get; init; } = string.Empty;

    [JsonPropertyName("description")]
    public string Description { get; init; } = string.Empty;

    [JsonPropertyName("category")]
    public string? Category { get; init; }

    [JsonPropertyName("module")]
    public string Module { get; init; } = string.Empty;

    [JsonPropertyName("exports")]
    public WasmPluginExport[] Exports { get; init; } = [];
}

public sealed record WasmPluginExport
{
    [JsonPropertyName("id")]
    public string Id { get; init; } = string.Empty;

    [JsonPropertyName("function")]
    public string Function { get; init; } = string.Empty;

    [JsonPropertyName("description")]
    public string Description { get; init; } = string.Empty;
}
