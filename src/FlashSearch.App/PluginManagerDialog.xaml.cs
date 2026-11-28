using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using FlashSearch.Core.Plugins;

namespace FlashSearch.App;

public partial class PluginManagerDialog : Window
{
    private readonly WasmPluginManager _pluginManager;
    private readonly PluginRegistry? _registry;
    private readonly string _pluginsDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FlashSearch", "Plugins");

    public sealed class PluginViewItem
    {
        public required string Id { get; init; }
        public required string Name { get; init; }
        public required string Version { get; init; }
        public required string Description { get; init; }
        public required string CategoryLabel { get; init; }
        public required bool IsBuiltIn { get; init; }
        public required bool IsEnabled { get; init; }
        public required bool IsQuarantined { get; init; }
        public required int ExecutionCount { get; init; }
        public string ExecutionCountText => $"Runs: {ExecutionCount:N0}";
        public required string StatusText { get; init; }
        public required string StatusBadgeBrush { get; init; }
        public required Visibility CanRetryVisibility { get; init; }
    }

    public PluginManagerDialog() : this(null, null) { }

    internal PluginManagerDialog(WasmPluginManager? pluginManager, PluginRegistry? registry = null)
    {
        _pluginManager = pluginManager ?? new WasmPluginManager();
        _registry = registry;
        InitializeComponent();
        Loaded += (_, _) => RefreshList();
    }

    private void RefreshList()
    {
        try
        {
            var items = new List<PluginViewItem>();

            if (_registry is not null)
            {
                foreach (var plugin in _registry.AllPlugins)
                {
                    var d = plugin.Descriptor;
                    bool isEnabled = _registry.IsEnabled(d.Id);
                    int executionCount = _registry.GetExecutionCount(d.Id);
                    items.Add(new PluginViewItem
                    {
                        Id = d.Id,
                        Name = d.Name,
                        Version = d.Version,
                        Description = d.Description,
                        CategoryLabel = FormatCategory(d.Category),
                        IsBuiltIn = true,
                        IsEnabled = isEnabled,
                        IsQuarantined = false,
                        ExecutionCount = executionCount,
                        StatusText = isEnabled ? "Active" : "Disabled",
                        StatusBadgeBrush = isEnabled ? "#10B981" : "#64748B",
                        CanRetryVisibility = Visibility.Collapsed
                    });
                }
            }

            var discovery = _pluginManager.Discover();
            foreach (var plugin in discovery.Plugins)
            {
                bool isQuarantined = _pluginManager.IsQuarantined(plugin.Manifest.Id);
                bool isEnabled = _pluginManager.IsEnabled(plugin.Manifest.Id);
                int executionCount = _pluginManager.GetExecutionCount(plugin.Manifest.Id);
                items.Add(new PluginViewItem
                {
                    Id = plugin.Manifest.Id,
                    Name = plugin.Manifest.Name,
                    Version = plugin.Manifest.Version,
                    Description = plugin.Manifest.Description,
                    CategoryLabel = "Wasm",
                    IsBuiltIn = false,
                    IsEnabled = isEnabled,
                    IsQuarantined = isQuarantined,
                    ExecutionCount = executionCount,
                    StatusText = isQuarantined ? "Quarantined" : (isEnabled ? "Active" : "Disabled"),
                    StatusBadgeBrush = isQuarantined ? "#EF4444" : (isEnabled ? "#10B981" : "#64748B"),
                    CanRetryVisibility = isQuarantined ? Visibility.Visible : Visibility.Collapsed
                });
            }

            PluginsListView.ItemsSource = items;
            if (items.Count == 0)
            {
                PluginsListView.Visibility = Visibility.Collapsed;
                EmptyStatePanel.Visibility = Visibility.Visible;
            }
            else
            {
                PluginsListView.Visibility = Visibility.Visible;
                EmptyStatePanel.Visibility = Visibility.Collapsed;
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Error discovering plugins: {ex.Message}", "Plugin Discovery Error", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnTogglePluginEnabledClick(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox { DataContext: PluginViewItem item } checkBox)
        {
            var enabled = checkBox.IsChecked == true;
            if (item.IsBuiltIn && _registry is not null)
            {
                _registry.SetEnabled(item.Id, enabled);
            }
            else
            {
                _pluginManager.SetEnabled(item.Id, enabled);
            }
            RefreshList();
        }
    }

    private static string FormatCategory(PluginCategory category) => category switch
    {
        PluginCategory.SearchProvider => "Search",
        PluginCategory.BentoAction => "Bento",
        PluginCategory.StashHandler => "Stash",
        PluginCategory.AiIntelligence => "AI",
        _ => "Plugin"
    };

    private void OnRetryPluginClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: PluginViewItem item })
        {
            _pluginManager.Retry(item.Id);
            RefreshList();
        }
    }

    private void OnOpenPluginsFolderClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(_pluginsDirectory);
            Process.Start(new ProcessStartInfo
            {
                FileName = _pluginsDirectory,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not open plugins folder: {ex.Message}", "FlashSearch", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OnRefreshClick(object sender, RoutedEventArgs e) => RefreshList();

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
