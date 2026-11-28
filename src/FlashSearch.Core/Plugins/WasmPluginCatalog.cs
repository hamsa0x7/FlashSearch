using System.Security;

namespace FlashSearch.Core.Plugins;

public sealed record WasmPluginDescriptor(string ManifestPath, WasmPluginManifest Manifest);

public sealed record WasmPluginDiscoveryIssue(string DirectoryPath, string Message);

public sealed record WasmPluginDiscoveryResult(
    IReadOnlyList<WasmPluginDescriptor> Plugins,
    IReadOnlyList<WasmPluginDiscoveryIssue> Issues);

/// <summary>
/// Discovers local Wasm plugins from the per-user plugin directory.
/// Invalid packages are reported individually so one bad plugin cannot hide valid ones.
/// </summary>
public sealed class WasmPluginCatalog
{
    public const int MaximumPlugins = 256;
    public const string ManifestFileName = "plugin.json";

    private readonly WasmPluginRuntime _runtime;

    public WasmPluginCatalog(WasmPluginRuntime? runtime = null)
    {
        _runtime = runtime ?? new WasmPluginRuntime();
    }

    public static string DefaultPluginDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FlashSearch", "Plugins");

    public WasmPluginDiscoveryResult DiscoverDefault() => Discover(DefaultPluginDirectory);

    public WasmPluginDiscoveryResult Discover(string pluginDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginDirectory);
        if (pluginDirectory.Length > PluginWorkerServer.MaximumPathCharacters || pluginDirectory.Contains('\0'))
        {
            throw new InvalidDataException("Plugin directory path is invalid or overlong.");
        }

        var root = Path.GetFullPath(pluginDirectory);
        if (!Directory.Exists(root))
        {
            return new WasmPluginDiscoveryResult([], []);
        }

        var rootAttributes = File.GetAttributes(root);
        if ((rootAttributes & FileAttributes.Directory) == 0 || (rootAttributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidDataException("The plugin directory must be a regular directory, not a reparse point.");
        }

        var plugins = new List<WasmPluginDescriptor>();
        var issues = new List<WasmPluginDiscoveryIssue>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var inspected = 0;

        foreach (var directory in Directory.EnumerateDirectories(root))
        {
            if (inspected++ >= MaximumPlugins)
            {
                issues.Add(new WasmPluginDiscoveryIssue(root,
                    $"Only the first {MaximumPlugins} plugin folders are inspected per scan."));
                break;
            }

            try
            {
                var attributes = File.GetAttributes(directory);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    throw new InvalidDataException("Plugin folders cannot be reparse points.");
                }

                var manifestPath = Path.Combine(directory, ManifestFileName);
                var manifest = _runtime.ReadManifest(manifestPath);
                if (!ids.Add(manifest.Id))
                {
                    throw new InvalidDataException($"Plugin id '{manifest.Id}' is already installed in another folder.");
                }

                plugins.Add(new WasmPluginDescriptor(manifestPath, manifest));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                SecurityException or InvalidDataException or System.Text.Json.JsonException)
            {
                issues.Add(new WasmPluginDiscoveryIssue(directory, exception.Message));
            }
        }

        plugins.Sort(static (left, right) => StringComparer.OrdinalIgnoreCase.Compare(left.Manifest.Name, right.Manifest.Name));
        issues.Sort(static (left, right) => StringComparer.OrdinalIgnoreCase.Compare(left.DirectoryPath, right.DirectoryPath));
        return new WasmPluginDiscoveryResult(plugins, issues);
    }
}
