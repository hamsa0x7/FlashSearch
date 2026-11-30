using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using FlashSearch.App.Plugins;
using FlashSearch.Core.Interfaces;
using FlashSearch.Core.Models;
using FlashSearch.Core.Plugins;
using FlashSearch.Core.Plugins.BuiltIn;
using FlashSearch.Core.Services;

namespace FlashSearch.App.ViewModels;

public class RelayCommand : ICommand
{
    private readonly Action<object?> _execute;
    private readonly Predicate<object?>? _canExecute;

    public RelayCommand(Action<object?> execute, Predicate<object?>? canExecute = null)
    {
        _execute = execute ?? throw new ArgumentNullException(nameof(execute));
        _canExecute = canExecute;
    }

    public bool CanExecute(object? parameter) => _canExecute?.Invoke(parameter) ?? true;
    public void Execute(object? parameter) => _execute(parameter);
    public event EventHandler? CanExecuteChanged
    {
        add => CommandManager.RequerySuggested += value;
        remove => CommandManager.RequerySuggested -= value;
    }
}

public sealed class RangeObservableCollection<T> : ObservableCollection<T>
{
    public void ReplaceAll(IEnumerable<T> items)
    {
        CheckReentrancy();
        Items.Clear();
        foreach (var item in items)
        {
            Items.Add(item);
        }

        OnPropertyChanged(new PropertyChangedEventArgs("Count"));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}

public class MainViewModel : System.ComponentModel.INotifyPropertyChanged
{
    private readonly ISearchEngine _searchEngine;
    private readonly bool _includeDemoStash;
    private readonly StashHistoryStore _stashHistoryStore = new();
    private string _stashPreflightSummary = string.Empty;
    private int _stashPreflightVersion;
    private readonly PluginRegistry _pluginRegistry;
    private CancellationTokenSource? _searchCts;
    private string _searchText = string.Empty;
    private FileCategory _selectedCategory = FileCategory.All;
    private SearchResultItem? _selectedResult;
    private bool _isActionCanvasVisible = true;
    private bool _isQuickPaneVisible;
    private bool _isStashExpanded;
    private bool _isSecondStashVisible;
    private bool _isStash2Expanded;
    private bool _isRestoringStash;
    private bool _isAiFeaturesEnabled = AppSettingsStore.Current.IsAiFeaturesEnabled;
    private string? _activeScopePath;
    private readonly QuickPaneStore _quickPaneStore = new();
    private string _statusText = "Ready";
    private string _searchMetrics = "0 items";
    private string _indexDiagnostics = "Index metrics are collected after startup indexing.";
    private double _uploadProgress;
    private bool _isUploadInProgress;
    private string _indexStatusText = string.Empty;
    private string _indexStateBadgeText = string.Empty;
    private string _indexStateBadgeBrush = "#38BDF8";
    private Visibility _indexStatusVisibility = Visibility.Collapsed;
    private bool _isIndexing;

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    public RangeObservableCollection<SearchResultItem> Results { get; } = new();
    public ObservableCollection<StashedItem> StashedItems { get; } = new();
    public ObservableCollection<StashedItem> SecondaryStashedItems { get; } = new();
    public ObservableCollection<QuickPaneItem> QuickPaneItems { get; } = new();
    public ICollectionView QuickPaneView { get; }

    public bool IsQuickPaneVisible
    {
        get => _isQuickPaneVisible;
        set
        {
            if (_isQuickPaneVisible != value)
            {
                _isQuickPaneVisible = value;
                OnPropertyChanged(nameof(IsQuickPaneVisible));
            }
        }
    }

    public string? ActiveScopePath
    {
        get => _activeScopePath;
        set
        {
            if (!string.Equals(_activeScopePath, value, StringComparison.OrdinalIgnoreCase))
            {
                _activeScopePath = value;
                OnPropertyChanged(nameof(ActiveScopePath));
                OnPropertyChanged(nameof(HasActiveScope));
                OnPropertyChanged(nameof(ActiveScopeLabel));
                TriggerSearch();
            }
        }
    }

    public bool HasActiveScope => !string.IsNullOrWhiteSpace(_activeScopePath);
    public string ActiveScopeLabel => string.IsNullOrWhiteSpace(_activeScopePath)
        ? string.Empty
        : $"Scope: {(Path.GetFileName(_activeScopePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) is { Length: > 0 } name ? name : _activeScopePath)}";

    public double UploadProgress
    {
        get => _uploadProgress;
        set
        {
            if (_uploadProgress != value)
            {
                _uploadProgress = value;
                OnPropertyChanged(nameof(UploadProgress));
            }
        }
    }

    public bool IsUploadInProgress
    {
        get => _isUploadInProgress;
        set
        {
            if (_isUploadInProgress != value)
            {
                _isUploadInProgress = value;
                OnPropertyChanged(nameof(IsUploadInProgress));
            }
        }
    }

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (_searchText != value)
            {
                _searchText = value;
                OnPropertyChanged(nameof(SearchText));
                OnPropertyChanged(nameof(EmptyResultsText));
                OnPropertyChanged(nameof(EmptyResultsHintText));
                OnPropertyChanged(nameof(HasActiveQuery));
                OnPropertyChanged(nameof(CanClearScopeFromEmptyState));
                OnPropertyChanged(nameof(CanResetCategoryFromEmptyState));
                OnPropertyChanged(nameof(CanSearchContentsFromEmptyState));
                TriggerSearch();
            }
        }
    }

    public bool IsDuplicatesMode => SelectedCategory == FileCategory.Duplicates;

    public FileCategory SelectedCategory
    {
        get => _selectedCategory;
        set
        {
            if (_selectedCategory != value)
            {
                _selectedCategory = value;
                OnPropertyChanged(nameof(SelectedCategory));
                OnPropertyChanged(nameof(IsDuplicatesMode));
                TriggerSearch();
            }
        }
    }

    public SearchResultItem? SelectedResult
    {
        get => _selectedResult;
        set
        {
            if (_selectedResult != value)
            {
                _selectedResult = value;
                OnPropertyChanged(nameof(SelectedResult));
            }
        }
    }

    public bool IsActionCanvasVisible
    {
        get => _isActionCanvasVisible;
        set
        {
            if (_isActionCanvasVisible != value)
            {
                _isActionCanvasVisible = value;
                OnPropertyChanged(nameof(IsActionCanvasVisible));
            }
        }
    }

    public string StatusText
    {
        get => _statusText;
        set
        {
            if (_statusText != value)
            {
                _statusText = value;
                OnPropertyChanged(nameof(StatusText));
            }
        }
    }

    public string SearchMetrics
    {
        get => _searchMetrics;
        set
        {
            if (_searchMetrics != value)
            {
                _searchMetrics = value;
                OnPropertyChanged(nameof(SearchMetrics));
            }
        }
    }

    public string IndexDiagnostics
    {
        get => _indexDiagnostics;
        private set
        {
            if (_indexDiagnostics != value)
            {
                _indexDiagnostics = value;
                OnPropertyChanged(nameof(IndexDiagnostics));
            }
        }
    }

    public string IndexStatusText => _indexStatusText;
    public string IndexStateBadgeText => _indexStateBadgeText;
    public string IndexStateBadgeBrush => _indexStateBadgeBrush;
    public Visibility IndexStateBadgeVisibility => string.IsNullOrEmpty(_indexStateBadgeText) ? Visibility.Collapsed : Visibility.Visible;
    public Visibility IndexStatusVisibility => _indexStatusVisibility;
    public bool IsIndexing => _isIndexing;
    public bool HasResults => Results.Count > 0;
    public Visibility EmptyResultsVisibility => HasResults ? Visibility.Collapsed : Visibility.Visible;
    public string EmptyResultsText => string.IsNullOrWhiteSpace(SearchText)
        ? "Search your indexed folders"
        : $"No results for ‘{SearchText}’";

    public string EmptyResultsHintText
    {
        get
        {
            if (string.IsNullOrWhiteSpace(SearchText))
            {
                return SearchRootsSummaryText;
            }

            var hints = new List<string>();
            if (HasActiveScope)
            {
                hints.Add($"Scoped to {ActiveScopeLabel}.");
            }
            if (SelectedCategory != FileCategory.All)
            {
                hints.Add($"Filtered to {SelectedCategory}.");
            }
            if (IsIndexing)
            {
                hints.Add("Indexing is still running — more files are arriving.");
            }
            if (_searchEngine is IFolderSearchEngine folderEngine)
            {
                var offline = folderEngine.SearchRoots
                    .Where(r => !string.IsNullOrWhiteSpace(r) && !Directory.Exists(r))
                    .Select(r => Path.GetFileName(r.TrimEnd('\\', '/')) is { Length: > 0 } name ? name : r)
                    .ToArray();
                if (offline.Length > 0)
                {
                    hints.Add($"Offline folder(s): {string.Join(", ", offline)}.");
                }

                if (folderEngine.ExcludedPaths.Count > 0)
                {
                    hints.Add($"{folderEngine.ExcludedPaths.Count} folder(s) excluded in Settings.");
                }
            }

            return hints.Count > 0
                ? string.Join(" ", hints)
                : "Try fewer terms, check spelling, or search inside file contents.";
        }
    }

    public bool HasActiveQuery => !string.IsNullOrWhiteSpace(SearchText);
    public bool CanClearScopeFromEmptyState => HasActiveQuery && HasActiveScope;
    public bool CanResetCategoryFromEmptyState => HasActiveQuery && SelectedCategory != FileCategory.All;
    public bool CanSearchContentsFromEmptyState =>
        HasActiveQuery && !SearchText.TrimStart().StartsWith("content:", StringComparison.OrdinalIgnoreCase);

    public void SearchContentsForCurrentQuery()
    {
        if (CanSearchContentsFromEmptyState)
        {
            SearchText = $"content:{SearchText.Trim()}";
        }
    }

    public void ResetCategoryToAll()
    {
        SelectedCategory = FileCategory.All;
    }

    public int StashCount => StashedItems.Count;
    public bool HasStashedItems => StashedItems.Count > 0;
    public int Stash2Count => SecondaryStashedItems.Count;
    public bool HasStash2Items => SecondaryStashedItems.Count > 0;
    public bool HasStashHistory => _stashHistoryStore.GetLatest() is not null;
    public string StashPreflightSummary => _stashPreflightSummary;
    public Visibility StashPreflightVisibility => string.IsNullOrEmpty(_stashPreflightSummary) ? Visibility.Collapsed : Visibility.Visible;
    public bool IsStashExpanded
    {
        get => _isStashExpanded;
        set
        {
            if (_isStashExpanded != value)
            {
                _isStashExpanded = value;
                OnPropertyChanged(nameof(IsStashExpanded));
                OnPropertyChanged(nameof(StashTitleText));
            }
        }
    }
    public bool IsSecondStashVisible
    {
        get => _isSecondStashVisible;
        set
        {
            if (_isSecondStashVisible != value)
            {
                _isSecondStashVisible = value;
                OnPropertyChanged(nameof(IsSecondStashVisible));
                PersistStashState();
            }
        }
    }
    public bool IsStash2Expanded
    {
        get => _isStash2Expanded;
        set
        {
            if (_isStash2Expanded != value)
            {
                _isStash2Expanded = value;
                OnPropertyChanged(nameof(IsStash2Expanded));
                OnPropertyChanged(nameof(Stash2TitleText));
            }
        }
    }
    public string StashSummaryText => StashedItems.Count == 0
        ? "Stash 1 · drop files or press Space"
        : $"Stash 1 · {StashedItems.Count} item{(StashedItems.Count == 1 ? string.Empty : "s")}";
    public string Stash2SummaryText => SecondaryStashedItems.Count == 0
        ? "Stash 2 · drop files to sort"
        : $"Stash 2 · {SecondaryStashedItems.Count} item{(SecondaryStashedItems.Count == 1 ? string.Empty : "s")}";
    public string StashTitleText => IsStashExpanded ? "Hide" : "Items";
    public string Stash2TitleText => IsStash2Expanded ? "Hide" : "Items";
    public IFolderSearchEngine? FolderSearchEngine => _searchEngine as IFolderSearchEngine;
    public PluginRegistry PluginRegistry => _pluginRegistry;

    public bool IsAiFeaturesEnabled
    {
        get => _isAiFeaturesEnabled;
        set
        {
            if (_isAiFeaturesEnabled != value)
            {
                _isAiFeaturesEnabled = value;
                var settings = AppSettingsStore.Current;
                settings.IsAiFeaturesEnabled = value;
                AppSettingsStore.Save(settings);
                OnPropertyChanged(nameof(IsAiFeaturesEnabled));
                StatusText = value
                    ? "AI features enabled (OCR image search & document summaries)."
                    : "AI features disabled.";
                TriggerSearch();
            }
        }
    }

    public Task RefreshSearchAsync() => ExecuteSearchAsync();

    public void NotifyRootsChanged() => OnPropertyChanged(nameof(SearchRootsSummaryText));

    public string SearchRootsSummaryText => _searchEngine is IFolderSearchEngine folderSearchEngine && folderSearchEngine.SearchRoots.Count > 0
        ? string.Join(" · ", folderSearchEngine.SearchRoots)
        : "No indexed folders";

    public ICommand AddToStashCommand { get; }
    public ICommand RemoveFromStashCommand { get; }
    public ICommand ClearStashCommand { get; }
    public ICommand RemoveFromStash2Command { get; }
    public ICommand ClearStash2Command { get; }
    public ICommand AddSecondStashCommand { get; }
    public ICommand CloseSecondStashCommand { get; }
    public ICommand ToggleStash2Command { get; }
    public ICommand ToggleDockCommand { get; }
    public ICommand ToggleQuickPaneCommand { get; }
    public ICommand PinToQuickPaneCommand { get; }
    public ICommand UnpinFromQuickPaneCommand { get; }
    public ICommand ToggleScopeFromQuickPaneCommand { get; }
    public ICommand ClearScopeCommand { get; }
    public ICommand ToggleStashCommand { get; }
    public ICommand SelectCategoryCommand { get; }
    public ICommand OpenResultCommand { get; }
    public ICommand CopyPathCommand { get; }
    public ICommand OpenFolderCommand { get; }

    public MainViewModel(ISearchEngine searchEngine, string initialSearchText = "", bool includeDemoStash = false)
    {
        _searchEngine = searchEngine;
        _includeDemoStash = includeDemoStash;
        _searchText = initialSearchText;
        _uploadProgress = includeDemoStash ? 58 : 0;
        _pluginRegistry = CreateDefaultPluginRegistry();
        QuickPaneView = CollectionViewSource.GetDefaultView(QuickPaneItems);
        QuickPaneView.GroupDescriptions.Add(new PropertyGroupDescription(nameof(QuickPaneItem.GroupName)));
        QuickPaneView.SortDescriptions.Add(new SortDescription(nameof(QuickPaneItem.GroupName), ListSortDirection.Ascending));
        QuickPaneView.SortDescriptions.Add(new SortDescription(nameof(QuickPaneItem.DisplayName), ListSortDirection.Ascending));
        StashedItems.CollectionChanged += OnStashedItemsChanged;
        SecondaryStashedItems.CollectionChanged += OnSecondaryStashedItemsChanged;
        if (_searchEngine is IFolderSearchEngine folderSearchEngine)
        {
            folderSearchEngine.ProgressChanged += OnIndexProgressChanged;
            folderSearchEngine.IndexChanged += OnIndexChanged;
        }

        AddToStashCommand = new RelayCommand(p =>
        {
            var item = p as SearchResultItem ?? SelectedResult;
            if (item != null)
            {
                AddToStash(item);
            }
        });

        RemoveFromStashCommand = new RelayCommand(p =>
        {
            if (p is StashedItem stashed)
            {
                StashedItems.Remove(stashed);
                NotifyStashChanged();
            }
        });

        ClearStashCommand = new RelayCommand(_ =>
        {
            if (StashedItems.Count > 0)
            {
                _stashHistoryStore.SaveSnapshot(StashedItems, $"Cleared {StashedItems.Count} item(s)");
            }
            StashedItems.Clear();
            _stashPreflightSummary = string.Empty;
            NotifyStashChanged();
        });

        RemoveFromStash2Command = new RelayCommand(p =>
        {
            if (p is StashedItem stashed)
            {
                SecondaryStashedItems.Remove(stashed);
                NotifyStashChanged();
            }
        });

        ClearStash2Command = new RelayCommand(_ =>
        {
            SecondaryStashedItems.Clear();
            NotifyStashChanged();
        });

        AddSecondStashCommand = new RelayCommand(_ => IsSecondStashVisible = true);
        CloseSecondStashCommand = new RelayCommand(_ =>
        {
            IsSecondStashVisible = false;
            IsStash2Expanded = false;
        });
        ToggleStash2Command = new RelayCommand(_ => IsStash2Expanded = !IsStash2Expanded);

        ToggleDockCommand = new RelayCommand(_ =>
        {
            IsActionCanvasVisible = !IsActionCanvasVisible;
        });

        ToggleQuickPaneCommand = new RelayCommand(_ =>
        {
            IsQuickPaneVisible = !IsQuickPaneVisible;
        });

        PinToQuickPaneCommand = new RelayCommand(p =>
        {
            var item = p as SearchResultItem ?? SelectedResult;
            if (item != null)
            {
                PinToQuickPane(item.FullPath, item.IsDirectory);
            }
        });

        UnpinFromQuickPaneCommand = new RelayCommand(p =>
        {
            if (p is QuickPaneItem qp && _quickPaneStore.Unpin(qp.FullPath))
            {
                RefreshQuickPaneItems();
                if (string.Equals(ActiveScopePath, qp.FullPath, StringComparison.OrdinalIgnoreCase))
                {
                    ActiveScopePath = null;
                }
            }
        });

        ToggleScopeFromQuickPaneCommand = new RelayCommand(p =>
        {
            if (p is QuickPaneItem qp && qp.IsDirectory)
            {
                ActiveScopePath = string.Equals(ActiveScopePath, qp.FullPath, StringComparison.OrdinalIgnoreCase)
                    ? null
                    : qp.FullPath;
            }
        });

        ClearScopeCommand = new RelayCommand(_ => ActiveScopePath = null);

        RefreshQuickPaneItems();

        ToggleStashCommand = new RelayCommand(_ => IsStashExpanded = !IsStashExpanded);

        SelectCategoryCommand = new RelayCommand(p =>
        {
            if (p is FileCategory cat)
            {
                SelectedCategory = cat;
            }
            else if (p is string catStr && Enum.TryParse<FileCategory>(catStr, out var parsed))
            {
                SelectedCategory = parsed;
            }
        });

        OpenResultCommand = new RelayCommand(p =>
        {
            var item = p as SearchResultItem ?? SelectedResult;
            if (item == null) return;

            if (WindowSwitcherSearchProvider.TrySwitchToWindowUri(item.FullPath) ||
                InstalledAppsSearchProvider.TryLaunchAppUri(item.FullPath))
            {
                return;
            }

            if (ProcessKillerSearchProvider.TryKillProcessUri(item.FullPath, out string killMessage))
            {
                StatusText = killMessage;
                return;
            }

            if (item.FullPath.StartsWith("ms-settings:", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    Process.Start(new ProcessStartInfo(item.FullPath) { UseShellExecute = true });
                }
                catch (Exception ex)
                {
                    StatusText = $"Unable to open '{item.Name}': {ex.Message}";
                }
                return;
            }

            if (item.FullPath.StartsWith("calc:", StringComparison.OrdinalIgnoreCase) ||
                item.FullPath.StartsWith(FlashSearch.App.Plugins.ClipboardHistorySearchProvider.ClipUriPrefix, StringComparison.OrdinalIgnoreCase))
            {
                string copyValue = item.FullPath.StartsWith(FlashSearch.App.Plugins.ClipboardHistorySearchProvider.ClipUriPrefix, StringComparison.OrdinalIgnoreCase)
                    ? item.FullPath[FlashSearch.App.Plugins.ClipboardHistorySearchProvider.ClipUriPrefix.Length..]
                    : item.Name;
                try
                {
                    Clipboard.SetText(copyValue);
                    StatusText = $"Copied '{item.Name}' to clipboard.";
                }
                catch { }
                return;
            }

            if (File.Exists(item.FullPath) || Directory.Exists(item.FullPath))
            {
                try
                {
                    Process.Start(new ProcessStartInfo(item.FullPath) { UseShellExecute = true });
                    (_searchEngine as FileSystemSearchEngine)?.RecordLaunch(item.FullPath);
                }
                catch (Exception ex)
                {
                    StatusText = $"Unable to open '{item.Name}': {ex.Message}";
                }
            }
        });

        CopyPathCommand = new RelayCommand(p =>
        {
            var item = p as SearchResultItem ?? SelectedResult;
            if (item != null)
            {
                try
                {
                    Clipboard.SetText(item.FullPath);
                    StatusText = $"Copied: {item.Name}";
                }
                catch (System.Runtime.InteropServices.ExternalException ex)
                {
                    StatusText = $"Clipboard is busy: {ex.Message}";
                }
            }
        });

        OpenFolderCommand = new RelayCommand(p =>
        {
            var item = p as SearchResultItem ?? SelectedResult;
            if (item != null && Directory.Exists(item.FullPath))
            {
                try
                {
                    Process.Start(new ProcessStartInfo(item.FullPath) { UseShellExecute = true });
                    (_searchEngine as FileSystemSearchEngine)?.RecordLaunch(item.FullPath);
                }
                catch (Exception ex)
                {
                    StatusText = $"Unable to open folder: {ex.Message}";
                }
            }
            else if (item != null && File.Exists(item.FullPath))
            {
                try
                {
                    NativeShellActions.OpenFolderAndSelectFile(item.FullPath);
                }
                catch (Exception ex)
                {
                    StatusText = $"Unable to highlight in Explorer: {ex.Message}";
                }
            }
        });

    }

    public async Task InitializeAsync()
    {
        StatusText = "Scanning drives...";
        var indexTimer = Stopwatch.StartNew();
        await _searchEngine.InitializeAsync();
        indexTimer.Stop();
        using (var process = Process.GetCurrentProcess())
        {
            IndexDiagnostics = $"Startup index: {indexTimer.Elapsed.TotalMilliseconds:N0} ms · {_searchEngine.IndexedItemCount:N0} entries · working set {SearchResultItem.FormatFileSize(process.WorkingSet64)}";
        }

        _isRestoringStash = true;
        try
        {
            StashedItems.Clear();
            SecondaryStashedItems.Clear();
            if (_includeDemoStash)
            {
                StashedItems.Add(new StashedItem { Name = "Q3_Report_2026.pdf", FullPath = @"D:\Work\Finance\Q3_Report.pdf", FormattedSize = "199 MB" });
                StashedItems.Add(new StashedItem { Name = "Q3_Report_2026.docx", FullPath = @"D:\Work\Legal\Q3_Report_2026.docx", FormattedSize = "25.3 KB" });
                StashedItems.Add(new StashedItem { Name = "Q3_Report_2026.xlsx", FullPath = @"D:\Work\Executive\Q3_Report_2026.xlsx", FormattedSize = "18.8 KB" });
            }
            else if (AppSettingsStore.Current.PersistStashAcrossRestarts)
            {
                var snapshot = StashStore.Load();
                foreach (var item in snapshot.Stash1)
                {
                    StashedItems.Add(item);
                }
                foreach (var item in snapshot.Stash2)
                {
                    SecondaryStashedItems.Add(item);
                }
                _isSecondStashVisible = snapshot.IsSecondStashVisible || SecondaryStashedItems.Count > 0;
                OnPropertyChanged(nameof(IsSecondStashVisible));
            }
        }
        finally
        {
            _isRestoringStash = false;
        }
        NotifyStashChanged();

        await ExecuteSearchAsync();
    }

    public void ToggleStash(SearchResultItem item)
    {
        var existing = StashedItems.FirstOrDefault(s => s.FullPath.Equals(item.FullPath, StringComparison.OrdinalIgnoreCase));
        if (existing != null)
        {
            StashedItems.Remove(existing);
            NotifyStashChanged();
            StatusText = $"Unpinned '{item.Name}' from Stash Tray";
        }
        else
        {
            AddToStash(item);
        }
    }

    public void ToggleStash(IEnumerable<SearchResultItem> items)
    {
        var list = items.ToList();
        if (list.Count == 0) return;
        if (list.Count == 1)
        {
            ToggleStash(list[0]);
            return;
        }

        bool allStashed = list.All(item => StashedItems.Any(s => s.FullPath.Equals(item.FullPath, StringComparison.OrdinalIgnoreCase)));
        if (allStashed)
        {
            foreach (var item in list)
            {
                var existing = StashedItems.FirstOrDefault(s => s.FullPath.Equals(item.FullPath, StringComparison.OrdinalIgnoreCase));
                if (existing != null)
                {
                    StashedItems.Remove(existing);
                }
            }
            NotifyStashChanged();
            StatusText = $"Unpinned {list.Count:N0} items from Stash Tray";
        }
        else
        {
            AddToStash(list);
        }
    }

    public void AddToStash(SearchResultItem item)
    {
        if (StashedItems.Any(s => s.FullPath.Equals(item.FullPath, StringComparison.OrdinalIgnoreCase)))
            return;

        StashedItems.Add(new StashedItem
        {
            Name = item.Name,
            FullPath = item.FullPath,
            Extension = item.Extension,
            SizeBytes = item.SizeBytes,
            FormattedSize = item.FormattedSize
        });

        NotifyStashChanged();
        StatusText = $"Pinned '{item.Name}' to Stash Tray";
    }

    public void AddToStash(IEnumerable<SearchResultItem> items)
    {
        var before = StashedItems.Count;
        foreach (var item in items)
        {
            if (StashedItems.Any(stashed => stashed.FullPath.Equals(item.FullPath, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            StashedItems.Add(new StashedItem
            {
                Name = item.Name,
                FullPath = item.FullPath,
                Extension = item.Extension,
                SizeBytes = item.SizeBytes,
                FormattedSize = item.FormattedSize
            });
        }

        NotifyStashChanged();
        if (StashedItems.Count > before)
        {
            StatusText = $"Pinned {StashedItems.Count - before} item{(StashedItems.Count - before == 1 ? string.Empty : "s")} to Stash 1";
        }
    }

    public int AddPathsToStash(IEnumerable<string> paths, int stashIndex = 1)
    {
        var target = stashIndex == 2 ? SecondaryStashedItems : StashedItems;
        int added = 0;
        foreach (var rawPath in paths)
        {
            if (string.IsNullOrWhiteSpace(rawPath)) continue;
            var fullPath = rawPath.Trim();
            if (!File.Exists(fullPath) && !Directory.Exists(fullPath)) continue;
            if (target.Any(s => s.FullPath.Equals(fullPath, StringComparison.OrdinalIgnoreCase))) continue;

            long sizeBytes = 0;
            string formattedSize = string.Empty;
            var isDir = Directory.Exists(fullPath);
            if (!isDir)
            {
                try
                {
                    var info = new FileInfo(fullPath);
                    if (info.Exists)
                    {
                        sizeBytes = info.Length;
                        formattedSize = SearchResultItem.FormatFileSize(info.Length);
                    }
                }
                catch (IOException ex)
                {
                    App.WriteDebugLog("Stash", $"Unable to read size for '{fullPath}': {ex.Message}");
                }
            }

            target.Add(new StashedItem
            {
                Name = Path.GetFileName(fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) is { Length: > 0 } n ? n : fullPath,
                FullPath = fullPath,
                Extension = isDir ? string.Empty : Path.GetExtension(fullPath),
                SizeBytes = sizeBytes,
                FormattedSize = formattedSize
            });
            added++;
        }

        if (added > 0)
        {
            if (stashIndex == 2 && !IsSecondStashVisible)
            {
                IsSecondStashVisible = true;
            }
            NotifyStashChanged();
            StatusText = $"Added {added} item{(added == 1 ? string.Empty : "s")} to Stash {stashIndex}.";
        }
        return added;
    }

    public async Task AddSearchRootsAsync(IEnumerable<string> roots)
    {
        if (_searchEngine is not IFolderSearchEngine folderSearchEngine)
        {
            StatusText = "Folder indexing is unavailable.";
            return;
        }

        var added = 0;
        foreach (var root in roots)
        {
            try
            {
                var previousCount = folderSearchEngine.SearchRoots.Count;
                await folderSearchEngine.AddSearchRootAsync(root);
                if (folderSearchEngine.SearchRoots.Count > previousCount)
                {
                    added++;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                SetIndexStatus($"Could not index '{root}': {ex.Message}", Visibility.Visible);
            }
        }

        await ExecuteSearchAsync();
        if (added > 0)
        {
            OnPropertyChanged(nameof(SearchRootsSummaryText));
            StatusText = $"Added {added} folder{(added == 1 ? string.Empty : "s")}; indexed {folderSearchEngine.IndexedItemCount:N0} files.";
        }
    }

    private void OnIndexProgressChanged(SearchIndexProgress progress)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.CheckAccess())
        {
            ApplyIndexProgress(progress);
        }
        else
        {
            _ = dispatcher.BeginInvoke(new Action(() => ApplyIndexProgress(progress)));
        }
    }

    private void ApplyIndexProgress(SearchIndexProgress progress)
    {
        _isIndexing = !progress.IsComplete;
        OnPropertyChanged(nameof(IsIndexing));

        string driveLabel = FormatAffectedDrive(progress.RootPath);
        string? reason = !string.IsNullOrWhiteSpace(progress.ErrorMessage)
            ? progress.ErrorMessage
            : progress.Reason;

        var (badge, brush, stateVerb) = progress.State switch
        {
            IndexStateKind.LoadedSnapshot => ("Snapshot", "#38BDF8", "Loaded snapshot"),
            IndexStateKind.CatchingUp => ("Catching up", "#F59E0B", "Catching up"),
            IndexStateKind.Rebuilding => ("Rebuilding", "#F59E0B", "Rebuilding"),
            IndexStateKind.Ready => ("Ready", "#10B981", "Index ready"),
            IndexStateKind.Error => ("Error", "#EF4444", "Index error"),
            _ => (progress.IsComplete ? "Ready" : "Indexing", progress.IsComplete ? "#10B981" : "#38BDF8", progress.IsComplete ? "Index ready" : "Indexing")
        };

        if (!string.IsNullOrWhiteSpace(progress.ErrorMessage))
        {
            badge = "Error";
            brush = "#EF4444";
            stateVerb = "Index error";
        }

        string details = string.IsNullOrEmpty(driveLabel)
            ? stateVerb
            : $"{stateVerb} ({driveLabel})";

        if (!string.IsNullOrWhiteSpace(reason))
        {
            details += $" · {reason}";
        }

        if (progress.FilesIndexed > 0)
        {
            details += $" · {progress.FilesIndexed:N0} files";
            if (!progress.IsComplete && progress.FoldersScanned > 0)
            {
                details += $" in {progress.FoldersScanned:N0} folders";
            }
        }

        if (progress.IsComplete && progress.SkippedEntries > 0)
        {
            details += $" · {progress.SkippedEntries:N0} skipped";
        }

        SetIndexStatus(details, Visibility.Visible, badge, brush);
        IndexDiagnostics = string.IsNullOrEmpty(IndexDiagnostics)
            ? details
            : $"{details} | {IndexDiagnostics.Split('|')[^1].Trim()}";
    }

    private static string FormatAffectedDrive(string rootPath)
    {
        if (string.IsNullOrWhiteSpace(rootPath))
        {
            return string.Empty;
        }

        string? root = Path.GetPathRoot(rootPath);
        if (!string.IsNullOrWhiteSpace(root))
        {
            return root.TrimEnd('\\');
        }

        return Path.GetFileName(rootPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
    }

    private void SetIndexStatus(string message, Visibility visibility, string badgeText = "", string badgeBrush = "#38BDF8")
    {
        _indexStatusText = message;
        _indexStateBadgeText = badgeText;
        _indexStateBadgeBrush = badgeBrush;
        _indexStatusVisibility = visibility;
        OnPropertyChanged(nameof(IndexStatusText));
        OnPropertyChanged(nameof(IndexStateBadgeText));
        OnPropertyChanged(nameof(IndexStateBadgeBrush));
        OnPropertyChanged(nameof(IndexStateBadgeVisibility));
        OnPropertyChanged(nameof(IndexStatusVisibility));
    }

    private void OnIndexChanged()
    {
        var dispatcher = Application.Current?.Dispatcher;
        void Refresh()
        {
            TriggerSearch();
            if (StashedItems.Count > 0)
            {
                ScheduleLiveStashPreflight();
            }
        }

        if (dispatcher == null || dispatcher.CheckAccess())
        {
            Refresh();
        }
        else
        {
            _ = dispatcher.BeginInvoke(new Action(Refresh));
        }
    }

    public void OpenResultAtLine(SearchResultItem? item)
    {
        if (item is null || !File.Exists(item.FullPath))
        {
            return;
        }

        int line = item.ContentLineNumber > 0 ? item.ContentLineNumber : 1;
        try
        {
            // Prefer VS Code (--goto path:line) if available on PATH, then fall back to default shell open.
            try
            {
                var codePsi = new ProcessStartInfo("code", $"--goto \"{item.FullPath}:{line}\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                if (Process.Start(codePsi) is not null)
                {
                    (_searchEngine as FileSystemSearchEngine)?.RecordLaunch(item.FullPath);
                    StatusText = $"Opened {item.Name} at line {line} in VS Code.";
                    return;
                }
            }
            catch (Exception)
            {
                // VS Code not on PATH; fall back to default shell open.
            }

            Process.Start(new ProcessStartInfo(item.FullPath) { UseShellExecute = true });
            (_searchEngine as FileSystemSearchEngine)?.RecordLaunch(item.FullPath);
            StatusText = $"Opened {item.Name} (line {line}).";
        }
        catch (Exception ex)
        {
            StatusText = $"Unable to open '{item.Name}' at line {line}: {ex.Message}";
        }
    }

    private bool _disposed;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        StashedItems.CollectionChanged -= OnStashedItemsChanged;
        SecondaryStashedItems.CollectionChanged -= OnSecondaryStashedItemsChanged;
        if (_searchEngine is IFolderSearchEngine folderSearchEngine)
        {
            folderSearchEngine.ProgressChanged -= OnIndexProgressChanged;
            folderSearchEngine.IndexChanged -= OnIndexChanged;
        }

        _searchCts?.Cancel();
        _searchCts?.Dispose();
        _searchCts = null;
        if (_searchEngine is IDisposable disposable)
        {
            disposable.Dispose();
        }
    }

    public StashPreflightReport RunStashPreflight()
    {
        var report = StashBatchService.RunPreflight(StashedItems);
        _stashPreflightSummary = report.Summary;
        OnPropertyChanged(nameof(StashPreflightSummary));
        OnPropertyChanged(nameof(StashPreflightVisibility));
        StatusText = report.Summary;
        return report;
    }

    public void ExportStashManifest(string filePath)
    {
        StashBatchService.ExportManifest(filePath, StashedItems);
        StatusText = $"Exported Stash manifest ({StashedItems.Count} items) to {Path.GetFileName(filePath)}.";
    }

    public bool RestoreLatestStash()
    {
        var latest = _stashHistoryStore.GetLatest();
        if (latest is null || latest.Items.Count == 0)
        {
            StatusText = "No saved Stash history to restore.";
            return false;
        }

        int added = 0;
        foreach (var item in latest.Items)
        {
            if (!StashedItems.Any(s => s.FullPath.Equals(item.FullPath, StringComparison.OrdinalIgnoreCase)))
            {
                StashedItems.Add(item);
                added++;
            }
        }

        IsStashExpanded = true;
        NotifyStashChanged();
        StatusText = $"Restored {added} item{(added == 1 ? string.Empty : "s")} from Stash history.";
        return added > 0;
    }

    private void ScheduleLiveStashPreflight()
    {
        int version = Interlocked.Increment(ref _stashPreflightVersion);
        if (StashedItems.Count == 0)
        {
            _stashPreflightSummary = string.Empty;
            OnPropertyChanged(nameof(StashPreflightSummary));
            OnPropertyChanged(nameof(StashPreflightVisibility));
            return;
        }

        var snapshot = StashedItems.ToArray();
        _ = Task.Run(() =>
        {
            var report = StashBatchService.RunPreflight(snapshot);
            var dispatcher = Application.Current?.Dispatcher;
            void Apply()
            {
                if (version != Volatile.Read(ref _stashPreflightVersion)) return;
                _stashPreflightSummary = report.Summary;
                OnPropertyChanged(nameof(StashPreflightSummary));
                OnPropertyChanged(nameof(StashPreflightVisibility));
            }

            if (dispatcher is null || dispatcher.CheckAccess()) Apply();
            else _ = dispatcher.BeginInvoke(Apply);
        });
    }

    private void NotifyStashChanged()
    {
        OnPropertyChanged(nameof(StashCount));
        OnPropertyChanged(nameof(HasStashedItems));
        OnPropertyChanged(nameof(Stash2Count));
        OnPropertyChanged(nameof(HasStash2Items));
        OnPropertyChanged(nameof(HasStashHistory));
        OnPropertyChanged(nameof(StashSummaryText));
        OnPropertyChanged(nameof(Stash2SummaryText));
        ScheduleLiveStashPreflight();
        PersistStashState();
    }

    private void PersistStashState()
    {
        if (_isRestoringStash || _includeDemoStash) return;
        if (!AppSettingsStore.Current.PersistStashAcrossRestarts)
        {
            StashStore.ClearPersisted();
            return;
        }

        StashStore.Save(new StashSnapshotData
        {
            Stash1 = StashedItems.ToList(),
            Stash2 = SecondaryStashedItems.ToList(),
            IsSecondStashVisible = IsSecondStashVisible
        });
    }

    private void OnStashedItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        NotifyStashChanged();
    }

    private void OnSecondaryStashedItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        NotifyStashChanged();
    }

    private void TriggerSearch()
    {
        if (_disposed) return;

        _searchCts?.Cancel();
        _searchCts?.Dispose();
        _searchCts = new CancellationTokenSource();
        var token = _searchCts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(25, token);
                if (token.IsCancellationRequested) return;
                var dispatcher = Application.Current?.Dispatcher;
                if (dispatcher is not null)
                {
                    await await dispatcher.InvokeAsync(() => ExecuteSearchAsync(token));
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        });
    }

    private async Task ExecuteSearchAsync(CancellationToken token = default)
    {
        var queryText = SearchText;
        var category = SelectedCategory;
        try
        {
            var sw = Stopwatch.StartNew();
            var query = new SearchQuery(queryText, category);
            var engineTask = Task.Run(() => _searchEngine.SearchAsync(query, token), token);
            var providerTask = Task.Run(() => _pluginRegistry.QuerySearchProvidersAsync(query, token), token);
            await Task.WhenAll(engineTask, providerTask);
            var items = engineTask.Result;
            var providerItems = providerTask.Result;

            sw.Stop();
            token.ThrowIfCancellationRequested();
            if (!string.Equals(queryText, SearchText, StringComparison.Ordinal) || category != SelectedCategory)
            {
                return;
            }

            var scope = ActiveScopePath;
            var scopedEngineItems = string.IsNullOrWhiteSpace(scope)
                ? items
                : items.Where(item => item.FullPath.StartsWith(scope, StringComparison.OrdinalIgnoreCase)).ToArray();

            var merged = new List<SearchResultItem>(providerItems.Count + scopedEngineItems.Count);
            var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in providerItems)
            {
                if (seenPaths.Add(p.FullPath)) merged.Add(p);
            }
            foreach (var f in scopedEngineItems)
            {
                if (seenPaths.Add(f.FullPath)) merged.Add(f);
            }
            var filteredItems = merged.ToArray();

            bool isSameResultSet = Results.Count == filteredItems.Length;
            if (isSameResultSet)
            {
                for (int i = 0; i < filteredItems.Length; i++)
                {
                    if (!string.Equals(Results[i].FullPath, filteredItems[i].FullPath, StringComparison.OrdinalIgnoreCase) ||
                        !string.Equals(Results[i].Name, filteredItems[i].Name, StringComparison.Ordinal))
                    {
                        isSameResultSet = false;
                        break;
                    }
                }
            }

            if (!isSameResultSet)
            {
                var previousSelectedPath = SelectedResult?.FullPath;
                Results.ReplaceAll(filteredItems);

                OnPropertyChanged(nameof(HasResults));
                OnPropertyChanged(nameof(EmptyResultsVisibility));
                OnPropertyChanged(nameof(EmptyResultsText));
                OnPropertyChanged(nameof(EmptyResultsHintText));
                OnPropertyChanged(nameof(HasActiveQuery));
                OnPropertyChanged(nameof(CanClearScopeFromEmptyState));
                OnPropertyChanged(nameof(CanResetCategoryFromEmptyState));
                OnPropertyChanged(nameof(CanSearchContentsFromEmptyState));

                var restored = !string.IsNullOrEmpty(previousSelectedPath)
                    ? Results.FirstOrDefault(r => string.Equals(r.FullPath, previousSelectedPath, StringComparison.OrdinalIgnoreCase))
                    : null;
                SelectedResult = restored ?? Results.ElementAtOrDefault(_includeDemoStash ? 2 : 0);
            }

            SearchMetrics = $"{sw.Elapsed.TotalMilliseconds:F1}ms — {Results.Count:N0} items";
            StatusText = Results.Count == 0
                ? string.IsNullOrWhiteSpace(queryText) ? "No indexed files are available." : $"No results for ‘{queryText}’."
                : $"Found {Results.Count:N0} items in {sw.Elapsed.TotalMilliseconds:F2}ms";

            if (IsAiFeaturesEnabled && !string.IsNullOrWhiteSpace(queryText) && queryText.Trim().Length >= 2)
            {
                _ = AppendAiResultsAsync(query, scope, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException or InvalidOperationException)
        {
            if (!token.IsCancellationRequested)
            {
                Results.Clear();
                OnPropertyChanged(nameof(HasResults));
                OnPropertyChanged(nameof(EmptyResultsVisibility));
                OnPropertyChanged(nameof(EmptyResultsText));
                OnPropertyChanged(nameof(EmptyResultsHintText));
                OnPropertyChanged(nameof(HasActiveQuery));
                OnPropertyChanged(nameof(CanClearScopeFromEmptyState));
                OnPropertyChanged(nameof(CanResetCategoryFromEmptyState));
                OnPropertyChanged(nameof(CanSearchContentsFromEmptyState));
                SelectedResult = null;
                StatusText = $"Search could not complete: {exception.Message}";
            }
        }
    }

    public void PinToQuickPane(string fullPath, bool? isDirectoryOverride = null)
    {
        var item = _quickPaneStore.Pin(fullPath, isDirectoryOverride);
        if (item != null)
        {
            RefreshQuickPaneItems();
            IsQuickPaneVisible = true;
            StatusText = $"Pinned '{item.DisplayName}' to QuickPane.";
        }
    }

    public bool PinDroppedPathsToQuickPane(IEnumerable<string> paths)
    {
        var pinned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            try
            {
                if (_quickPaneStore.Pin(path) is { } item) pinned.Add(item.FullPath);
            }
            catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
            {
                System.Diagnostics.Trace.TraceWarning($"QuickPane could not pin a dropped path: {exception.Message}");
            }
        }

        if (pinned.Count == 0)
        {
            StatusText = "QuickPane couldn't pin any of the dropped files or folders.";
            return false;
        }

        RefreshQuickPaneItems();
        IsQuickPaneVisible = true;
        StatusText = pinned.Count == 1
            ? "Pinned 1 item to QuickPane."
            : $"Pinned {pinned.Count:N0} items to QuickPane.";
        return true;
    }

    private void RefreshQuickPaneItems()
    {
        QuickPaneItems.Clear();
        foreach (var item in _quickPaneStore.GetItems())
        {
            if (string.IsNullOrWhiteSpace(item.GroupName) ||
                string.Equals(item.GroupName, "Pinned", StringComparison.OrdinalIgnoreCase))
            {
                item.GroupName = QuickPaneStore.ResolveAutoGroup(item.FullPath, item.IsDirectory);
            }
            QuickPaneItems.Add(item);
        }
        QuickPaneView.Refresh();
    }

    private static PluginRegistry CreateDefaultPluginRegistry()
    {
        var registry = new PluginRegistry();
        registry.Register(new CalculatorSearchProvider());
        registry.Register(new UnitConverterSearchProvider());
        registry.Register(new BrowserBookmarksSearchProvider());
        registry.Register(new DevWorkspaceSearchProvider());
        registry.Register(new WindowSwitcherSearchProvider());
        registry.Register(new InstalledAppsSearchProvider());
        registry.Register(new ProcessKillerSearchProvider());
        registry.Register(new FlashSearch.App.Plugins.ClipboardHistorySearchProvider());
        registry.Register(new ValueGeneratorSearchProvider());
        registry.Register(new WindowsSettingsSearchProvider());
        registry.Register(new NotesSearchProvider());
        registry.Register(new BatchFlattenStashPlugin());
        registry.Register(new CopyPathsStashPlugin());
        registry.Register(new FileHashBentoPlugin());
        registry.Register(new UnarchiveBentoPlugin());
        registry.Register(new DuplicateFinderBentoPlugin());
        registry.Register(new OcrImageSearchPlugin(new WindowsMediaOcrExtractor()));
        registry.Register(new DocumentSummaryPlugin());
        registry.Register(new SemanticFileSearchPlugin());
        registry.Register(new FlashSearch.App.Plugins.DocumentContentAiPlugin());
        return registry;
    }

    private async Task AppendAiResultsAsync(SearchQuery query, string? scope, CancellationToken token)
    {
        try
        {
            var candidatePaths = await GetCachedAiCandidatePathsAsync(token).ConfigureAwait(false);
            var aiItems = await _pluginRegistry.QueryAiPluginsAsync(query, candidatePaths, aiEnabled: true, token).ConfigureAwait(false);
            if (token.IsCancellationRequested || aiItems.Count == 0) return;

            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is null) return;

            await dispatcher.InvokeAsync(() =>
            {
                if (token.IsCancellationRequested || _disposed) return;

                var existing = new HashSet<string>(Results.Select(r => r.FullPath), StringComparer.OrdinalIgnoreCase);
                bool addedAny = false;
                foreach (var a in aiItems)
                {
                    if (!string.IsNullOrWhiteSpace(scope) && !a.FullPath.StartsWith(scope, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    if (existing.Add(a.FullPath))
                    {
                        Results.Add(a);
                        addedAny = true;
                    }
                }

                if (addedAny)
                {
                    OnPropertyChanged(nameof(HasResults));
                    OnPropertyChanged(nameof(EmptyResultsVisibility));
                    SelectedResult ??= Results.FirstOrDefault();
                    StatusText = $"Found {Results.Count:N0} items (AI/OCR matches included)";
                }
            });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            App.WriteDebugLog("AI", $"Background AI search failed: {ex.Message}");
        }
    }

    private string[] _cachedAiCandidatePaths = Array.Empty<string>();
    private DateTime _aiCacheExpiresUtc = DateTime.MinValue;

    private async Task<string[]> GetCachedAiCandidatePathsAsync(CancellationToken token)
    {
        if (DateTime.UtcNow < _aiCacheExpiresUtc && _cachedAiCandidatePaths.Length > 0)
        {
            return _cachedAiCandidatePaths;
        }

        var imageQuery = new SearchQuery(string.Empty, FileCategory.Images, MaxResults: 24);
        var generalQuery = new SearchQuery(string.Empty, FileCategory.All, MaxResults: 200);
        var imageCandidates = await Task.Run(() => _searchEngine.SearchAsync(imageQuery, token), token);
        var generalCandidates = await Task.Run(() => _searchEngine.SearchAsync(generalQuery, token), token);

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var paths = new List<string>(224);
        foreach (var item in imageCandidates)
        {
            if (seen.Add(item.FullPath)) paths.Add(item.FullPath);
        }
        foreach (var item in generalCandidates)
        {
            if (!item.IsDirectory && seen.Add(item.FullPath)) paths.Add(item.FullPath);
        }

        _cachedAiCandidatePaths = paths.ToArray();
        _aiCacheExpiresUtc = DateTime.UtcNow.AddSeconds(5);
        return _cachedAiCandidatePaths;
    }

    public void ShowDuplicateResults(IReadOnlyList<string> duplicatePaths, string statusMessage)
    {
        Results.Clear();
        long? currentGroupSize = null;
        foreach (string path in duplicatePaths)
        {
            if (string.IsNullOrWhiteSpace(path)) continue;
            long sizeBytes = 0;
            DateTime modified = DateTime.MinValue;
            try
            {
                var info = new FileInfo(path);
                if (info.Exists)
                {
                    sizeBytes = info.Length;
                    modified = info.LastWriteTime;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

            bool isKeep = currentGroupSize != sizeBytes;
            currentGroupSize = sizeBytes;

            Results.Add(new SearchResultItem
            {
                Name = Path.GetFileName(path),
                FullPath = path,
                Extension = Path.GetExtension(path),
                SizeBytes = sizeBytes,
                LastModified = modified,
                BadgeText = isKeep ? "KEEP" : "DEL",
                BadgeBrush = isKeep ? "#16A34A" : "#DC2626"
            });
        }

        SelectedResult = Results.FirstOrDefault();
        OnPropertyChanged(nameof(HasResults));
        OnPropertyChanged(nameof(EmptyResultsVisibility));
        StatusText = statusMessage;
    }

    private void OnPropertyChanged(string propName)
    {
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(propName));
    }
}
