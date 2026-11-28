using System.Text.Json;
using Extism.Sdk;

namespace FlashSearch.Core.Plugins;

/// <summary>
/// Loads and calls one local WebAssembly plugin using the Extism runtime.
/// </summary>
public sealed class WasmPluginRuntime
{
    public const int MaximumManifestBytes = 65_536;
    public const int MaximumModuleBytes = 33_554_432;
    public const int MaximumInputCharacters = 262_144;
    public const int MaximumOutputCharacters = 262_144;
    public const int MaximumMemoryPages = 512;
    public const long MaximumFuel = 100_000;
    /// <summary>
    /// Wall-clock call deadline for plugin execution. Standardized to 1,500 milliseconds (1.5 seconds)
    /// to resolve the brief/runtime discrepancy (tasks.md:140).
    /// </summary>
    public static readonly TimeSpan MaximumCallDuration = TimeSpan.FromMilliseconds(1_500);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public WasmPluginManifest ReadManifest(string manifestPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(manifestPath);
        if (manifestPath.Length > PluginWorkerServer.MaximumPathCharacters || manifestPath.Contains('\0'))
        {
            throw new InvalidDataException("Plugin manifest path is invalid or overlong.");
        }

        var fullManifestPath = Path.GetFullPath(manifestPath);
        var manifestAttributes = File.GetAttributes(fullManifestPath);
        if ((manifestAttributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
        {
            throw new InvalidDataException("Plugin manifests must be regular files, not directories or reparse points.");
        }

        var manifestInfo = new FileInfo(fullManifestPath);
        if (manifestInfo.Length is <= 0 or > MaximumManifestBytes)
        {
            throw new InvalidDataException($"Plugin manifests must be between 1 and {MaximumManifestBytes:N0} bytes.");
        }

        var manifest = JsonSerializer.Deserialize<WasmPluginManifest>(File.ReadAllBytes(fullManifestPath), JsonOptions)
            ?? throw new InvalidDataException("Plugin manifest is empty.");
        ValidateManifest(manifest);

        var pluginDirectory = Path.GetDirectoryName(fullManifestPath)
            ?? throw new InvalidDataException("Plugin manifest must be inside a plugin directory.");
        var directoryAttributes = File.GetAttributes(pluginDirectory);
        if ((directoryAttributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidDataException("Plugin directories cannot be reparse points.");
        }

        if (!string.Equals(Path.GetFileName(manifest.Module), manifest.Module, StringComparison.Ordinal) ||
            !string.Equals(Path.GetExtension(manifest.Module), ".wasm", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Plugin modules must be .wasm files beside their manifest.");
        }

        var modulePath = Path.Combine(pluginDirectory, manifest.Module);
        var moduleAttributes = File.GetAttributes(modulePath);
        if ((moduleAttributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
        {
            throw new InvalidDataException("Plugin modules must be regular files, not directories or reparse points.");
        }

        var moduleInfo = new FileInfo(modulePath);
        if (moduleInfo.Length is <= 0 or > MaximumModuleBytes)
        {
            throw new InvalidDataException($"Plugin modules must be between 1 and {MaximumModuleBytes:N0} bytes.");
        }

        return manifest;
    }

    public async Task<string> InvokeAsync(
        string manifestPath,
        string exportId,
        string inputJson,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(exportId);
        ArgumentNullException.ThrowIfNull(inputJson);
        cancellationToken.ThrowIfCancellationRequested();
        if (inputJson.Length > MaximumInputCharacters)
        {
            throw new InvalidDataException($"Plugin input cannot exceed {MaximumInputCharacters:N0} characters.");
        }

        ValidateJson(inputJson, "Plugin input must be valid JSON.");
        var manifest = ReadManifest(manifestPath);
        var pluginExport = manifest.Exports.FirstOrDefault(export =>
            string.Equals(export.Id, exportId, StringComparison.Ordinal));
        if (pluginExport is null)
        {
            throw new InvalidDataException($"Plugin '{manifest.Id}' does not declare export '{exportId}'.");
        }

        var pluginDirectory = Path.GetDirectoryName(Path.GetFullPath(manifestPath))!;
        var wasmManifest = new Manifest(new PathWasmSource(Path.Combine(pluginDirectory, manifest.Module)))
        {
            AllowedHosts = new List<string>(),
            AllowedPaths = new Dictionary<string, string>(),
            MemoryOptions = new MemoryOptions
            {
                MaxPages = MaximumMemoryPages,
                MaxHttpResponseBytes = 0,
                MaxVarBytes = MaximumOutputCharacters
            },
            Timeout = MaximumCallDuration
        };

        using var plugin = new Plugin(wasmManifest, [], new PluginIntializationOptions
        {
            WithWasi = false,
            FuelLimit = MaximumFuel
        });
        var result = await Task.Run(
            () => plugin.Call(pluginExport.Function, inputJson, cancellationToken),
            CancellationToken.None).ConfigureAwait(false);
        if (result.Length > MaximumOutputCharacters)
        {
            throw new InvalidDataException($"Plugin output cannot exceed {MaximumOutputCharacters:N0} characters.");
        }

        ValidateJson(result, "Plugin returned invalid JSON.");
        return result;
    }

    private static void ValidateManifest(WasmPluginManifest manifest)
    {
        if (manifest.ApiVersion != 1)
        {
            throw new InvalidDataException($"Unsupported FlashSearch plugin API version '{manifest.ApiVersion}'.");
        }

        if (!IsValidIdentifier(manifest.Id, allowDot: true) || manifest.Id.Length > 128)
        {
            throw new InvalidDataException("Plugin id must use 1–128 lowercase ASCII letters, digits, dots, and hyphens.");
        }

        if (string.IsNullOrWhiteSpace(manifest.Name) || manifest.Name.Length > 128 ||
            string.IsNullOrWhiteSpace(manifest.Version) || manifest.Version.Length > 64 ||
            manifest.Description is null || manifest.Description.Length > 512)
        {
            throw new InvalidDataException("Plugin name, version, or description is invalid or too long.");
        }

        if (manifest.Exports is null || manifest.Exports.Length is 0 or > 32)
        {
            throw new InvalidDataException("A plugin must declare between 1 and 32 exports.");
        }

        var exportIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var export in manifest.Exports)
        {
            if (!IsValidIdentifier(export.Id, allowDot: false) || export.Id.Length > 128 ||
                !IsValidFunctionName(export.Function) ||
                export.Description is null || export.Description.Length > 512 ||
                !exportIds.Add(export.Id))
            {
                throw new InvalidDataException("Plugin export metadata is invalid or contains duplicate ids.");
            }
        }

        if (string.IsNullOrWhiteSpace(manifest.Module) || manifest.Module.Length > 255 || manifest.Module.Contains('\0'))
        {
            throw new InvalidDataException("Plugin module name is invalid or too long.");
        }
    }

    private static bool IsValidIdentifier(string value, bool allowDot)
    {
        if (string.IsNullOrEmpty(value) || !IsAsciiLowerOrDigit(value[0]) || !IsAsciiLowerOrDigit(value[^1]))
        {
            return false;
        }

        var previousSeparator = false;
        foreach (var character in value)
        {
            var separator = character == '-' || (allowDot && character == '.');
            if (!IsAsciiLowerOrDigit(character) && !separator || separator && previousSeparator)
            {
                return false;
            }

            previousSeparator = separator;
        }

        return true;
    }

    private static bool IsAsciiLowerOrDigit(char character)
        => character is >= 'a' and <= 'z' or >= '0' and <= '9';

    private static bool IsValidFunctionName(string value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 128 ||
            !(value[0] is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or '_'))
        {
            return false;
        }

        return value.All(character => character is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or
            >= '0' and <= '9' or '_' or '.' or '-');
    }

    private static void ValidateJson(string json, string errorMessage)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException(errorMessage, exception);
        }
    }
}
