using System;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;

namespace FlashSearch.App;

/// <summary>
/// Optional external previewer bridge for QuickLook and Seer (ported from EverythingToolbar FilePreviewerAdapter).
/// Falls back cleanly to FlashSearch's built-in PreviewWindow when neither is running.
/// </summary>
internal static class FilePreviewerAdapter
{
    private const int WmCopyData = 0x004A;
    private const int SeerRequestInvoke = 5000;

    [StructLayout(LayoutKind.Sequential)]
    private struct CopyDataStruct
    {
        public IntPtr dwData;
        public int cbData;
        public IntPtr lpData;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, ref CopyDataStruct lParam);

    public static bool TryPreviewExternal(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || (!File.Exists(path) && !Directory.Exists(path)))
        {
            return false;
        }

        return TryPreviewInQuickLook(path) || TryPreviewInSeer(path);
    }

    private static bool TryPreviewInQuickLook(string path)
    {
        try
        {
            string? sid = WindowsIdentity.GetCurrent().User?.Value;
            if (string.IsNullOrEmpty(sid)) return false;

            using var pipe = new NamedPipeClientStream(".", $"QuickLook.App.Pipe.{sid}", PipeDirection.Out);
            pipe.Connect(120);
            using var writer = new StreamWriter(pipe, Encoding.UTF8) { AutoFlush = true };
            writer.WriteLine($"QuickLook.App.PipeMessages.Toggle|{path}");
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryPreviewInSeer(string path)
    {
        try
        {
            IntPtr seerWnd = FindWindow("SeerWindowClass", null);
            if (seerWnd == IntPtr.Zero) return false;

            byte[] pathBytes = Encoding.Unicode.GetBytes(path + '\0');
            IntPtr ptr = Marshal.AllocHGlobal(pathBytes.Length);
            try
            {
                Marshal.Copy(pathBytes, 0, ptr, pathBytes.Length);
                var cds = new CopyDataStruct
                {
                    dwData = (IntPtr)SeerRequestInvoke,
                    cbData = pathBytes.Length,
                    lpData = ptr
                };
                SendMessage(seerWnd, WmCopyData, IntPtr.Zero, ref cds);
                return true;
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }
        }
        catch
        {
            return false;
        }
    }
}
