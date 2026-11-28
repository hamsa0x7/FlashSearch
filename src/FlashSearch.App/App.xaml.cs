using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Wpf.Ui.Appearance;

namespace FlashSearch.App;

/// <summary>
/// Interaction logic for App.xaml
/// </summary>
public partial class App : Application
{
    private static readonly string DebugLogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FlashSearch", "Logs", "FlashSearch_Debug.log");
    private Mutex? _singleInstanceMutex;

    internal static void WriteDebugLog(string source, string msg)
    {
        try
        {
            var dir = Path.GetDirectoryName(DebugLogPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            File.AppendAllText(DebugLogPath, $"[{DateTime.Now:HH:mm:ss.fff}] [{source}] {msg}\n");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            System.Diagnostics.Trace.TraceWarning($"Log writing failed: {ex.Message}");
        }
    }

    private static void Log(string msg) => WriteDebugLog("App", msg);

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var commandLine = Environment.GetCommandLineArgs();
        _singleInstanceMutex = new Mutex(initiallyOwned: true,
            $"Local\\FlashSearch-{Environment.UserName}", out var createdNew);
        if (!createdNew)
        {
            var existingWindow = FindWindow(null, "FlashSearch");
            if (existingWindow == IntPtr.Zero)
            {
                existingWindow = FindWindow(null, "Flash Search");
            }
            if (existingWindow != IntPtr.Zero)
            {
                _ = ShowWindow(existingWindow, 5);
                _ = SetForegroundWindow(existingWindow);
                _ = PostMessage(existingWindow, 0x0312, new IntPtr(0x4653), IntPtr.Zero);
            }

            Shutdown(0);
            return;
        }

        Exit += (_, _) =>
        {
            try
            {
                _singleInstanceMutex?.ReleaseMutex();
            }
            catch (ApplicationException)
            {
                // Mutex may not be owned by the exiting thread
            }
            _singleInstanceMutex?.Dispose();
            _singleInstanceMutex = null;
        };

        Log($"App Started. ProcessPath: {Environment.ProcessPath}");

        Exit += (s, ev) => Log($"Application Exit event! ExitCode={ev.ApplicationExitCode}");

        AppDomain.CurrentDomain.UnhandledException += (s, args) =>
        {
            Log($"AppDomain Exception: {args.ExceptionObject}");
        };

        TaskScheduler.UnobservedTaskException += (s, args) =>
        {
            Log($"Unobserved Task Exception: {args.Exception}");
            args.SetObserved();
        };

        DispatcherUnhandledException += (s, args) =>
        {
            Log($"Dispatcher Exception: {args.Exception}");
            args.Handled = true;
            MessageBox.Show($"Flash Search encountered an unexpected error and will close.\n\n{args.Exception.Message}",
                "Flash Search", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(-1);
        };

        try
        {
            ApplicationThemeManager.Apply(ApplicationTheme.Dark);
            ThemeManager.ApplyTheme(AppSettingsStore.Current.Theme);
            Log("Theme applied");
        }
        catch (Exception ex)
        {
            Log($"Theme Apply Exception: {ex.Message}");
        }

        var cmdArgs = commandLine;
        var useMockSearch = cmdArgs.Any(a => a.Equals("--screenshot", StringComparison.OrdinalIgnoreCase));
        Log($"CommandLineArgs: {string.Join(" ", cmdArgs)}");

        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        Log($"ShutdownMode set to: {ShutdownMode}");

        var mainWindow = new MainWindow(useMockSearch);
        MainWindow = mainWindow;
        Log($"MainWindow assigned. Windows.Count={Windows.Count}");

        if (useMockSearch)
        {
            mainWindow.Loaded += async (s, ev) =>
            {
                try
                {
                    Log("Rendering screenshot in Loaded event...");
                    mainWindow.Width = 880;
                    mainWindow.Height = 600;
                    await mainWindow.InitializationTask;

                    mainWindow.Measure(new Size(880, 600));
                    mainWindow.Arrange(new Rect(0, 0, 880, 600));
                    mainWindow.UpdateLayout();

                    var rtb = new RenderTargetBitmap(880, 600, 96, 96, PixelFormats.Pbgra32);
                    rtb.Render(mainWindow);

                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(rtb));
                    var outPath = Path.Combine(AppContext.BaseDirectory, "rendered_window.png");
                    using (var fs = File.Create(outPath))
                    {
                        encoder.Save(fs);
                    }
                    Log($"Screenshot saved successfully to {outPath}");
                }
                catch (Exception ex)
                {
                    Log($"Screenshot Error: {ex.Message}");
                }
                finally
                {
                    Shutdown(0);
                }
            };

            mainWindow.Show();
            return;
        }

        mainWindow.Show();
        Log($"mainWindow.Show() called. IsVisible={mainWindow.IsVisible}");
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern IntPtr FindWindow(string? className, string windowName);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr window, int command);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr window);

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
}
