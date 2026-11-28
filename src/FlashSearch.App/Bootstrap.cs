using System.Runtime.InteropServices;
using FlashSearch.Core.Plugins;

namespace FlashSearch.App;

internal static class Bootstrap
{
    private const uint LoadLibrarySearchDefaultDirs = 0x00001000;

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetDefaultDllDirectories(uint directoryFlags);

    [STAThread]
    public static int Main(string[] args)
    {
        _ = SetDefaultDllDirectories(LoadLibrarySearchDefaultDirs);

        if (args is ["--plugin-worker", var pipeName])
        {
            // Worker processes need the pipe protocol, not a WPF application
            // or its resources. Run this before constructing the desktop app.
            try
            {
                PluginWorkerServer.RunAsync(pipeName).GetAwaiter().GetResult();
                return 0;
            }
            catch (Exception exception)
            {
                App.WriteDebugLog("Worker", $"Plugin worker failed: {exception}");
                return -1;
            }
        }

        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}
