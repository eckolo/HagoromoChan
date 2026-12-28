using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace HagoromoChan.Desktop;

// No permanent hook, no input history, no synthetic system mouse events.
// Begin only after a real wheel routed to a visible SSP surface under the
// pointer. While that short lease lives, the low-level callback suppresses
// only its following vertical wheel messages and queues the existing SSP route.
internal sealed class NativeScrollGesture : IDisposable
{
    private const int WhMouseLl = 14;
    private const int HcAction = 0;
    private const uint MouseWheel = 0x020A;
    private const uint MouseHWheel = 0x020E;
    private const uint Injected = 0x00000001;
    private const uint RootAncestor = 2;
    private readonly Dispatcher _dispatcher;
    private readonly Func<bool> _allowed;
    private readonly Action<ScrollGestureTarget, int, ScrollGestureInput> _deliver;
    private readonly ScrollGestureLease _lease = new();
    private readonly DispatcherTimer _expiry;
    private readonly HookProc _callback;
    private nint _hook;
    private nint _foreground;
    private bool _disabled;
    private bool _disposed;

    internal NativeScrollGesture(Dispatcher dispatcher, Func<bool> allowed,
        Action<ScrollGestureTarget, int, ScrollGestureInput> deliver)
    {
        _dispatcher = dispatcher;
        _allowed = allowed;
        _deliver = deliver;
        _callback = MouseEvent;
        _expiry = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(50)
        };
        _expiry.Tick += (_, _) =>
        {
            if (!_lease.Active || _lease.Expire(Environment.TickCount64) || !CanContinue())
                Cancel();
        };
    }

    internal ScrollGestureInput? Begin(ScrollGestureTarget target, Window window)
    {
        if (_disposed || _disabled || _dispatcher.HasShutdownStarted || !_allowed() || ModifiersDown() || !window.IsVisible || !window.IsEnabled)
            return null;
        // A wheel may be routed to the focused window despite the pointer
        // being elsewhere. Do not begin ownership unless the window under
        // the physical cursor belongs to this exact surface.
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == 0 || !GetCursorPos(out var point) || GetAncestor(WindowFromPoint(point), RootAncestor) != handle)
            return null;
        Cancel();
        if (_disabled) return null;
        _foreground = GetForegroundWindow();
        if (_foreground == 0) return null;
        _hook = SetWindowsHookEx(WhMouseLl, _callback, GetModuleHandle(null), 0);
        if (_hook == 0)
        {
            // A permission/platform failure must never change normal input.
            Trace.TraceWarning("SSP scroll gesture hook unavailable.");
            _disabled = true;
            return null;
        }
        var timestamp = Environment.TickCount64;
        var generation = _lease.Begin(target, timestamp);
        _expiry.Start();
        return new(timestamp, generation);
    }

    private bool CanContinue() => !_disposed && !_disabled && !_dispatcher.HasShutdownStarted && _allowed() && !ModifiersDown() &&
        _foreground != 0 && GetForegroundWindow() == _foreground;

    private nint MouseEvent(int code, nint wParam, nint lParam)
    {
        try
        {
            if (code == HcAction && _lease.Active)
            {
                var message = unchecked((uint)wParam.ToInt64());
                // Horizontal wheel or a button press indicates a new intent.
                // Do not inspect or suppress non-wheel input.
                if (message is MouseHWheel or 0x0201 or 0x0204 or 0x0207 or 0x020B)
                    Cancel();
                else if (message == MouseWheel)
                {
                    var data = Marshal.PtrToStructure<LowLevelMouseData>(lParam);
                    var delta = unchecked((short)(data.MouseData >> 16));
                    var timestamp = Environment.TickCount64;
                    if (delta != 0 && (data.Flags & Injected) == 0 &&
                        _lease.TryContinue(timestamp, CanContinue(), out var target, out var generation))
                    {
                        // Never perform layout or another window's operation in the hook.
                        // An explicit cancellation while dispatch is pending discards the delta.
                        _dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
                        {
                            if (_lease.IsCurrent(generation) && CanContinue())
                                _deliver(target, delta, new(timestamp, generation));
                        }));
                        return 1;
                    }
                    Cancel();
                }
            }
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException)
        {
            // Fail open on teardown or an unavailable dispatcher/surface.
            Cancel();
        }
        return CallNextHookEx(0, code, wParam, lParam);
    }

    internal void Cancel()
    {
        _lease.Cancel();
        _expiry.Stop();
        _foreground = 0;
        if (_hook == 0) return;
        var hook = _hook;
        if (UnhookWindowsHookEx(hook) || Marshal.GetLastWin32Error() == 1404)
            _hook = 0;
        else
        {
            // Leave a rooted callback that forwards everything, rather than
            // installing another hook or releasing a possibly live delegate.
            _disabled = true;
            Trace.TraceWarning("SSP scroll gesture hook release unconfirmed; ownership disabled.");
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        Cancel();
        _disposed = true;
    }

    private static bool ModifiersDown() => (GetAsyncKeyState(0x10) & 0x8000) != 0 ||
        (GetAsyncKeyState(0x11) & 0x8000) != 0 || (GetAsyncKeyState(0x12) & 0x8000) != 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct ScreenPoint { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)]
    private struct LowLevelMouseData
    {
        public ScreenPoint Point;
        public uint MouseData, Flags, Time;
        public nuint ExtraInfo;
    }
    private delegate nint HookProc(int code, nint wParam, nint lParam);
    [DllImport("user32.dll", SetLastError = true)] private static extern nint SetWindowsHookEx(int idHook, HookProc callback, nint module, uint threadId);
    [DllImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("user32.dll")] private static extern nint CallNextHookEx(nint hook, int code, nint wParam, nint lParam);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandle(string? name);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetCursorPos(out ScreenPoint point);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(ScreenPoint point);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint handle, uint flags);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
}
