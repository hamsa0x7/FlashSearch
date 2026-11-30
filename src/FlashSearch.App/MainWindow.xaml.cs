using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Interop;
using Microsoft.Win32;
using FlashSearch.Core.Interfaces;
using FlashSearch.Core.Models;
using FlashSearch.App.ViewModels;
using FlashSearch.Core.Services;
using FlashSearch.Core.Plugins;

namespace FlashSearch.App;

public partial class MainWindow : Wpf.Ui.Controls.FluentWindow
{
    private const int HotKeyId = 0x4653;
    private const int WmHotKey = 0x0312;
    private const uint ModAlt = 0x0001;
    private const uint ModControl = 0x0002;
    private const uint ModNoRepeat = 0x4000;
    private const uint VkSpace = 0x20;
    private const int WmDeviceChange = 0x0219;
    private const int WmQueryEndSession = 0x0011;
    private const int DbtDeviceArrival = 0x8000;
    private const int DbtDeviceRemoveComplete = 0x8004;
    private const int DbtDevTypVolume = 0x00000002;
    private readonly bool _useMockSearch;
    private readonly string _actionSettingsPath = FlashSearchPaths.GetDataFile("action-settings.json");
    private readonly PluginWorkerClient _pluginWorkerClient = new();
    private readonly WindowsShareSheet _windowsShareSheet = new();
    private DriveActionSettings _actionSettings = new();
    private string? _driveFolder;
    private string? _googleDriveClientSecretsPath;
    private readonly WasmPluginManager _pluginManager = new();
    private CancellationTokenSource? _activeFileActionCts;
    private TrayIconManager? _trayIconManager;
    private bool _isExplicitExit;
    public MainViewModel ViewModel { get; }
    private Point _resultsDragStart;
    private Point _stashDragStart;
    private int _stashDragSourceIndex;
    private bool _stashDragArmed;
    private Point _stashItemDragStart;
    private StashedItem? _stashItemDragCandidate;
    private bool _isSettingsDrawerOpen;
    public Task InitializationTask { get; private set; } = Task.CompletedTask;

    private static void Log(string msg) => App.WriteDebugLog("Window", msg);

    public MainWindow(bool useMockSearch = false)
    {
        _useMockSearch = useMockSearch;
        var actionSettings = LoadActionSettings();
        _actionSettings = actionSettings;
        _driveFolder = actionSettings.Folder;
        _googleDriveClientSecretsPath = actionSettings.GoogleClientSecretsPath;
        Log("Constructor start");
        InitializeComponent();
        Topmost = AppSettingsStore.Current.AlwaysOnTop;
        ApplySavedActionCardLayout();
        Log("InitializeComponent done");

        ISearchEngine searchEngine = useMockSearch
            ? new MockSearchEngine()
            : new FileSystemSearchEngine(new FileSystemSearchEngineOptions { EnableStartupCheckpoints = true });
        ViewModel = new MainViewModel(searchEngine, useMockSearch ? "quarterly report 2026" : string.Empty, useMockSearch);
        DataContext = ViewModel;
        Log("ViewModel set");

        SourceInitialized += OnSourceInitialized;

        _pluginManager.StateChanged += () => Dispatcher.InvokeAsync(RefreshQuarantineAlert);
        Loaded += (_, _) =>
        {
            InitializationTask = InitializeViewModelAsync();
            RefreshQuarantineAlert();
        };

        if (!useMockSearch)
        {
            _trayIconManager = new TrayIconManager(
                () => Dispatcher.InvokeAsync(ShowFromTray),
                () => Dispatcher.InvokeAsync(ExitApplication));
        }

        Closing += (s, e) =>
        {
            Log($"Closing event! Cancel={e.Cancel}, ExplicitExit={_isExplicitExit}");
            if (!_isExplicitExit && !_useMockSearch)
            {
                e.Cancel = true;
                HideToTray();
            }
        };
        Closed += (s, e) =>
        {
            Log("Closed event! Calling Application.Current.Shutdown()");
            _activeFileActionCts?.Cancel();
            _trayIconManager?.Dispose();
            _trayIconManager = null;
            ViewModel.Dispose();
            _windowsShareSheet.Dispose();
            var handle = new WindowInteropHelper(this).Handle;
            HwndSource.FromHwnd(handle)?.RemoveHook(WindowMessageHook);
            UnregisterHotKey(handle, HotKeyId);
            try
            {
                Application.Current.Shutdown();
            }
            catch (Exception ex)
            {
                Log($"Shutdown exception: {ex.Message}");
            }
        };

        // Window drag moving from top bar area, ignoring button and textbox clicks
        MouseDown += (s, e) =>
        {
            if (e.LeftButton == MouseButtonState.Pressed && e.GetPosition(this).Y < 75)
            {
                if (e.OriginalSource is DependencyObject dep &&
                    (FindParent<System.Windows.Controls.Primitives.ButtonBase>(dep) != null || FindParent<TextBox>(dep) != null))
                {
                    return;
                }

                try
                {
                    DragMove();
                }
                catch (InvalidOperationException ex)
                {
                    // DragMove requires the mouse left button to remain pressed during invocation
                    Trace.TraceInformation($"DragMove aborted: {ex.Message}");
                }
            }
        };

        KeyDown += OnWindowKeyDown;
        SettingsDrawerControl.CloseRequested += (_, _) => CloseSettingsDrawer();
        SettingsDrawerControl.SettingsSaved += async (_, _) =>
        {
            Topmost = AppSettingsStore.Current.AlwaysOnTop;
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
            {
                RegisterConfiguredHotKey(hwnd);
            }
            ViewModel.NotifyRootsChanged();
            await ViewModel.RefreshSearchAsync();
        };
        Log("Constructor end");
    }

    private async Task InitializeViewModelAsync()
    {
        Log("Loaded event start");
        try
        {
            await ViewModel.InitializeAsync();
            Log("ViewModel.InitializeAsync done");
        }
        catch (Exception exception)
        {
            Log($"ViewModel.InitializeAsync failed: {exception}");
            ViewModel.StatusText = $"Search initialization failed: {exception.Message}";
        }
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        Log("SourceInitialized");
        var handle = new WindowInteropHelper(this).Handle;
        if (!_useMockSearch)
        {
            PlaceNearCursor(handle);
        }

        var source = HwndSource.FromHwnd(handle);
        source?.AddHook(WindowMessageHook);
        RegisterConfiguredHotKey(handle);
    }

    private void RegisterConfiguredHotKey(IntPtr handle)
    {
        _ = UnregisterHotKey(handle, HotKeyId);
        var settings = AppSettingsStore.Current;
        uint mods = (settings.HotKeyModifiers != 0 ? settings.HotKeyModifiers : (ModControl | ModAlt)) | ModNoRepeat;
        uint vk = settings.HotKeyVirtualKey != 0 ? settings.HotKeyVirtualKey : VkSpace;
        string display = !string.IsNullOrWhiteSpace(settings.HotKeyDisplay) ? settings.HotKeyDisplay : "Ctrl+Alt+Space";
        if (!RegisterHotKey(handle, HotKeyId, mods, vk))
        {
            ViewModel.StatusText = $"Global shortcut {display} is already in use.";
        }
    }

    private IntPtr WindowMessageHook(IntPtr handle, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == WmHotKey && wParam.ToInt32() == HotKeyId)
        {
            FileDialogBridge.CaptureActiveFileDialog(handle);
            if (!IsVisible)
            {
                Show();
            }

            if (WindowState == WindowState.Minimized)
            {
                WindowState = WindowState.Normal;
            }

            NativeShellActions.ForceForegroundWindow(handle);
            Activate();
            SearchTextBox.Focus();
            Keyboard.Focus(SearchTextBox);
            handled = true;
        }
        else if (TaskbarAnchorHelper.IsTaskbarCreatedMessage(message) && _isTaskbarAnchored)
        {
            if (TaskbarAnchorHelper.TryComputeTaskbarAnchoredBounds(ActualWidth > 0 ? ActualWidth : Width, ActualHeight > 0 ? ActualHeight : Height, out double left, out double top))
            {
                Left = left;
                Top = top;
            }
        }
        else if (message == WmQueryEndSession)
        {
            _isExplicitExit = true;
            ViewModel.Dispose();
        }
        else if (message == WmDeviceChange &&
                 (wParam.ToInt32() == DbtDeviceArrival || wParam.ToInt32() == DbtDeviceRemoveComplete) &&
                 lParam != IntPtr.Zero &&
                 ViewModel.FolderSearchEngine is FileSystemSearchEngine fsEngine)
        {
            var header = System.Runtime.InteropServices.Marshal.PtrToStructure<DevBroadcastHdr>(lParam);
            if (header.DeviceType == DbtDevTypVolume)
            {
                var vol = System.Runtime.InteropServices.Marshal.PtrToStructure<DevBroadcastVolume>(lParam);
                var eventType = wParam.ToInt32();
                foreach (var driveRoot in GetDrivesFromMask(vol.UnitMask))
                {
                    if (eventType == DbtDeviceArrival)
                    {
                        _ = fsEngine.HandleVolumeConnectedAsync(driveRoot);
                    }
                    else
                    {
                        fsEngine.HandleVolumeDisconnected(driveRoot);
                    }
                }
            }
        }

        return IntPtr.Zero;
    }

    private static IEnumerable<string> GetDrivesFromMask(uint unitMask)
    {
        for (int i = 0; i < 26; i++)
        {
            if ((unitMask & (1u << i)) != 0)
            {
                yield return $"{(char)('A' + i)}:\\";
            }
        }
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct DevBroadcastHdr
    {
        public int Size;
        public int DeviceType;
        public int Reserved;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct DevBroadcastVolume
    {
        public int Size;
        public int DeviceType;
        public int Reserved;
        public uint UnitMask;
        public ushort Flags;
    }

    private void PlaceNearCursor(IntPtr windowHandle)
    {
        if (!GetCursorPos(out var cursor)) return;
        var monitor = MonitorFromPoint(cursor, 2);
        var monitorInfo = new MonitorInfo { Size = System.Runtime.InteropServices.Marshal.SizeOf<MonitorInfo>() };
        if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref monitorInfo)) return;

        var dpi = GetDpiForWindow(windowHandle);
        if (dpi == 0) dpi = 96;
        var scale = dpi / 96d;
        var width = (int)Math.Round(Width * scale);
        var height = (int)Math.Round(Height * scale);
        var work = monitorInfo.WorkArea;
        var left = Math.Clamp(cursor.X - width / 2, work.Left, Math.Max(work.Left, work.Right - width));
        var top = Math.Clamp(cursor.Y - height / 3, work.Top, Math.Max(work.Top, work.Bottom - height));
        _ = SetWindowPos(windowHandle, IntPtr.Zero, left, top, width, height, 0x0004);
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct NativePoint { public int X; public int Y; }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct NativeRect { public int Left; public int Top; public int Right; public int Bottom; }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, CharSet = System.Runtime.InteropServices.CharSet.Auto)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect MonitorArea;
        public NativeRect WorkArea;
        public uint Flags;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint virtualKey);

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(IntPtr window, int id);

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint point);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(NativePoint point, uint flags);

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Auto)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y, int width, int height, uint flags);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr window);

    private static T? FindParent<T>(DependencyObject? child) where T : DependencyObject
    {
        while (child != null)
        {
            if (child is T parent) return parent;
            child = VisualTreeHelper.GetParent(child);
        }
        return null;
    }

    private void OnMinimizeClick(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState.Minimized;
    }

    private void OnMaximizeClick(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        Log("OnCloseClick invoked");
        if (_useMockSearch)
        {
            Close();
        }
        else
        {
            HideToTray();
        }
    }

    private void ShowFromTray()
    {
        if (!IsVisible)
        {
            Show();
        }
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }
        Activate();
        Focus();
        SearchTextBox.Focus();
    }

    private void HideToTray()
    {
        Hide();
        ViewModel.StatusText = "Minimized to tray. Press Ctrl+Alt+Space to show FlashSearch.";
    }

    private void ExitApplication()
    {
        _isExplicitExit = true;
        Close();
    }

    private void OnQuickPaneDragOver(object sender, DragEventArgs e)
    {
        e.Effects = GetQuickPaneDropEffect(e);
        e.Handled = true;
    }

    private void OnQuickPaneDrop(object sender, DragEventArgs e)
    {
        e.Effects = DragDropEffects.None;
        e.Handled = true;
        var allowedEffect = GetQuickPaneDropEffect(e);
        if (allowedEffect == DragDropEffects.None ||
            e.Data.GetData(DataFormats.FileDrop) is not string[] { Length: > 0 } droppedPaths)
        {
            return;
        }

        if (ViewModel.PinDroppedPathsToQuickPane(droppedPaths))
        {
            e.Effects = allowedEffect;
        }
    }

    private static DragDropEffects GetQuickPaneDropEffect(DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return DragDropEffects.None;
        if ((e.AllowedEffects & DragDropEffects.Link) != 0) return DragDropEffects.Link;
        if ((e.AllowedEffects & DragDropEffects.Copy) != 0) return DragDropEffects.Copy;
        return DragDropEffects.None;
    }

    private void OnQuickPaneItemClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source &&
            FindParent<ListBoxItem>(source)?.DataContext is QuickPaneItem item &&
            item.IsDirectory)
        {
            ViewModel.ToggleScopeFromQuickPaneCommand.Execute(item);
        }
    }

    private void OnQuickPaneDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (QuickPaneListBox.SelectedItem is QuickPaneItem item &&
            (File.Exists(item.FullPath) || Directory.Exists(item.FullPath)))
        {
            try
            {
                Process.Start(new ProcessStartInfo(item.FullPath) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                ViewModel.StatusText = $"Unable to open '{item.DisplayName}': {ex.Message}";
            }
        }
    }

    private const string ActionCardDragFormat = "FlashSearch.ActionCardId";
    private Point _actionCardDragStart;
    private string? _actionCardDragId;

    private FrameworkElement[] GetActionCardElements() =>
        new FrameworkElement[] { CardDrive, CardArchive, CardShare, CardTools };

    private void ApplySavedActionCardLayout()
    {
        var settings = AppSettingsStore.Current;
        var cardsById = GetActionCardElements()
            .Where(c => c.Tag is string)
            .ToDictionary(c => (string)c.Tag, c => c, StringComparer.OrdinalIgnoreCase);

        if (settings.ActionCardOrder.Count > 0)
        {
            var ordered = new List<FrameworkElement>(cardsById.Count);
            foreach (var id in settings.ActionCardOrder)
            {
                if (cardsById.Remove(id, out var card))
                {
                    ordered.Add(card);
                }
            }
            ordered.AddRange(cardsById.Values);

            ActionCardsHost.Children.Clear();
            foreach (var card in ordered)
            {
                ActionCardsHost.Children.Add(card);
            }
            UpdateActionCardMargins();
        }

        foreach (var card in GetActionCardElements())
        {
            if (card.Tag is string id &&
                settings.ActionCardHeights.TryGetValue(id, out double h) &&
                h >= 46 && h <= 360)
            {
                card.Height = h;
            }
        }
    }

    private void UpdateActionCardMargins()
    {
        int count = ActionCardsHost.Children.Count;
        for (int i = 0; i < count; i++)
        {
            if (ActionCardsHost.Children[i] is FrameworkElement el)
            {
                el.Margin = i < count - 1 ? new Thickness(0, 0, 0, 12) : new Thickness(0);
            }
        }
    }

    private void PersistActionCardLayout()
    {
        var settings = AppSettingsStore.Current;
        settings.ActionCardOrder = ActionCardsHost.Children
            .OfType<FrameworkElement>()
            .Where(c => c.Tag is string)
            .Select(c => (string)c.Tag)
            .ToList();
        foreach (var card in GetActionCardElements())
        {
            if (card.Tag is string id && !double.IsNaN(card.Height))
            {
                settings.ActionCardHeights[id] = Math.Round(card.Height);
            }
        }
        AppSettingsStore.Save(settings);
    }

    private static bool IsInteractiveCardChild(DependencyObject? source)
    {
        while (source is not null)
        {
            if (source is System.Windows.Controls.Primitives.ButtonBase or System.Windows.Controls.Primitives.Thumb)
            {
                return true;
            }
            source = VisualTreeHelper.GetParent(source);
        }
        return false;
    }

    private void OnActionCardMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement card && card.Tag is string id &&
            !IsInteractiveCardChild(e.OriginalSource as DependencyObject))
        {
            _actionCardDragStart = e.GetPosition(ActionCardsHost);
            _actionCardDragId = id;
        }
        else
        {
            _actionCardDragId = null;
        }
    }

    private void OnActionCardMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || string.IsNullOrEmpty(_actionCardDragId)) return;

        var pos = e.GetPosition(ActionCardsHost);
        if (Math.Abs(pos.X - _actionCardDragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(pos.Y - _actionCardDragStart.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        if (sender is FrameworkElement card && string.Equals(card.Tag as string, _actionCardDragId, StringComparison.OrdinalIgnoreCase))
        {
            var id = _actionCardDragId;
            _actionCardDragId = null;
            var data = new DataObject(ActionCardDragFormat, id);
            DragDrop.DoDragDrop(card, data, DragDropEffects.Move);
        }
    }

    private void OnActionCardDragOver(object sender, DragEventArgs e)
    {
        if (TryHandleActionCardDragOver(e)) return;
        if (ReferenceEquals(sender, CardShare) && e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
            return;
        }
        e.Effects = DragDropEffects.None;
        e.Handled = true;
    }

    private void OnActionCardDrop(object sender, DragEventArgs e)
    {
        if (TryHandleActionCardDrop(sender, e)) return;
        if (ReferenceEquals(sender, CardShare) && e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
        {
            var validPaths = files.Where(PathExists).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (validPaths.Length > 0)
            {
                SharePaths(validPaths);
            }
            e.Handled = true;
        }
    }

    private bool TryHandleActionCardDragOver(DragEventArgs e)
    {
        if (e.Data.GetDataPresent(ActionCardDragFormat))
        {
            e.Effects = DragDropEffects.Move;
            e.Handled = true;
            return true;
        }
        return false;
    }

    private bool TryHandleActionCardDrop(object sender, DragEventArgs e)
    {
        if (sender is not FrameworkElement targetCard ||
            !e.Data.GetDataPresent(ActionCardDragFormat) ||
            e.Data.GetData(ActionCardDragFormat) is not string sourceId)
        {
            return false;
        }

        var sourceCard = GetActionCardElements()
            .FirstOrDefault(c => string.Equals(c.Tag as string, sourceId, StringComparison.OrdinalIgnoreCase));
        if (sourceCard is null || ReferenceEquals(sourceCard, targetCard))
        {
            e.Handled = true;
            return true;
        }

        int targetIndex = ActionCardsHost.Children.IndexOf(targetCard);
        if (targetIndex >= 0)
        {
            ActionCardsHost.Children.Remove(sourceCard);
            ActionCardsHost.Children.Insert(targetIndex, sourceCard);
            UpdateActionCardMargins();
            PersistActionCardLayout();
        }

        e.Handled = true;
        return true;
    }

    private void OnActionCardResizeDelta(object sender, System.Windows.Controls.Primitives.DragDeltaEventArgs e)
    {
        if (sender is not System.Windows.Controls.Primitives.Thumb thumb || thumb.Tag is not string id) return;
        var card = GetActionCardElements()
            .FirstOrDefault(c => string.Equals(c.Tag as string, id, StringComparison.OrdinalIgnoreCase));
        if (card is null) return;

        double current = double.IsNaN(card.Height) ? card.ActualHeight : card.Height;
        card.Height = Math.Clamp(current + e.VerticalChange, 46, 360);
    }

    private void OnActionCardResizeCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
    {
        PersistActionCardLayout();
    }

    private void OnResetCategoryClick(object sender, RoutedEventArgs e)
    {
        ViewModel.ResetCategoryToAll();
        SearchTextBox.Focus();
    }

    private void OnSearchContentsFromEmptyClick(object sender, RoutedEventArgs e)
    {
        ViewModel.SearchContentsForCurrentQuery();
        SearchTextBox.Focus();
    }

    private static string DescribeDraggedFiles(DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths || paths.Length == 0)
        {
            return "items";
        }

        long totalBytes = 0;
        int fileCount = 0;
        foreach (string path in paths)
        {
            try
            {
                if (File.Exists(path))
                {
                    totalBytes += new FileInfo(path).Length;
                    fileCount++;
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        string countLabel = paths.Length == 1 ? "1 item" : $"{paths.Length:N0} items";
        return fileCount > 0
            ? $"{countLabel} ({SearchResultItem.FormatFileSize(totalBytes)})"
            : countLabel;
    }

    private void ResetActionCardDropState()
    {
        if (TryFindResource("CardBorderDashed") is Brush dashedBrush)
        {
            DriveDropBorder.Stroke = dashedBrush;
            ArchiveDropBorder.Stroke = dashedBrush;
        }
        if (TryFindResource("CardBorderSubtle") is Brush subtleBrush)
        {
            CardTools.BorderBrush = subtleBrush;
        }
        DriveDropHintText.Text = "Drop to upload to My Drive";
        ArchiveDropHintText.Text = "Drop files · AES-256";
    }

    private void OnActionCardDragLeave(object sender, DragEventArgs e)
    {
        ResetActionCardDropState();
    }

    private void OnToolsCardDragOver(object sender, DragEventArgs e)
    {
        if (TryHandleActionCardDragOver(e)) return;
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            if (TryFindResource("RowSelectedBorder") is Brush accent)
            {
                CardTools.BorderBrush = accent;
            }
            ViewModel.StatusText = $"Drop onto Quick Tools to hash or rename {DescribeDraggedFiles(e)}.";
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
            return;
        }
        e.Effects = DragDropEffects.None;
        e.Handled = true;
    }

    private void OnToolsCardDrop(object sender, DragEventArgs e)
    {
        ResetActionCardDropState();
        if (TryHandleActionCardDrop(sender, e)) return;
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
        {
            OpenToolsDialog(files, 0);
            e.Handled = true;
        }
    }

    private void OnOpenChecksumToolClick(object sender, RoutedEventArgs e) => OpenToolsDialog(ResolveCurrentActionFiles(), 0);
    private void OnOpenRenameToolClick(object sender, RoutedEventArgs e) => OpenToolsDialog(ResolveCurrentActionFiles(), 1);
    private void OnOpenConvertToolClick(object sender, RoutedEventArgs e) => OpenToolsDialog(ResolveCurrentActionFiles(), 2);
    private void OnOpenScratchpadToolClick(object sender, RoutedEventArgs e) => OpenToolsDialog(ResolveCurrentActionFiles(), 3);

    private string[] ResolveCurrentActionFiles()
    {
        if (ViewModel.StashedItems.Count > 0)
        {
            return ViewModel.StashedItems.Select(s => s.FullPath).Where(File.Exists).ToArray();
        }
        return ResultsListView.SelectedItems.OfType<SearchResultItem>()
            .Select(r => r.FullPath)
            .Where(File.Exists)
            .ToArray();
    }

    private void OpenToolsDialog(IReadOnlyList<string> files, int tabIndex)
    {
        var dialog = new ToolsActionDialog(files, tabIndex) { Owner = this };
        dialog.ShowDialog();
    }

    private void OnManagePluginsClick(object sender, RoutedEventArgs e)
    {
        Log("OnManagePluginsClick invoked");
        var dialog = new PluginManagerDialog(_pluginManager, ViewModel.PluginRegistry) { Owner = this };
        dialog.ShowDialog();
        RefreshQuarantineAlert();
    }

    private async void OnExtractZipPluginClick(object sender, RoutedEventArgs e)
    {
        var files = ResolveCurrentActionFiles();
        var plugin = ViewModel.PluginRegistry.FindById<IBentoActionPlugin>("builtin.bento.unarchive");
        if (plugin is null || !ViewModel.PluginRegistry.IsEnabled(plugin.Descriptor.Id))
        {
            ViewModel.StatusText = "Unarchive plugin is disabled.";
            return;
        }

        try
        {
            var result = await plugin.ExecuteAsync(files);
            ViewModel.StatusText = result.Message;
            if (result.Success && result.OutputPaths is { Count: > 0 })
            {
                Process.Start("explorer.exe", $"\"{result.OutputPaths[0]}\"");
            }
        }
        catch (Exception ex)
        {
            ViewModel.StatusText = $"Unarchive failed: {ex.Message}";
        }
    }

    private async void OnFindDuplicatesClick(object sender, RoutedEventArgs e)
    {
        var plugin = ViewModel.PluginRegistry.FindById<IBentoActionPlugin>("builtin.bento.duplicates");
        if (plugin is null || !ViewModel.PluginRegistry.IsEnabled(plugin.Descriptor.Id))
        {
            ViewModel.StatusText = "Duplicate File Finder plugin is disabled.";
            return;
        }

        var files = ViewModel.StashedItems.Select(s => s.FullPath).ToArray();
        if (files.Length < 2)
        {
            var dialog = new OpenFolderDialog
            {
                Title = "Choose folder to scan for duplicate files"
            };
            if (dialog.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dialog.FolderName))
            {
                return;
            }
            files = [dialog.FolderName];
        }

        try
        {
            ViewModel.StatusText = "Scanning for duplicate files...";
            var result = await plugin.ExecuteAsync(files);
            ViewModel.StatusText = result.Message;
            if (result.Success && result.OutputPaths is { Count: > 0 } dupes)
            {
                ViewModel.ShowDuplicateResults(dupes, result.Message);
            }
        }
        catch (Exception ex)
        {
            ViewModel.StatusText = $"Duplicate scan failed: {ex.Message}";
        }
    }

    private async void OnFlattenStashPluginClick(object sender, RoutedEventArgs e)
    {
        var files = ViewModel.StashedItems.Select(s => s.FullPath).ToArray();
        if (files.Length == 0)
        {
            ViewModel.StatusText = "Stash Tray is empty.";
            return;
        }

        var plugin = ViewModel.PluginRegistry.FindById<IStashActionPlugin>("builtin.stash.flatten");
        if (plugin is null || !ViewModel.PluginRegistry.IsEnabled(plugin.Descriptor.Id))
        {
            ViewModel.StatusText = "Batch Flatten plugin is disabled.";
            return;
        }

        var dialog = new OpenFolderDialog
        {
            Title = "Choose destination folder to collect stashed files"
        };
        if (dialog.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            return;
        }

        try
        {
            var result = await plugin.ExecuteAsync(files, dialog.FolderName);
            ViewModel.StatusText = result.Message;
        }
        catch (Exception ex)
        {
            ViewModel.StatusText = $"Flatten failed: {ex.Message}";
        }
    }

    private async void OnCopyMarkdownLinksPluginClick(object sender, RoutedEventArgs e)
    {
        var files = ViewModel.StashedItems.Select(s => s.FullPath).ToArray();
        if (files.Length == 0)
        {
            files = ResolveCurrentActionFiles();
        }

        var plugin = ViewModel.PluginRegistry.FindById<IStashActionPlugin>("builtin.stash.copy-paths");
        if (plugin is null || !ViewModel.PluginRegistry.IsEnabled(plugin.Descriptor.Id))
        {
            ViewModel.StatusText = "Copy Markdown Links plugin is disabled.";
            return;
        }

        try
        {
            var result = await plugin.ExecuteAsync(files);
            if (result.Success && !string.IsNullOrEmpty(result.ClipboardText))
            {
                if (!TrySetClipboardText(result.ClipboardText))
                {
                    return;
                }
            }
            ViewModel.StatusText = result.Message;
        }
        catch (Exception ex)
        {
            ViewModel.StatusText = $"Copy Markdown Links failed: {ex.Message}";
        }
    }

    private async void OnAiSummarizeClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedResult is not { } item)
        {
            return;
        }

        if (!ViewModel.IsAiFeaturesEnabled)
        {
            ViewModel.StatusText = "Turn on the AI toggle beside the search bar to use Quick Summary.";
            return;
        }

        _inlinePreviewCts?.Cancel();
        _inlinePreviewCts?.Dispose();
        var cts = new CancellationTokenSource();
        _inlinePreviewCts = cts;
        _inlinePreviewItem = item;

        try
        {
            var summary = await ViewModel.PluginRegistry.SummarizeWithAiAsync(item.FullPath, aiEnabled: true, cts.Token);
            if (cts.IsCancellationRequested || !ReferenceEquals(_inlinePreviewCts, cts))
            {
                return;
            }
            if (string.IsNullOrWhiteSpace(summary))
            {
                ViewModel.StatusText = "No text or summary could be extracted from this file.";
                return;
            }

            InlinePreviewTitle.Text = $"Quick Summary — {item.Name}";
            InlinePreviewText.Text = summary;
            InlinePreviewText.Visibility = Visibility.Visible;
            InlinePreviewImage.Visibility = Visibility.Collapsed;
            InlinePreviewMarkdown.Visibility = Visibility.Collapsed;
            InlinePreviewStatus.Text = "AI Quick Summary (TF-IDF)";
            SlideOverPreviewPanel.Visibility = Visibility.Visible;
            ViewModel.StatusText = $"Summary ready for {item.Name}.";
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer preview or summary request.
        }
        catch (Exception ex)
        {
            if (!cts.IsCancellationRequested && ReferenceEquals(_inlinePreviewCts, cts))
            {
                ViewModel.StatusText = $"Quick Summary failed: {ex.Message}";
            }
        }
    }

    private void OnRetryQuarantinedPluginsClick(object sender, RoutedEventArgs e)
    {
        _pluginManager.RetryAllQuarantined();
        ViewModel.StatusText = "Cleared plugin quarantine.";
        RefreshQuarantineAlert();
    }

    private void RefreshQuarantineAlert()
    {
        var quarantined = _pluginManager.GetQuarantinedPluginIds();
        if (quarantined.Count == 0)
        {
            QuarantineAlertBanner.Visibility = Visibility.Collapsed;
            return;
        }

        QuarantineAlertText.Text = quarantined.Count == 1
            ? $"Plugin '{quarantined[0]}' quarantined"
            : $"{quarantined.Count} plugins quarantined";
        QuarantineAlertBanner.Visibility = Visibility.Visible;
    }

    private void OnResultsContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (Mouse.DirectlyOver is DependencyObject source && FindParent<ListBoxItem>(source)?.DataContext is SearchResultItem item)
        {
            ViewModel.SelectedResult = item;
            if (!ResultsListView.SelectedItems.Contains(item))
            {
                ResultsListView.SelectedItem = item;
            }

            var settings = AppSettingsStore.Current;
            if (settings.UseNativeShellContextMenu)
            {
                var selectedPaths = ResultsListView.SelectedItems.OfType<SearchResultItem>().Select(x => x.FullPath).ToArray();
                if (selectedPaths.Length == 0) selectedPaths = [item.FullPath];
                bool extended = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
                e.Handled = NativeShellContextMenu.TryShow(new WindowInteropHelper(this).Handle, selectedPaths, extended);
                return;
            }

            if (ResultsListView.ContextMenu is { } menu)
            {
                if (menu.Items.OfType<MenuItem>().FirstOrDefault(m => m.Name == "OpenAtLineMenuItem") is { } openAtLineItem)
                {
                    openAtLineItem.Visibility = item.HasContentMatch ? Visibility.Visible : Visibility.Collapsed;
                    openAtLineItem.Header = item.HasContentMatch
                        ? $"Open at line {item.ContentLineNumber}"
                        : "Open at line";
                }

                if (menu.Items.OfType<MenuItem>().FirstOrDefault(m => m.Name == "SendToFileDialogMenuItem") is { } dialogItem)
                {
                    dialogItem.Visibility = FileDialogBridge.HasActiveFileDialog ? Visibility.Visible : Visibility.Collapsed;
                }

                for (int i = menu.Items.Count - 1; i >= 0; i--)
                {
                    if (menu.Items[i] is FrameworkElement fe && Equals(fe.Tag, "CustomMenuItem"))
                    {
                        menu.Items.RemoveAt(i);
                    }
                }

                if (settings.CustomContextMenuItems.Count > 0)
                {
                    int insertIndex = Math.Max(0, menu.Items.Count - 3);
                    menu.Items.Insert(insertIndex++, new Separator { Tag = "CustomMenuItem" });
                    foreach (var custom in settings.CustomContextMenuItems)
                    {
                        var customItem = new MenuItem { Header = custom.Label, Tag = "CustomMenuItem" };
                        customItem.Click += (_, _) => ExecuteCustomContextMenuItem(custom, item);
                        menu.Items.Insert(insertIndex++, customItem);
                    }
                }
            }
        }
    }

    private void ExecuteCustomContextMenuItem(CustomContextMenuItem custom, SearchResultItem item)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(custom.Command))
            {
                return;
            }

            static string SanitizeArg(string value) =>
                value.Replace("\0", string.Empty)
                     .Replace("\r", string.Empty)
                     .Replace("\n", string.Empty)
                     .Replace("\"", "\\\"");

            var dir = Path.GetDirectoryName(item.FullPath) ?? string.Empty;
            var args = (custom.Arguments ?? string.Empty)
                .Replace("{path}", SanitizeArg(item.FullPath), StringComparison.OrdinalIgnoreCase)
                .Replace("{dir}", SanitizeArg(dir), StringComparison.OrdinalIgnoreCase)
                .Replace("{name}", SanitizeArg(item.Name), StringComparison.OrdinalIgnoreCase);

            Process.Start(new ProcessStartInfo
            {
                FileName = custom.Command.Trim(),
                Arguments = args,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            Log($"Custom context menu command failed: {ex.Message}");
            ViewModel.StatusText = $"Unable to run '{custom.Label}': {ex.Message}";
        }
    }

    private void OnOpenAtLineClick(object sender, RoutedEventArgs e)
    {
        ViewModel.OpenResultAtLine(ViewModel.SelectedResult);
    }

    private void OnResultsDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (Mouse.DirectlyOver is DependencyObject source && FindParent<ListBoxItem>(source)?.DataContext is SearchResultItem item)
        {
            ViewModel.SelectedResult = item;
            if (ViewModel.OpenResultCommand.CanExecute(item))
            {
                ViewModel.OpenResultCommand.Execute(item);
                e.Handled = true;
            }
        }
    }

    private void OnShowNativeShellMenuClick(object sender, RoutedEventArgs e)
    {
        var selectedPaths = ResultsListView.SelectedItems.OfType<SearchResultItem>().Select(x => x.FullPath).ToArray();
        if (selectedPaths.Length == 0 && ViewModel.SelectedResult is { } item)
        {
            selectedPaths = [item.FullPath];
        }
        if (selectedPaths.Length > 0)
        {
            bool extended = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
            NativeShellContextMenu.TryShow(new WindowInteropHelper(this).Handle, selectedPaths, extended);
        }
    }

    private bool _isTaskbarAnchored;

    private void OnToggleTaskbarAnchorClick(object sender, RoutedEventArgs e)
    {
        _isTaskbarAnchored = !_isTaskbarAnchored;
        if (_isTaskbarAnchored)
        {
            if (TaskbarAnchorHelper.TryComputeTaskbarAnchoredBounds(ActualWidth > 0 ? ActualWidth : Width, ActualHeight > 0 ? ActualHeight : Height, out double left, out double top))
            {
                Left = left;
                Top = top;
                ViewModel.StatusText = "Anchored above Windows taskbar.";
            }
        }
        else
        {
            PlaceNearCursor(new WindowInteropHelper(this).Handle);
            ViewModel.StatusText = "Returned to cursor-aware floating launcher.";
        }
    }

    private void OnSendToFileDialogClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedResult is not { } item)
        {
            return;
        }

        if (FileDialogBridge.TryNavigateActiveDialog(item.FullPath))
        {
            ViewModel.StatusText = $"Sent '{item.Name}' to active File Dialog.";
            Hide();
        }
        else
        {
            ViewModel.StatusText = "No active Windows Open/Save dialog found.";
        }
    }

    private void OnOpenSettingsClick(object sender, RoutedEventArgs e)
    {
        if (_isSettingsDrawerOpen)
        {
            CloseSettingsDrawer();
        }
        else
        {
            OpenSettingsDrawer();
        }
    }

    private void OnSettingsBackdropClick(object sender, MouseButtonEventArgs e) => CloseSettingsDrawer();

    private IInputElement? _focusBeforeSettingsDrawer;

    private void OpenSettingsDrawer()
    {
        _focusBeforeSettingsDrawer = Keyboard.FocusedElement;
        _isSettingsDrawerOpen = true;
        SettingsDrawerControl.LoadState(ViewModel.FolderSearchEngine);
        SettingsBackdrop.Visibility = Visibility.Visible;
        SettingsDrawerContainer.Visibility = Visibility.Visible;

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var slideIn = new DoubleAnimation(410, 0, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease };
        var fadeIn = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180));
        SettingsDrawerTransform.BeginAnimation(TranslateTransform.XProperty, slideIn);
        SettingsBackdrop.BeginAnimation(OpacityProperty, fadeIn);
        SettingsDrawerControl.Focus();
    }

    private void CloseSettingsDrawer()
    {
        if (!_isSettingsDrawerOpen) return;
        _isSettingsDrawerOpen = false;

        var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
        var slideOut = new DoubleAnimation(0, 410, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease };
        slideOut.Completed += (_, _) =>
        {
            if (!_isSettingsDrawerOpen)
            {
                SettingsDrawerContainer.Visibility = Visibility.Collapsed;
                SettingsBackdrop.Visibility = Visibility.Collapsed;
                _focusBeforeSettingsDrawer?.Focus();
                _focusBeforeSettingsDrawer = null;
            }
        };
        var fadeOut = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(160));
        SettingsDrawerTransform.BeginAnimation(TranslateTransform.XProperty, slideOut);
        SettingsBackdrop.BeginAnimation(OpacityProperty, fadeOut);
    }

    private void OnPreviewClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedResult is { } item)
        {
            if (AppSettingsStore.Current.SlideOverPreviewInActionPane && ViewModel.IsActionCanvasVisible)
            {
                _ = ShowInlinePreviewAsync(item);
                return;
            }
            if (FilePreviewerAdapter.TryPreviewExternal(item.FullPath))
            {
                return;
            }
            var preview = new PreviewWindow(item.FullPath, item.ContentOccurrences) { Owner = this };
            preview.Show();
        }
    }

    private CancellationTokenSource? _inlinePreviewCts;
    private SearchResultItem? _inlinePreviewItem;

    private void OnResultsSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!AppSettingsStore.Current.SlideOverPreviewInActionPane || !ViewModel.IsActionCanvasVisible)
        {
            return;
        }

        if (ViewModel.SelectedResult is { } item && !item.IsDirectory)
        {
            _ = ShowInlinePreviewAsync(item);
        }
    }

    private async Task ShowInlinePreviewAsync(SearchResultItem item)
    {
        _inlinePreviewCts?.Cancel();
        _inlinePreviewCts?.Dispose();
        var cts = new CancellationTokenSource();
        _inlinePreviewCts = cts;
        _inlinePreviewItem = item;

        InlinePreviewTitle.Text = item.Name;
        InlinePreviewStatus.Text = "Loading preview…";
        InlinePreviewText.Visibility = Visibility.Visible;
        InlinePreviewImage.Visibility = Visibility.Collapsed;
        InlinePreviewMarkdown.Visibility = Visibility.Collapsed;
        InlinePreviewText.Text = string.Empty;

        if (SlideOverPreviewPanel.Visibility != Visibility.Visible)
        {
            SlideOverPreviewPanel.Visibility = Visibility.Visible;
            var slide = new DoubleAnimation(24, 0, TimeSpan.FromMilliseconds(160))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            SlideOverPreviewTransform.BeginAnimation(TranslateTransform.XProperty, slide);
        }

        try
        {
            string ext = System.IO.Path.GetExtension(item.FullPath);
            if (PreviewWindow.IsArchiveExtension(ext))
            {
                string peek = await Task.Run(() => PreviewWindow.BuildArchivePeek(item.FullPath), cts.Token);
                if (cts.IsCancellationRequested) return;
                InlinePreviewText.Text = peek;
                InlinePreviewStatus.Text = "Archive peek · source handle closed";
                return;
            }

            if (ext.Equals(".pdf", StringComparison.OrdinalIgnoreCase) || PreviewWindow.IsMediaExtension(ext))
            {
                InlinePreviewText.Text = $"Rich {ext.ToUpperInvariant().TrimStart('.')} preview is available in the Pop-out viewer.";
                InlinePreviewStatus.Text = "Click 'Pop out' above for full PDF/Media playback";
                return;
            }

            bool isImage = PreviewWindow.IsImageExtension(ext);
            bool isText = PreviewWindow.IsTextExtension(ext);
            int limit = isImage ? 8 * 1024 * 1024 : isText ? 256 * 1024 : 64 * 1024;
            var (bytes, truncated) = await FileActionUtilities.ReadPreviewBytesAsync(item.FullPath, limit);
            if (cts.IsCancellationRequested) return;

            if (isImage)
            {
                using var ms = new MemoryStream(bytes, writable: false);
                var bitmap = new System.Windows.Media.Imaging.BitmapImage();
                bitmap.BeginInit();
                bitmap.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                bitmap.DecodePixelWidth = 1280;
                bitmap.StreamSource = ms;
                bitmap.EndInit();
                bitmap.Freeze();
                InlinePreviewImage.Source = bitmap;
                InlinePreviewImage.Visibility = Visibility.Visible;
                InlinePreviewText.Visibility = Visibility.Collapsed;
                InlinePreviewStatus.Text = truncated ? "Image preview (8 MB cap)" : "Image preview · zero-lock";
                return;
            }

            var encoding = isText
                ? SimdContentScanner.DetectEncoding(bytes.AsSpan(0, Math.Min(4096, bytes.Length)), out _)
                : ContentEncodingMode.Utf8;
            if (isText && (encoding != ContentEncodingMode.Utf8 || !bytes.Contains((byte)0)))
            {
                using var ms = new MemoryStream(bytes, writable: false);
                using var reader = new StreamReader(ms, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                string content = await reader.ReadToEndAsync(cts.Token);
                if (cts.IsCancellationRequested) return;

                if (ext.Equals(".md", StringComparison.OrdinalIgnoreCase))
                {
                    InlinePreviewMarkdown.Document = PreviewWindow.BuildMarkdownDocument(content);
                    InlinePreviewMarkdown.Visibility = Visibility.Visible;
                    InlinePreviewText.Visibility = Visibility.Collapsed;
                    InlinePreviewStatus.Text = "Markdown preview · zero-lock";
                }
                else
                {
                    InlinePreviewText.Text = content;
                    InlinePreviewStatus.Text = truncated ? "Text preview (256 KB cap)" : "Text preview · zero-lock";
                }
            }
            else
            {
                InlinePreviewText.Text = PreviewWindow.ToHexPreview(bytes);
                InlinePreviewStatus.Text = "Hex preview · zero-lock";
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            if (!cts.IsCancellationRequested)
            {
                InlinePreviewText.Text = $"Preview unavailable: {ex.Message}";
                InlinePreviewStatus.Text = "Preview error";
            }
        }
    }

    private void OnCloseInlinePreviewClick(object sender, RoutedEventArgs e)
    {
        _inlinePreviewCts?.Cancel();
        SlideOverPreviewPanel.Visibility = Visibility.Collapsed;
    }

    private void OnPopOutInlinePreviewClick(object sender, RoutedEventArgs e)
    {
        if (_inlinePreviewItem is { } item)
        {
            var preview = new PreviewWindow(item.FullPath, item.ContentOccurrences) { Owner = this };
            preview.Show();
        }
    }

    private void OnSelectAllDuplicatesClick(object sender, RoutedEventArgs e)
    {
        ResultsListView.SelectedItems.Clear();
        int count = 0;
        foreach (var item in ViewModel.Results)
        {
            if (string.Equals(item.BadgeText, "DEL", StringComparison.Ordinal))
            {
                ResultsListView.SelectedItems.Add(item);
                count++;
            }
        }
        ViewModel.StatusText = count > 0
            ? $"Selected {count:N0} redundant duplicate file{(count == 1 ? string.Empty : "s")} (KEEP originals untouched)."
            : "No redundant DEL items found in current results.";
    }

    private DateTime _duplicateDeleteArmedUntilUtc = DateTime.MinValue;
    private string[] _duplicateDeleteArmedPaths = Array.Empty<string>();

    private void OnDeleteSelectedDuplicatesClick(object sender, RoutedEventArgs e)
    {
        var selected = ResultsListView.SelectedItems.OfType<SearchResultItem>()
            .Where(i => !i.IsDirectory &&
                        !string.Equals(i.BadgeText, "KEEP", StringComparison.OrdinalIgnoreCase) &&
                        File.Exists(i.FullPath))
            .ToArray();

        if (selected.Length == 0)
        {
            _duplicateDeleteArmedUntilUtc = DateTime.MinValue;
            _duplicateDeleteArmedPaths = Array.Empty<string>();
            ViewModel.StatusText = "Select redundant (DEL) duplicate files to delete (KEEP originals are protected).";
            return;
        }

        string[] selectedPaths = selected.Select(i => i.FullPath).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToArray();
        long totalBytes = selected.Sum(i => Math.Max(0, i.SizeBytes));
        if (DateTime.UtcNow > _duplicateDeleteArmedUntilUtc ||
            !_duplicateDeleteArmedPaths.SequenceEqual(selectedPaths, StringComparer.OrdinalIgnoreCase))
        {
            _duplicateDeleteArmedUntilUtc = DateTime.UtcNow.AddSeconds(6);
            _duplicateDeleteArmedPaths = selectedPaths;
            ViewModel.StatusText = $"Click 'Delete Selected' again within 6s to move {selected.Length:N0} DEL file(s) ({SearchResultItem.FormatFileSize(totalBytes)}) to Recycle Bin.";
            return;
        }

        _duplicateDeleteArmedUntilUtc = DateTime.MinValue;
        _duplicateDeleteArmedPaths = Array.Empty<string>();

        int deleted = 0;
        foreach (var item in selected)
        {
            try
            {
                Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(
                    item.FullPath,
                    Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                    Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                ViewModel.Results.Remove(item);
                deleted++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                App.WriteDebugLog("Duplicates", $"Failed to recycle '{item.FullPath}': {ex.Message}");
            }
        }

        ViewModel.StatusText = $"Moved {deleted:N0} duplicate file(s) to the Recycle Bin.";
    }

    private void OnCopySelectedPathClick(object sender, RoutedEventArgs e)
    {
        var selectedPaths = ResultsListView.SelectedItems.OfType<SearchResultItem>()
            .Select(item => item.FullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (selectedPaths.Length == 0 && ViewModel.SelectedResult is { } selected)
        {
            selectedPaths = [selected.FullPath];
        }

        if (selectedPaths.Length > 0 && TrySetClipboardText(string.Join(Environment.NewLine, selectedPaths)))
        {
            ViewModel.StatusText = selectedPaths.Length == 1
                ? $"Copied path: {Path.GetFileName(selectedPaths[0])}"
                : $"Copied {selectedPaths.Length:N0} paths.";
        }
    }

    private void OnQuickShareClick(object sender, RoutedEventArgs e)
    {
        var selectedItems = ResultsListView.SelectedItems.OfType<SearchResultItem>()
            .Where(item => PathExists(item.FullPath))
            .DistinctBy(item => item.FullPath, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (selectedItems.Length == 0 && ViewModel.SelectedResult is { } selected && PathExists(selected.FullPath))
        {
            selectedItems = [selected];
        }

        if (selectedItems.Length == 0)
        {
            ViewModel.StatusText = "Select an existing file or folder before sharing.";
            return;
        }

        var paths = selectedItems.Select(item => item.FullPath).ToArray();
        SharePaths(paths);
    }

    private void SharePaths(string[] paths)
    {
        var owner = new WindowInteropHelper(this).Handle;
        if (paths.Select(Path.GetDirectoryName).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1)
        {
            ViewModel.StatusText = _windowsShareSheet.TryShow(owner, paths)
                ? $"Opened the Windows share sheet for {paths.Length:N0} items."
                : "Windows sharing could not start for this selection. Try sharing the items from File Explorer.";
            return;
        }

        ViewModel.StatusText = NativeShellContextMenu.TryInvokeVerb(owner, paths, "share")
            ? $"Opened the Windows share sheet for {paths.Length:N0} item{(paths.Length == 1 ? string.Empty : "s")}."
            : "Windows sharing is unavailable for this item. Try its native context menu.";
    }

    private int _localSendInProgress;

    private async void OnLocalSendShareClick(object sender, RoutedEventArgs e)
    {
        if (System.Threading.Interlocked.CompareExchange(ref _localSendInProgress, 1, 0) != 0)
        {
            ViewModel.StatusText = "A LocalSend transfer is already in progress.";
            return;
        }

        try
        {
            var files = ViewModel.StashedItems.Select(s => s.FullPath).Where(File.Exists).ToArray();
            if (files.Length == 0)
            {
                files = ResolveCurrentActionFiles().Where(File.Exists).ToArray();
            }

            if (files.Length == 0)
            {
                ViewModel.StatusText = "Select or stash at least one local file to send via LocalSend.";
                return;
            }

            using var transferCts = new System.Threading.CancellationTokenSource(TimeSpan.FromMinutes(10));
            ViewModel.StatusText = "Scanning LAN for LocalSend devices...";
            using var localSend = new LocalSendShareService();
            var peers = await localSend.DiscoverPeersAsync(TimeSpan.FromSeconds(2), transferCts.Token);
            if (peers.Count == 0)
            {
                ViewModel.StatusText = "No LocalSend devices found on LAN (ensure LocalSend is open on port 53317).";
                return;
            }

            LocalSendPeer? target = SelectLocalSendPeer(peers, files.Length);
            if (target is null)
            {
                ViewModel.StatusText = "LocalSend transfer canceled.";
                return;
            }

            ViewModel.StatusText = $"Sending {files.Length} file(s) to {target.Alias} ({target.Address})...";
            bool sent = await localSend.SendFilesAsync(target, files, transferCts.Token);
            ViewModel.StatusText = sent
                ? $"Sent {files.Length} file(s) to {target.Alias} via LocalSend."
                : $"LocalSend transfer to {target.Alias} was declined or failed.";
        }
        catch (Exception ex)
        {
            ViewModel.StatusText = $"LocalSend error: {ex.Message}";
        }
        finally
        {
            System.Threading.Interlocked.Exchange(ref _localSendInProgress, 0);
        }
    }

    private LocalSendPeer? SelectLocalSendPeer(IReadOnlyList<LocalSendPeer> peers, int fileCount)
    {
        foreach (var peer in peers)
        {
            var result = MessageBox.Show(
                this,
                $"Send {fileCount} file(s) to {peer.Alias} ({peer.DeviceModel} at {peer.Address}:{peer.Port}) via LocalSend?",
                "Confirm LocalSend Recipient",
                MessageBoxButton.YesNoCancel,
                MessageBoxImage.Question);

            if (result == MessageBoxResult.Yes)
            {
                return peer;
            }

            if (result == MessageBoxResult.Cancel)
            {
                return null;
            }
        }
        return null;
    }

    private void OnMiniWidgetOptionsClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { ContextMenu: { } menu } button)
        {
            menu.PlacementTarget = button;
            menu.IsOpen = true;
        }
    }

    private void OnResultsMouseDown(object sender, MouseButtonEventArgs e) => _resultsDragStart = e.GetPosition(ResultsListView);

    private void OnResultsMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed ||
            Math.Abs(e.GetPosition(ResultsListView).X - _resultsDragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(e.GetPosition(ResultsListView).Y - _resultsDragStart.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        var paths = ResultsListView.SelectedItems.OfType<SearchResultItem>()
            .Select(item => item.FullPath).Where(PathExists).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (paths.Length == 0 && ViewModel.SelectedResult is { } selected && PathExists(selected.FullPath))
        {
            paths = new[] { selected.FullPath };
        }

        StartFileDrag(paths, ResultsListView);
    }

    private void OnStash1DragOver(object sender, DragEventArgs e) => HandleStashDragOver(Stash1Border, e);
    private void OnStash2DragOver(object sender, DragEventArgs e) => HandleStashDragOver(Stash2Border, e);

    private static void HandleStashDragOver(Border target, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            target.BorderBrush = new SolidColorBrush(Color.FromRgb(0x38, 0xBD, 0xF8));
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }
        e.Handled = true;
    }

    private void OnStashDragLeave(object sender, DragEventArgs e)
    {
        if (sender is Border border && TryFindResource("CardBorderSubtle") is Brush brush)
        {
            border.BorderBrush = brush;
        }
    }

    private void OnStash1Drop(object sender, DragEventArgs e) => HandleStashDrop(Stash1Border, 1, e);
    private void OnStash2Drop(object sender, DragEventArgs e) => HandleStashDrop(Stash2Border, 2, e);

    private void HandleStashDrop(Border target, int stashIndex, DragEventArgs e)
    {
        if (TryFindResource("CardBorderSubtle") is Brush brush)
        {
            target.BorderBrush = brush;
        }

        if (e.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } paths)
        {
            ViewModel.AddPathsToStash(paths, stashIndex);
            e.Effects = DragDropEffects.Copy;
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }
        e.Handled = true;
    }

    private void OnStash1MouseDown(object sender, MouseButtonEventArgs e) => ArmStashDrag(sender, e, 1);
    private void OnStash2MouseDown(object sender, MouseButtonEventArgs e) => ArmStashDrag(sender, e, 2);

    private void ArmStashDrag(object sender, MouseButtonEventArgs e, int stashIndex)
    {
        _stashDragStart = e.GetPosition((IInputElement)sender);
        _stashDragSourceIndex = stashIndex;
        var btnContent = e.OriginalSource is DependencyObject source ? FindParent<Button>(source)?.Content?.ToString() : null;
        _stashDragArmed = e.OriginalSource is not DependencyObject dep ||
                          FindParent<Button>(dep) is null ||
                          btnContent is "Drag all" or "Drag";
    }

    private void OnStash1MouseMove(object sender, MouseEventArgs e) => TryStartStashDrag(sender, e, 1);
    private void OnStash2MouseMove(object sender, MouseEventArgs e) => TryStartStashDrag(sender, e, 2);

    private void TryStartStashDrag(object sender, MouseEventArgs e, int stashIndex)
    {
        if (!_stashDragArmed || _stashDragSourceIndex != stashIndex || e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        var position = e.GetPosition((IInputElement)sender);
        if (Math.Abs(position.X - _stashDragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(position.Y - _stashDragStart.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        _stashDragArmed = false;
        var items = stashIndex == 2 ? ViewModel.SecondaryStashedItems : ViewModel.StashedItems;
        StartFileDrag(items.Select(item => item.FullPath).Where(PathExists)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), (DependencyObject)sender);
    }

    private void OnStashItemMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject dep && FindParent<Button>(dep) is not null)
        {
            _stashItemDragCandidate = null;
            return;
        }

        _stashDragArmed = false;
        _stashItemDragStart = e.GetPosition((IInputElement)sender);
        _stashItemDragCandidate = (sender as FrameworkElement)?.DataContext as StashedItem;
    }

    private void OnStashItemMouseMove(object sender, MouseEventArgs e)
    {
        if (_stashItemDragCandidate is null || e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        var pos = e.GetPosition((IInputElement)sender);
        if (Math.Abs(pos.X - _stashItemDragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(pos.Y - _stashItemDragStart.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        var item = _stashItemDragCandidate;
        _stashItemDragCandidate = null;
        var parentList = FindParent<ListBox>((DependencyObject)sender);
        if (parentList is not null && parentList.SelectedItems.Contains(item) && parentList.SelectedItems.Count > 1)
        {
            var selectedPaths = parentList.SelectedItems.OfType<StashedItem>()
                .Select(s => s.FullPath)
                .Where(PathExists)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (selectedPaths.Length > 0)
            {
                StartFileDrag(selectedPaths, (DependencyObject)sender);
                return;
            }
        }

        if (PathExists(item.FullPath))
        {
            StartFileDrag(new[] { item.FullPath }, (DependencyObject)sender);
        }
    }

    private void StartFileDrag(IReadOnlyCollection<string> paths, DependencyObject source)
    {
        if (paths.Count > 0)
        {
            var data = new DataObject(DataFormats.FileDrop, paths.ToArray());
            DragDrop.DoDragDrop(source, data, DragDropEffects.Copy);
        }
    }

    private void OnUploadDragOver(object sender, DragEventArgs e)
    {
        if (TryHandleActionCardDragOver(e)) return;
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            if (TryFindResource("RowSelectedBorder") is Brush accent)
            {
                DriveDropBorder.Stroke = accent;
            }
            DriveDropHintText.Text = $"Drop to upload {DescribeDraggedFiles(e)}";
            e.Effects = DragDropEffects.Copy;
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }
        e.Handled = true;
    }

    private async void OnUploadDrop(object sender, DragEventArgs e)
    {
        ResetActionCardDropState();
        if (TryHandleActionCardDrop(sender, e)) return;
        try
        {
            if (e.Data.GetData(DataFormats.FileDrop) is string[] paths)
            {
                await UploadPathsAsync(paths);
            }
        }
        catch (Exception ex)
        {
            Log($"Drive drop failed: {ex.Message}");
            ViewModel.StatusText = $"Unable to read dropped items: {ex.Message}";
        }
    }

    private async void OnUploadClick(object sender, RoutedEventArgs e)
    {
        if (_activeFileActionCts is not null)
        {
            _activeFileActionCts.Cancel();
            ViewModel.StatusText = "Canceling Drive action…";
            return;
        }

        try
        {
            await UploadPathsAsync(ViewModel.StashedItems.Select(item => item.FullPath).ToArray());
        }
        catch (Exception ex)
        {
            Log($"Drive upload failed: {ex.Message}");
            ViewModel.StatusText = $"Drive upload failed: {ex.Message}";
        }
    }

    private async Task UploadPathsAsync(IReadOnlyCollection<string> sourcePaths)
    {
        if (_activeFileActionCts is not null)
        {
            ViewModel.StatusText = "A Drive action is already in progress.";
            return;
        }

        var paths = sourcePaths.Where(PathExists).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (paths.Length == 0)
        {
            ViewModel.StatusText = "Drop files here or stash files before uploading to Google Drive.";
            return;
        }

        _activeFileActionCts = new CancellationTokenSource();
        ViewModel.IsUploadInProgress = true;
        try
        {
            var cancellationToken = _activeFileActionCts.Token;
            if (_driveFolder is not null && Directory.Exists(_driveFolder))
            {
                var destination = Path.Combine(_driveFolder, "FlashSearch Drops");
                ViewModel.UploadProgress = 0;
                ViewModel.StatusText = "Copying files to the mounted Drive folder…";
                var copied = await Task.Run(() => CopyToFolder(paths, destination, progress =>
                {
                    if (!Dispatcher.HasShutdownStarted)
                    {
                        _ = Dispatcher.InvokeAsync(() => ViewModel.UploadProgress = progress);
                    }
                }, cancellationToken), cancellationToken);
                ViewModel.UploadProgress = 100;
                ViewModel.StatusText = $"Copied {copied:N0} file{(copied == 1 ? string.Empty : "s")} to {destination}.";
                return;
            }

            if (!string.IsNullOrWhiteSpace(_googleDriveClientSecretsPath) && File.Exists(_googleDriveClientSecretsPath))
            {
                await UploadToGoogleDriveAsync(paths, cancellationToken);
                return;
            }

            ViewModel.StatusText = "Configure a mounted Drive folder or Google Desktop OAuth client in Drive settings.";
            _ = ConfigureDriveSettings();
        }
        catch (OperationCanceledException)
        {
            ViewModel.StatusText = "Drive action canceled.";
        }
        catch (Exception exception)
        {
            ViewModel.StatusText = $"Drive action failed: {exception.Message}";
        }
        finally
        {
            _activeFileActionCts.Dispose();
            _activeFileActionCts = null;
            ViewModel.IsUploadInProgress = false;
        }
    }

    private async Task UploadToGoogleDriveAsync(IReadOnlyCollection<string> paths, CancellationToken cancellationToken)
    {
        ViewModel.UploadProgress = 0;
        ViewModel.StatusText = "Opening Google sign-in or resuming Drive upload…";
        try
        {
            var progress = new Progress<PluginWorkerMessage>(update =>
            {
                if (update.Type == "progress")
                {
                    ViewModel.UploadProgress = Math.Clamp(update.Progress, 0, 100);
                    ViewModel.StatusText = $"Uploading to Google Drive · {update.CompletedFiles:N0} of {update.TotalFiles:N0} files…";
                }
            });
            await _pluginWorkerClient.RunAsync(new PluginWorkerRequest(
                "google-drive-upload", paths.ToArray(), OAuthClientSecretsPath: _googleDriveClientSecretsPath), progress, cancellationToken);
            ViewModel.UploadProgress = 100;
            ViewModel.StatusText = "Uploaded files to Google Drive.";
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            ViewModel.StatusText = $"Google Drive upload failed: {exception.Message}";
        }
    }

    private void OnConfigureDriveClick(object sender, RoutedEventArgs e) => _ = ConfigureDriveSettings();

    private void OnConfigureArchiveClick(object sender, RoutedEventArgs e)
    {
        var dialog = new ArchiveSettingsDialog(_actionSettings.EncryptArchivesByDefault, _actionSettings.ArchiveCompressionLevel)
        {
            Owner = this
        };
        if (dialog.ShowDialog() != true) return;

        var updated = _actionSettings with
        {
            EncryptArchivesByDefault = dialog.EncryptByDefault,
            ArchiveCompressionLevel = dialog.CompressionLevel
        };
        if (SaveActionSettings(updated))
        {
            _actionSettings = updated;
            ViewModel.StatusText = "ZIP action settings saved.";
        }
    }

    private bool ConfigureDriveSettings()
    {
        var dialog = new DriveSettingsDialog(_driveFolder, _googleDriveClientSecretsPath) { Owner = this };
        if (dialog.ShowDialog() != true)
        {
            return false;
        }

        string? folder;
        string? clientSecretsPath;
        try
        {
            folder = dialog.MountedFolder is null ? null : Path.GetFullPath(dialog.MountedFolder);
            clientSecretsPath = dialog.OAuthClientPath is null ? null : Path.GetFullPath(dialog.OAuthClientPath);
            if (clientSecretsPath is not null)
            {
                using var secrets = JsonDocument.Parse(File.ReadAllText(clientSecretsPath));
                if (!secrets.RootElement.TryGetProperty("installed", out var installed) ||
                    !installed.TryGetProperty("client_id", out var clientId) ||
                    string.IsNullOrWhiteSpace(clientId.GetString()) ||
                    !installed.TryGetProperty("client_secret", out var clientSecret) ||
                    string.IsNullOrWhiteSpace(clientSecret.GetString()))
                {
                    ViewModel.StatusText = "Choose a Google OAuth client JSON file for a Desktop app.";
                    return false;
                }
            }

            var updated = _actionSettings with { Folder = folder, GoogleClientSecretsPath = clientSecretsPath };
            if (!SaveActionSettings(updated)) return false;
            _actionSettings = updated;
            _driveFolder = folder;
            _googleDriveClientSecretsPath = clientSecretsPath;
            ViewModel.StatusText = folder is not null
                ? $"Mounted Drive folder set to {folder}."
                : clientSecretsPath is not null
                    ? "Google Drive OAuth client configured. The first upload will open Google sign-in."
                    : "Google Drive upload settings cleared.";
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                                          System.Security.SecurityException or JsonException or ArgumentException)
        {
            ViewModel.StatusText = $"Could not save Drive settings: {exception.Message}";
            return false;
        }
    }

    private DriveActionSettings LoadActionSettings()
    {
        try
        {
            if (!File.Exists(_actionSettingsPath)) return new DriveActionSettings();
            var settings = JsonSerializer.Deserialize<DriveActionSettings>(File.ReadAllText(_actionSettingsPath));
            if (settings is null) return new DriveActionSettings();
            return settings with
            {
                Folder = string.IsNullOrWhiteSpace(settings.Folder) ? null : Path.GetFullPath(settings.Folder),
                GoogleClientSecretsPath = string.IsNullOrWhiteSpace(settings.GoogleClientSecretsPath)
                    ? null
                    : Path.GetFullPath(settings.GoogleClientSecretsPath),
                ArchiveCompressionLevel = Math.Clamp(settings.ArchiveCompressionLevel, 0, 9)
            };
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException or JsonException or ArgumentException)
        {
            Log($"Could not load action settings: {exception.Message}");
            return new DriveActionSettings();
        }
    }

    private bool SaveActionSettings(DriveActionSettings settings)
    {
        try
        {
            var settingsDirectory = Path.GetDirectoryName(_actionSettingsPath)!;
            Directory.CreateDirectory(settingsDirectory);
            var tempPath = _actionSettingsPath + ".tmp";
            File.WriteAllText(tempPath, JsonSerializer.Serialize(settings));
            File.Move(tempPath, _actionSettingsPath, overwrite: true);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException or JsonException)
        {
            ViewModel.StatusText = $"Could not save action settings: {exception.Message}";
            return false;
        }
    }

    private static int CopyToFolder(IReadOnlyList<string> sources, string destination, Action<double> reportProgress, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(destination);
        var excludedDirectory = Path.GetFullPath(destination).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var fileCount = EnumerateFiles(sources, cancellationToken, excludedDirectory).Count();
        var copied = 0;
        var lastProgress = -1;
        foreach (var source in EnumerateFiles(sources, cancellationToken, excludedDirectory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var requestedPath = Path.Combine(destination, source.RelativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(requestedPath)!);
            var target = GetUniquePath(requestedPath);
            var partialPath = Path.Combine(Path.GetDirectoryName(target)!, $".fastsearch-{Guid.NewGuid():N}.partial");
            try
            {
                using (var input = new FileStream(source.FullPath, FileMode.Open, FileAccess.Read,
                           FileShare.ReadWrite | FileShare.Delete, 128 * 1024, FileOptions.SequentialScan))
                using (var output = new FileStream(partialPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                           128 * 1024, FileOptions.SequentialScan))
                {
                    var buffer = new byte[128 * 1024];
                    while (true)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var read = input.Read(buffer, 0, buffer.Length);
                        if (read == 0) break;
                        output.Write(buffer, 0, read);
                    }
                }

                cancellationToken.ThrowIfCancellationRequested();
                File.Move(partialPath, target);
            }
            catch
            {
                try
                {
                    File.Delete(partialPath);
                }
                catch (Exception cleanupException) when (cleanupException is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                {
                    throw new IOException($"Drive copy failed and its incomplete temporary file could not be removed: {partialPath}", cleanupException);
                }
                throw;
            }
            copied++;
            var progress = fileCount == 0 ? 100 : Math.Min(100, (int)(100d * copied / fileCount));
            if (progress != lastProgress)
            {
                reportProgress(progress);
                lastProgress = progress;
            }
        }

        reportProgress(100);
        return copied;
    }

    private void OnArchiveDragOver(object sender, DragEventArgs e)
    {
        if (TryHandleActionCardDragOver(e)) return;
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            if (TryFindResource("RowSelectedBorder") is Brush accent)
            {
                ArchiveDropBorder.Stroke = accent;
            }
            ArchiveDropHintText.Text = $"Drop to zip {DescribeDraggedFiles(e)}";
            e.Effects = DragDropEffects.Copy;
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }
        e.Handled = true;
    }

    private async void OnArchiveDrop(object sender, DragEventArgs e)
    {
        ResetActionCardDropState();
        if (TryHandleActionCardDrop(sender, e)) return;
        try
        {
            if (e.Data.GetData(DataFormats.FileDrop) is string[] paths)
            {
                await CreateArchiveAsync(paths);
            }
        }
        catch (Exception ex)
        {
            Log($"Archive drop failed: {ex.Message}");
            ViewModel.StatusText = $"Unable to read dropped items: {ex.Message}";
        }
    }

    private async void OnCreateArchiveClick(object sender, RoutedEventArgs e)
    {
        if (_activeFileActionCts is not null)
        {
            _activeFileActionCts.Cancel();
            ViewModel.StatusText = "Canceling file action…";
            return;
        }

        try
        {
            await CreateArchiveAsync(ViewModel.StashedItems.Select(item => item.FullPath).ToArray());
        }
        catch (Exception ex)
        {
            Log($"Archive creation failed: {ex.Message}");
            ViewModel.StatusText = $"Archive creation failed: {ex.Message}";
        }
    }

    private async Task CreateArchiveAsync(IReadOnlyCollection<string> sourcePaths)
    {
        if (_activeFileActionCts is not null)
        {
            ViewModel.StatusText = "A file action is already in progress.";
            return;
        }

        var paths = sourcePaths.Where(PathExists).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (paths.Length == 0)
        {
            ViewModel.StatusText = "Drop files here or stash files before creating an archive.";
            return;
        }

        var dialog = new SaveFileDialog
        {
            Title = "Create encrypted ZIP archive",
            Filter = "ZIP archive (*.zip)|*.zip",
            AddExtension = true,
            DefaultExt = ".zip",
            FileName = "FlashSearch-Archive.zip"
        };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        var passwordDialog = new ArchivePasswordDialog(_actionSettings.EncryptArchivesByDefault) { Owner = this };
        if (passwordDialog.ShowDialog() != true)
        {
            return;
        }

        var archivePassword = passwordDialog.ArchivePassword;
        _activeFileActionCts = new CancellationTokenSource();
        ViewModel.StatusText = archivePassword is null ? "Creating ZIP archive…" : "Creating AES-256 encrypted ZIP archive…";
        try
        {
            var progress = new Progress<PluginWorkerMessage>(update =>
            {
                if (update.Type == "progress")
                {
                    ViewModel.StatusText = $"Adding files to ZIP · {update.CompletedFiles:N0} added.";
                }
            });
            await _pluginWorkerClient.RunAsync(new PluginWorkerRequest(
                "archive", paths, dialog.FileName, archivePassword,
                CompressionLevel: _actionSettings.ArchiveCompressionLevel), progress, _activeFileActionCts.Token);
            ViewModel.StatusText = $"Created {(archivePassword is null ? "unencrypted" : "AES-256 encrypted")} {Path.GetFileName(dialog.FileName)}.";
        }
        catch (OperationCanceledException)
        {
            ViewModel.StatusText = "Archive creation canceled.";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException)
        {
            ViewModel.StatusText = $"Archive creation failed: {exception.Message}";
        }
        finally
        {
            _activeFileActionCts.Dispose();
            _activeFileActionCts = null;
        }
    }

    private static IEnumerable<FileSource> EnumerateFiles(
        IEnumerable<string> sourcePaths,
        CancellationToken cancellationToken = default,
        string? excludedDirectory = null)
    {
        var pending = new Stack<(string Path, string RelativePath)>();
        var rootNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var sourcePath in sourcePaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sourceName = Path.GetFileName(sourcePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (string.IsNullOrWhiteSpace(sourceName)) sourceName = "Drive";
            var name = MakeUniqueRootName(sourceName, rootNames);
            pending.Push((sourcePath, name));
        }

        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (current, relativePath) = pending.Pop();
            if (excludedDirectory is not null && IsSameOrDescendant(current, excludedDirectory))
            {
                continue;
            }
            FileAttributes attributes;
            try { attributes = File.GetAttributes(current); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException) { continue; }

            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                continue;
            }

            if ((attributes & FileAttributes.Directory) == 0)
            {
                yield return new FileSource(current, relativePath);
                continue;
            }

            IEnumerable<string> children;
            try { children = Directory.EnumerateFileSystemEntries(current).ToArray(); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException) { continue; }
            foreach (var child in children)
            {
                var childName = Path.GetFileName(child);
                pending.Push((child, Path.Combine(relativePath, childName)));
            }
        }
    }

    private static bool IsSameOrDescendant(string path, string directory)
    {
        var fullPath = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return string.Equals(fullPath, directory, StringComparison.OrdinalIgnoreCase) ||
               fullPath.StartsWith(directory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static string GetUniquePath(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path)) return path;
        var folder = Path.GetDirectoryName(path)!;
        var stem = Path.GetFileNameWithoutExtension(path);
        var extension = Path.GetExtension(path);
        for (var index = 2; ; index++)
        {
            var candidate = Path.Combine(folder, $"{stem} ({index}){extension}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate)) return candidate;
        }
    }

    private static string MakeUniqueRootName(string name, HashSet<string> usedNames)
    {
        if (usedNames.Add(name)) return name;
        var stem = Path.GetFileNameWithoutExtension(name);
        var extension = Path.GetExtension(name);
        for (var index = 2; ; index++)
        {
            var candidate = $"{stem} ({index}){extension}";
            if (usedNames.Add(candidate)) return candidate;
        }
    }

    private static bool PathExists(string path) => File.Exists(path) || Directory.Exists(path);

    private sealed record FileSource(string FullPath, string RelativePath);
    private sealed record DriveActionSettings
    {
        public string? Folder { get; init; }
        public string? GoogleClientSecretsPath { get; init; }
        public bool EncryptArchivesByDefault { get; init; } = true;
        public int ArchiveCompressionLevel { get; init; } = 6;
    }

    private async void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if ((e.Key == Key.P || (e.Key == Key.System && e.SystemKey == Key.P)) &&
            Keyboard.Modifiers == ModifierKeys.Alt &&
            ViewModel.SelectedResult is { } selectedForPreview)
        {
            if (AppSettingsStore.Current.SlideOverPreviewInActionPane && ViewModel.IsActionCanvasVisible)
            {
                _ = ShowInlinePreviewAsync(selectedForPreview);
            }
            else if (!FilePreviewerAdapter.TryPreviewExternal(selectedForPreview.FullPath))
            {
                var preview = new PreviewWindow(selectedForPreview.FullPath, selectedForPreview.ContentOccurrences) { Owner = this };
                preview.Show();
            }
            e.Handled = true;
        }
        else if (e.Key == Key.B && Keyboard.Modifiers == ModifierKeys.Control)
        {
            ViewModel.ToggleQuickPaneCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.P && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && ViewModel.SelectedResult is { } selectedToPin)
        {
            ViewModel.PinToQuickPaneCommand.Execute(selectedToPin);
            e.Handled = true;
        }
        else if (e.Key == Key.OemComma && Keyboard.Modifiers == ModifierKeys.Control)
        {
            OnOpenSettingsClick(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (e.Key == Key.O && Keyboard.Modifiers == ModifierKeys.Control)
        {
            var dialog = new OpenFolderDialog
            {
                Title = "Add folders to Flash Search",
                Multiselect = true
            };

            if (dialog.ShowDialog(this) == true)
            {
                try
                {
                    await ViewModel.AddSearchRootsAsync(dialog.FolderNames);
                }
                catch (Exception ex)
                {
                    Log($"Failed to add search roots: {ex.Message}");
                    ViewModel.StatusText = $"Unable to add folders: {ex.Message}";
                }
            }

            e.Handled = true;
        }
        else if (!_isSettingsDrawerOpen && e.Key == Key.Space && Keyboard.Modifiers == ModifierKeys.None)
        {
            if (ResultsListView.IsKeyboardFocusWithin && ViewModel.SelectedResult != null)
            {
                var selectedItems = ResultsListView.SelectedItems.OfType<SearchResultItem>().ToArray();
                ViewModel.ToggleStash(selectedItems.Length == 0 ? new[] { ViewModel.SelectedResult! } : selectedItems);
                e.Handled = true;
            }
        }
        else if (!_isSettingsDrawerOpen && e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None)
        {
            if ((SearchTextBox.IsKeyboardFocused || ResultsListView.IsKeyboardFocusWithin) && ViewModel.SelectedResult != null)
            {
                ViewModel.OpenResultCommand.Execute(ViewModel.SelectedResult);
                e.Handled = true;
            }
        }
        else if (!_isSettingsDrawerOpen && e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control)
        {
            if (ViewModel.SelectedResult is { } selected &&
                (File.Exists(selected.FullPath) || Directory.Exists(selected.FullPath)))
            {
                NativeShellActions.OpenFolderAndSelectFile(selected.FullPath);
                e.Handled = true;
            }
        }
        else if (!_isSettingsDrawerOpen && e.Key == Key.System && e.SystemKey == Key.Enter && Keyboard.Modifiers == ModifierKeys.Alt)
        {
            if (ViewModel.SelectedResult is { } selected &&
                (File.Exists(selected.FullPath) || Directory.Exists(selected.FullPath)))
            {
                bool wasTopmost = Topmost;
                Topmost = false;
                try
                {
                    NativeShellActions.ShowFileProperties(selected.FullPath);
                }
                finally
                {
                    Topmost = wasTopmost;
                }
                e.Handled = true;
            }
        }
        else if (!_isSettingsDrawerOpen && e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Shift)
        {
            if (ViewModel.SelectedResult is { } selected && File.Exists(selected.FullPath))
            {
                bool wasTopmost = Topmost;
                Topmost = false;
                try
                {
                    NativeShellActions.ShowOpenWithDialog(selected.FullPath, new WindowInteropHelper(this).Handle);
                }
                finally
                {
                    Topmost = wasTopmost;
                }
                e.Handled = true;
            }
        }
        else if (!_isSettingsDrawerOpen && Keyboard.Modifiers == ModifierKeys.Control &&
                 e.Key >= Key.D1 && e.Key <= Key.D8)
        {
            int index = e.Key - Key.D1;
            if (index >= 0 && index < ResultsListView.Items.Count &&
                ResultsListView.Items[index] is SearchResultItem targetItem)
            {
                ViewModel.OpenResultCommand.Execute(targetItem);
                e.Handled = true;
            }
        }
        else if (!_isSettingsDrawerOpen && e.Key == Key.Down && Keyboard.Modifiers == ModifierKeys.None)
        {
            if (SearchTextBox.IsKeyboardFocused)
            {
                if (ResultsListView.Items.Count > 0)
                {
                    if (ResultsListView.SelectedIndex < 0) ResultsListView.SelectedIndex = 0;
                    ResultsListView.Focus();
                    var container = ResultsListView.ItemContainerGenerator.ContainerFromIndex(ResultsListView.SelectedIndex) as ListBoxItem;
                    container?.Focus();
                    e.Handled = true;
                }
            }
            else if (ResultsListView.IsKeyboardFocusWithin && ResultsListView.SelectedIndex < ResultsListView.Items.Count - 1)
            {
                ResultsListView.SelectedIndex++;
                ResultsListView.ScrollIntoView(ResultsListView.SelectedItem);
                var container = ResultsListView.ItemContainerGenerator.ContainerFromIndex(ResultsListView.SelectedIndex) as ListBoxItem;
                container?.Focus();
                e.Handled = true;
            }
        }
        else if (!_isSettingsDrawerOpen && e.Key == Key.Up && Keyboard.Modifiers == ModifierKeys.None)
        {
            if (ResultsListView.IsKeyboardFocusWithin && ResultsListView.SelectedIndex <= 0)
            {
                SearchTextBox.Focus();
                SearchTextBox.CaretIndex = SearchTextBox.Text.Length;
                e.Handled = true;
            }
            else if (ResultsListView.IsKeyboardFocusWithin && ResultsListView.SelectedIndex > 0)
            {
                ResultsListView.SelectedIndex--;
                ResultsListView.ScrollIntoView(ResultsListView.SelectedItem);
                var container = ResultsListView.ItemContainerGenerator.ContainerFromIndex(ResultsListView.SelectedIndex) as ListBoxItem;
                container?.Focus();
                e.Handled = true;
            }
        }
        else if (e.Key == Key.Escape)
        {
            if (_isSettingsDrawerOpen)
            {
                CloseSettingsDrawer();
                e.Handled = true;
            }
            else if (!string.IsNullOrEmpty(ViewModel.SearchText))
            {
                ViewModel.SearchText = string.Empty;
                e.Handled = true;
            }
            else
            {
                Log("Escape pressed with empty search, hiding");
                Hide();
                ViewModel.StatusText = "Hidden. Press Ctrl+Alt+Space to show Flash Search.";
            }
        }
    }

    private void OnResultsPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Space && Keyboard.Modifiers == ModifierKeys.None)
        {
            var selectedItems = ResultsListView.SelectedItems.OfType<SearchResultItem>().ToArray();
            if (selectedItems.Length == 0 && ViewModel.SelectedResult is { } selected)
            {
                selectedItems = new[] { selected };
            }

            if (selectedItems.Length > 0)
            {
                ViewModel.ToggleStash(selectedItems);
                e.Handled = true;
            }
        }
        else if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control)
        {
            var fileDrop = new System.Collections.Specialized.StringCollection();
            foreach (var item in ResultsListView.SelectedItems.OfType<SearchResultItem>())
            {
                if (File.Exists(item.FullPath) || Directory.Exists(item.FullPath))
                {
                    fileDrop.Add(item.FullPath);
                }
            }

            if (fileDrop.Count == 0 && ViewModel.SelectedResult is { } selected &&
                (File.Exists(selected.FullPath) || Directory.Exists(selected.FullPath)))
            {
                fileDrop.Add(selected.FullPath);
            }

            if (fileDrop.Count > 0)
            {
                try
                {
                    Clipboard.SetFileDropList(fileDrop);
                    ViewModel.StatusText = $"Copied {fileDrop.Count} item(s) to clipboard";
                }
                catch (System.Runtime.InteropServices.ExternalException ex)
                {
                    ViewModel.StatusText = $"Clipboard is busy: {ex.Message}";
                }
                e.Handled = true;
            }
        }
    }

    private void OnStashPreflightClick(object sender, RoutedEventArgs e)
    {
        ViewModel.RunStashPreflight();
    }

    private void OnExportStashManifestClick(object sender, RoutedEventArgs e)
    {
        if (!ViewModel.HasStashedItems) return;

        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Export Stash Manifest",
            Filter = "JSON manifest (*.json)|*.json|CSV manifest (*.csv)|*.csv",
            FileName = $"flashsearch-stash-{DateTime.Now:yyyyMMdd-HHmmss}.json"
        };

        if (dialog.ShowDialog(this) == true)
        {
            ViewModel.ExportStashManifest(dialog.FileName);
        }
    }

    private void OnRestoreStashHistoryClick(object sender, RoutedEventArgs e)
    {
        ViewModel.RestoreLatestStash();
    }

    private bool TrySetClipboardText(string text)
    {
        try
        {
            Clipboard.SetText(text);
            return true;
        }
        catch (System.Runtime.InteropServices.ExternalException ex)
        {
            ViewModel.StatusText = $"Clipboard is busy: {ex.Message}";
            return false;
        }
    }

    private void OnCopyAllStashPathsClick(object sender, RoutedEventArgs e)
    {
        var paths = ViewModel.StashedItems.Select(item => item.FullPath).ToArray();
        if (paths.Length > 0)
        {
            if (TrySetClipboardText(string.Join(Environment.NewLine, paths)))
            {
                ViewModel.StatusText = $"Copied {paths.Length:N0} stashed paths to clipboard.";
            }
        }
        else
        {
            ViewModel.StatusText = "No items in Stash Tray.";
        }
    }

    private void OnCopyAllStash2PathsClick(object sender, RoutedEventArgs e)
    {
        var paths = ViewModel.SecondaryStashedItems.Select(item => item.FullPath).ToArray();
        if (paths.Length > 0)
        {
            if (TrySetClipboardText(string.Join(Environment.NewLine, paths)))
            {
                ViewModel.StatusText = $"Copied {paths.Length:N0} Stash 2 paths to clipboard.";
            }
        }
        else
        {
            ViewModel.StatusText = "No items in Stash 2.";
        }
    }

    private async void OnCreateArchiveFromStash2Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.SecondaryStashedItems.Count > 0)
        {
            try
            {
                await CreateArchiveAsync(ViewModel.SecondaryStashedItems.Select(item => item.FullPath).ToArray());
            }
            catch (Exception ex)
            {
                Log($"Stash 2 archive creation failed: {ex.Message}");
                ViewModel.StatusText = $"Archive creation failed: {ex.Message}";
            }
        }
    }

    private async void OnUploadStash2Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.SecondaryStashedItems.Count > 0)
        {
            try
            {
                await UploadPathsAsync(ViewModel.SecondaryStashedItems.Select(item => item.FullPath).ToArray());
            }
            catch (Exception ex)
            {
                Log($"Stash 2 Drive upload failed: {ex.Message}");
                ViewModel.StatusText = $"Drive upload failed: {ex.Message}";
            }
        }
    }

    private void OnOpenStashedFoldersClick(object sender, RoutedEventArgs e)
    {
        var paths = ViewModel.StashedItems.Select(item => item.FullPath).Where(PathExists).ToArray();
        var folders = paths.Select(p => Directory.Exists(p) ? p : Path.GetDirectoryName(p))
                           .Where(d => !string.IsNullOrEmpty(d) && Directory.Exists(d))
                           .Distinct(StringComparer.OrdinalIgnoreCase)
                           .Take(5)
                           .ToArray();

        int opened = 0;
        foreach (var folder in folders)
        {
            try
            {
                Process.Start(new ProcessStartInfo(folder!) { UseShellExecute = true });
                opened++;
            }
            catch (Exception ex)
            {
                Log($"Failed to open folder '{folder}': {ex.Message}");
            }
        }

        if (opened > 0)
        {
            ViewModel.StatusText = $"Opened {opened} folder{(opened == 1 ? string.Empty : "s")} in File Explorer.";
        }
        else if (folders.Length > 0)
        {
            ViewModel.StatusText = "Could not open selected folders in File Explorer.";
        }
    }
}

