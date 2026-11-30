using System;
using System.Collections.Generic;
using System.Data.OleDb;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FlashSearch.Core.Interfaces;
using FlashSearch.Core.Models;

namespace FlashSearch.Core.Services;

public sealed class FileSystemSearchEngine : IFolderSearchEngine, IDisposable
{
    private static readonly TimeSpan WindowsSearchProviderBudget = TimeSpan.FromMilliseconds(25);
    private const int FileAttributeRecallOnOpen = 0x00040000;
    private const int FileAttributeRecallOnDataAccess = 0x00400000;

    private static readonly HashSet<string> DocumentExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".doc", ".docx", ".pdf", ".ppt", ".pptx", ".rtf", ".txt", ".xls", ".xlsx", ".odt", ".ods"
    };

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".bmp", ".gif", ".heic", ".jpeg", ".jpg", ".png", ".svg", ".tif", ".tiff", ".webp"
    };

    private static readonly HashSet<string> CodeExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".c", ".cpp", ".cs", ".css", ".go", ".html", ".java", ".js", ".json", ".md", ".py", ".rs", ".sql", ".ts", ".tsx", ".xml", ".yaml", ".yml"
    };

    private static readonly HashSet<string> ArchiveExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".7z", ".bz2", ".gz", ".rar", ".tar", ".zip"
    };

    private readonly object _sync = new();
    private readonly SemaphoreSlim _indexLock = new(1, 1);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Dictionary<string, VolumeArenaState> _volumes = new(StringComparer.OrdinalIgnoreCase);
    private readonly AclSecurityChecker _aclChecker = new();
    private readonly List<IndexedSearchEntry> _cachedItems = new();
    private readonly List<string> _indexedRoots = new();
    private readonly List<string> _additionalRoots = new();
    private readonly List<string> _excludedPaths = new();
    private readonly HashSet<string> _removedDefaultRoots = new(StringComparer.OrdinalIgnoreCase);
    private readonly WindowsSearchIndexProvider _windowsSearchProvider = new();
    private readonly NtfsMftIndexProvider _mftIndexProvider = new();
    private readonly Dictionary<string, NtfsMftIndexProvider.LiveUsnVolumeSession> _liveUsnSessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, FileSystemWatcher> _watchers = new(StringComparer.OrdinalIgnoreCase);
    private Task? _liveUsnPollingTask;
    private int _liveUsnPollingStarted;
    private readonly Dictionary<string, string> _monitoringErrors = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _changeSync = new();
    private readonly Dictionary<string, Dictionary<string, PendingChange>> _pendingChanges = new(StringComparer.OrdinalIgnoreCase);
    private readonly FileSystemSearchEngineOptions _options;
    private readonly string? _snapshotPath;
    private readonly string? _indexDirectory;
    private Dictionary<string, string[]>? _startupPendingDirectories;
    private long _lastStartupCheckpoint;
    private readonly string? _frecencyPath;
    private readonly Dictionary<string, int> _launchCounts = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _settingsPath = FlashSearchPaths.GetDataFile("search-roots.json");
    private Timer? _changeTimer;
    private bool _processingChanges;
    private bool _disposed;
    private bool _isInitialized;
    private string? _settingsLoadError;
    private SearchProviderMetrics? _lastWindowsSearchMetrics;

    private bool IsPerVolumeMode => _indexDirectory is not null;

    public event Action<SearchIndexProgress>? ProgressChanged;
    public event Action? IndexChanged;
    public SearchProviderMetrics? LastWindowsSearchMetrics => Volatile.Read(ref _lastWindowsSearchMetrics);

    public bool IsIndexing { get; private set; }

    public int IndexedItemCount
    {
        get
        {
            lock (_sync)
            {
                var arenaCount = 0;
                foreach (var vol in _volumes.Values)
                {
                    arenaCount += vol.Arena.Count;
                }
                return Math.Max(_cachedItems.Count, arenaCount);
            }
        }
    }

    public long ArenaCapacityBytes
    {
        get
        {
            lock (_sync)
            {
                long total = 0;
                foreach (var vol in _volumes.Values)
                {
                    total += vol.Arena.TotalAllocatedBytes;
                }
                return total;
            }
        }
    }

    public IReadOnlyList<string> SearchRoots
    {
        get
        {
            lock (_sync)
            {
                return _indexedRoots.ToArray();
            }
        }
    }

    public IReadOnlyList<string> ExcludedPaths
    {
        get
        {
            lock (_sync)
            {
                return _excludedPaths.ToArray();
            }
        }
    }

    public FileSystemSearchEngine() : this(new FileSystemSearchEngineOptions()) { }

    public FileSystemSearchEngine(FileSystemSearchEngineOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        if (_options.EnableIndexSnapshot)
        {
            if (_options.SnapshotPath is not null)
            {
                _snapshotPath = _options.SnapshotPath;
            }
            else if (_options.IndexDirectory is not null || _options.InitialRoots is null)
            {
                _indexDirectory = _options.IndexDirectory ?? FlashSearchPaths.GetDataSubdirectory("indexes");
            }

            if (_options.LoadPersistedRoots && (_snapshotPath is not null || _indexDirectory is not null))
            {
                _frecencyPath = FlashSearchPaths.GetDataFile("frecency.json");
                LoadFrecency();
            }
        }

        if (options.InitialRoots is null)
        {
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            AddInitialRoot(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
            AddInitialRoot(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
            AddInitialRoot(Path.Combine(profile, "Downloads"));
            AddInitialRoot(Environment.GetFolderPath(Environment.SpecialFolder.Programs));
            AddInitialRoot(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms));
        }
        else
        {
            foreach (var root in options.InitialRoots)
            {
                AddInitialRoot(root);
            }
        }

        if (options.LoadPersistedRoots)
        {
            LoadAdditionalRoots();
        }
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdown.Token);
        cancellationToken = lifetime.Token;
        await _indexLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_isInitialized)
            {
                return;
            }

            IsIndexing = true;
            try
            {
                if (_settingsLoadError is not null)
                {
                    ReportProgress(new SearchIndexProgress(string.Empty, 0, 0, 1, true,
                        $"Could not load saved search folders: {_settingsLoadError}"));
                }

                string[] roots;
                lock (_sync)
                {
                    roots = _indexedRoots.ToArray();
                }

                var activeRoots = IsPerVolumeMode
                    ? roots.Where(r => VolumeIdentity.IsVolumeConnected(VolumeIdentity.NormalizeVolumeRoot(r))).ToArray()
                    : roots;

                foreach (var root in activeRoots)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (_options.EnableWatchers) StartWatcher(root);
                }

                var rootsToScan = activeRoots;
                if (IsPerVolumeMode)
                {
                    var pendingScanRoots = new List<string>();
                    foreach (var volumeGroup in activeRoots.GroupBy(VolumeIdentity.NormalizeVolumeRoot, StringComparer.OrdinalIgnoreCase))
                    {
                        VolumeArenaState volumeState;
                        lock (_sync)
                        {
                            volumeState = GetOrCreateVolumeLocked(volumeGroup.Key);
                        }

                        if (volumeState.Arena.TryLoadSnapshot(volumeState.SnapshotPath))
                        {
                            volumeState.Arena.AttachWriteAheadLog(volumeState.SnapshotPath);
                            _ = volumeState.Arena.WarmUpLayeredIndexAsync();
                            if (!_options.RescanOnSnapshotLoad && volumeState.Arena.Count > 0)
                            {
                                volumeState.SnapshotLookupsPending = true;
                                volumeState.CheckSnapshotMatches = true;
                                continue;
                            }

                            lock (_sync)
                            {
                                volumeState.StagingArena = new SearchArena();
                                volumeState.StagingDirToRecordId = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
                                volumeState.StagingIndexedPaths = new IndexedPathLookup();
                            }
                        }
                        else if (_options.EnableStartupCheckpoints && !_options.RescanOnSnapshotLoad)
                        {
                            var groupRoots = volumeGroup.ToArray();
                            var resumed = LoadVolumeStartupCheckpoint(volumeState, groupRoots);
                            _startupPendingDirectories ??= new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
                            if (resumed is not null)
                            {
                                volumeState.SnapshotLookupsPending = true;
                                volumeState.CheckSnapshotMatches = true;
                                foreach (var kvp in resumed)
                                {
                                    _startupPendingDirectories[kvp.Key] = kvp.Value;
                                    if (kvp.Value.Length > 0)
                                    {
                                        pendingScanRoots.Add(kvp.Key);
                                    }
                                }
                                continue;
                            }

                            foreach (var r in groupRoots)
                            {
                                _startupPendingDirectories[r] = new[] { r };
                            }
                        }

                        pendingScanRoots.AddRange(volumeGroup);
                    }

                    rootsToScan = pendingScanRoots.ToArray();
                    if (rootsToScan.Length == 0)
                    {
                        _isInitialized = true;
                        IndexChanged?.Invoke();
                        var primaryRoot = activeRoots.FirstOrDefault() ?? string.Empty;
                        ReportProgress(new SearchIndexProgress(primaryRoot, IndexedItemCount, 0,
                            _settingsLoadError is null ? 0 : 1, true, _settingsLoadError,
                            IndexStateKind.LoadedSnapshot, "Loaded per-volume index snapshots"));
                        if (_options.EnableWatchers && _options.EnableOfflineCatchUp && !_disposed && activeRoots.Length > 0)
                        {
                            _ = CatchUpAfterSnapshotAsync(activeRoots, _shutdown.Token);
                        }
                        StartLiveUsnWatcherIfEnabled(activeRoots);
                        return;
                    }

                    if (IndexedItemCount > 0)
                    {
                        IndexChanged?.Invoke();
                    }
                }
                else
                {
                    VolumeArenaState singleState;
                    lock (_sync)
                    {
                        singleState = GetOrCreateVolumeLocked(string.Empty);
                    }

                    if (_snapshotPath is not null && singleState.Arena.TryLoadSnapshot(_snapshotPath))
                    {
                        singleState.Arena.AttachWriteAheadLog(_snapshotPath);
                        _ = singleState.Arena.WarmUpLayeredIndexAsync();
                        if (!_options.RescanOnSnapshotLoad && singleState.Arena.Count > 0)
                        {
                            singleState.SnapshotLookupsPending = true;
                            singleState.CheckSnapshotMatches = true;
                            _isInitialized = true;
                            IndexChanged?.Invoke();
                            var primaryRoot = activeRoots.FirstOrDefault() ?? string.Empty;
                            ReportProgress(new SearchIndexProgress(primaryRoot, IndexedItemCount, 0,
                                _settingsLoadError is null ? 0 : 1, true, _settingsLoadError,
                                IndexStateKind.LoadedSnapshot, "Loaded saved index snapshot"));
                            if (_options.EnableWatchers && _options.EnableOfflineCatchUp && !_disposed)
                            {
                                _ = CatchUpAfterSnapshotAsync(activeRoots, _shutdown.Token);
                            }
                            return;
                        }

                        lock (_sync)
                        {
                            singleState.StagingArena = new SearchArena();
                            singleState.StagingDirToRecordId = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
                            singleState.StagingIndexedPaths = new IndexedPathLookup();
                        }
                        IndexChanged?.Invoke();
                    }
                    else if (_options.EnableStartupCheckpoints && _snapshotPath is not null && !_options.RescanOnSnapshotLoad)
                    {
                        _startupPendingDirectories = LoadStartupCheckpoint(activeRoots);
                        if (_startupPendingDirectories is not null)
                        {
                            singleState.SnapshotLookupsPending = true;
                            singleState.CheckSnapshotMatches = true;
                            IndexChanged?.Invoke();
                        }
                        else
                        {
                            _startupPendingDirectories = activeRoots.ToDictionary(root => root, root => new[] { root },
                                StringComparer.OrdinalIgnoreCase);
                        }
                    }
                }

                var rebuildReason = _options.RescanOnSnapshotLoad
                    ? "Full rescan requested"
                    : _startupPendingDirectories is not null && IndexedItemCount > 0
                        ? "Resuming interrupted startup checkpoint"
                        : "No saved index snapshot";
                ReportProgress(new SearchIndexProgress(rootsToScan.FirstOrDefault() ?? string.Empty, IndexedItemCount, 0, 0, false,
                    null, IndexStateKind.Rebuilding, rebuildReason));

                var mftIndexedRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (_options.UseNtfsMft)
                {
                    var mftCandidates = rootsToScan
                        .Select(root => (Root: root, VolumeRoot: NtfsMftIndexProvider.GetSupportedVolumeRoot(root)))
                        .Where(candidate => candidate.VolumeRoot is not null)
                        .GroupBy(candidate => candidate.VolumeRoot!, StringComparer.OrdinalIgnoreCase);

                    foreach (var volumeGroup in mftCandidates)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var groupRoots = volumeGroup.Select(candidate => candidate.Root).ToArray();
                        if (_startupPendingDirectories is not null &&
                            groupRoots.Any(root => !_startupPendingDirectories[root].SequenceEqual(new[] { root })))
                            continue;
                        ReportProgress(new SearchIndexProgress(groupRoots[0], IndexedItemCount, 0, 0, false,
                            "Reading the existing NTFS index; no journal changes will be made."));
                        var mftItems = await Task.Run(
                            () => _mftIndexProvider.TryIndexRoots(groupRoots, cancellationToken), cancellationToken).ConfigureAwait(false);
                        if (mftItems is null)
                        {
                            continue;
                        }

                        AddIndexedItems(mftItems.Select(CreateMftItem));
                        mftIndexedRoots.UnionWith(groupRoots);
                        foreach (var root in groupRoots) RecordStartupProgress(root, []);
                    }
                }

                var totalSkippedEntries = 0;
                var totalFoldersScanned = 0;
                var nonMftRoots = rootsToScan.Where(root => !mftIndexedRoots.Contains(root) &&
                    (_startupPendingDirectories is null || _startupPendingDirectories[root].Length > 0)).ToArray();
                if (nonMftRoots.Length > 0)
                {
                    var scans = _startupPendingDirectories is null
                        ? await Task.WhenAll(nonMftRoots.Select(root =>
                            Task.Run(() => IndexRoot(root, cancellationToken), cancellationToken))).ConfigureAwait(false)
                        : await Task.Run(() => nonMftRoots.Select(root =>
                            IndexRoot(root, cancellationToken, _startupPendingDirectories[root])).ToArray(), cancellationToken)
                            .ConfigureAwait(false);
                    foreach (var scan in scans)
                    {
                        totalSkippedEntries += scan.Progress.SkippedEntries;
                        totalFoldersScanned += scan.Progress.FoldersScanned;
                    }
                }

                lock (_sync)
                {
                    foreach (var vol in _volumes.Values)
                    {
                        vol.CommitStaging();
                        vol.Arena.TrimUnusedCapacity();
                    }
                }

                _isInitialized = true;
                bool snapshotSaved = SaveSnapshots();
                if (snapshotSaved)
                {
                    SaveUsnCursors(rootsToScan);
                    if (_startupPendingDirectories is not null)
                        ClearStartupCheckpoint();
                }

                if (_options.EnableWatchers && _options.EnableOfflineCatchUp && !_disposed)
                {
                    var warmRoots = activeRoots
                        .Where(r => !rootsToScan.Contains(r, StringComparer.OrdinalIgnoreCase))
                        .ToArray();
                    if (warmRoots.Length > 0)
                    {
                        _ = CatchUpAfterSnapshotAsync(warmRoots, _shutdown.Token);
                    }
                }
                StartLiveUsnWatcherIfEnabled(activeRoots);
                IndexChanged?.Invoke();
                var errors = totalSkippedEntries + (_settingsLoadError is null ? 0 : 1);
                string[] monitoringErrors;
                lock (_sync)
                {
                    monitoringErrors = _monitoringErrors.Values.ToArray();
                }
                errors += monitoringErrors.Length;
                var errorMessages = monitoringErrors.ToList();
                if (!snapshotSaved && IndexedItemCount > 0)
                {
                    errors++;
                    errorMessages.Add("FlashSearch could not save its index. Check drive space and access to the index cache.");
                }
                if (_settingsLoadError is not null)
                {
                    errorMessages.Insert(0, $"Could not load saved search folders: {_settingsLoadError}");
                }
                var errorMessage = errorMessages.Count == 0 ? null : string.Join(" ", errorMessages);
                ReportProgress(new SearchIndexProgress(roots.FirstOrDefault() ?? string.Empty, IndexedItemCount, totalFoldersScanned, errors, true,
                    errorMessage, errors > 0 ? IndexStateKind.Error : IndexStateKind.Ready,
                    errors > 0 ? errorMessage : "Index up to date"));
            }
            finally
            {
                _startupPendingDirectories = null;
                IsIndexing = false;
            }
        }
        finally
        {
            _indexLock.Release();
        }
    }


    public async Task AddSearchRootAsync(string path, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("A folder path is required.", nameof(path));
        }

        var root = Path.GetFullPath(path);
        if (IsExcluded(root))
        {
            throw new InvalidOperationException($"The folder is excluded from indexing: {root}");
        }
        if (!Directory.Exists(root))
        {
            throw new DirectoryNotFoundException($"The folder does not exist: {root}");
        }

        await _indexLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (_sync)
            {
                if (_indexedRoots.Contains(root, StringComparer.OrdinalIgnoreCase))
                {
                    return;
                }
            }

            IsIndexing = true;
            try
            {
                if (_options.EnableWatchers) StartWatcher(root);
                var canTryMft = _options.UseNtfsMft && NtfsMftIndexProvider.GetSupportedVolumeRoot(root) is not null;
                if (canTryMft)
                {
                    ReportProgress(new SearchIndexProgress(root, IndexedItemCount, 0, 0, false,
                        "Checking the existing NTFS index; no journal changes will be made."));
                }

                var mftItems = canTryMft
                    ? await Task.Run(
                        () => _mftIndexProvider.TryIndexRoots(new[] { root }, cancellationToken), cancellationToken).ConfigureAwait(false)
                    : null;
                if (mftItems is not null)
                {
                    AddIndexedItems(mftItems.Select(CreateMftItem));
                }
                else
                {
                    var scan = await Task.Run(() => IndexRoot(root, cancellationToken), cancellationToken).ConfigureAwait(false);
                    AddIndexedItems(scan.Items);
                }
                var isAdditionalRoot = false;
                lock (_sync)
                {
                    if (!_indexedRoots.Contains(root, StringComparer.OrdinalIgnoreCase))
                    {
                        _indexedRoots.Add(root);
                        if (!IsDefaultRoot(root))
                        {
                            _additionalRoots.Add(root);
                            isAdditionalRoot = true;
                        }
                    }
                }
                if (isAdditionalRoot && _options.LoadPersistedRoots)
                {
                    var saveError = SaveAdditionalRoots();
                    string? watcherError;
                    lock (_sync)
                    {
                        _monitoringErrors.TryGetValue(root, out watcherError);
                    }
                    if (saveError is not null || watcherError is not null)
                    {
                        var messages = new List<string>();
                        if (saveError is not null) messages.Add($"Folder was indexed, but its settings could not be saved: {saveError}");
                        if (watcherError is not null) messages.Add(watcherError);
                        ReportProgress(new SearchIndexProgress(root, 0, 0, messages.Count, true, string.Join(" ", messages)));
                    }
                }
                _isInitialized = true;
                SaveSnapshots(root);
                IndexChanged?.Invoke();
                if (mftItems is not null)
                {
                    ReportProgress(new SearchIndexProgress(root, IndexedItemCount, 0, 0, true));
                }
            }
            finally
            {
                IsIndexing = false;
            }
        }
        finally
        {
            _indexLock.Release();
        }
    }

    public async Task RemoveSearchRootAsync(string path, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        var root = NormalizeIndexPath(path);
        await _indexLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (_sync)
            {
                _indexedRoots.RemoveAll(r => string.Equals(NormalizeIndexPath(r), root, StringComparison.OrdinalIgnoreCase));
                _additionalRoots.RemoveAll(r => string.Equals(NormalizeIndexPath(r), root, StringComparison.OrdinalIgnoreCase));
                if (IsDefaultRoot(root))
                {
                    _removedDefaultRoots.Add(root);
                }

                if (_watchers.TryGetValue(root, out var watcher))
                {
                    _watchers.Remove(root);
                    watcher.Dispose();
                }

                _monitoringErrors.Remove(root);
                RemoveIndexedPathLocked(root);
            }

            if (_options.LoadPersistedRoots)
            {
                SaveAdditionalRoots();
            }

            await RebuildArenaFromRootsAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _indexLock.Release();
        }
    }

    public async Task SetExcludedPathsAsync(IEnumerable<string> paths, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(paths);
        await _indexLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            string[] previousExcluded;
            string[] previousRoots;
            var reactivatedRoots = new List<string>();
            lock (_sync)
            {
                previousExcluded = _excludedPaths.ToArray();
                previousRoots = _indexedRoots.ToArray();

                _excludedPaths.Clear();
                foreach (var raw in paths)
                {
                    if (string.IsNullOrWhiteSpace(raw))
                    {
                        continue;
                    }

                    var normalized = raw.Trim();
                    try
                    {
                        if (Path.IsPathRooted(normalized))
                        {
                            normalized = NormalizeIndexPath(normalized);
                        }
                    }
                    catch (ArgumentException ex)
                    {
                        System.Diagnostics.Trace.TraceInformation($"Skipped normalizing exclusion '{raw}': {ex.Message}");
                    }

                    if (!_excludedPaths.Contains(normalized, StringComparer.OrdinalIgnoreCase))
                    {
                        _excludedPaths.Add(normalized);
                    }
                }

                foreach (var retained in _additionalRoots)
                {
                    if (!IsExcluded(retained) && !_indexedRoots.Contains(retained, StringComparer.OrdinalIgnoreCase))
                    {
                        _indexedRoots.Add(retained);
                        reactivatedRoots.Add(retained);
                    }
                }
            }

            if (_options.LoadPersistedRoots)
            {
                string? saveError = SaveAdditionalRoots();
                if (saveError is not null)
                {
                    lock (_sync)
                    {
                        _excludedPaths.Clear();
                        _excludedPaths.AddRange(previousExcluded);
                        _indexedRoots.Clear();
                        _indexedRoots.AddRange(previousRoots);
                    }
                    throw new IOException($"Could not save exclusion policy; previous policy remains active: {saveError}");
                }
            }

            if (_options.EnableWatchers)
            {
                foreach (var root in reactivatedRoots)
                {
                    StartWatcher(root);
                }
            }

            await RebuildArenaFromRootsAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _indexLock.Release();
        }
    }

    public async Task ReindexAsync(CancellationToken cancellationToken = default)
    {
        await _indexLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await RebuildArenaFromRootsAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _indexLock.Release();
        }
    }

    private async Task RebuildArenaFromRootsAsync(CancellationToken cancellationToken)
    {
        string[] roots;
        lock (_sync)
        {
            roots = _indexedRoots.Where(r => !IsExcluded(r)).ToArray();
            if (IsPerVolumeMode)
            {
                roots = roots.Where(r => VolumeIdentity.IsVolumeConnected(VolumeIdentity.NormalizeVolumeRoot(r))).ToArray();
            }

            foreach (var vol in _volumes.Values)
            {
                vol.StagingArena = new SearchArena();
                vol.StagingDirToRecordId = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
                vol.StagingIndexedPaths = new IndexedPathLookup();
            }

            if (!IsPerVolumeMode && _volumes.Count == 0)
            {
                var single = GetOrCreateVolumeLocked(string.Empty);
                single.StagingArena = new SearchArena();
                single.StagingDirToRecordId = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
                single.StagingIndexedPaths = new IndexedPathLookup();
            }
        }

        IsIndexing = true;
        try
        {
            var mftIndexedRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (_options.UseNtfsMft)
            {
                var mftCandidates = roots
                    .Select(root => (Root: root, VolumeRoot: NtfsMftIndexProvider.GetSupportedVolumeRoot(root)))
                    .Where(candidate => candidate.VolumeRoot is not null)
                    .GroupBy(candidate => candidate.VolumeRoot!, StringComparer.OrdinalIgnoreCase);

                foreach (var volumeGroup in mftCandidates)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var groupRoots = volumeGroup.Select(candidate => candidate.Root).ToArray();
                    var mftItems = await Task.Run(
                        () => _mftIndexProvider.TryIndexRoots(groupRoots, cancellationToken), cancellationToken).ConfigureAwait(false);
                    if (mftItems is null)
                    {
                        continue;
                    }

                    AddIndexedItems(mftItems.Select(CreateMftItem));
                    mftIndexedRoots.UnionWith(groupRoots);
                }
            }

            var nonMftRoots = roots.Where(root => !mftIndexedRoots.Contains(root)).ToArray();
            if (nonMftRoots.Length > 0)
            {
                await Task.WhenAll(nonMftRoots.Select(root =>
                    Task.Run(() => IndexRoot(root, cancellationToken), cancellationToken))).ConfigureAwait(false);
            }

            lock (_sync)
            {
                foreach (var vol in _volumes.Values)
                {
                    vol.CommitStaging();
                    vol.Arena.TrimUnusedCapacity();
                }
            }

            SaveSnapshots();

            IndexChanged?.Invoke();
        }
        finally
        {
            IsIndexing = false;
        }
    }

    private bool IsExcluded(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        string[] excluded;
        lock (_sync)
        {
            if (_excludedPaths.Count == 0)
            {
                return false;
            }
            excluded = _excludedPaths.ToArray();
        }

        string normalized;
        try
        {
            normalized = NormalizeIndexPath(path);
        }
        catch (ArgumentException)
        {
            normalized = path;
        }

        foreach (var entry in excluded)
        {
            if (string.IsNullOrWhiteSpace(entry))
            {
                continue;
            }

            if (Path.IsPathRooted(entry))
            {
                var exNorm = entry.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (exNorm.EndsWith(':'))
                {
                    exNorm += Path.DirectorySeparatorChar;
                }

                if (string.Equals(normalized, exNorm, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                var prefix = exNorm.EndsWith(Path.DirectorySeparatorChar) ? exNorm : exNorm + Path.DirectorySeparatorChar;
                if (normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            else
            {
                if (normalized.Contains($"{Path.DirectorySeparatorChar}{entry}{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) ||
                    normalized.EndsWith($"{Path.DirectorySeparatorChar}{entry}", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    public async Task<IReadOnlyList<SearchResultItem>> SearchAsync(SearchQuery query, CancellationToken cancellationToken = default)
    {
        if (query.MaxResults <= 0)
        {
            return Array.Empty<SearchResultItem>();
        }

        var parsed = QueryFilterParser.Parse(query.RawQuery, query.Category);
        if (!string.IsNullOrWhiteSpace(parsed.ContentTerm))
        {
            return await SearchFileContentsAsync(parsed, query.MaxResults, cancellationToken)
                .ConfigureAwait(false);
        }

        if (parsed.DuplicatesOnly || query.Category == FileCategory.Duplicates)
        {
            return await SearchDuplicatesAcrossIndexAsync(parsed, query.MaxResults, cancellationToken)
                .ConfigureAwait(false);
        }

        FileCategory arenaCategory = parsed.Category == FileCategory.Apps ? FileCategory.All : parsed.Category;
        bool hasOrBranches = parsed.OrTerms is { Count: > 1 };
        var effectiveQuery = query with
        {
            RawQuery = parsed.CleanQuery,
            Category = arenaCategory,
            MaxResults = parsed.HasPostFilters || parsed.Category == FileCategory.Apps || hasOrBranches
                ? Math.Clamp(query.MaxResults * 4, 500, 2_000)
                : query.MaxResults
        };

        var windowsRoots = SearchRoots.ToArray();
        Volatile.Write(ref _lastWindowsSearchMetrics, null);

        IReadOnlyList<SearchResultItem>? arenaItems = null;
        VolumeArenaState[] activeVolumes;
        Dictionary<string, int>? launchCountsSnapshot;
        lock (_sync)
        {
            activeVolumes = _volumes.Values.Where(v => v.Arena.Count > 0).ToArray();
            launchCountsSnapshot = _launchCounts.Count > 0
                ? new Dictionary<string, int>(_launchCounts, StringComparer.OrdinalIgnoreCase)
                : null;
        }

        if (activeVolumes.Length > 0)
        {
            bool isFilterOnly = string.IsNullOrWhiteSpace(effectiveQuery.RawQuery) && !hasOrBranches && parsed.HasPostFilters;
            int arenaBudget = parsed.SortMode == QuerySortMode.Relevance
                ? effectiveQuery.MaxResults
                : Math.Max(effectiveQuery.MaxResults * 4, 2_000);

            bool needsMetadataForFilter = parsed.MinSizeBytes.HasValue || parsed.MaxSizeBytes.HasValue ||
                                          parsed.ModifiedAfterUtc.HasValue ||
                                          parsed.SortMode is QuerySortMode.Size or QuerySortMode.DateModified;
            Func<SearchResultItem, SearchResultItem?>? filterTransform = isFilterOnly
                ? item =>
                {
                    if (needsMetadataForFilter && item.MetadataDeferred)
                    {
                        item = ResolveDeferredMetadata(item) ?? item;
                    }
                    return parsed.MatchesItem(item) ? item : null;
                }
                : null;
            IComparer<SearchResultItem>? sortComparer = isFilterOnly ? GetSortComparer(parsed.SortMode) : null;

            Func<string, int>? launchLookup = launchCountsSnapshot is not null
                ? path => launchCountsSnapshot.TryGetValue(path, out int c) ? c : 0
                : null;
            if (hasOrBranches)
            {
                var orSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var orMerged = new List<SearchResultItem>(arenaBudget);
                foreach (string branch in parsed.OrTerms!)
                {
                    string branchQuery = string.IsNullOrWhiteSpace(effectiveQuery.RawQuery)
                        ? branch
                        : $"{branch} {effectiveQuery.RawQuery}";
                    foreach (var vol in activeVolumes)
                    {
                        foreach (var hit in vol.Arena.Query(branchQuery, effectiveQuery.Category, arenaBudget, cancellationToken, launchLookup))
                        {
                            if (orSeen.Add(hit.FullPath))
                            {
                                orMerged.Add(hit);
                            }
                        }
                    }
                }
                arenaItems = orMerged;
            }
            else if (activeVolumes.Length == 1)
            {
                arenaItems = isFilterOnly
                    ? activeVolumes[0].Arena.QueryUnfiltered(effectiveQuery.Category, effectiveQuery.MaxResults, cancellationToken, filterTransform, sortComparer)
                    : activeVolumes[0].Arena.Query(effectiveQuery.RawQuery, effectiveQuery.Category, arenaBudget, cancellationToken, launchLookup);
            }
            else
            {
                var merged = new List<SearchResultItem>(arenaBudget * activeVolumes.Length);
                foreach (var vol in activeVolumes)
                {
                    merged.AddRange(isFilterOnly
                        ? vol.Arena.QueryUnfiltered(effectiveQuery.Category, effectiveQuery.MaxResults, cancellationToken, filterTransform, sortComparer)
                        : vol.Arena.Query(effectiveQuery.RawQuery, effectiveQuery.Category, arenaBudget, cancellationToken, launchLookup));
                }
                arenaItems = merged;
            }

            if (!isFilterOnly && (parsed.HasPostFilters || parsed.Category == FileCategory.Apps))
            {
                if (needsMetadataForFilter)
                {
                    arenaItems = arenaItems
                        .Select(item => item.MetadataDeferred ? ResolveDeferredMetadata(item) : item)
                        .OfType<SearchResultItem>()
                        .ToArray();
                }
                arenaItems = arenaItems.Where(parsed.MatchesItem).ToArray();
            }

            var anySnapshotMatches = activeVolumes.Any(v => v.CheckSnapshotMatches);
            if (_options.UseWindowsSearch && arenaItems.Count >= query.MaxResults &&
                !anySnapshotMatches && launchCountsSnapshot is null &&
                parsed.SortMode == QuerySortMode.Relevance &&
                arenaItems.All(item => !item.MetadataDeferred && _aclChecker.CanCurrentUserAccess(item.FullPath) &&
                                       !IsExcluded(item.FullPath)) &&
                HasFullUniqueResultPage(arenaItems, query.MaxResults))
            {
                return arenaItems.Take(query.MaxResults).ToArray();
            }
        }

        var indexedItems = new List<SearchResultItem>();
        if (_options.UseWindowsSearch && windowsRoots.Length > 0 && !string.IsNullOrWhiteSpace(effectiveQuery.RawQuery))
        {
            CancellationTokenSource? providerCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Task<IReadOnlyList<SearchResultItem>>? providerTask = null;
            var providerStartedAt = Stopwatch.GetTimestamp();
            try
            {
                var providerQuery = parsed.SortMode == QuerySortMode.Relevance
                    ? effectiveQuery
                    : effectiveQuery with { MaxResults = Math.Max(effectiveQuery.MaxResults * 4, 2_000) };
                providerTask = Task.Run(
                    () => SearchWindowsResultsAsync(providerQuery, windowsRoots, providerCancellation.Token),
                    CancellationToken.None);

                var providerDeadline = Task.Delay(WindowsSearchProviderBudget, cancellationToken);
                var completedTask = await Task.WhenAny(providerTask, providerDeadline).ConfigureAwait(false);
                if (completedTask == providerTask)
                {
                    indexedItems.AddRange(await providerTask.ConfigureAwait(false));
                    Volatile.Write(ref _lastWindowsSearchMetrics, new SearchProviderMetrics(
                        SearchProviderOutcome.Completed,
                        indexedItems.Count,
                        Stopwatch.GetElapsedTime(providerStartedAt).TotalMilliseconds));
                    providerCancellation.Dispose();
                    providerCancellation = null;
                }
                else
                {
                    Volatile.Write(ref _lastWindowsSearchMetrics, new SearchProviderMetrics(
                        cancellationToken.IsCancellationRequested ? SearchProviderOutcome.Cancelled : SearchProviderOutcome.TimedOut,
                        0,
                        Stopwatch.GetElapsedTime(providerStartedAt).TotalMilliseconds));
                    CancelProviderAndDisposeWhenComplete(providerTask, providerCancellation);
                    providerCancellation = null;
                    cancellationToken.ThrowIfCancellationRequested();
                }
            }
            finally
            {
                providerCancellation?.Dispose();
            }
        }

        if (parsed.HasPostFilters && indexedItems.Count > 0)
        {
            indexedItems = indexedItems.Where(parsed.MatchesItem).ToList();
        }

        if (parsed.SortMode == QuerySortMode.Relevance && HasFullUniqueResultPage(indexedItems, query.MaxResults))
        {
            return await ResolveFinalResultsAsync(
                indexedItems.Take(query.MaxResults).ToArray(), cancellationToken).ConfigureAwait(false);
        }

        IReadOnlyList<SearchResultItem> localItems;
        if (arenaItems is not null)
        {
            localItems = arenaItems;
        }
        else
        {
            IndexedSearchEntry[] snapshot;
            lock (_sync)
            {
                snapshot = _cachedItems.ToArray();
            }

            var normalizedQuery = SearchTextNormalizer.Normalize(query.RawQuery);
            var tokens = normalizedQuery.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            localItems = await Task.Run<IReadOnlyList<SearchResultItem>>(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                PriorityQueue<SearchResultItem, SearchRank> ranked;
                if (snapshot.Length < ParallelSearchThreshold * 2)
                {
                    ranked = RankSnapshotRange(snapshot, 0, snapshot.Length, query, normalizedQuery, tokens, cancellationToken);
                }
                else
                {
                    var maximumParallelism = Math.Max(1, Math.Min(Environment.ProcessorCount, 4));
                    var partitionCount = Math.Min(maximumParallelism,
                        (snapshot.Length + ParallelSearchThreshold - 1) / ParallelSearchThreshold);
                    var partitionSize = (snapshot.Length + partitionCount - 1) / partitionCount;
                    var partialResults = new PriorityQueue<SearchResultItem, SearchRank>[partitionCount];
                    Parallel.For(0, partitionCount, new ParallelOptions
                    {
                        CancellationToken = cancellationToken,
                        MaxDegreeOfParallelism = maximumParallelism
                    }, partitionIndex =>
                    {
                        var start = partitionIndex * partitionSize;
                        var end = Math.Min(start + partitionSize, snapshot.Length);
                        partialResults[partitionIndex] = RankSnapshotRange(
                            snapshot, start, end, query, normalizedQuery, tokens, cancellationToken);
                    });

                    ranked = new PriorityQueue<SearchResultItem, SearchRank>(
                        Math.Min(query.MaxResults, snapshot.Length), WorstFirstSearchRankComparer.Instance);
                    foreach (var partial in partialResults)
                    {
                        foreach (var candidate in partial.UnorderedItems)
                        {
                            EnqueueIfTopRanked(ranked, candidate.Element, candidate.Priority, query.MaxResults);
                        }
                    }
                }

                return (IReadOnlyList<SearchResultItem>)ranked.UnorderedItems
                    .OrderByDescending(result => result.Priority.Score)
                    .ThenBy(result => result.Priority.Name, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(result => result.Priority.FullPath, StringComparer.OrdinalIgnoreCase)
                    .Select(result => result.Element)
                    .ToList();
            }, cancellationToken).ConfigureAwait(false);
        }

        var results = new List<SearchResultItem>(Math.Max(0, query.MaxResults));
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var calcResult = FlashSearch.Core.Plugins.PluginEventBus.TryEvaluateCalculatorTrigger(query.RawQuery);
        if (calcResult != null)
        {
            results.Add(calcResult);
            seenPaths.Add(calcResult.FullPath);
        }

        int collectLimit = parsed.SortMode == QuerySortMode.Relevance
            ? query.MaxResults
            : Math.Max(query.MaxResults * 4, 2_000);

        foreach (var item in indexedItems.Concat(localItems))
        {
            if (!_aclChecker.CanCurrentUserAccess(item.FullPath) || IsExcluded(item.FullPath))
            {
                continue;
            }

            if (seenPaths.Add(item.FullPath))
            {
                results.Add(item);
                if (results.Count >= collectLimit)
                {
                    break;
                }
            }
        }

        // Frecency is applied with bounded tie-breaking inside SearchArena via SmithWatermanScorer.
        var finalResults = await ResolveFinalResultsAsync(results, cancellationToken).ConfigureAwait(false);
        return parsed.SortMode switch
        {
            QuerySortMode.Name => finalResults.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).Take(query.MaxResults).ToArray(),
            QuerySortMode.Size => finalResults.OrderByDescending(r => r.SizeBytes).Take(query.MaxResults).ToArray(),
            QuerySortMode.DateModified => finalResults.OrderByDescending(r => r.LastModified).Take(query.MaxResults).ToArray(),
            QuerySortMode.Path => finalResults.OrderBy(r => r.FullPath, StringComparer.OrdinalIgnoreCase).Take(query.MaxResults).ToArray(),
            _ => finalResults
        };
    }

    private async Task<IReadOnlyList<SearchResultItem>> SearchWindowsResultsAsync(
        SearchQuery query,
        IReadOnlyCollection<string> windowsRoots,
        CancellationToken cancellationToken)
    {
        var indexedItems = new List<SearchResultItem>();
        try
        {
            var searchResults = await _windowsSearchProvider.SearchAsync(
                query.RawQuery,
                windowsRoots,
                query.MaxResults,
                cancellationToken).ConfigureAwait(false);

            foreach (var result in searchResults)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!IsPathInsideAnyRoot(result.FullPath, windowsRoots))
                {
                    continue;
                }
                if (!_aclChecker.CanCurrentUserAccess(result.FullPath) || IsExcluded(result.FullPath))
                {
                    continue;
                }

                try
                {
                    var item = result.IsDirectory ? CreateDirectoryItem(result.FullPath) : CreateItem(result.FullPath);
                    if (item is not null && (query.Category == FileCategory.All || item.Category == query.Category))
                    {
                        indexedItems.Add(item);
                    }
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                {
                    // Indexed results can disappear between query execution and metadata retrieval.
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The provider is best-effort; local index results remain the coverage and timeout fallback.
        }
        catch (Exception exception) when (exception is WindowsSearchUnavailableException or OleDbException or InvalidOperationException)
        {
            // The watcher-backed local index remains available when Windows Search is disabled or fails.
        }

        return indexedItems;
    }

    private static void CancelProviderAndDisposeWhenComplete(Task providerTask, CancellationTokenSource providerCancellation)
    {
        providerCancellation.Cancel();
        _ = providerTask.ContinueWith(
            static (completedTask, state) =>
            {
                _ = completedTask.Exception;
                ((CancellationTokenSource)state!).Dispose();
            },
            providerCancellation,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private static bool HasFullUniqueResultPage(IReadOnlyList<SearchResultItem> items, int maxResults)
    {
        if (items.Count < maxResults)
        {
            return false;
        }

        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < maxResults; index++)
        {
            if (!seenPaths.Add(items[index].FullPath))
            {
                return false;
            }
        }

        return true;
    }

    private async Task<IReadOnlyList<SearchResultItem>> ResolveFinalResultsAsync(
        IReadOnlyList<SearchResultItem> results,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        bool checkSnapshotMatches;
        lock (_sync)
        {
            checkSnapshotMatches = _volumes.Values.Any(v => v.CheckSnapshotMatches);
        }
        if (!checkSnapshotMatches && !results.Any(item => item.MetadataDeferred))
        {
            return results;
        }

        var finalResults = new SearchResultItem?[results.Count];
        await Parallel.ForEachAsync(
            Enumerable.Range(0, results.Count),
            new ParallelOptions
            {
                CancellationToken = cancellationToken,
                MaxDegreeOfParallelism = Math.Max(1, Math.Min(Environment.ProcessorCount, 4))
            },
            (index, token) =>
            {
                token.ThrowIfCancellationRequested();
                var item = results[index];
                if (checkSnapshotMatches && !string.IsNullOrEmpty(item.FullPath) &&
                    Path.IsPathFullyQualified(item.FullPath) && !SnapshotMatchStillExists(item))
                {
                    return ValueTask.CompletedTask;
                }
                finalResults[index] = item.MetadataDeferred ? ResolveDeferredMetadata(item) : item;
                return ValueTask.CompletedTask;
            }).ConfigureAwait(false);

        return finalResults.Where(item => item is not null).Cast<SearchResultItem>().ToList();
    }

    private static bool SnapshotMatchStillExists(SearchResultItem item)
    {
        try
        {
            return ((File.GetAttributes(item.FullPath) & FileAttributes.Directory) != 0) == item.IsDirectory;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }

    private SearchResultItem? ResolveDeferredMetadata(SearchResultItem item)
    {
        try
        {
            var attributes = File.GetAttributes(item.FullPath);
            var resolved = (attributes & FileAttributes.Directory) != 0
                ? CreateDirectoryItem(item.FullPath)
                : CreateItem(item.FullPath);

            if (resolved is null)
            {
                return null;
            }

            lock (_sync)
            {
                var index = _cachedItems.FindIndex(entry =>
                    string.Equals(entry.Item.FullPath, item.FullPath, StringComparison.OrdinalIgnoreCase));
                if (index >= 0)
                {
                    _cachedItems[index] = CreateSearchEntry(resolved);
                }
            }

            return resolved;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            RemoveIndexedPath(item.FullPath);
            return null;
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or System.Security.SecurityException)
        {
            // NTFS enumeration can reveal names that the current user can no longer access.
            // Fail closed instead of returning cached MFT metadata for a denied path.
            RemoveIndexedPath(item.FullPath);
            return null;
        }
        catch (IOException)
        {
            return CopyWithoutDeferredMetadata(item);
        }
    }

    private static SearchResultItem CopyWithoutDeferredMetadata(SearchResultItem item) => new()
    {
        Name = item.Name,
        FullPath = item.FullPath,
        Extension = item.Extension,
        SizeBytes = item.SizeBytes,
        LastModified = item.LastModified,
        IsDirectory = item.IsDirectory,
        IsCloudOnly = item.IsCloudOnly,
        MetadataDeferred = false,
        Category = item.Category,
        BadgeText = item.BadgeText,
        BadgeBrush = item.BadgeBrush,
        ContentLineNumber = item.ContentLineNumber,
        ContentSnippetBefore = item.ContentSnippetBefore,
        ContentMatchText = item.ContentMatchText,
        ContentSnippetAfter = item.ContentSnippetAfter
    };

    private static SearchResultItem CreateMftItem(NtfsMftIndexProvider.MftIndexedEntry entry)
    {
        var name = Path.GetFileName(entry.FullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var extension = entry.IsDirectory ? string.Empty : Path.GetExtension(name).ToLowerInvariant();
        var category = entry.IsDirectory ? FileCategory.Folders : GetCategory(extension);
        var badgeText = entry.IsDirectory
            ? "DIR"
            : category == FileCategory.Code
                ? "</>"
                : extension.TrimStart('.').ToUpperInvariant();
        if (badgeText.Length > 5)
        {
            badgeText = badgeText[..5];
        }

        var cloudOnly = IsCloudOnly(entry.Attributes);
        return new SearchResultItem
        {
            Name = name,
            FullPath = entry.FullPath,
            Extension = extension,
            LastModified = DateTime.MinValue,
            IsDirectory = entry.IsDirectory,
            IsCloudOnly = cloudOnly,
            MetadataDeferred = !cloudOnly,
            Category = category,
            BadgeText = badgeText,
            BadgeBrush = entry.IsDirectory ? "#D7A83E" : GetBadgeBrush(category)
        };
    }

    private static IComparer<SearchResultItem>? GetSortComparer(QuerySortMode sortMode) => sortMode switch
    {
        QuerySortMode.Name => Comparer<SearchResultItem>.Create((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase)),
        QuerySortMode.Size => Comparer<SearchResultItem>.Create((a, b) => b.SizeBytes.CompareTo(a.SizeBytes)),
        QuerySortMode.DateModified => Comparer<SearchResultItem>.Create((a, b) => b.LastModified.CompareTo(a.LastModified)),
        QuerySortMode.Path => Comparer<SearchResultItem>.Create((a, b) => string.Compare(a.FullPath, b.FullPath, StringComparison.OrdinalIgnoreCase)),
        _ => null
    };

    private static bool IsPathInsideAnyRoot(string path, IEnumerable<string> roots)
    {
        var fullPath = Path.GetFullPath(path);
        foreach (var root in roots)
        {
            var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(fullPath, fullRoot, StringComparison.OrdinalIgnoreCase) ||
                fullPath.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static int Score(IndexedSearchEntry entry, string query, IReadOnlyList<string> tokens)
    {
        if (tokens.Count == 0)
        {
            return 0;
        }

        var score = 0;
        var nameQueryIndex = entry.NameKey.IndexOf(query, StringComparison.Ordinal);
        if (entry.NameKey.Equals(query, StringComparison.Ordinal)) score += 12_000;
        else if (nameQueryIndex == 0) score += 8_000;
        else if (nameQueryIndex > 0) score += 5_000;

        foreach (var token in tokens)
        {
            var nameIndex = tokens.Count == 1
                ? nameQueryIndex
                : entry.NameKey.IndexOf(token, StringComparison.Ordinal);
            if (nameIndex >= 0)
            {
                score += nameIndex == 0 ? 2_000 : Math.Max(800, 1_500 - nameIndex);
                continue;
            }

            var pathIndex = entry.PathKey.IndexOf(token, StringComparison.Ordinal);
            if (pathIndex < 0)
            {
                return -1;
            }

            score += Math.Max(100, 600 - pathIndex);
        }

        return score;
    }

    private readonly record struct SearchRank(int Score, string Name, string FullPath);

    private const int ParallelSearchThreshold = 20_000;

    private static PriorityQueue<SearchResultItem, SearchRank> RankSnapshotRange(
        IReadOnlyList<IndexedSearchEntry> snapshot,
        int start,
        int end,
        SearchQuery query,
        string normalizedQuery,
        IReadOnlyList<string> tokens,
        CancellationToken cancellationToken)
    {
        var ranked = new PriorityQueue<SearchResultItem, SearchRank>(
            Math.Min(query.MaxResults, end - start), WorstFirstSearchRankComparer.Instance);
        for (var index = start; index < end; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entry = snapshot[index];
            if (query.Category != FileCategory.All && entry.Item.Category != query.Category)
            {
                continue;
            }

            var score = Score(entry, normalizedQuery, tokens);
            if (score < 0) continue;
            EnqueueIfTopRanked(ranked, entry.Item,
                new SearchRank(score, entry.Item.Name, entry.Item.FullPath), query.MaxResults);
        }

        return ranked;
    }

    private static void EnqueueIfTopRanked(
        PriorityQueue<SearchResultItem, SearchRank> ranked,
        SearchResultItem item,
        SearchRank rank,
        int maxResults)
    {
        if (ranked.Count < maxResults)
        {
            ranked.Enqueue(item, rank);
            return;
        }

        if (ranked.TryPeek(out _, out var worstRank) &&
            WorstFirstSearchRankComparer.Instance.Compare(rank, worstRank) > 0)
        {
            _ = ranked.Dequeue();
            ranked.Enqueue(item, rank);
        }
    }

    private sealed class WorstFirstSearchRankComparer : IComparer<SearchRank>
    {
        public static WorstFirstSearchRankComparer Instance { get; } = new();

        public int Compare(SearchRank left, SearchRank right)
        {
            var scoreOrder = left.Score.CompareTo(right.Score);
            if (scoreOrder != 0) return scoreOrder;

            var nameOrder = StringComparer.OrdinalIgnoreCase.Compare(right.Name, left.Name);
            return nameOrder != 0
                ? nameOrder
                : StringComparer.OrdinalIgnoreCase.Compare(right.FullPath, left.FullPath);
        }
    }

    private void AddInitialRoot(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
        {
            return;
        }

        var fullPath = Path.GetFullPath(path);
        if (!_indexedRoots.Contains(fullPath, StringComparer.OrdinalIgnoreCase))
        {
            _indexedRoots.Add(fullPath);
        }
    }

    private void StartWatcher(string root)
    {
        lock (_sync)
        {
            if (_disposed || _watchers.ContainsKey(root))
            {
                return;
            }
        }

        try
        {
            var watcher = new FileSystemWatcher(root)
            {
                IncludeSubdirectories = true,
                InternalBufferSize = 64 * 1024,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName |
                               NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.Attributes
            };
            watcher.Created += (_, args) => QueueChange(new PendingChange(root, ChangeKind.Upsert, args.FullPath));
            watcher.Changed += (_, args) =>
            {
                if (!Directory.Exists(args.FullPath))
                {
                    QueueChange(new PendingChange(root, ChangeKind.Upsert, args.FullPath));
                }
            };
            watcher.Deleted += (_, args) => QueueChange(new PendingChange(root, ChangeKind.Delete, args.FullPath));
            watcher.Renamed += (_, args) => QueueChange(new PendingChange(root, ChangeKind.Rename, args.FullPath, args.OldFullPath));
            watcher.Error += (_, args) => QueueChange(new PendingChange(root, ChangeKind.FullRescan, root,
                ErrorMessage: args.GetException()?.Message));

            lock (_sync)
            {
                if (_disposed || _watchers.ContainsKey(root))
                {
                    watcher.Dispose();
                    return;
                }

                _watchers.Add(root, watcher);
                watcher.EnableRaisingEvents = true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
                                   System.Security.SecurityException or PlatformNotSupportedException)
        {
            var message = $"Could not monitor {Path.GetFileName(root)} for changes: {ex.Message}";
            lock (_sync)
            {
                _monitoringErrors[root] = message;
            }
            ReportProgress(new SearchIndexProgress(root, 0, 0, 1, true, message));
        }
    }

    private static bool IsHighChurnPath(string path, string? root = null)
    {
        var span = root is not null && path.StartsWith(root, StringComparison.OrdinalIgnoreCase)
            ? path.AsSpan(Path.TrimEndingDirectorySeparator(root).Length)
            : path.AsSpan();
        return span.Contains(@"\node_modules\", StringComparison.OrdinalIgnoreCase) ||
               span.Contains(@"\.git\objects\", StringComparison.OrdinalIgnoreCase) ||
               span.Contains(@"\target\debug\", StringComparison.OrdinalIgnoreCase) ||
               span.Contains(@"\__pycache__\", StringComparison.OrdinalIgnoreCase) ||
               span.Contains(@"\AppData\Local\Temp\", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsIgnoredWatcherPath(string root, string path)
    {
        if (IsHighChurnPath(path, root)) return true;
        var relative = path.AsSpan(Math.Min(Path.TrimEndingDirectorySeparator(root).Length, path.Length));
        foreach (var segment in relative.ToString().Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment.StartsWith('$') || BuiltinSkippedDirectories.Contains(segment))
            {
                return true;
            }
        }
        return false;
    }

    private void QueueChange(PendingChange change)
    {
        if (IsIgnoredWatcherPath(change.RootPath, change.Path))
        {
            if (change.PreviousPath is not { } oldPath || IsIgnoredWatcherPath(change.RootPath, oldPath))
                return;
            change = change with { Kind = ChangeKind.Upsert, Path = oldPath, PreviousPath = null };
        }

        lock (_changeSync)
        {
            if (_disposed)
            {
                return;
            }

            var wasEmpty = _pendingChanges.Count == 0;
            if (!_pendingChanges.TryGetValue(change.RootPath, out var rootChanges))
            {
                rootChanges = new Dictionary<string, PendingChange>(StringComparer.OrdinalIgnoreCase);
                _pendingChanges.Add(change.RootPath, rootChanges);
            }

            if (change.Kind == ChangeKind.FullRescan || rootChanges.Count >= 8_192)
            {
                rootChanges.Clear();
                rootChanges[string.Empty] = new PendingChange(change.RootPath, ChangeKind.FullRescan,
                    change.RootPath, ErrorMessage: change.ErrorMessage);
            }
            else if (!rootChanges.ContainsKey(string.Empty))
            {
                // Coalesce rapid Create/Modify/Delete bursts per path
                if (change.PreviousPath is { } previous && !IsIgnoredWatcherPath(change.RootPath, previous))
                {
                    rootChanges[previous] = new PendingChange(change.RootPath, ChangeKind.Upsert, previous);
                }

                if (change.Kind == ChangeKind.Delete &&
                    rootChanges.TryGetValue(change.Path, out var prior) &&
                    prior.Kind == ChangeKind.Upsert)
                {
                    rootChanges[change.Path] = change;
                }
                else
                {
                    rootChanges[change.Path] = change with { Kind = ChangeKind.Upsert, PreviousPath = null };
                }
            }

            _changeTimer ??= new Timer(OnChangeTimer, null, Timeout.Infinite, Timeout.Infinite);
            if (wasEmpty && !_processingChanges) _changeTimer.Change(250, Timeout.Infinite);
        }
    }

    private void OnChangeTimer(object? state) => _ = ProcessPendingChangesAsync();

    private async Task ProcessPendingChangesAsync()
    {
        List<PendingChange> changes;
        lock (_changeSync)
        {
            if (_disposed || _processingChanges || _pendingChanges.Count == 0)
            {
                return;
            }

            _processingChanges = true;
            _changeTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            changes = _pendingChanges.Values.SelectMany(root => root.Values).ToList();
            _pendingChanges.Clear();
        }

        var lockAcquired = false;
        try
        {
            await _indexLock.WaitAsync().ConfigureAwait(false);
            lockAcquired = true;
            string[] currentRoots;
            lock (_sync)
            {
                currentRoots = _indexedRoots.ToArray();
            }
            changes = changes
                .Where(c => IsPathInsideAnyRoot(c.Path, currentRoots) ||
                            currentRoots.Any(r => string.Equals(r, c.RootPath, StringComparison.OrdinalIgnoreCase)))
                .ToList();
            if (changes.Count == 0)
            {
                return;
            }
            IsIndexing = true;
            ReportProgress(new SearchIndexProgress(string.Empty, IndexedItemCount, 0, 0, false));
            var skippedEntries = 0;

            foreach (var root in changes.Where(change => change.Kind == ChangeKind.FullRescan)
                         .Select(change => change.RootPath).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                RemoveIndexedPath(root);
                var scan = await Task.Run(() => IndexRoot(root, _shutdown.Token), _shutdown.Token).ConfigureAwait(false);
                skippedEntries += scan.Progress.SkippedEntries;
            }

            foreach (var change in changes.Where(change => change.Kind != ChangeKind.FullRescan))
            {
                skippedEntries += await RefreshPathAsync(change.Path).ConfigureAwait(false);
            }

            var refreshError = skippedEntries == 0 ? null : $"Index updated; skipped {skippedEntries:N0} inaccessible entries.";
            ReportProgress(new SearchIndexProgress(string.Empty, IndexedItemCount, 0, skippedEntries, true, refreshError));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            ReportProgress(new SearchIndexProgress(string.Empty, IndexedItemCount, 0, 1, true,
                $"Could not refresh the search index: {ex.Message}"));
        }
        finally
        {
            if (lockAcquired)
            {
                IsIndexing = false;
                _indexLock.Release();
                IndexChanged?.Invoke();
            }

            lock (_changeSync)
            {
                _processingChanges = false;
                if (!_disposed && _pendingChanges.Count > 0)
                {
                    _changeTimer?.Change(250, Timeout.Infinite);
                }
            }
        }
    }

    private async Task<int> RefreshPathAsync(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path))
        {
            RemoveIndexedPath(path);
            return 0;
        }

        FileAttributes attributes;
        try
        {
            attributes = File.GetAttributes(path);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            RemoveIndexedPath(path);
            return 0;
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or System.Security.SecurityException)
        {
            RemoveIndexedPath(path);
            return 1;
        }

        if ((attributes & FileAttributes.Directory) != 0)
        {
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                return 0;
            }

            RemoveIndexedPath(path);
            var scan = await Task.Run(() => IndexRoot(path, _shutdown.Token), _shutdown.Token).ConfigureAwait(false);
            AddIndexedItems(new[] { CreateDirectoryItem(path) });
            AddIndexedItems(scan.Items);
            return scan.Progress.SkippedEntries;
        }

        SearchResultItem? item;
        try
        {
            item = CreateItem(path);
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or System.Security.SecurityException)
        {
            RemoveIndexedPath(path);
            return 1;
        }

        if (item is null)
        {
            RemoveIndexedPath(path);
            return 0;
        }

        UpsertIndexedItem(item);
        return 0;
    }

    private void UpsertIndexedItem(SearchResultItem item)
    {
        if (IsExcluded(item.FullPath))
        {
            return;
        }

        lock (_sync)
        {
            RemoveIndexedPathLocked(item.FullPath);
            AddIndexedItems(new[] { item });
        }
    }

    private void RemoveIndexedPath(string path)
    {
        lock (_sync)
        {
            RemoveIndexedPathLocked(path);
        }
    }

    private void RemoveIndexedPathLocked(string path)
    {
        var fullPath = NormalizeIndexPath(path);
        var directoryPrefix = fullPath.EndsWith(Path.DirectorySeparatorChar)
            ? fullPath
            : fullPath + Path.DirectorySeparatorChar;
        _cachedItems.RemoveAll(entry => string.Equals(entry.Item.FullPath, fullPath, StringComparison.OrdinalIgnoreCase) ||
                                        entry.Item.FullPath.StartsWith(directoryPrefix, StringComparison.OrdinalIgnoreCase));

        if (!TryGetVolumeLocked(fullPath, out var vol) || vol is null)
        {
            return;
        }

        vol.EnsureLookups();
        var isDirectory = vol.DirToRecordId.Remove(fullPath);
        if (vol.IndexedPaths.Remove(fullPath, vol.Arena, out var recordId))
        {
            vol.Arena.RemoveRecord(recordId);
        }

        if (isDirectory)
        {
            vol.IndexedPaths.RemoveDescendants(directoryPrefix, vol.Arena);
            foreach (var descendant in vol.DirToRecordId.Keys
                         .Where(key => key.StartsWith(directoryPrefix, StringComparison.OrdinalIgnoreCase)).ToArray())
            {
                vol.Arena.RemoveRecord(vol.DirToRecordId[descendant]);
                vol.DirToRecordId.Remove(descendant);
            }
        }
    }

    private static string NormalizeIndexPath(string path)
    {
        var fullPath = Path.GetFullPath(path);
        var pathRoot = Path.GetPathRoot(fullPath);
        return string.Equals(fullPath, pathRoot, StringComparison.OrdinalIgnoreCase)
            ? fullPath
            : fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    // Built-in directory exclusions aligned with omni-search (indexer.rs is_builtin_ignored_dir)
    // plus .NET/Rust/IDE build & benchmark directories.
    private static readonly HashSet<string> BuiltinSkippedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "node_modules",
        "dist",
        "venv",
        ".venv",
        ".git",
        "appdata",
        "obj",
        "bin",
        "out",
        "target",
        ".next",
        ".nuxt",
        ".cache",
        "cache",
        ".cargo",
        ".rustup",
        ".npm",
        ".m2",
        ".nuget",
        "vendor",
        "cmake-build-debug",
        "cmake-build-release",
        ".yarn",
        "__pycache__",
        ".idea",
        ".vs",
        ".vscode",
        ".gradle",
        ".metadata",
        ".benchmarks",
        "system volume information",
        "temp",
        "tmp"
    };

    private static bool ShouldSkipDirectory(string name, string fullPath, string root)
    {
        return name.StartsWith('$') ||
               BuiltinSkippedDirectories.Contains(name) ||
               IsHighChurnPath(fullPath, root);
    }

    private static SearchResultItem CreateItemFromFileInfo(FileInfo info)
    {
        var attributes = info.Attributes;
        var isCloudOnly = IsCloudOnly(attributes);
        var extension = info.Extension.ToLowerInvariant();
        var category = GetCategory(extension);
        var badgeText = category == FileCategory.Code ? "</>" : extension.TrimStart('.').ToUpperInvariant();
        if (badgeText.Length > 5)
        {
            badgeText = badgeText[..5];
        }

        return new SearchResultItem
        {
            Name = info.Name,
            FullPath = info.FullName,
            Extension = extension,
            SizeBytes = isCloudOnly ? 0 : info.Length,
            LastModified = isCloudOnly ? DateTime.MinValue : info.LastWriteTime,
            Category = category,
            IsCloudOnly = isCloudOnly,
            BadgeText = badgeText,
            BadgeBrush = GetBadgeBrush(category)
        };
    }

    private static SearchResultItem CreateDirectoryItemFromDirInfo(DirectoryInfo info, FileAttributes attributes)
    {
        var isCloudOnly = IsCloudOnly(attributes);
        return new SearchResultItem
        {
            Name = info.Name,
            FullPath = info.FullName,
            LastModified = isCloudOnly ? DateTime.MinValue : info.LastWriteTime,
            IsDirectory = true,
            IsCloudOnly = isCloudOnly,
            Category = FileCategory.Folders,
            BadgeText = "DIR",
            BadgeBrush = "#D7A83E"
        };
    }

    private RootScanResult IndexRoot(string root, CancellationToken cancellationToken, string[]? startupDirectories = null)
    {
        var items = new List<SearchResultItem>();
        var filesIndexed = 0;
        var foldersScanned = 0;
        var skippedEntries = 0;
        if (IsExcluded(root) || !Directory.Exists(root))
        {
            if (startupDirectories is not null) RecordStartupProgress(root, []);
            var missingRoot = new SearchIndexProgress(root, 0, 0, 1, true,
                IsExcluded(root) ? "Folder is excluded from indexing." : "Folder is no longer available.");
            ReportProgress(missingRoot);
            return new RootScanResult(items, missingRoot);
        }

        try
        {
            var rootAttributes = File.GetAttributes(root);
            if ((rootAttributes & FileAttributes.ReparsePoint) != 0 && IsCloudOnly(rootAttributes))
            {
                items.Add(CreateDirectoryItem(root, rootAttributes));
                AddIndexedItems(items);
                if (startupDirectories is not null) RecordStartupProgress(root, []);
                var cloudRoot = new SearchIndexProgress(root, 0, 0, 0, true);
                ReportProgress(cloudRoot);
                return new RootScanResult(items, cloudRoot);
            }
        }
        catch (IOException ex) { skippedEntries++; System.Diagnostics.Trace.TraceWarning($"Root attribute read IO error for {root}: {ex.Message}"); }
        catch (UnauthorizedAccessException ex) { skippedEntries++; System.Diagnostics.Trace.TraceWarning($"Root attribute access denied for {root}: {ex.Message}"); }
        catch (System.Security.SecurityException ex) { skippedEntries++; System.Diagnostics.Trace.TraceWarning($"Root attribute security error for {root}: {ex.Message}"); }

        ReportProgress(new SearchIndexProgress(root, 0, 0, 0, false));
        var pendingDirectories = new Queue<string>(startupDirectories ?? new[] { root });

        VolumeArenaState? rootVolume = null;
        if (IsPerVolumeMode)
        {
            lock (_sync)
            {
                rootVolume = GetOrCreateVolumeLocked(root);
            }
        }
        var lastIndexChangedTimestamp = Stopwatch.GetTimestamp();
        var lastProgressTimestamp = Stopwatch.GetTimestamp();
        var lastCheckpointTimestamp = Stopwatch.GetTimestamp();
        var pendingBatch = new List<SearchResultItem>(1536);
        var enumOptions = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.System
        };

        string? activeDirectory = null;
        try
        {
            while (pendingDirectories.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                activeDirectory = pendingDirectories.Dequeue();
                var currentDirectory = activeDirectory;
            foldersScanned++;
            if (foldersScanned % 128 == 0 || Stopwatch.GetElapsedTime(lastProgressTimestamp).TotalMilliseconds > 250)
            {
                lastProgressTimestamp = Stopwatch.GetTimestamp();
                ReportProgress(new SearchIndexProgress(root, filesIndexed, foldersScanned, skippedEntries, false));
            }

            try
            {
                var dirInfo = new DirectoryInfo(currentDirectory);
                foreach (var info in dirInfo.EnumerateFileSystemInfos("*", enumOptions))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        if (info is FileInfo fileInfo)
                        {
                            pendingBatch.Add(CreateItemFromFileInfo(fileInfo));
                            filesIndexed++;
                            if (filesIndexed % 1024 == 0)
                            {
                                ReportProgress(new SearchIndexProgress(root, filesIndexed, foldersScanned, skippedEntries, false));
                            }
                        }
                        else if (info is DirectoryInfo childDirInfo)
                        {
                            var attributes = childDirInfo.Attributes;
                            if (ShouldSkipDirectory(childDirInfo.Name, childDirInfo.FullName, root))
                            {
                                continue;
                            }

                            if ((attributes & FileAttributes.ReparsePoint) != 0)
                            {
                                if (IsCloudOnly(attributes))
                                {
                                    pendingBatch.Add(CreateDirectoryItemFromDirInfo(childDirInfo, attributes));
                                }

                                continue;
                            }

                            pendingBatch.Add(CreateDirectoryItemFromDirInfo(childDirInfo, attributes));
                            pendingDirectories.Enqueue(childDirInfo.FullName);
                        }

                        if (pendingBatch.Count >= 4096)
                        {
                            AddIndexedItems(pendingBatch, rootVolume);
                            pendingBatch.Clear();
                            if (!HasAnyStagingArena() && Stopwatch.GetElapsedTime(lastIndexChangedTimestamp).TotalSeconds >= 2)
                            {
                                lastIndexChangedTimestamp = Stopwatch.GetTimestamp();
                                IndexChanged?.Invoke();
                            }
                        }
                    }
                    catch (IOException) { skippedEntries++; }
                    catch (UnauthorizedAccessException) { skippedEntries++; }
                    catch (System.Security.SecurityException ex)
                    {
                        skippedEntries++;
                        System.Diagnostics.Trace.TraceWarning($"Directory access restricted: {ex.Message}");
                    }
                }
            }
            catch (IOException) { skippedEntries++; }
            catch (UnauthorizedAccessException) { skippedEntries++; }
            catch (System.Security.SecurityException ex)
            {
                skippedEntries++;
                System.Diagnostics.Trace.TraceWarning($"Root crawl access restricted: {ex.Message}");
            }

                if (startupDirectories is not null &&
                    (pendingDirectories.Count == 0 || Stopwatch.GetElapsedTime(lastCheckpointTimestamp).TotalSeconds >= 5))
                {
                    lastCheckpointTimestamp = Stopwatch.GetTimestamp();
                    if (pendingBatch.Count > 0)
                    {
                        AddIndexedItems(pendingBatch);
                        pendingBatch.Clear();
                    }
                    RecordStartupProgress(root, pendingDirectories);
                }
                activeDirectory = null;
            }
        }
        catch (OperationCanceledException)
        {
            if (startupDirectories is not null)
            {
                if (pendingBatch.Count > 0)
                {
                    AddIndexedItems(pendingBatch);
                    pendingBatch.Clear();
                }
                if (activeDirectory is not null)
                {
                    pendingDirectories.Enqueue(activeDirectory);
                }
                RecordStartupProgress(root, pendingDirectories);
            }
            throw;
        }

        if (pendingBatch.Count > 0)
        {
            AddIndexedItems(pendingBatch);
            pendingBatch.Clear();
            if (!HasAnyStagingArena())
            {
                IndexChanged?.Invoke();
            }
        }

        var result = new SearchIndexProgress(root, filesIndexed, foldersScanned, skippedEntries, true);
        ReportProgress(result);
        return new RootScanResult(items, result);
    }

    private Dictionary<string, string[]>? LoadVolumeStartupCheckpoint(VolumeArenaState volumeState, string[] roots)
    {
        var cursorPath = volumeState.SnapshotPath + ".pending.json";
        try
        {
            if (!File.Exists(cursorPath)) return null;
            var saved = JsonSerializer.Deserialize<Dictionary<string, string[]>>(File.ReadAllText(cursorPath));
            if (saved is null) return null;
            var pending = new Dictionary<string, string[]>(saved, StringComparer.OrdinalIgnoreCase);
            if (pending.Count != roots.Length || roots.Any(root =>
                    !pending.TryGetValue(root, out var directories) || directories is null ||
                    directories.Any(directory => string.IsNullOrWhiteSpace(directory) || !IsPathInsideAnyRoot(directory, [root]))))
                return null;

            return volumeState.Arena.TryLoadSnapshot(volumeState.SnapshotPath + ".pending.bin") ? pending : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            Trace.TraceWarning($"Could not load volume index checkpoint: {exception.Message}");
            return null;
        }
    }

    private Dictionary<string, string[]>? LoadStartupCheckpoint(string[] roots)
    {
        if (_snapshotPath is null) return null;
        var cursorPath = _snapshotPath + ".pending.json";
        try
        {
            if (!File.Exists(cursorPath)) return null;
            var saved = JsonSerializer.Deserialize<Dictionary<string, string[]>>(File.ReadAllText(cursorPath));
            if (saved is null) return null;
            var pending = new Dictionary<string, string[]>(saved, StringComparer.OrdinalIgnoreCase);
            if (pending.Count != roots.Length || roots.Any(root =>
                    !pending.TryGetValue(root, out var directories) || directories is null ||
                    directories.Any(directory => string.IsNullOrWhiteSpace(directory) || !IsPathInsideAnyRoot(directory, [root]))))
                return null;

            VolumeArenaState singleState;
            lock (_sync)
            {
                singleState = GetOrCreateVolumeLocked(string.Empty);
            }
            return singleState.Arena.TryLoadSnapshot(_snapshotPath + ".pending.bin") ? pending : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            Trace.TraceWarning($"Could not load index checkpoint: {exception.Message}");
            return null;
        }
    }

    private void RecordStartupProgress(string root, IReadOnlyCollection<string> remaining)
    {
        if (_startupPendingDirectories is not { } pending || _disposed) return;
        if (!IsPerVolumeMode && _snapshotPath is null) return;
        if (remaining.Count > 0 && _lastStartupCheckpoint != 0 &&
            Stopwatch.GetElapsedTime(_lastStartupCheckpoint) < TimeSpan.FromSeconds(15)) return;

        pending[root] = remaining.ToArray();
        try
        {
            VolumeArenaState targetState;
            string baseSnapshotPath;
            Dictionary<string, string[]> payload;
            if (IsPerVolumeMode)
            {
                string volKey = VolumeIdentity.NormalizeVolumeRoot(root);
                lock (_sync)
                {
                    targetState = GetOrCreateVolumeLocked(volKey);
                }
                baseSnapshotPath = targetState.SnapshotPath;
                payload = pending
                    .Where(kvp => string.Equals(VolumeIdentity.NormalizeVolumeRoot(kvp.Key), volKey, StringComparison.OrdinalIgnoreCase))
                    .ToDictionary(kvp => kvp.Key, kvp => kvp.Value, StringComparer.OrdinalIgnoreCase);
            }
            else
            {
                lock (_sync)
                {
                    targetState = GetOrCreateVolumeLocked(string.Empty);
                }
                baseSnapshotPath = _snapshotPath!;
                payload = pending;
            }

            if (!targetState.Arena.TrySaveSnapshot(baseSnapshotPath + ".pending.bin")) return;
            var cursorPath = baseSnapshotPath + ".pending.json";
            var temporary = cursorPath + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(payload));
            File.Move(temporary, cursorPath, overwrite: true);
            _lastStartupCheckpoint = Stopwatch.GetTimestamp();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning($"Could not save index checkpoint: {exception.Message}");
        }
    }

    private void StartLiveUsnWatcherIfEnabled(string[] roots)
    {
        if (!IsPerVolumeMode || !_options.EnableWatchers || !_options.UseNtfsMft || _disposed || roots.Length == 0)
        {
            return;
        }

        var savedCursors = LoadUsnCursors();
        var volumeGroups = roots
            .GroupBy(root => NtfsMftIndexProvider.GetSupportedVolumeRoot(root), StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Key is not null);

        var anySession = false;
        foreach (var group in volumeGroups)
        {
            var volumeRoot = group.Key!;
            lock (_sync)
            {
                if (_disposed || _liveUsnSessions.ContainsKey(volumeRoot))
                {
                    if (!_disposed && _liveUsnSessions.ContainsKey(volumeRoot)) anySession = true;
                    continue;
                }
            }

            savedCursors.TryGetValue(volumeRoot, out var startCursor);
            var session = _mftIndexProvider.TryOpenLiveUsnSession(volumeRoot, group.ToArray(), startCursor);
            if (session is null)
            {
                continue;
            }

            lock (_sync)
            {
                if (_disposed || _liveUsnSessions.ContainsKey(volumeRoot))
                {
                    session.Dispose();
                    if (!_disposed) anySession = true;
                    continue;
                }

                _liveUsnSessions[volumeRoot] = session;
                anySession = true;
            }
        }

        if (anySession && Interlocked.CompareExchange(ref _liveUsnPollingStarted, 1, 0) == 0)
        {
            _liveUsnPollingTask = Task.Run(() => PollLiveUsnVolumesAsync(_shutdown.Token));
        }
    }

    private async Task PollLiveUsnVolumesAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested && !_disposed)
            {
                await Task.Delay(250, cancellationToken).ConfigureAwait(false);

                KeyValuePair<string, NtfsMftIndexProvider.LiveUsnVolumeSession>[] sessions;
                lock (_sync)
                {
                    if (_disposed || _liveUsnSessions.Count == 0)
                    {
                        break;
                    }
                    sessions = _liveUsnSessions.ToArray();
                }

                foreach (var (volumeRoot, session) in sessions)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var delta = session.PollDelta(cancellationToken, out var journalReset);
                    if (journalReset)
                    {
                        lock (_sync)
                        {
                            if (_liveUsnSessions.Remove(volumeRoot, out var stale))
                            {
                                stale.Dispose();
                            }
                        }
                        continue;
                    }

                    if (delta is null || (delta.PathsToRemove.Count == 0 && delta.PathsToRefresh.Count == 0))
                    {
                        continue;
                    }

                    await _indexLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                    try
                    {
                        if (_disposed)
                        {
                            return;
                        }

                        foreach (var removedPath in delta.PathsToRemove)
                        {
                            RemoveIndexedPath(removedPath);
                        }

                        foreach (var refreshedPath in delta.PathsToRefresh)
                        {
                            await RefreshPathAsync(refreshedPath).ConfigureAwait(false);
                        }
                    }
                    finally
                    {
                        _indexLock.Release();
                    }

                    IndexChanged?.Invoke();
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            System.Diagnostics.Trace.TraceWarning($"Live USN polling stopped: {ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _liveUsnPollingStarted, 0);
        }
    }

    private async Task CatchUpAfterSnapshotAsync(string[] roots, CancellationToken cancellationToken)
    {
        var lockAcquired = false;
        try
        {
            await _indexLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            lockAcquired = true;
            if (_disposed || cancellationToken.IsCancellationRequested)
            {
                return;
            }

            var savedCursors = LoadUsnCursors();
            var updatedCursors = new Dictionary<string, NtfsMftIndexProvider.UsnJournalCursor>(
                savedCursors, StringComparer.OrdinalIgnoreCase);
            bool anyChanges = false;

            var volumeGroups = roots
                .GroupBy(root => _options.UseNtfsMft ? NtfsMftIndexProvider.GetSupportedVolumeRoot(root) : null,
                    StringComparer.OrdinalIgnoreCase);

            foreach (var group in volumeGroups)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var groupRoots = group.ToArray();
                var volumeRoot = group.Key;
                string catchUpReason;

                if (volumeRoot is not null && savedCursors.TryGetValue(volumeRoot, out var savedCursor))
                {
                    ReportProgress(new SearchIndexProgress(groupRoots[0], IndexedItemCount, 0, 0, false, null,
                        IndexStateKind.CatchingUp, "Checking USN journal for offline changes"));
                    var delta = await Task.Run(
                        () => _mftIndexProvider.TryReadUsnDelta(volumeRoot, groupRoots, savedCursor, out var reason, cancellationToken) is { } result
                            ? (Result: result, Reason: string.Empty)
                            : (Result: (NtfsMftIndexProvider.UsnDeltaResult?)null, Reason: reason),
                        cancellationToken).ConfigureAwait(false);

                    if (delta.Result is { } usnDelta)
                    {
                        updatedCursors[volumeRoot] = usnDelta.NewCursor;
                        foreach (var removedPath in usnDelta.PathsToRemove)
                        {
                            RemoveIndexedPath(removedPath);
                            anyChanges = true;
                        }

                        foreach (var refreshedPath in usnDelta.PathsToRefresh)
                        {
                            await RefreshPathAsync(refreshedPath).ConfigureAwait(false);
                            anyChanges = true;
                        }

                        if (usnDelta.PathsToRemove.Count > 0 || usnDelta.PathsToRefresh.Count > 0)
                        {
                            anyChanges = true;
                        }
                        continue;
                    }

                    catchUpReason = delta.Reason;
                }
                else
                {
                    catchUpReason = volumeRoot is null
                        ? "Reconciling non-NTFS or reparse-point folders"
                        : "No USN journal cursor saved; reconciling folders";
                }

                foreach (var root in groupRoots)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    ReportProgress(new SearchIndexProgress(root, IndexedItemCount, 0, 0, false, null,
                        IndexStateKind.CatchingUp, catchUpReason));
                    var rootChanged = await Task.Run(
                        () => ReconcileRootIncremental(root, cancellationToken), cancellationToken).ConfigureAwait(false);
                    if (rootChanged)
                    {
                        anyChanges = true;
                    }
                }
            }

            lock (_sync)
            {
                foreach (var vol in _volumes.Values)
                {
                    vol.CheckSnapshotMatches = false;
                }
            }

            bool snapshotSaved = true;
            if (anyChanges)
            {
                snapshotSaved = SaveSnapshots();
                IndexChanged?.Invoke();
            }

            if (snapshotSaved)
            {
                SaveUsnCursors(roots, updatedCursors);
            }
            ReportProgress(new SearchIndexProgress(roots.FirstOrDefault() ?? string.Empty, IndexedItemCount, 0, 0, true,
                null, IndexStateKind.Ready, "Index up to date"));
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            ReportProgress(new SearchIndexProgress(roots.FirstOrDefault() ?? string.Empty, IndexedItemCount, 0, 1, true,
                ex.Message, IndexStateKind.Error, $"Catch-up failed: {ex.Message}"));
        }
        finally
        {
            if (lockAcquired)
            {
                _indexLock.Release();
            }
        }
    }

    private bool ReconcileRootIncremental(string root, CancellationToken cancellationToken)
    {
        if (IsExcluded(root) || !Directory.Exists(root))
        {
            return false;
        }

        VolumeArenaState vol;
        lock (_sync)
        {
            vol = GetOrCreateVolumeLocked(root);
            vol.EnsureLookups();
        }

        var seenIds = new HashSet<uint>();
        var pendingBatch = new List<SearchResultItem>(512);
        var pendingDirectories = new Queue<string>();
        pendingDirectories.Enqueue(root);
        var enumOptions = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.System
        };
        bool changed = false;

        lock (_sync)
        {
            if (vol.IndexedPaths.TryGetId(NormalizeIndexPath(root), vol.Arena, out var rootId))
            {
                seenIds.Add(rootId);
            }
        }

        while (pendingDirectories.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var currentDirectory = pendingDirectories.Dequeue();
            try
            {
                var dirInfo = new DirectoryInfo(currentDirectory);
                foreach (var info in dirInfo.EnumerateFileSystemInfos("*", enumOptions))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        var normalizedPath = NormalizeIndexPath(info.FullName);
                        if (info is FileInfo fileInfo)
                        {
                            uint existingId = 0;
                            bool exists;
                            lock (_sync)
                            {
                                exists = vol.IndexedPaths.TryGetId(normalizedPath, vol.Arena, out existingId);
                            }

                            if (exists)
                            {
                                if (vol.Arena.TryGetRecordSizeBytes(existingId, out long existingSize) &&
                                    existingSize != fileInfo.Length)
                                {
                                    lock (_sync)
                                    {
                                        vol.Arena.RemoveRecord(existingId);
                                        vol.IndexedPaths.Remove(normalizedPath, vol.Arena, out _);
                                    }
                                    pendingBatch.Add(CreateItemFromFileInfo(fileInfo));
                                }
                                else
                                {
                                    seenIds.Add(existingId);
                                }
                            }
                            else
                            {
                                pendingBatch.Add(CreateItemFromFileInfo(fileInfo));
                            }
                        }
                        else if (info is DirectoryInfo childDirInfo)
                        {
                            var attributes = childDirInfo.Attributes;
                            if (ShouldSkipDirectory(childDirInfo.Name, childDirInfo.FullName, root))
                            {
                                continue;
                            }

                            uint existingId = 0;
                            bool exists;
                            lock (_sync)
                            {
                                exists = vol.IndexedPaths.TryGetId(normalizedPath, vol.Arena, out existingId);
                            }

                            if (exists)
                            {
                                seenIds.Add(existingId);
                            }
                            else if ((attributes & FileAttributes.ReparsePoint) == 0 || IsCloudOnly(attributes))
                            {
                                pendingBatch.Add(CreateDirectoryItemFromDirInfo(childDirInfo, attributes));
                            }

                            if ((attributes & FileAttributes.ReparsePoint) == 0)
                            {
                                pendingDirectories.Enqueue(childDirInfo.FullName);
                            }
                        }

                        if (pendingBatch.Count >= 1024)
                        {
                            AddIndexedItemsAndTrack(pendingBatch, seenIds, vol);
                            pendingBatch.Clear();
                            changed = true;
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                    {
                        System.Diagnostics.Trace.TraceInformation($"Skipped entry during directory crawl: {ex.Message}");
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                System.Diagnostics.Trace.TraceInformation($"Skipped directory during crawl: {ex.Message}");
            }
        }

        if (pendingBatch.Count > 0)
        {
            AddIndexedItemsAndTrack(pendingBatch, seenIds, vol);
            pendingBatch.Clear();
            changed = true;
        }

        var normalizedRoot = NormalizeIndexPath(root);
        var rootPrefix = normalizedRoot.EndsWith(Path.DirectorySeparatorChar)
            ? normalizedRoot
            : normalizedRoot + Path.DirectorySeparatorChar;
        lock (_sync)
        {
            int removed = vol.IndexedPaths.RemoveUnseenUnderRoot(rootPrefix, seenIds, vol.Arena, vol.DirToRecordId);
            if (removed > 0)
            {
                changed = true;
            }
        }

        return changed;
    }

    private void AddIndexedItemsAndTrack(IReadOnlyList<SearchResultItem> items, HashSet<uint> seenIds, VolumeArenaState vol)
    {
        AddIndexedItems(items);
        lock (_sync)
        {
            foreach (var item in items)
            {
                if (vol.IndexedPaths.TryGetId(NormalizeIndexPath(item.FullPath), vol.Arena, out var id))
                {
                    seenIds.Add(id);
                }
            }
        }
    }

    private string? GetUsnCursorPath()
    {
        if (_snapshotPath is not null) return _snapshotPath + ".usn.json";
        if (_indexDirectory is not null) return Path.Combine(_indexDirectory, "usn-cursors.json");
        return null;
    }

    private Dictionary<string, NtfsMftIndexProvider.UsnJournalCursor> LoadUsnCursors()
    {
        var cursorPath = GetUsnCursorPath();
        if (cursorPath is null)
        {
            return new Dictionary<string, NtfsMftIndexProvider.UsnJournalCursor>(StringComparer.OrdinalIgnoreCase);
        }

        try
        {
            if (File.Exists(cursorPath))
            {
                var loaded = JsonSerializer.Deserialize<Dictionary<string, NtfsMftIndexProvider.UsnJournalCursor>>(
                    File.ReadAllText(cursorPath));
                if (loaded is not null)
                {
                    return new Dictionary<string, NtfsMftIndexProvider.UsnJournalCursor>(loaded, StringComparer.OrdinalIgnoreCase);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            System.Diagnostics.Trace.TraceWarning($"USN cursor load failed: {ex.Message}");
        }

        return new Dictionary<string, NtfsMftIndexProvider.UsnJournalCursor>(StringComparer.OrdinalIgnoreCase);
    }

    private void SaveUsnCursors(
        string[] roots,
        Dictionary<string, NtfsMftIndexProvider.UsnJournalCursor>? precomputed = null)
    {
        var cursorPath = GetUsnCursorPath();
        if (cursorPath is null || !_options.UseNtfsMft)
        {
            return;
        }

        try
        {
            var cursors = precomputed ?? new Dictionary<string, NtfsMftIndexProvider.UsnJournalCursor>(StringComparer.OrdinalIgnoreCase);
            if (precomputed is null)
            {
                foreach (var volumeRoot in roots
                             .Select(NtfsMftIndexProvider.GetSupportedVolumeRoot)
                             .Where(v => v is not null)
                             .Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (volumeRoot is not null &&
                        _mftIndexProvider.TryQueryUsnJournalCursor(volumeRoot, CancellationToken.None) is { } cursor)
                    {
                        cursors[volumeRoot] = cursor;
                    }
                }
            }

            if (cursors.Count == 0)
            {
                return;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(cursorPath)!);
            var tempPath = cursorPath + ".tmp";
            File.WriteAllText(tempPath, JsonSerializer.Serialize(cursors));
            File.Move(tempPath, cursorPath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            System.Diagnostics.Trace.TraceWarning($"USN cursor save failed: {ex.Message}");
        }
    }

    private void ClearStartupCheckpoint()
    {
        try
        {
            if (_snapshotPath is not null)
            {
                File.Delete(_snapshotPath + ".pending.json");
                File.Delete(_snapshotPath + ".pending.bin");
            }

            VolumeArenaState[] volumes;
            lock (_sync)
            {
                volumes = _volumes.Values.ToArray();
            }
            foreach (var vol in volumes)
            {
                File.Delete(vol.SnapshotPath + ".pending.json");
                File.Delete(vol.SnapshotPath + ".pending.bin");
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning($"Could not remove completed index checkpoint: {exception.Message}");
        }
    }

    private sealed class SearchRootsSettings
    {
        public string[] AdditionalRoots { get; set; } = Array.Empty<string>();
        public string[] ExcludedPaths { get; set; } = Array.Empty<string>();
        public string[] RemovedDefaultRoots { get; set; } = Array.Empty<string>();
    }

    private void LoadAdditionalRoots()
    {
        try
        {
            if (!File.Exists(_settingsPath))
            {
                return;
            }

            var json = File.ReadAllText(_settingsPath).Trim();
            string[] roots = Array.Empty<string>();
            if (json.StartsWith("[", StringComparison.Ordinal))
            {
                roots = JsonSerializer.Deserialize<string[]>(json) ?? Array.Empty<string>();
            }
            else if (json.StartsWith("{", StringComparison.Ordinal))
            {
                var settings = JsonSerializer.Deserialize<SearchRootsSettings>(json);
                if (settings is not null)
                {
                    roots = settings.AdditionalRoots;
                    foreach (var ex in settings.ExcludedPaths)
                    {
                        if (!string.IsNullOrWhiteSpace(ex) && !_excludedPaths.Contains(ex, StringComparer.OrdinalIgnoreCase))
                        {
                            _excludedPaths.Add(ex);
                        }
                    }

                    foreach (var removed in settings.RemovedDefaultRoots)
                    {
                        if (!string.IsNullOrWhiteSpace(removed))
                        {
                            var norm = NormalizeIndexPath(removed);
                            _removedDefaultRoots.Add(norm);
                            _indexedRoots.RemoveAll(r => string.Equals(NormalizeIndexPath(r), norm, StringComparison.OrdinalIgnoreCase));
                        }
                    }
                }
            }

            foreach (var path in roots)
            {
                if (!string.IsNullOrWhiteSpace(path))
                {
                    var fullPath = Path.GetFullPath(path);
                    if (!IsDefaultRoot(fullPath) && !_additionalRoots.Contains(fullPath, StringComparer.OrdinalIgnoreCase))
                    {
                        _additionalRoots.Add(fullPath);
                    }
                    if (!IsExcluded(path) && !_indexedRoots.Contains(fullPath, StringComparer.OrdinalIgnoreCase))
                    {
                        _indexedRoots.Add(fullPath);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            _settingsLoadError = ex.Message;
        }
    }

    private string? SaveAdditionalRoots()
    {
        try
        {
            SearchRootsSettings settings;
            lock (_sync)
            {
                settings = new SearchRootsSettings
                {
                    AdditionalRoots = _additionalRoots.ToArray(),
                    ExcludedPaths = _excludedPaths.ToArray(),
                    RemovedDefaultRoots = _removedDefaultRoots.ToArray()
                };
            }

            Directory.CreateDirectory(Path.GetDirectoryName(_settingsPath)!);
            var tempPath = _settingsPath + ".tmp";
            File.WriteAllText(tempPath, JsonSerializer.Serialize(settings));
            File.Move(tempPath, _settingsPath, overwrite: true);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return ex.Message;
        }
    }

    private static bool IsDefaultRoot(string path)
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var defaults = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Path.Combine(profile, "Downloads"),
            Environment.GetFolderPath(Environment.SpecialFolder.Programs),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms)
        };

        return defaults.Any(root => !string.IsNullOrWhiteSpace(root) &&
                                    string.Equals(Path.GetFullPath(root), path, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsContentSearchableExtension(string ext) =>
        CodeExtensions.Contains(ext) ||
        ext.Equals(".txt", StringComparison.OrdinalIgnoreCase) ||
        ext.Equals(".log", StringComparison.OrdinalIgnoreCase) ||
        ext.Equals(".csv", StringComparison.OrdinalIgnoreCase) ||
        ext.Equals(".ini", StringComparison.OrdinalIgnoreCase) ||
        ext.Equals(".config", StringComparison.OrdinalIgnoreCase) ||
        ext.Equals(".ps1", StringComparison.OrdinalIgnoreCase) ||
        ext.Equals(".sh", StringComparison.OrdinalIgnoreCase) ||
        ext.Equals(".bat", StringComparison.OrdinalIgnoreCase) ||
        ext.Equals(".csproj", StringComparison.OrdinalIgnoreCase) ||
        ext.Equals(".slnx", StringComparison.OrdinalIgnoreCase);

    private async Task<IReadOnlyList<SearchResultItem>> SearchFileContentsAsync(
        ParsedQueryFilters parsed,
        int maxResults,
        CancellationToken cancellationToken)
    {
        string term = parsed.ContentTerm!;
        FileCategory category = parsed.Category;
        const long maxSearchableBytes = 2 * 1024 * 1024; // 2 MB cap per file
        List<SearchResultItem> candidates;
        VolumeArenaState[] activeVolumes;
        lock (_sync)
        {
            activeVolumes = _volumes.Values.Where(v => v.Arena.Count > 0).ToArray();
        }
        if (activeVolumes.Length > 0)
        {
            candidates = new List<SearchResultItem>();
            foreach (var vol in activeVolumes)
            {
                candidates.AddRange(vol.Arena.CollectFileCandidates(category, maxSearchableBytes));
            }
        }
        else
        {
            lock (_sync)
            {
                candidates = _cachedItems
                    .Where(e => !e.Item.IsDirectory && !e.Item.IsCloudOnly &&
                                (category == FileCategory.All || e.Item.Category == category) &&
                                e.Item.SizeBytes > 0 && e.Item.SizeBytes <= maxSearchableBytes)
                    .Select(e => e.Item)
                    .ToList();
            }
        }

        if (parsed.HasPostFilters)
        {
            candidates = candidates.Where(parsed.MatchesItem).ToList();
        }

        var gitIgnore = parsed.RespectGitIgnore ? new GitIgnoreMatcher() : null;
        var matched = await Task.Run(() =>
        {
            var hits = new List<SearchResultItem>(Math.Min(maxResults, 64));
            var parallelOptions = new ParallelOptions
            {
                CancellationToken = cancellationToken,
                MaxDegreeOfParallelism = Math.Min(Environment.ProcessorCount, 8)
            };
            const int batchSize = 128;
            var matchedBatch = new SearchResultItem?[batchSize];

            for (int start = 0; start < candidates.Count && hits.Count < maxResults; start += batchSize)
            {
                int count = Math.Min(batchSize, candidates.Count - start);
                Parallel.For(0, count, parallelOptions, offset =>
                {
                    var item = candidates[start + offset];
                    matchedBatch[offset] = null;
                    if (!IsContentSearchableExtension(item.Extension) || IsExcluded(item.FullPath) ||
                        (gitIgnore is not null && gitIgnore.IsIgnored(item.FullPath, isDirectory: false)) ||
                        !_aclChecker.CanCurrentUserAccess(item.FullPath))
                    {
                        return;
                    }
                    try
                    {
                        var occurrences = SimdContentScanner.FindAllMatches(
                            item.FullPath,
                            term,
                            parsed.ContentEncoding,
                            isRegex: parsed.ContentIsRegex,
                            multiline: parsed.ContentMultiline,
                            maxFileBytes: maxSearchableBytes,
                            maxMatchesPerFile: 50);

                        if (occurrences.Count > 0)
                        {
                            var first = occurrences[0];
                            matchedBatch[offset] = new SearchResultItem
                            {
                                Name = item.Name,
                                FullPath = item.FullPath,
                                Extension = item.Extension,
                                SizeBytes = item.SizeBytes,
                                LastModified = item.LastModified,
                                IsDirectory = item.IsDirectory,
                                IsCloudOnly = item.IsCloudOnly,
                                MetadataDeferred = item.MetadataDeferred,
                                Category = item.Category,
                                BadgeText = item.BadgeText,
                                BadgeBrush = item.BadgeBrush,
                                ContentLineNumber = first.LineNumber,
                                ContentColumnNumber = first.ColumnNumber,
                                ContentOccurrenceCount = occurrences.Count,
                                ContentOccurrences = occurrences,
                                ContentSnippetBefore = first.Before,
                                ContentMatchText = first.MatchText,
                                ContentSnippetAfter = first.After
                            };
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                    {
                        // Skip unreadable/locked files during content scan.
                    }
                });
                for (int offset = 0; offset < count && hits.Count < maxResults; offset++)
                {
                    if (matchedBatch[offset] is { } hit) hits.Add(hit);
                }
            }

            return hits;
        }, cancellationToken).ConfigureAwait(false);

        return await ResolveFinalResultsAsync(matched, cancellationToken).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<SearchResultItem>> SearchDuplicatesAcrossIndexAsync(
        ParsedQueryFilters parsed,
        int maxResults,
        CancellationToken cancellationToken)
    {
        VolumeArenaState[] activeVolumes;
        lock (_sync)
        {
            activeVolumes = _volumes.Values.Where(v => v.Arena.Count > 0).ToArray();
        }

        long minSizeBytes = Math.Max(1, parsed.MinSizeBytes ?? 1);
        var sizeGroups = new Dictionary<long, List<string>>();
        foreach (var vol in activeVolumes)
        {
            foreach (var (sizeBytes, path) in vol.Arena.CollectSizedFileCandidates(
                minSizeBytes: minSizeBytes,
                maxCandidates: 10_000))
            {
                if (!sizeGroups.TryGetValue(sizeBytes, out var paths))
                {
                    paths = new List<string>(1);
                    sizeGroups[sizeBytes] = paths;
                }
                paths.Add(path);
            }
        }

        var candidatePaths = new List<string>();
        foreach (var paths in sizeGroups.Values)
        {
            if (paths.Count < 2) continue;
            foreach (string path in paths)
            {
                candidatePaths.Add(path);
                if (candidatePaths.Count >= 5_000)
                {
                    break;
                }
            }
            if (candidatePaths.Count >= 5_000)
            {
                break;
            }
        }

        if (candidatePaths.Count < 2)
        {
            return Array.Empty<SearchResultItem>();
        }

        var groups = await DuplicateFinderService.FindDuplicatesAsync(
            candidatePaths,
            minFileSizeBytes: minSizeBytes,
            cancellationToken).ConfigureAwait(false);

        var results = new List<SearchResultItem>(Math.Min(maxResults, 256));
        string filterTerm = parsed.CleanQuery;
        foreach (var group in groups.OrderByDescending(g => g.ReclaimableBytes))
        {
            // Filter eligible paths first so every returned group has >= 2 visible copies and one KEEP.
            var eligibleItems = new List<SearchResultItem>();
            foreach (string path in group.FilePaths.OrderBy(p => p.Length).ThenBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (IsExcluded(path) || !_aclChecker.CanCurrentUserAccess(path)) continue;

                string name = Path.GetFileName(path);
                if (!string.IsNullOrEmpty(filterTerm) &&
                    !name.Contains(filterTerm, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var candidate = new SearchResultItem
                {
                    Name = name,
                    FullPath = path,
                    Extension = Path.GetExtension(path),
                    SizeBytes = group.FileSizeBytes,
                    Category = FileCategory.Duplicates
                };

                if (parsed.HasPostFilters && !parsed.MatchesItem(candidate))
                {
                    continue;
                }

                eligibleItems.Add(candidate);
            }

            if (eligibleItems.Count < 2)
            {
                continue;
            }

            for (int idx = 0; idx < eligibleItems.Count; idx++)
            {
                bool isKeep = idx == 0;
                eligibleItems[idx].BadgeText = isKeep ? "KEEP" : "DEL";
                eligibleItems[idx].BadgeBrush = isKeep ? "#10B981" : "#EF4444";
                results.Add(eligibleItems[idx]);
                if (results.Count >= maxResults)
                {
                    return results;
                }
            }
        }

        return results;
    }

    private void ReportProgress(SearchIndexProgress progress) => ProgressChanged?.Invoke(progress);

    private static SearchResultItem? CreateItem(string path)
    {
        var attributes = File.GetAttributes(path);
        var info = new FileInfo(path);
        var isCloudOnly = IsCloudOnly(attributes);
        var extension = info.Extension.ToLowerInvariant();
        var category = GetCategory(extension);
        var badgeText = category == FileCategory.Code ? "</>" : extension.TrimStart('.').ToUpperInvariant();
        if (badgeText.Length > 5)
        {
            badgeText = badgeText[..5];
        }

        return new SearchResultItem
        {
            Name = info.Name,
            FullPath = info.FullName,
            Extension = extension,
            SizeBytes = isCloudOnly ? 0 : info.Length,
            LastModified = isCloudOnly ? DateTime.MinValue : info.LastWriteTime,
            Category = category,
            IsCloudOnly = isCloudOnly,
            BadgeText = badgeText,
            BadgeBrush = GetBadgeBrush(category)
        };
    }

    private static SearchResultItem CreateDirectoryItem(string path) => CreateDirectoryItem(path, File.GetAttributes(path));

    private static SearchResultItem CreateDirectoryItem(string path, FileAttributes attributes)
    {
        var info = new DirectoryInfo(path);
        var isCloudOnly = IsCloudOnly(attributes);
        return new SearchResultItem
        {
            Name = info.Name,
            FullPath = info.FullName,
            LastModified = isCloudOnly ? DateTime.MinValue : info.LastWriteTime,
            IsDirectory = true,
            IsCloudOnly = isCloudOnly,
            Category = FileCategory.Folders,
            BadgeText = "DIR",
            BadgeBrush = "#D7A83E"
        };
    }

    private static bool IsCloudOnly(FileAttributes attributes) =>
        (attributes & FileAttributes.Offline) != 0 ||
        (((int)attributes & (FileAttributeRecallOnOpen | FileAttributeRecallOnDataAccess)) != 0);

    private static FileCategory GetCategory(string extension)
    {
        if (DocumentExtensions.Contains(extension)) return FileCategory.Documents;
        if (ImageExtensions.Contains(extension)) return FileCategory.Images;
        if (CodeExtensions.Contains(extension)) return FileCategory.Code;
        if (ArchiveExtensions.Contains(extension)) return FileCategory.Archives;
        return FileCategory.Other;
    }

    private static string GetBadgeBrush(FileCategory category) => category switch
    {
        FileCategory.Documents => "#E5252A",
        FileCategory.Images => "#8B5CF6",
        FileCategory.Code => "#0284C7",
        FileCategory.Archives => "#D97706",
        _ => "#64748B"
    };

    public void RecordLaunch(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return;

        lock (_sync)
        {
            _launchCounts.TryGetValue(fullPath, out int current);
            _launchCounts[fullPath] = current + 1;
            if (_launchCounts.Count > 500)
            {
                var lowest = _launchCounts.OrderBy(kv => kv.Value).First().Key;
                _launchCounts.Remove(lowest);
            }
        }

        SaveFrecency();
    }

    private int GetLaunchCount(string fullPath)
    {
        lock (_sync)
        {
            return _launchCounts.TryGetValue(fullPath, out int count) ? count : 0;
        }
    }

    private void LoadFrecency()
    {
        if (string.IsNullOrWhiteSpace(_frecencyPath) || !File.Exists(_frecencyPath)) return;
        try
        {
            var data = JsonSerializer.Deserialize<Dictionary<string, int>>(File.ReadAllText(_frecencyPath));
            if (data is null) return;
            lock (_sync)
            {
                foreach (var kv in data)
                {
                    _launchCounts[kv.Key] = kv.Value;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Ignore corrupt/locked frecency cache
        }
    }

    private void SaveFrecency()
    {
        if (string.IsNullOrWhiteSpace(_frecencyPath)) return;
        try
        {
            Dictionary<string, int> copy;
            lock (_sync)
            {
                copy = new Dictionary<string, int>(_launchCounts, StringComparer.OrdinalIgnoreCase);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(_frecencyPath)!);
            var tempPath = _frecencyPath + ".tmp";
            File.WriteAllText(tempPath, JsonSerializer.Serialize(copy));
            File.Move(tempPath, _frecencyPath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Non-critical telemetry persistence
        }
    }

    private bool HasAnyStagingArena()
    {
        lock (_sync)
        {
            foreach (var vol in _volumes.Values)
            {
                if (vol.StagingArena is not null)
                {
                    return true;
                }
            }
            return false;
        }
    }

    private uint EnsureDirectoryChain(VolumeArenaState vol, string directoryPath)
    {
        var dirMap = vol.StagingDirToRecordId ?? vol.DirToRecordId;
        var arena = vol.StagingArena ?? vol.Arena;
        var normalized = NormalizeIndexPath(directoryPath);
        if (dirMap.TryGetValue(normalized, out var existingId))
        {
            return existingId;
        }

        var parent = Directory.GetParent(normalized);
        uint parentId = SearchRecord.RootParentId;
        string name;

        if (parent == null)
        {
            name = normalized.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.IsNullOrEmpty(name))
            {
                name = normalized;
            }
        }
        else
        {
            parentId = EnsureDirectoryChain(vol, parent.FullName);
            name = Path.GetFileName(normalized);
            if (string.IsNullOrEmpty(name))
            {
                name = normalized.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
        }

        uint recordId = arena.AddRecord(
            parentId,
            name,
            isDirectory: true,
            isCloudOnly: false,
            isReparsePoint: false,
            isHidden: false,
            category: FileCategory.Folders,
            sizeBytes: 0);

        dirMap[normalized] = recordId;
        return recordId;
    }

    private void AddIndexedItems(IEnumerable<SearchResultItem> items, VolumeArenaState? knownVolume = null)
    {
        lock (_sync)
        {
            if (_disposed) return;

            if (knownVolume is not null && knownVolume.StagingArena is null)
            {
                knownVolume.EnsureLookups();
            }

            foreach (var item in items)
            {
                if (IsExcluded(item.FullPath))
                {
                    continue;
                }

                var vol = knownVolume ?? GetOrCreateVolumeLocked(item.FullPath);
                if (knownVolume is null && vol.StagingArena is null) vol.EnsureLookups();
                var arena = vol.StagingArena ?? vol.Arena;
                var dirMap = vol.StagingDirToRecordId ?? vol.DirToRecordId;
                var pathSet = vol.StagingIndexedPaths ?? vol.IndexedPaths;

                var normalizedPath = NormalizeIndexPath(item.FullPath);
                if (!pathSet.Contains(normalizedPath, arena))
                {
                    uint parentId = SearchRecord.RootParentId;
                    string? dir = item.DirectoryPath;
                    if (!string.IsNullOrEmpty(dir))
                    {
                        parentId = EnsureDirectoryChain(vol, dir);
                    }

                    var recordId = arena.AddRecord(
                        parentId,
                        item.Name,
                        item.IsDirectory,
                        item.IsCloudOnly,
                        false,
                        false,
                        item.Category,
                        item.SizeBytes);

                    pathSet.Add(normalizedPath, recordId);
                    if (item.IsDirectory)
                    {
                        if (dirMap.TryGetValue(normalizedPath, out var previousId))
                        {
                            arena.RemoveRecord(previousId);
                        }
                        dirMap[normalizedPath] = recordId;
                    }
                }
            }
        }
    }

    private VolumeArenaState GetOrCreateVolumeLocked(string path)
    {
        if (!IsPerVolumeMode)
        {
            const string singleKey = "__single__";
            if (_volumes.TryGetValue(singleKey, out var single))
            {
                return single;
            }

            var created = new VolumeArenaState(string.Empty, singleKey, _snapshotPath ?? string.Empty);
            _volumes[singleKey] = created;
            return created;
        }

        var volumeRoot = VolumeIdentity.NormalizeVolumeRoot(path);
        if (_volumes.TryGetValue(volumeRoot, out var existing))
        {
            return existing;
        }

        var volumeKey = VolumeIdentity.GetVolumeKey(volumeRoot);
        var snapshotPath = Path.Combine(_indexDirectory!, $"{volumeKey}.bin");
        var state = new VolumeArenaState(volumeRoot, volumeKey, snapshotPath);
        _volumes[volumeRoot] = state;
        return state;
    }

    private bool TryGetVolumeLocked(string path, out VolumeArenaState? state)
    {
        var key = IsPerVolumeMode ? VolumeIdentity.NormalizeVolumeRoot(path) : "__single__";
        return _volumes.TryGetValue(key, out state);
    }

    private bool SaveSnapshots(string? targetRoot = null)
    {
        if (_snapshotPath is null && _indexDirectory is null)
        {
            return true;
        }

        VolumeArenaState[] targets;
        lock (_sync)
        {
            if (targetRoot is not null && IsPerVolumeMode)
            {
                var volumeRoot = VolumeIdentity.NormalizeVolumeRoot(targetRoot);
                targets = _volumes.TryGetValue(volumeRoot, out var single) ? [single] : [];
            }
            else
            {
                targets = _volumes.Values.ToArray();
            }
        }

        var allSaved = true;
        foreach (var vol in targets)
        {
            if (string.IsNullOrEmpty(vol.SnapshotPath))
            {
                continue;
            }

            try
            {
                var dir = Path.GetDirectoryName(vol.SnapshotPath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                vol.Arena.TrimUnusedCapacity();
                if (!vol.Arena.TrySaveSnapshot(vol.SnapshotPath))
                {
                    allSaved = false;
                }
                else if (!vol.Arena.HasWriteAheadLog)
                {
                    vol.Arena.AttachWriteAheadLog(vol.SnapshotPath);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Trace.TraceWarning($"Could not save volume snapshot '{vol.SnapshotPath}': {ex.Message}");
                allSaved = false;
            }
        }

        return allSaved;
    }

    public void HandleVolumeDisconnected(string volumeRoot)
    {
        if (!IsPerVolumeMode || _disposed)
        {
            return;
        }

        var normalizedVolume = VolumeIdentity.NormalizeVolumeRoot(volumeRoot);
        var prefix = normalizedVolume.EndsWith(Path.DirectorySeparatorChar)
            ? normalizedVolume
            : normalizedVolume + Path.DirectorySeparatorChar;

        List<FileSystemWatcher> watchersToDispose = new();
        VolumeArenaState? removedVolume = null;
        lock (_sync)
        {
            foreach (var watcherKey in _watchers.Keys
                         .Where(k => NormalizeIndexPath(k).StartsWith(normalizedVolume, StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(NormalizeIndexPath(k) + Path.DirectorySeparatorChar, prefix, StringComparison.OrdinalIgnoreCase))
                         .ToArray())
            {
                if (_watchers.Remove(watcherKey, out var watcher))
                {
                    watchersToDispose.Add(watcher);
                }
                _monitoringErrors.Remove(watcherKey);
            }

            if (_volumes.Remove(normalizedVolume, out removedVolume))
            {
                _cachedItems.RemoveAll(entry => entry.Item.FullPath.StartsWith(normalizedVolume, StringComparison.OrdinalIgnoreCase));
            }
        }

        foreach (var watcher in watchersToDispose)
        {
            watcher.Dispose();
        }

        if (removedVolume is not null)
        {
            removedVolume.Dispose();
            IndexChanged?.Invoke();
        }
    }

    public async Task HandleVolumeConnectedAsync(string volumeRoot, CancellationToken cancellationToken = default)
    {
        if (!IsPerVolumeMode || _disposed)
        {
            return;
        }

        var normalizedVolume = VolumeIdentity.NormalizeVolumeRoot(volumeRoot);
        if (!VolumeIdentity.IsVolumeConnected(normalizedVolume))
        {
            return;
        }

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdown.Token);
        cancellationToken = lifetime.Token;
        await _indexLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            string[] volumeRoots;
            lock (_sync)
            {
                if (_volumes.ContainsKey(normalizedVolume))
                {
                    return;
                }

                volumeRoots = _indexedRoots
                    .Where(r => !IsExcluded(r) &&
                                string.Equals(VolumeIdentity.NormalizeVolumeRoot(r), normalizedVolume, StringComparison.OrdinalIgnoreCase))
                    .ToArray();
            }

            if (volumeRoots.Length == 0)
            {
                return;
            }

            foreach (var root in volumeRoots)
            {
                if (_options.EnableWatchers) StartWatcher(root);
            }

            VolumeArenaState volumeState;
            lock (_sync)
            {
                volumeState = GetOrCreateVolumeLocked(normalizedVolume);
            }

            if (volumeState.Arena.TryLoadSnapshot(volumeState.SnapshotPath) &&
                !_options.RescanOnSnapshotLoad &&
                volumeState.Arena.Count > 0)
            {
                volumeState.Arena.AttachWriteAheadLog(volumeState.SnapshotPath);
                _ = volumeState.Arena.WarmUpLayeredIndexAsync();
                volumeState.SnapshotLookupsPending = true;
                volumeState.CheckSnapshotMatches = true;
                IndexChanged?.Invoke();
                if (_options.EnableWatchers && _options.EnableOfflineCatchUp && !_disposed)
                {
                    _ = CatchUpAfterSnapshotAsync(volumeRoots, _shutdown.Token);
                }
                StartLiveUsnWatcherIfEnabled(volumeRoots);
                return;
            }

            IsIndexing = true;
            try
            {
                var mftIndexed = false;
                if (_options.UseNtfsMft && NtfsMftIndexProvider.GetSupportedVolumeRoot(normalizedVolume) is not null)
                {
                    var mftItems = await Task.Run(
                        () => _mftIndexProvider.TryIndexRoots(volumeRoots, cancellationToken), cancellationToken).ConfigureAwait(false);
                    if (mftItems is not null)
                    {
                        AddIndexedItems(mftItems.Select(CreateMftItem));
                        mftIndexed = true;
                    }
                }

                if (!mftIndexed)
                {
                    await Task.WhenAll(volumeRoots.Select(root =>
                        Task.Run(() => IndexRoot(root, cancellationToken), cancellationToken))).ConfigureAwait(false);
                }

                SaveSnapshots(normalizedVolume);
                SaveUsnCursors(volumeRoots);
                IndexChanged?.Invoke();
            }
            finally
            {
                IsIndexing = false;
            }
        }
        finally
        {
            _indexLock.Release();
        }
    }

    private static IndexedSearchEntry CreateSearchEntry(SearchResultItem item) => new(
        item,
        SearchTextNormalizer.Normalize(item.Name));

    public void Dispose()
    {
        lock (_changeSync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _shutdown.Cancel();
            _pendingChanges.Clear();
            _changeTimer?.Dispose();
            _changeTimer = null;
        }

        var lockAcquired = _indexLock.Wait(TimeSpan.FromSeconds(2));
        if (lockAcquired)
        {
            try
            {
                if (_isInitialized)
                {
                    SaveSnapshots();
                }

                DisposeVolumesLocked();
            }
            finally
            {
                _indexLock.Release();
            }
        }
        else
        {
            _ = Task.Run(() =>
            {
                if (_indexLock.Wait(TimeSpan.FromSeconds(2)))
                {
                    try
                    {
                        DisposeVolumesLocked();
                    }
                    finally
                    {
                        _indexLock.Release();
                    }
                }
                else
                {
                    System.Diagnostics.Trace.TraceWarning("Timed out waiting for index lock during Dispose.");
                }
            });
        }

        FileSystemWatcher[] watchers;
        NtfsMftIndexProvider.LiveUsnVolumeSession[] liveUsnSessions;
        lock (_sync)
        {
            watchers = _watchers.Values.ToArray();
            _watchers.Clear();
            liveUsnSessions = _liveUsnSessions.Values.ToArray();
            _liveUsnSessions.Clear();
        }

        foreach (var watcher in watchers)
        {
            watcher.Dispose();
        }

        foreach (var session in liveUsnSessions)
        {
            session.Dispose();
        }
    }

    private enum ChangeKind
    {
        Upsert,
        Delete,
        Rename,
        FullRescan
    }

    private sealed record PendingChange(
        string RootPath,
        ChangeKind Kind,
        string Path,
        string? PreviousPath = null,
        string? ErrorMessage = null);

    private void DisposeVolumesLocked()
    {
        lock (_sync)
        {
            foreach (var vol in _volumes.Values)
            {
                vol.Dispose();
            }
            _volumes.Clear();
        }
    }

    private sealed record RootScanResult(List<SearchResultItem> Items, SearchIndexProgress Progress);

    private sealed class IndexedSearchEntry(SearchResultItem item, string nameKey)
    {
        private string? _pathKey;

        public SearchResultItem Item { get; } = item;
        public string NameKey { get; } = nameKey;
        public string PathKey => LazyInitializer.EnsureInitialized(
            ref _pathKey,
            () => SearchTextNormalizer.Normalize(Item.FullPath));
    }
}
