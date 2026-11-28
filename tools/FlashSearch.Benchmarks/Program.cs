using System.Diagnostics;
using System.Text.Json;
using FlashSearch.App;
using FlashSearch.Core.Interfaces;
using FlashSearch.Core.Models;
using FlashSearch.Core.Plugins;
using FlashSearch.Core.Services;

const int defaultFileCount = 10_000;
const int maximumFileCount = 2_000_000;
const int iterations = 12;

if (args is ["--plugin-worker", var pipeName])
{
    await PluginWorkerServer.RunAsync(pipeName);
    return;
}

if (args is ["--relevance"])
{
    var relevance = FlashSearch.Benchmarks.RelevanceBenchmark.Run();
    Console.WriteLine(JsonSerializer.Serialize(relevance, new JsonSerializerOptions { WriteIndented = true }));
    if (relevance.PassedCount != relevance.TotalCount)
    {
        Environment.ExitCode = 1;
    }
    return;
}

var options = ParseOptions(args, defaultFileCount, maximumFileCount);
var fileCount = options.FileCount;
var benchmarkRoot = Path.GetFullPath(Path.Combine(
    Directory.GetCurrentDirectory(), ".benchmarks",
    $"run-{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}"));
var indexedRoot = options.Dataset ?? Path.Combine(benchmarkRoot, "dataset");
Directory.CreateDirectory(benchmarkRoot);
if (options.Dataset is null)
{
    Directory.CreateDirectory(indexedRoot);
    GenerateDataset(indexedRoot, fileCount, options.MeasureContent);
}

var process = Process.GetCurrentProcess();
var workingSetBefore = process.WorkingSet64;
var engineOptions = new FileSystemSearchEngineOptions
{
    InitialRoots = [indexedRoot],
    LoadPersistedRoots = false,
    UseWindowsSearch = options.UseWindowsSearch,
    UseNtfsMft = options.UseMft,
    EnableWatchers = options.MeasureFilesystem,
    SnapshotPath = options.MeasureSnapshot ? Path.Combine(benchmarkRoot, "index.bin") : null
};
var engine = new FileSystemSearchEngine(engineOptions);
bool directoryWalkObserved = false;
bool watcherWalkObserved = false;
bool measuringWatcher = false;
engine.ProgressChanged += progress =>
{
    if (progress.RootPath == indexedRoot && !progress.IsComplete && progress.ErrorMessage is null)
    {
        if (measuringWatcher) watcherWalkObserved = true;
        else directoryWalkObserved = true;
    }
};

long indexingMilliseconds;
long workingSetAfterIndex;
long managedHeapAfterIndex;
try
{
    var indexing = Stopwatch.StartNew();
    await engine.InitializeAsync();
    indexing.Stop();
    indexingMilliseconds = indexing.ElapsedMilliseconds;
    long arenaCapacity = engine.ArenaCapacityBytes;
    process.Refresh();
    workingSetAfterIndex = process.WorkingSet64;
    managedHeapAfterIndex = GC.GetTotalMemory(forceFullCollection: true);

    _ = await engine.SearchAsync(new SearchQuery("report"));
    var broadQuery = await MeasureAsync(engine, new SearchQuery("report"), iterations);
    var preciseQuery = await MeasureAsync(engine, new SearchQuery("report 00000042"), iterations);
    QueryMeasurement? contentQuery = null;
    if (options.MeasureContent)
    {
        var query = new SearchQuery("content:uniquebenchmarkmarker");
        _ = await engine.SearchAsync(query);
        contentQuery = await MeasureAsync(engine, query, iterations);
        if (contentQuery.ResultCount != 1)
            throw new InvalidOperationException("Expected exactly one content match.");
    }
    FilesystemMeasurement? filesystem = null;
    if (options.MeasureFilesystem)
    {
        measuringWatcher = true;
        filesystem = await MeasureFilesystemAsync(engine, indexedRoot);
        filesystem = filesystem with { FullRootWalkObserved = watcherWalkObserved };
    }
    process.Refresh();

    var indexedItems = engine.IndexedItemCount;
    var workingSetAfterQueries = process.WorkingSet64;
    var heapAfterQueries = GC.GetTotalMemory(forceFullCollection: true);
    engine.Dispose();

    WorkerMeasurement? worker = null;
    if (options.WorkerExecutable is { } executable)
    {
        try
        {
            worker = await MeasureWorkerAsync(executable, benchmarkRoot);
        }
        catch (Exception exception) when (exception is TimeoutException or OperationCanceledException or
                                          InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
        {
            worker = new WorkerMeasurement([], [], WasmPluginRuntime.MaximumMemoryPages * 64 * 1024,
                WasmPluginRuntime.MaximumCallDuration.TotalMilliseconds, exception.Message, null);
        }
    }

    double[]? snapshotOpenAndFirstQueryMilliseconds = null;
    if (engineOptions.SnapshotPath is { } snapshot)
    {
        if (!File.Exists(snapshot)) throw new IOException("The cold run did not save an index snapshot.");
        snapshotOpenAndFirstQueryMilliseconds = new double[5];
        for (int trial = 0; trial < snapshotOpenAndFirstQueryMilliseconds.Length; trial++)
        {
            var timer = Stopwatch.StartNew();
            using var reopened = new FileSystemSearchEngine(engineOptions);
            reopened.ProgressChanged += progress =>
            {
                if (!progress.IsComplete)
                    throw new InvalidOperationException("Warm run attempted to scan the filesystem.");
            };
            await reopened.InitializeAsync();
            var matches = await reopened.SearchAsync(new SearchQuery("report"));
            timer.Stop();
            if (reopened.IndexedItemCount != indexedItems || matches.Count != broadQuery.ResultCount)
                throw new InvalidOperationException("Reopened index did not return the same count as the cold run.");
            snapshotOpenAndFirstQueryMilliseconds[trial] = timer.Elapsed.TotalMilliseconds;
        }
    }

    var report = new BenchmarkReport(
        DateTime.UtcNow,
        Environment.OSVersion.VersionString,
        Environment.ProcessorCount,
        options.UseWindowsSearch,
        fileCount,
        indexedItems,
        indexingMilliseconds,
        workingSetBefore,
        workingSetAfterIndex,
        managedHeapAfterIndex,
        workingSetAfterQueries,
        heapAfterQueries,
        broadQuery,
        preciseQuery,
        benchmarkRoot,
        indexedRoot,
        options.Dataset is not null,
        options.UseMft,
        directoryWalkObserved,
        snapshotOpenAndFirstQueryMilliseconds,
        contentQuery,
        arenaCapacity,
        filesystem,
        fileCount / Math.Max(indexingMilliseconds / 1000d, 0.001),
        worker);

    var json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
    var reportPath = Path.Combine(benchmarkRoot, "benchmark.json");
    await File.WriteAllTextAsync(reportPath, json);
    Console.WriteLine(json);
    Console.WriteLine($"Saved: {reportPath}");
}
finally
{
    engine.Dispose();
}

static (int FileCount, bool UseWindowsSearch, string? Dataset, bool UseMft, bool MeasureSnapshot, bool MeasureContent, bool MeasureFilesystem, string? WorkerExecutable)
    ParseOptions(string[] arguments, int defaultValue, int maximum)
{
    var fileCount = defaultValue;
    var fileCountProvided = false;
    var useWindowsSearch = false;
    string? dataset = null;
    var useMft = false;
    var measureSnapshot = false;
    var measureContent = false;
    var measureFilesystem = false;
    string? workerExecutable = null;
    for (var index = 0; index < arguments.Length; index++)
    {
        if (string.Equals(arguments[index], "--files", StringComparison.OrdinalIgnoreCase) &&
            index + 1 < arguments.Length && !fileCountProvided &&
            int.TryParse(arguments[index + 1], out var parsedFileCount) && parsedFileCount is >= 1 && parsedFileCount <= maximum)
        {
            fileCount = parsedFileCount;
            fileCountProvided = true;
            index++;
        }
        else if (string.Equals(arguments[index], "--windows-search", StringComparison.OrdinalIgnoreCase) && !useWindowsSearch)
        {
            useWindowsSearch = true;
        }
        else if (arguments[index] == "--dataset" && dataset is null && index + 1 < arguments.Length)
        {
            dataset = Path.GetFullPath(arguments[++index]);
            if (!Directory.Exists(dataset)) throw new DirectoryNotFoundException(dataset);
        }
        else if (arguments[index] == "--mft" && !useMft)
        {
            useMft = true;
        }
        else if (arguments[index] == "--snapshot" && !measureSnapshot)
        {
            measureSnapshot = true;
        }
        else if (arguments[index] == "--content" && !measureContent)
        {
            measureContent = true;
        }
        else if (arguments[index] == "--filesystem-checks" && !measureFilesystem)
        {
            measureFilesystem = true;
        }
        else if (arguments[index] == "--worker" && workerExecutable is null && index + 1 < arguments.Length)
        {
            string workerArgument = arguments[++index];
            workerExecutable = workerArgument == "headless" && Environment.ProcessPath is { } currentExecutable
                ? currentExecutable
                : Path.GetFullPath(workerArgument);
            if (!File.Exists(workerExecutable)) throw new FileNotFoundException("The worker executable was not found.", workerExecutable);
        }
        else
        {
            throw new ArgumentException($"Usage: FlashSearch.Benchmarks [--files 1..{maximum:N0}] [--dataset path] [--windows-search] [--mft] [--snapshot] [--content] [--filesystem-checks] [--worker path]");
        }
    }

    if (dataset is not null && !fileCountProvided)
        throw new ArgumentException("Supply --files with the known fixture count when reusing --dataset.");
    if (measureContent && (fileCount < 43 || fileCount > 10_000))
        throw new ArgumentException("--content requires a content fixture with 43 to 10,000 files.");
    if (measureFilesystem && (dataset is not null || measureSnapshot || useWindowsSearch))
        throw new ArgumentException("--filesystem-checks requires a new local fixture without --snapshot or --windows-search.");
    return (fileCount, useWindowsSearch, dataset, useMft, measureSnapshot, measureContent, measureFilesystem, workerExecutable);
}

static async Task<WorkerMeasurement> MeasureWorkerAsync(string executable, string root)
{
    var client = new PluginWorkerClient(executable);
    var source = Path.Combine(root, "worker-fixture.txt");
    await File.WriteAllTextAsync(source, "FlashSearch worker benchmark");
    var recovery = new double[5];
    var ready = new double[recovery.Length];
    for (int trial = 0; trial < recovery.Length; trial++)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            await client.RunAsync(new PluginWorkerRequest("archive", [Path.Combine(root, "absent-file")],
                Path.Combine(root, $"worker-failed-{trial}.zip")), cancellationToken: deadline.Token);
            throw new InvalidOperationException("An archive of a missing source unexpectedly succeeded.");
        }
        catch (PluginWorkerException)
        {
            // The failure originated inside the isolated worker.
        }

        string output = Path.Combine(root, $"worker-recovery-{trial}.zip");
        var timer = Stopwatch.StartNew();
        await client.RunAsync(new PluginWorkerRequest("archive", [source], output), cancellationToken: deadline.Token,
            onConnected: () => ready[trial] = timer.Elapsed.TotalMilliseconds);
        recovery[trial] = timer.Elapsed.TotalMilliseconds;
        using var zip = System.IO.Compression.ZipFile.OpenRead(output);
        if (zip.Entries.Count != 1 || zip.Entries[0].Name != Path.GetFileName(source))
            throw new InvalidOperationException("The worker did not recover with a valid ZIP archive.");
    }

    var loopFixture = Path.Combine("References", "extism-dotnet-sdk", "wasm", "loop.wasm");
    WasmMeasurement? wasm = null;
    if (File.Exists(loopFixture))
    {
        var plugin = Directory.CreateDirectory(Path.Combine(root, "wasm-probe")).FullName;
        File.Copy(loopFixture, Path.Combine(plugin, "loop.wasm"));
        File.Copy(Path.Combine("References", "extism-dotnet-sdk", "LICENSE"), Path.Combine(plugin, "LICENSE"));
        var manifest = Path.Combine(plugin, "manifest.json");
        await File.WriteAllTextAsync(manifest, JsonSerializer.Serialize(new WasmPluginManifest
        {
            ApiVersion = 1, Id = "benchmark-loop", Name = "Benchmark loop", Version = "1.0.0", Module = "loop.wasm",
            Exports = [new WasmPluginExport { Id = "loop", Function = "loop_forever" }]
        }));
        var durations = new List<double>();
        var failures = new List<string>();
        var breaker = new WasmPluginCircuitBreaker();
        for (int trial = 0; trial < 3; trial++)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var timer = Stopwatch.StartNew();
            try
            {
                await client.RunAsync(new PluginWorkerRequest("wasm-plugin", [], ManifestPath: manifest,
                    ExportId: "loop", InputJson: "{}"), cancellationToken: deadline.Token);
                failures.Add("The infinite loop unexpectedly returned successfully.");
            }
            catch (PluginWorkerException exception)
            {
                failures.Add(exception.Message);
                breaker.RecordFailure("benchmark-loop");
            }
            durations.Add(timer.Elapsed.TotalMilliseconds);
        }

        wasm = new WasmMeasurement(durations.ToArray(), failures.ToArray(), breaker.IsQuarantined("benchmark-loop"));
    }

    return new WorkerMeasurement(ready, recovery, WasmPluginRuntime.MaximumMemoryPages * 64 * 1024,
        WasmPluginRuntime.MaximumCallDuration.TotalMilliseconds, null, wasm);
}

static async Task<FilesystemMeasurement> MeasureFilesystemAsync(FileSystemSearchEngine engine, string root)
{
    string previewFile = Path.Combine(root, "preview-probe.txt");
    await File.WriteAllTextAsync(previewFile, new string('x', 4096));
    var previewTrials = new double[12];
    for (int trial = 0; trial < previewTrials.Length; trial++)
    {
        var previewTimer = Stopwatch.StartNew();
        var preview = await FileActionUtilities.ReadPreviewBytesAsync(previewFile, 1024 * 1024);
        previewTrials[trial] = previewTimer.Elapsed.TotalMilliseconds;
        if (preview.Bytes.Length != 4096 || preview.Truncated)
            throw new InvalidOperationException("Unexpected preview bytes.");
        // Opening with no share fails if the preview still holds a read handle.
        using var probe = File.Open(previewFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    const int fileCount = 1_000;
    var churnTimer = Stopwatch.StartNew();
    for (int index = 0; index < fileCount; index++)
    {
        var before = Path.Combine(root, $"watcher-probe-before-{index:D4}.txt");
        using (File.Create(before))
        {
        }
        File.Move(before, Path.Combine(root, $"watcher-probe-after-{index:D4}.txt"));
    }
    double churnMilliseconds = churnTimer.Elapsed.TotalMilliseconds;
    var settleTimer = Stopwatch.StartNew();
    int found = 0;
    int stale = 0;
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    while (!deadline.IsCancellationRequested)
    {
        found = (await engine.SearchAsync(new SearchQuery("watcher probe after", MaxResults: fileCount + 1))).Count;
        stale = (await engine.SearchAsync(new SearchQuery("watcher probe before", MaxResults: fileCount + 1))).Count;
        if (found == fileCount && stale == 0) break;
        await Task.Delay(20);
    }

    return new FilesystemMeasurement(fileCount * 2, churnMilliseconds, settleTimer.Elapsed.TotalMilliseconds,
        found, stale, false, previewTrials);
}

static void GenerateDataset(string root, int fileCount, bool withContent)
{
    const int filesPerDirectory = 1_000;
    for (var index = 0; index < fileCount; index++)
    {
        var directory = Path.Combine(root, $"batch-{index / filesPerDirectory:D4}");
        Directory.CreateDirectory(directory);
        string extension = withContent ? (index % 4) switch { 0 => ".txt", 1 => ".md", 2 => ".cs", _ => ".json" } : ".txt";
        var file = Path.Combine(directory, $"report-document-{index:D8}{extension}");
        using var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        if (withContent)
        {
            var line = "The quick brown fox jumps over the lazy dog.\r\n"u8;
            for (int row = 0; row < 85; row++) stream.Write(line);
            if (index == 42) stream.Write("UniqueBenchmarkMarker\r\n"u8);
        }
    }
}

static async Task<QueryMeasurement> MeasureAsync(FileSystemSearchEngine engine, SearchQuery query, int count)
{
    var milliseconds = new double[count];
    var results = 0;
    var providerCompleted = 0;
    var providerTimedOut = 0;
    var providerCancelled = 0;
    var providerResultCount = 0;
    var providerMilliseconds = new List<double>(count);
    for (var index = 0; index < count; index++)
    {
        var timer = Stopwatch.StartNew();
        var items = await engine.SearchAsync(query);
        timer.Stop();
        milliseconds[index] = timer.Elapsed.TotalMilliseconds;
        results = items.Count;

        if (engine.LastWindowsSearchMetrics is { } providerMetrics)
        {
            switch (providerMetrics.Outcome)
            {
                case SearchProviderOutcome.Completed:
                    providerCompleted++;
                    providerResultCount += providerMetrics.ResultCount;
                    break;
                case SearchProviderOutcome.TimedOut:
                    providerTimedOut++;
                    break;
                case SearchProviderOutcome.Cancelled:
                    providerCancelled++;
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(providerMetrics.Outcome));
            }

            providerMilliseconds.Add(providerMetrics.ElapsedMilliseconds);
        }
    }

    Array.Sort(milliseconds);
    providerMilliseconds.Sort();
    return new QueryMeasurement(
        query.RawQuery,
        count,
        results,
        milliseconds[0],
        milliseconds[milliseconds.Length / 2],
        milliseconds[Math.Clamp((int)Math.Ceiling(milliseconds.Length * 0.95) - 1, 0, milliseconds.Length - 1)],
        milliseconds[^1],
        providerCompleted,
        providerTimedOut,
        providerCancelled,
        providerResultCount,
        providerMilliseconds.Count == 0 ? 0 : providerMilliseconds[providerMilliseconds.Count / 2]);
}

internal sealed record BenchmarkReport(
    DateTime CapturedUtc,
    string OperatingSystem,
    int ProcessorCount,
    bool WindowsSearchEnabled,
    int GeneratedFiles,
    int IndexedItems,
    long IndexingMilliseconds,
    long WorkingSetBeforeBytes,
    long WorkingSetAfterIndexBytes,
    long ManagedHeapAfterIndexBytes,
    long WorkingSetAfterIndexAndQueriesBytes,
    long ManagedHeapAfterQueryBytes,
    QueryMeasurement BroadQuery,
    QueryMeasurement PreciseQuery,
    string OutputDirectory,
    string DatasetDirectory,
    bool DatasetReused,
    bool MftRequested,
    bool DirectoryWalkObserved,
    double[]? SnapshotOpenAndFirstQueryMilliseconds,
    QueryMeasurement? ContentQuery,
    long ArenaCapacityBytes,
    FilesystemMeasurement? Filesystem,
    double FilesPerSecond,
    WorkerMeasurement? Worker);

internal sealed record WorkerMeasurement(double[] RelaunchToConnectionMilliseconds,
    double[] RelaunchThroughArchiveMilliseconds, int ConfiguredWasmMemoryBytes,
    double ConfiguredWasmTimeoutMilliseconds, string? Error, WasmMeasurement? Wasm);

internal sealed record WasmMeasurement(double[] CallMilliseconds, string[] Outcomes, bool CoreBreakerQuarantined);

internal sealed record FilesystemMeasurement(
    int FileOperations,
    double ChurnMilliseconds,
    double SettleMilliseconds,
    int ExpectedPathsFound,
    int StalePathsFound,
    bool FullRootWalkObserved,
    double[] PreviewReadMilliseconds);

internal sealed record QueryMeasurement(
    string Query,
    int Iterations,
    int ResultCount,
    double MinimumMilliseconds,
    double MedianMilliseconds,
    double P95Milliseconds,
    double MaximumMilliseconds,
    int WindowsSearchCompletedCount,
    int WindowsSearchTimedOutCount,
    int WindowsSearchCancelledCount,
    int WindowsSearchResultCount,
    double WindowsSearchMedianMilliseconds);
