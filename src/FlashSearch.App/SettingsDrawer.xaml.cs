using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using FlashSearch.Core.Interfaces;
using Microsoft.Win32;

namespace FlashSearch.App;

public partial class SettingsDrawer : UserControl
{
    private IFolderSearchEngine? _folderEngine;
    private readonly List<string> _exclusions = new();
    private readonly List<CustomContextMenuItem> _customMenuItems = new();
    private bool _exclusionsDirty;

    public event EventHandler? CloseRequested;
    public event EventHandler? SettingsSaved;

    public SettingsDrawer()
    {
        InitializeComponent();
    }

    public void LoadState(IFolderSearchEngine? folderEngine)
    {
        _folderEngine = folderEngine;
        _exclusions.Clear();
        _customMenuItems.Clear();
        _exclusionsDirty = false;
        StatusLabel.Text = string.Empty;

        if (_folderEngine is not null)
        {
            RootsListBox.ItemsSource = _folderEngine.SearchRoots.ToList();
            _exclusions.AddRange(_folderEngine.ExcludedPaths);
            ExclusionsListBox.ItemsSource = _exclusions.ToList();
        }
        else
        {
            RootsListBox.ItemsSource = Array.Empty<string>();
            ExclusionsListBox.ItemsSource = Array.Empty<string>();
        }

        var appSettings = AppSettingsStore.Current;
        UseNativeShellMenuCheckBox.IsChecked = appSettings.UseNativeShellContextMenu;
        PersistStashCheckBox.IsChecked = appSettings.PersistStashAcrossRestarts;
        AlwaysOnTopCheckBox.IsChecked = appSettings.AlwaysOnTop;
        ThemeComboBox.SelectedIndex = string.Equals(appSettings.Theme, ThemeManager.ObsidianAmber, StringComparison.OrdinalIgnoreCase) ? 1 : 0;

        foreach (var item in appSettings.CustomContextMenuItems)
        {
            _customMenuItems.Add(new CustomContextMenuItem
            {
                Label = item.Label,
                Command = item.Command,
                Arguments = item.Arguments
            });
        }
        CustomMenuListBox.ItemsSource = _customMenuItems.ToList();
    }

    private void OnTabChanged(object sender, RoutedEventArgs e)
    {
        if (IndexingPanel is null || ContextMenuPanel is null || GeneralPanel is null) return;
        IndexingPanel.Visibility = TabIndexing.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        ContextMenuPanel.Visibility = TabContextMenu.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        GeneralPanel.Visibility = TabGeneral.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void OnAddRootClick(object sender, RoutedEventArgs e)
    {
        if (_folderEngine is null) return;
        var owner = Window.GetWindow(this);
        var dialog = new OpenFolderDialog { Title = "Select folder to index", Multiselect = true };
        if ((owner is not null ? dialog.ShowDialog(owner) : dialog.ShowDialog()) != true) return;

        foreach (var folder in dialog.FolderNames)
        {
            try
            {
                await _folderEngine.AddSearchRootAsync(folder);
            }
            catch (Exception ex)
            {
                StatusLabel.Text = ex.Message;
            }
        }

        RootsListBox.ItemsSource = _folderEngine.SearchRoots.ToList();
    }

    private async void OnRemoveRootClick(object sender, RoutedEventArgs e)
    {
        if (_folderEngine is null || RootsListBox.SelectedItem is not string selected) return;
        try
        {
            await _folderEngine.RemoveSearchRootAsync(selected);
            RootsListBox.ItemsSource = _folderEngine.SearchRoots.ToList();
            StatusLabel.Text = $"Removed {selected}";
        }
        catch (Exception ex)
        {
            StatusLabel.Text = $"Failed to remove folder: {ex.Message}";
        }
    }

    private async void OnReindexClick(object sender, RoutedEventArgs e)
    {
        if (_folderEngine is null) return;
        StatusLabel.Text = "Re-indexing…";
        try
        {
            await _folderEngine.ReindexAsync();
            StatusLabel.Text = "Re-index complete.";
        }
        catch (Exception ex)
        {
            StatusLabel.Text = $"Re-index failed: {ex.Message}";
        }
    }

    private void OnAddExclusionClick(object sender, RoutedEventArgs e)
    {
        var value = ExclusionInputBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(value)) return;
        if (!_exclusions.Contains(value, StringComparer.OrdinalIgnoreCase))
        {
            _exclusions.Add(value);
            _exclusionsDirty = true;
            ExclusionsListBox.ItemsSource = _exclusions.ToList();
        }
        ExclusionInputBox.Clear();
    }

    private void OnBrowseExclusionClick(object sender, RoutedEventArgs e)
    {
        var owner = Window.GetWindow(this);
        var dialog = new OpenFolderDialog { Title = "Select drive or folder to exclude" };
        bool? ok = owner is not null ? dialog.ShowDialog(owner) : dialog.ShowDialog();
        if (ok == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            if (!_exclusions.Contains(dialog.FolderName, StringComparer.OrdinalIgnoreCase))
            {
                _exclusions.Add(dialog.FolderName);
                _exclusionsDirty = true;
                ExclusionsListBox.ItemsSource = _exclusions.ToList();
            }
        }
    }

    private void OnRemoveExclusionClick(object sender, RoutedEventArgs e)
    {
        if (ExclusionsListBox.SelectedItem is not string selected) return;
        _exclusions.RemoveAll(x => string.Equals(x, selected, StringComparison.OrdinalIgnoreCase));
        _exclusionsDirty = true;
        ExclusionsListBox.ItemsSource = _exclusions.ToList();
    }

    private void OnAddMenuItemClick(object sender, RoutedEventArgs e)
    {
        var label = MenuLabelBox.Text.Trim();
        var cmd = MenuCommandBox.Text.Trim();
        var args = MenuArgsBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(label) || string.IsNullOrWhiteSpace(cmd))
        {
            StatusLabel.Text = "Enter both a menu label and a command.";
            return;
        }

        _customMenuItems.Add(new CustomContextMenuItem
        {
            Label = label,
            Command = cmd,
            Arguments = string.IsNullOrWhiteSpace(args) ? "\"{path}\"" : args
        });
        CustomMenuListBox.ItemsSource = _customMenuItems.ToList();
        MenuLabelBox.Clear();
        MenuCommandBox.Clear();
        MenuArgsBox.Text = "\"{path}\"";
        StatusLabel.Text = $"Added '{label}'.";
    }

    private void OnRemoveMenuItemClick(object sender, RoutedEventArgs e)
    {
        if (CustomMenuListBox.SelectedItem is not CustomContextMenuItem selected) return;
        _customMenuItems.Remove(selected);
        CustomMenuListBox.ItemsSource = _customMenuItems.ToList();
    }

    private async void OnSaveClick(object sender, RoutedEventArgs e)
    {
        var current = AppSettingsStore.Current;
        bool persistStash = PersistStashCheckBox.IsChecked == true;
        var selectedTheme = (ThemeComboBox.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? ThemeManager.MidnightSlate;
        if (!AppSettingsStore.Save(new AppUserSettings
        {
            UseNativeShellContextMenu = UseNativeShellMenuCheckBox.IsChecked == true,
            IsAiFeaturesEnabled = current.IsAiFeaturesEnabled,
            PersistStashAcrossRestarts = persistStash,
            AlwaysOnTop = AlwaysOnTopCheckBox.IsChecked == true,
            Theme = selectedTheme,
            CustomContextMenuItems = _customMenuItems.ToList()
        }))
        {
            StatusLabel.Text = "Could not save settings to disk.";
            return;
        }

        ThemeManager.ApplyTheme(selectedTheme);

        if (!persistStash)
        {
            StashStore.ClearPersisted();
        }

        if (_exclusionsDirty && _folderEngine is not null)
        {
            StatusLabel.Text = "Applying exclusions…";
            try
            {
                await _folderEngine.SetExcludedPathsAsync(_exclusions);
            }
            catch (Exception ex)
            {
                StatusLabel.Text = $"Failed to apply exclusions: {ex.Message}";
                return;
            }
        }

        SettingsSaved?.Invoke(this, EventArgs.Empty);
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    private void OnCloseDrawerClick(object sender, RoutedEventArgs e)
    {
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }
}
