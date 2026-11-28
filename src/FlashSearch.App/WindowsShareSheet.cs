using System.IO;
using System.Runtime.InteropServices;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;

namespace FlashSearch.App;

internal sealed class WindowsShareSheet : IDisposable
{
    private static readonly Guid DataTransferManagerId = new("A5CAEE9B-8708-49D1-8D36-67D25A8DA00C");
    private IDataTransferManagerInterop? _interop;
    private DataTransferManager? _manager;
    private IReadOnlyList<string> _pendingPaths = Array.Empty<string>();
    private bool _disposed;

    public bool TryShow(IntPtr windowHandle, IReadOnlyList<string> paths)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(paths);
        if (windowHandle == IntPtr.Zero || paths.Count == 0)
        {
            return false;
        }

        try
        {
            if (_manager is null)
            {
                _interop = DataTransferManager.As<IDataTransferManagerInterop>();
                var managerId = DataTransferManagerId;
                var managerPointer = _interop.GetForWindow(windowHandle, ref managerId);
                if (managerPointer == IntPtr.Zero)
                {
                    return false;
                }

                _manager = WinRT.MarshalInterface<DataTransferManager>.FromAbi(managerPointer);
                _manager.DataRequested += OnDataRequested;
            }

            _pendingPaths = paths.ToArray();
            _interop!.ShowShareUIForWindow(windowHandle);
            return true;
        }
        catch (Exception exception) when (exception is COMException or ArgumentException or InvalidOperationException or InvalidCastException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_manager is not null)
        {
            _manager.DataRequested -= OnDataRequested;
            _manager = null;
        }
        _pendingPaths = Array.Empty<string>();
    }

    private async void OnDataRequested(DataTransferManager sender, DataRequestedEventArgs args)
    {
        var request = args.Request;
        var deferral = request.GetDeferral();
        try
        {
            var paths = _pendingPaths;
            var storageItems = new List<IStorageItem>(paths.Count);
            foreach (var path in paths)
            {
                storageItems.Add(Directory.Exists(path)
                    ? await StorageFolder.GetFolderFromPathAsync(path)
                    : await StorageFile.GetFileFromPathAsync(path));
            }

            var singleItemName = paths.Count == 1
                ? Path.GetFileName(paths[0].TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
                : string.Empty;
            request.Data.Properties.Title = string.IsNullOrWhiteSpace(singleItemName)
                ? $"Share {paths.Count:N0} item{(paths.Count == 1 ? string.Empty : "s")}"
                : singleItemName;
            request.Data.SetStorageItems(storageItems, readOnly: true);
        }
        catch (Exception exception) when (exception is COMException or ArgumentException or IOException or UnauthorizedAccessException)
        {
            request.FailWithDisplayText("One or more selected items are no longer available to share.");
        }
        finally
        {
            deferral.Complete();
            _pendingPaths = Array.Empty<string>();
        }
    }

    [ComImport]
    [Guid("3A3DCD6C-3EAB-43DC-BCDE-45671CE800C8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDataTransferManagerInterop
    {
        IntPtr GetForWindow([In] IntPtr appWindow, [In] ref Guid riid);
        void ShowShareUIForWindow(IntPtr appWindow);
    }
}
