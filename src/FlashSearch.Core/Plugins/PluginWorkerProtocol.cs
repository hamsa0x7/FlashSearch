using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using FlashSearch.Core.Services;

namespace FlashSearch.Core.Plugins;

public sealed record PluginWorkerRequest(
    string Action,
    string[] Paths,
    string? Destination = null,
    string? Password = null,
    string? OAuthClientSecretsPath = null,
    int CompressionLevel = 6,
    string? ManifestPath = null,
    string? ExportId = null,
    string? InputJson = null);

public sealed record PluginWorkerMessage(
    string Type,
    double Progress = 0,
    string? Message = null,
    int CompletedFiles = 0,
    int TotalFiles = 0,
    long CompletedBytes = 0,
    long TotalBytes = 0);

public static class PluginWorkerServer
{
    public const int MaximumRequestCharacters = 1_048_576;
    public const int MaximumPaths = 4_096;
    public const int MaximumPathCharacters = 32_767;
    private const int MaximumPasswordCharacters = 1_024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static async Task RunAsync(string pipeName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pipeName);
        await using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(15_000, cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(pipe, leaveOpen: true);
        await using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };

        try
        {
            var requestJson = await ReadBoundedLineAsync(reader, MaximumRequestCharacters, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidDataException("Plugin worker did not receive an action request.");
            var request = JsonSerializer.Deserialize<PluginWorkerRequest>(requestJson, JsonOptions)
                ?? throw new InvalidDataException("Plugin worker action request was empty.");
            ValidateRequest(request);
            await ExecuteAsync(request, writer, cancellationToken).ConfigureAwait(false);
            await WriteMessageAsync(writer, new PluginWorkerMessage("completed", 100, "Action completed."), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await WriteMessageAsync(writer, new PluginWorkerMessage("canceled", Message: "Action canceled."), CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            await WriteMessageAsync(writer, new PluginWorkerMessage("failed", Message: exception.Message), CancellationToken.None)
                .ConfigureAwait(false);
        }
    }

    public static void ValidateRequest(PluginWorkerRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Action == "wasm-plugin")
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(request.ManifestPath);
            ArgumentException.ThrowIfNullOrWhiteSpace(request.ExportId);
            ArgumentNullException.ThrowIfNull(request.InputJson);
            if (request.ManifestPath.Length > MaximumPathCharacters || request.ManifestPath.Contains('\0'))
            {
                throw new InvalidDataException("Plugin manifest path is invalid or overlong.");
            }

            if (request.ExportId.Length > 128 || request.InputJson.Length > WasmPluginRuntime.MaximumInputCharacters)
            {
                throw new InvalidDataException("Plugin export id or input exceeds the supported size.");
            }

            if (request.Paths is { Length: > 0 })
            {
                throw new InvalidDataException("Wasm plugin requests cannot include filesystem paths.");
            }

            return;
        }

        if (request.Paths is null || request.Paths.Length == 0 || request.Paths.Length > MaximumPaths)
        {
            throw new InvalidDataException($"An action must include between 1 and {MaximumPaths:N0} paths.");
        }

        foreach (var path in request.Paths)
        {
            if (string.IsNullOrWhiteSpace(path) || path.Length > MaximumPathCharacters || path.Contains('\0'))
            {
                throw new InvalidDataException("An action contains an invalid or overlong path.");
            }
        }

        if (request.CompressionLevel is < 0 or > 9)
        {
            throw new InvalidDataException("Archive compression level must be between 0 and 9.");
        }

        if (request.Password?.Length > MaximumPasswordCharacters)
        {
            throw new InvalidDataException($"Archive passwords cannot exceed {MaximumPasswordCharacters:N0} characters.");
        }

        switch (request.Action)
        {
            case "archive":
                ArgumentException.ThrowIfNullOrWhiteSpace(request.Destination);
                if (request.Destination.Length > MaximumPathCharacters || request.Destination.Contains('\0'))
                {
                    throw new InvalidDataException("Archive destination is invalid or overlong.");
                }
                break;
            case "google-drive-upload":
                ArgumentException.ThrowIfNullOrWhiteSpace(request.OAuthClientSecretsPath);
                if (request.OAuthClientSecretsPath.Length > MaximumPathCharacters || request.OAuthClientSecretsPath.Contains('\0'))
                {
                    throw new InvalidDataException("OAuth client secrets path is invalid or overlong.");
                }
                break;
            case "wasm-plugin":
                break;
            default:
                throw new InvalidDataException($"Unknown plugin action '{request.Action}'.");
        }
    }

    private static async Task<string?> ReadBoundedLineAsync(TextReader reader, int maximumCharacters, CancellationToken cancellationToken)
    {
        var builder = new StringBuilder(Math.Min(maximumCharacters, 4096));
        var buffer = new char[4096];
        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return builder.Length == 0 ? null : builder.ToString();
            }

            var newlineIndex = Array.IndexOf(buffer, '\n', 0, read);
            var charactersToAppend = newlineIndex >= 0 ? newlineIndex : read;
            if (builder.Length + charactersToAppend > maximumCharacters)
            {
                throw new InvalidDataException("Plugin worker action request exceeded the maximum message size.");
            }

            builder.Append(buffer, 0, charactersToAppend);
            if (newlineIndex >= 0)
            {
                if (builder.Length > 0 && builder[^1] == '\r') builder.Length--;
                return builder.ToString();
            }
        }
    }

    private static async Task ExecuteAsync(PluginWorkerRequest request, StreamWriter writer, CancellationToken cancellationToken)
    {
        var progress = new SynchronousProgress<PluginWorkerMessage>(message => WriteMessage(writer, message));

        switch (request.Action)
        {
            case "archive":
                ArgumentException.ThrowIfNullOrWhiteSpace(request.Destination);
                var archiveProgress = new SynchronousProgress<ArchiveCreationProgress>(update =>
                {
                    progress.Report(new PluginWorkerMessage("progress", Message: "Creating ZIP archive.",
                        CompletedFiles: update.FilesAdded, TotalFiles: 0));
                });
                var archiveResult = await Task.Run(() => new ArchiveService().CreateZip(
                    request.Destination, request.Paths, request.Password, archiveProgress, cancellationToken, request.CompressionLevel), cancellationToken)
                    .ConfigureAwait(false);
                await WriteMessageAsync(writer, new PluginWorkerMessage("progress", 100,
                    $"Created archive with {archiveResult.FilesAdded:N0} files.", archiveResult.FilesAdded, archiveResult.FilesAdded), cancellationToken)
                    .ConfigureAwait(false);
                break;

            case "google-drive-upload":
                ArgumentException.ThrowIfNullOrWhiteSpace(request.OAuthClientSecretsPath);
                var files = await Task.Run(() => EnumerateFiles(request.Paths, cancellationToken).ToArray(), cancellationToken)
                    .ConfigureAwait(false);
                var driveProgress = new SynchronousProgress<DriveUploadProgress>(update =>
                {
                    var percentage = update.TotalBytes > 0
                        ? 100d * update.BytesUploaded / update.TotalBytes
                        : 100d * update.FilesUploaded / Math.Max(1, update.TotalFiles);
                    progress.Report(new PluginWorkerMessage("progress", percentage, "Uploading to Google Drive.",
                        update.FilesUploaded, update.TotalFiles, update.BytesUploaded, update.TotalBytes));
                });
                var driveResult = await new GoogleDriveUploadService().UploadAsync(
                    request.OAuthClientSecretsPath, files, driveProgress, cancellationToken).ConfigureAwait(false);
                await WriteMessageAsync(writer, new PluginWorkerMessage("progress", 100,
                    $"Uploaded {driveResult.FilesUploaded:N0} files to Google Drive.", driveResult.FilesUploaded, driveResult.FilesUploaded), cancellationToken)
                    .ConfigureAwait(false);
                break;

            case "wasm-plugin":
                var runtime = new WasmPluginRuntime();
                var pluginOutput = await runtime.InvokeAsync(
                    request.ManifestPath!, request.ExportId!, request.InputJson!, cancellationToken).ConfigureAwait(false);
                await WriteMessageAsync(writer, new PluginWorkerMessage("output", Message: pluginOutput), cancellationToken)
                    .ConfigureAwait(false);
                break;

            default:
                throw new InvalidDataException($"Unknown plugin action '{request.Action}'.");
        }
    }

    private static IEnumerable<DriveUploadFile> EnumerateFiles(IEnumerable<string> paths, CancellationToken cancellationToken)
    {
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var sourcePath in paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var root = Path.GetFullPath(sourcePath);
            var rootName = Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (string.IsNullOrWhiteSpace(rootName)) rootName = "Drive";
            rootName = MakeUniqueName(rootName, roots);
            FileAttributes rootAttributes;
            try { rootAttributes = File.GetAttributes(root); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException) { continue; }
            if ((rootAttributes & FileAttributes.ReparsePoint) != 0) continue;
            if ((rootAttributes & FileAttributes.Directory) == 0)
            {
                yield return new DriveUploadFile(root, rootName);
                continue;
            }

            var pending = new Stack<DirectoryCursor>();
            try
            {
                try { pending.Push(new DirectoryCursor(rootName, Directory.EnumerateFileSystemEntries(root).GetEnumerator())); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException) { continue; }
                while (pending.Count > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var cursor = pending.Peek();
                    bool hasNext;
                    try { hasNext = cursor.Entries.MoveNext(); }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                    {
                        pending.Pop().Dispose();
                        continue;
                    }
                    if (!hasNext)
                    {
                        pending.Pop().Dispose();
                        continue;
                    }

                    var current = cursor.Entries.Current;
                    var relative = Path.Combine(cursor.RelativePath, Path.GetFileName(current));
                    FileAttributes attributes;
                    try { attributes = File.GetAttributes(current); }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException) { continue; }
                    if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
                    if ((attributes & FileAttributes.Directory) == 0)
                    {
                        yield return new DriveUploadFile(current, relative);
                        continue;
                    }

                    try
                    {
                        pending.Push(new DirectoryCursor(relative, Directory.EnumerateFileSystemEntries(current).GetEnumerator()));
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
                }
            }
            finally
            {
                while (pending.Count > 0) pending.Pop().Dispose();
            }
        }
    }

    private static string MakeUniqueName(string name, HashSet<string> names)
    {
        if (names.Add(name)) return name;
        var stem = Path.GetFileNameWithoutExtension(name);
        var extension = Path.GetExtension(name);
        for (var index = 2; ; index++)
        {
            var candidate = $"{stem} ({index}){extension}";
            if (names.Add(candidate)) return candidate;
        }
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<StreamWriter, SemaphoreSlim> WriterGates = new();

    private static async Task WriteMessageAsync(StreamWriter writer, PluginWorkerMessage message, CancellationToken cancellationToken)
    {
        var gate = WriterGates.GetOrCreateValue(writer);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await writer.WriteLineAsync(JsonSerializer.Serialize(message, JsonOptions).AsMemory(), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private static void WriteMessage(StreamWriter writer, PluginWorkerMessage message)
    {
        var gate = WriterGates.GetOrCreateValue(writer);
        gate.Wait();
        try
        {
            writer.WriteLine(JsonSerializer.Serialize(message, JsonOptions));
        }
        finally
        {
            gate.Release();
        }
    }

    private sealed class SynchronousProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    private sealed class DirectoryCursor(string relativePath, IEnumerator<string> entries) : IDisposable
    {
        public string RelativePath { get; } = relativePath;
        public IEnumerator<string> Entries { get; } = entries;
        public void Dispose() => Entries.Dispose();
    }
}
