// Portions adapted from Files Community's ClassicContextMenuBackend and ComCallTimeout.
// Copyright (c) 2018-present Files Community. Licensed under the MIT License.
// See THIRD-PARTY-NOTICES.md for the complete notice.

using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace FlashSearch.App;

/// <summary>
/// Requests cancellation if a shell extension's outgoing COM call exceeds its time budget.
/// </summary>
internal sealed class ShellComCallTimeout : IDisposable
{
    private static readonly TimeSpan RetryInterval = TimeSpan.FromMilliseconds(100);

    private readonly uint _threadId;
    private readonly object _gate = new();
    private readonly Timer _timer;
    private bool _disposed;

    public ShellComCallTimeout(TimeSpan timeout)
    {
        _threadId = GetCurrentThreadId();
        _ = CoEnableCallCancellation(IntPtr.Zero);
        _timer = new Timer(static state => ((ShellComCallTimeout)state!).Cancel(), this, timeout, RetryInterval);
    }

    private void Cancel()
    {
        lock (_gate)
        {
            if (!_disposed)
            {
                _ = CoCancelCall(_threadId, 0);
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        _timer.Dispose();
        _ = CoDisableCallCancellation(IntPtr.Zero);
    }

    [DllImport("ole32.dll")]
    private static extern int CoEnableCallCancellation(IntPtr reserved);

    [DllImport("ole32.dll")]
    private static extern int CoDisableCallCancellation(IntPtr reserved);

    [DllImport("ole32.dll")]
    private static extern int CoCancelCall(uint threadId, uint timeout);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
}
