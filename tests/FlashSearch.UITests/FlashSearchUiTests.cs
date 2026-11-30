using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using FlaUI.Core;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.Input;
using FlaUI.Core.Tools;
using FlaUI.Core.WindowsAPI;
using FlaUI.UIA3;
using Xunit;

namespace FlashSearch.UITests;

[CollectionDefinition("FlashSearch.UI", DisableParallelization = true)]
public sealed class UiTestCollection { }

[Collection("FlashSearch.UI")]
public sealed class FlashSearchUiTests : IDisposable
{
    private Application? _app;
    private UIA3Automation? _automation;

    private static string ResolveExePath()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var portableCandidate = Path.Combine(dir.FullName, "FlashSearch-Portable", "FlashSearch.exe");
            if (File.Exists(portableCandidate))
            {
                return portableCandidate;
            }

            var candidate = Path.Combine(dir.FullName, "win-x64", "FlashSearch.exe");
            if (File.Exists(candidate))
            {
                return candidate;
            }
            dir = dir.Parent;
        }

        throw new FileNotFoundException("Could not locate FlashSearch-Portable/FlashSearch.exe or win-x64/FlashSearch.exe from test base directory.");
    }

    private Window LaunchAndGetMainWindow()
    {
        // Ensure no stale single-instance FlashSearch process blocks startup
        foreach (var existing in Process.GetProcessesByName("FlashSearch"))
        {
            try
            {
                existing.Kill(entireProcessTree: true);
                existing.WaitForExit(3000);
            }
            catch { }
        }

        var exePath = ResolveExePath();
        _automation = new UIA3Automation();
        _app = Application.Launch(exePath);

        var window = Retry.WhileNull(
            () => _app.GetMainWindow(_automation),
            timeout: TimeSpan.FromSeconds(15),
            interval: TimeSpan.FromMilliseconds(150)).Result;

        Assert.NotNull(window);
        window!.Focus();
        return window;
    }

    private static AutomationElement WaitForElement(Window window, string automationName, TimeSpan? timeout = null)
    {
        var el = Retry.WhileNull(
            () => window.FindFirstDescendant(cf => cf.ByName(automationName)),
            timeout: timeout ?? TimeSpan.FromSeconds(10),
            interval: TimeSpan.FromMilliseconds(100)).Result;

        Assert.NotNull(el);
        return el!;
    }

    private static void TypeQueryAndWaitForResults(Window window, string query)
    {
        var searchBox = WaitForElement(window, "Search query").AsTextBox();
        searchBox.Focus();
        searchBox.Text = query;

        var listBox = WaitForElement(window, "Search results list");
        var populated = Retry.WhileFalse(
            () => listBox.FindAllChildren(cf => cf.ByControlType(ControlType.ListItem)).Length > 0,
            timeout: TimeSpan.FromSeconds(20),
            interval: TimeSpan.FromMilliseconds(200)).Result;

        Assert.True(populated, $"Expected Search results list to populate for query '{query}'.");
    }

    [Fact]
    public void SearchAndCategoryFilter_ShouldPopulateAndFilterResults()
    {
        var window = LaunchAndGetMainWindow();

        TypeQueryAndWaitForResults(window, "a");

        var foldersPill = WaitForElement(window, "Folders").AsRadioButton();
        foldersPill.IsChecked = true;

        var allPill = WaitForElement(window, "All").AsRadioButton();
        allPill.IsChecked = true;

        var listBox = WaitForElement(window, "Search results list");
        var hasItems = Retry.WhileFalse(
            () => listBox.FindAllChildren(cf => cf.ByControlType(ControlType.ListItem)).Length > 0,
            timeout: TimeSpan.FromSeconds(5)).Result;
        Assert.True(hasItems);
    }

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKey(uint uCode, uint uMapType);

    private static void SendKey(Window window, VirtualKeyShort key)
    {
        try
        {
            Keyboard.Press(key);
        }
        catch (Win32Exception)
        {
            // Fallback for non-interactive/sandboxed sessions where SendInput is blocked by UIPI
            const uint wmKeyDown = 0x0100;
            const uint wmKeyUp = 0x0101;
            var hwnd = new IntPtr(window.Properties.NativeWindowHandle.Value);
            uint scanCode = MapVirtualKey((uint)key, 0);
            IntPtr downLParam = new IntPtr((long)(1u | (scanCode << 16)));
            IntPtr upLParam = new IntPtr((long)(1u | (scanCode << 16) | (1u << 30) | (1u << 31)));
            PostMessage(hwnd, wmKeyDown, new IntPtr((int)key), downLParam);
            PostMessage(hwnd, wmKeyUp, new IntPtr((int)key), upLParam);
        }
    }

    [Fact]
    public void KeyboardDownAndSpace_ShouldStashAndClearItem()
    {
        var window = LaunchAndGetMainWindow();
        TypeQueryAndWaitForResults(window, "a");

        var clearBtn = WaitForElement(window, "Clear stash tray").AsButton();
        Assert.False(clearBtn.IsEnabled);

        Thread.Sleep(500);
        var listBox = WaitForElement(window, "Search results list");
        var firstItem = Retry.WhileNull(
            () => listBox.FindFirstChild(cf => cf.ByControlType(ControlType.ListItem))?.AsListBoxItem(),
            timeout: TimeSpan.FromSeconds(5),
            interval: TimeSpan.FromMilliseconds(200)).Result;
        Assert.NotNull(firstItem);
        if (!firstItem!.IsSelected)
        {
            firstItem.Select();
        }
        listBox.Focus();
        Wait.UntilInputIsProcessed();

        SendKey(window, VirtualKeyShort.SPACE);
        Wait.UntilInputIsProcessed();

        var stashEnabled = Retry.WhileFalse(
            () => clearBtn.IsEnabled,
            timeout: TimeSpan.FromSeconds(5),
            interval: TimeSpan.FromMilliseconds(100)).Result;
        Assert.True(stashEnabled, "Pressing Space on a result should enable Clear stash tray.");

        var toggleDrawerBtn = WaitForElement(window, "Toggle stash tray drawer").AsButton();
        toggleDrawerBtn.Invoke();
        Wait.UntilInputIsProcessed();

        clearBtn.Invoke();
        var stashCleared = Retry.WhileTrue(
            () => clearBtn.IsEnabled,
            timeout: TimeSpan.FromSeconds(5),
            interval: TimeSpan.FromMilliseconds(100)).Result;
        Assert.True(stashCleared, "Clicking Clear stash tray should disable Clear button again.");
    }

    [Fact]
    public void ToggleActionCanvas_AndOpenPluginDialog_ShouldWork()
    {
        var window = LaunchAndGetMainWindow();

        var uploadBtn = WaitForElement(window, "Upload stashed files to Google Drive");
        Assert.NotNull(uploadBtn);

        var toggleDockBtn = WaitForElement(window, "Toggle action canvas").AsButton();
        toggleDockBtn.Invoke();

        var hidden = Retry.WhileFalse(
            () => window.FindFirstDescendant(cf => cf.ByName("Upload stashed files to Google Drive")) is null,
            timeout: TimeSpan.FromSeconds(5)).Result;
        Assert.True(hidden, "Action canvas should collapse when toggled off.");

        toggleDockBtn.Invoke();
        var restored = WaitForElement(window, "Upload stashed files to Google Drive", TimeSpan.FromSeconds(5));
        Assert.NotNull(restored);

        var pluginsBtn = WaitForElement(window, "Manage plugins and extensions").AsButton();
        pluginsBtn.Invoke();

        var modal = Retry.WhileNull(
            () => window.ModalWindows.FirstOrDefault(),
            timeout: TimeSpan.FromSeconds(5)).Result;
        Assert.NotNull(modal);
        modal!.Close();
    }

    [Fact]
    public void CloseButton_ShouldHideWindowToTrayInsteadOfExiting()
    {
        var window = LaunchAndGetMainWindow();
        var closeBtn = WaitForElement(window, "Close window").AsButton();
        closeBtn.Invoke();

        Thread.Sleep(500);
        Assert.False(_app!.HasExited, "Clicking Close should hide FlashSearch to the system tray instead of exiting.");
    }

    public void Dispose()
    {
        try
        {
            if (_app is not null && !_app.HasExited)
            {
                _app.Kill();
            }
        }
        catch { }
        _app?.Dispose();
        _automation?.Dispose();
    }
}
