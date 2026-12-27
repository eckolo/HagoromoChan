using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace HagoromoChan.Desktop;

public partial class MainWindow
{
    private readonly DispatcherTimer _desktopRetreatClock = new(DispatcherPriority.Input)
        { Interval = TimeSpan.FromMilliseconds(32) };
    private HwndSource? _desktopRetreatSource;
    private bool _desktopRetreatWtsRegistered;
    private bool _desktopRetreatRequireRelease;
    private RetreatOutline? _desktopRetreatOutline;
    private (double Dpi, ScreenRect Bounds, ScreenRect Work, Guid? Desktop) _desktopRetreatGeometry;
    private readonly List<RetreatSurface> _desktopRetreatSurfaces = [];
    private IVirtualDesktopIdentity? _desktopRetreatDesktopManager;
    private nint _desktopRetreatForeground;
    private Guid? _desktopRetreatLastDesktop;

    private bool DesktopRetreatIsEngaged => _desktopRetreatSurfaces.Count != 0;

    private void StartDesktopRetreat()
    {
        if (_desktopRetreatClock.IsEnabled) return;
        var handle = NativeDesktop.Handle(this);
        _desktopRetreatSource = HwndSource.FromHwnd(handle);
        _desktopRetreatSource?.AddHook(DesktopRetreatMessage);
        if (_desktopRetreatSource is not null)
            _desktopRetreatWtsRegistered = WTSRegisterSessionNotification(handle, 0);
        try
        {
            var type = Type.GetTypeFromCLSID(new Guid("AA509086-5CA9-4C25-8F95-589D3C07B48A"));
            if (type is not null)
                _desktopRetreatDesktopManager = Activator.CreateInstance(type) as IVirtualDesktopIdentity;
        }
        catch (COMException) { } // The layered mask works even without the optional desktop identity.
        _desktopRetreatClock.Tick += SampleDesktopRetreat;
        _desktopRetreatClock.Start();
    }

    private void StopDesktopRetreat()
    {
        CancelOwnedWheel();
        _desktopRetreatClock.Stop();
        _desktopRetreatClock.Tick -= SampleDesktopRetreat;
        EndDesktopRetreat(invalidate: true);
        if (_desktopRetreatSource is { IsDisposed: false } source)
        {
            if (_desktopRetreatWtsRegistered) _ = WTSUnRegisterSessionNotification(source.Handle);
            source.RemoveHook(DesktopRetreatMessage);
        }
        _desktopRetreatWtsRegistered = false;
        _desktopRetreatSource = null;
        _desktopRetreatDesktopManager = null;
        _desktopRetreatForeground = 0;
        _desktopRetreatLastDesktop = null;
    }

    private nint DesktopRetreatMessage(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        const int DisplayChange = 0x007E;
        const int DpiChange = 0x02E0;
        const int SessionChange = 0x02B1;
        if (message is DisplayChange or DpiChange or SessionChange)
        {
            CancelOwnedWheel();
            EndDesktopRetreat(invalidate: true);
        }
        return 0;
    }

    private void SampleDesktopRetreat(object? sender, EventArgs args)
    {
        if (!_initialized || _closing || _exitRequested || _sessionEnding)
        {
            StopDesktopRetreat();
            return;
        }

        var shift = RetreatKeyDown(0xA0) || RetreatKeyDown(0xA1);
        if (!shift)
        {
            _desktopRetreatRequireRelease = false;
            if (!DesktopRetreatIsEngaged) _desktopRetreatOutline = null;
        }
        if (!DesktopRetreatIsEngaged && (_desktopRetreatRequireRelease || !shift)) return;
        var cursor = NativeDesktop.TryCursor();
        if (cursor is null || !IsVisible || _desktopRetreatSource is not { IsDisposed: false } source ||
            RetreatWindowIsCloaked(source.Handle))
        {
            EndDesktopRetreat(invalidate: true);
            return;
        }

        // A previously moved/disposed HWND is not a reason to hide permanently.
        ScreenRect bounds;
        ScreenRect work;
        double dpi;
        try
        {
            bounds = NativeDesktop.Bounds(this);
            work = NativeDesktop.WorkArea(this);
            dpi = NativeDesktop.Scale(this);
        }
        catch (InvalidOperationException)
        {
            EndDesktopRetreat(invalidate: true);
            return;
        }

        var position = cursor.Value;
        var desktop = CurrentRetreatDesktop();
        if (_desktopRetreatOutline is { } previous)
        {
            var stored = _desktopRetreatGeometry;
            var desktopChanged = desktop is { } here && stored.Desktop is { } there && here != there;
            if (desktopChanged || stored.Dpi != dpi || stored.Bounds != bounds || stored.Work != work)
            {
                EndDesktopRetreat(invalidate: true);
                return;
            }
            if (DesktopRetreatIsEngaged)
            {
                if (previous.Contains(position.X, position.Y, 0))
                    return;
                // Keep the previous outline only for same-press hysteresis, not for restoring UI.
                RestoreRetreatSurfaces();
                if (!shift || !previous.Contains(position.X, position.Y, Math.Max(1, (int)Math.Ceiling(2 * dpi))))
                    _desktopRetreatOutline = null;
                return;
            }
            if (previous.Contains(position.X, position.Y, Math.Max(1, (int)Math.Ceiling(2 * dpi))))
                return;
            _desktopRetreatOutline = null;
        }

        if (!shift || _desktopRetreatRequireRelease)
            return;
        if (_panels.HasConversationVisibleForRetreat || _contextMenu is { IsOpen: true } ||
            _pointerDown || _dragging || Mouse.Captured is not null || RetreatMouseButtonDown() ||
            !CanStartRetreatAt(position.X, position.Y, source.Handle))
            return;

        var outline = CaptureRetreatOutline();
        if (outline is null || !outline.Contains(position.X, position.Y, 0))
            return;

        if (!TryMaskRetreatSurfaces())
        {
            EndDesktopRetreat(invalidate: true);
            return;
        }
        _desktopRetreatGeometry = (dpi, bounds, work, desktop);
        _desktopRetreatOutline = outline;
    }

    private static bool CanStartRetreatAt(int x, int y, nint mascot)
    {
        if (RetreatWindowFromPoint(new RetreatPoint(x, y)) != mascot) return false;
        var info = new RetreatGuiThreadInfo { Size = Marshal.SizeOf<RetreatGuiThreadInfo>() };
        const int MenuOrMoveSize = 0x1E;
        return !RetreatGetGuiThreadInfo(0, ref info) ||
            (info.Capture == 0 && (info.Flags & MenuOrMoveSize) == 0);
    }

    private RetreatOutline? CaptureRetreatOutline()
    {
        if (!MascotSurface.IsArrangeValid || MascotSurface.RenderSize.Width <= 0 ||
            MascotSurface.RenderSize.Height <= 0)
            return null;

        var dpi = VisualTreeHelper.GetDpi(MascotSurface);
        var width = (int)Math.Ceiling(MascotSurface.RenderSize.Width * dpi.DpiScaleX);
        var height = (int)Math.Ceiling(MascotSurface.RenderSize.Height * dpi.DpiScaleY);
        if (width <= 0 || height <= 0 || (long)width * height > 4_000_000) return null;
        try
        {
            var origin = MascotSurface.PointToScreen(new Point());
            var bitmap = new RenderTargetBitmap(width, height, dpi.PixelsPerInchX, dpi.PixelsPerInchY,
                PixelFormats.Pbgra32);
            bitmap.Render(MascotSurface);
            var pixels = new byte[width * height * 4];
            bitmap.CopyPixels(pixels, width * 4, 0);
            for (var i = 0; i < width * height; i++) pixels[i] = pixels[i * 4 + 3];
            return new RetreatOutline((int)Math.Round(origin.X), (int)Math.Round(origin.Y), width, height, pixels);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private bool TryMaskRetreatSurfaces()
    {
        CancelOwnedWheel();
        // There are three long-lived, layered WPF HWNDs. Ensure and mask the hidden
        // ones too, so any new request can show them while still passing input through.
        foreach (var window in new Window[] { this, _panels.Conversation, _panels.Status })
        {
            var handle = NativeDesktop.Handle(window);
            Marshal.SetLastPInvokeError(0);
            var style = RetreatGetWindowLong(handle, RetreatExtendedStyle);
            if ((style & RetreatLayered) == 0 ||
                ((style & RetreatTransparent) == 0 && !SetRetreatStyle(handle, style | RetreatTransparent)))
                return false;
            _desktopRetreatSurfaces.Add(new(window, handle, (style & RetreatTransparent) == 0, window.Opacity));
        }

        _panels.SetHistoryReadMaskedByRetreat(true);
        foreach (var state in _desktopRetreatSurfaces)
            state.Window.SetCurrentValue(OpacityProperty, 0d);
        return true;
    }

    private void RestoreRetreatSurfaces()
    {
        // WPF visibility/ownership and ShowActivated are unchanged. Do not
        // activate the old focus owner or release capture on another HWND.
        foreach (var state in _desktopRetreatSurfaces)
        {
            state.Window.SetCurrentValue(OpacityProperty, state.Opacity);
            if (state.AddedPassThrough)
            {
                Marshal.SetLastPInvokeError(0);
                var style = RetreatGetWindowLong(state.Handle, RetreatExtendedStyle);
                if (style != 0 || Marshal.GetLastPInvokeError() == 0)
                    _ = SetRetreatStyle(state.Handle, style & ~RetreatTransparent);
            }
        }
        _desktopRetreatSurfaces.Clear();
        _panels.SetHistoryReadMaskedByRetreat(false);
    }

    private void EndDesktopRetreat(bool invalidate)
    {
        RestoreRetreatSurfaces();
        _desktopRetreatOutline = null;
        if (invalidate) _desktopRetreatRequireRelease = true;
    }

    private Guid? CurrentRetreatDesktop()
    {
        // DWM cloak covers ordinary windows switching away. If this mascot is
        // pinned, the desktop of a different foreground window is additional
        // evidence; no window title, input history, or app identity is used.
        var foreground = GetRetreatForegroundWindow();
        if (foreground == 0 || foreground == _desktopRetreatForeground ||
            foreground == _desktopRetreatSource?.Handle ||
            _desktopRetreatSurfaces.Any(surface => surface.Handle == foreground))
            return _desktopRetreatLastDesktop;
        _desktopRetreatForeground = foreground;
        try
        {
            if (_desktopRetreatDesktopManager is { } manager &&
                manager.IsWindowOnCurrentVirtualDesktop(foreground, out var current) == 0 && current &&
                manager.GetWindowDesktopId(foreground, out var id) == 0 && id != Guid.Empty)
                _desktopRetreatLastDesktop = id;
        }
        catch (COMException) { }
        return _desktopRetreatLastDesktop;
    }

    private readonly record struct RetreatSurface(Window Window, nint Handle, bool AddedPassThrough, double Opacity);

    private sealed record RetreatOutline(int X, int Y, int Width, int Height, byte[] Alpha)
    {
        public bool Contains(int screenX, int screenY, int radius)
        {
            var x = screenX - X;
            var y = screenY - Y;
            for (var offsetY = -radius; offsetY <= radius; offsetY++)
            for (var offsetX = -radius; offsetX <= radius; offsetX++)
            {
                if (offsetX * offsetX + offsetY * offsetY > radius * radius) continue;
                var px = x + offsetX;
                var py = y + offsetY;
                if ((uint)px < (uint)Width && (uint)py < (uint)Height && Alpha[py * Width + px] != 0) return true;
            }
            return false;
        }
    }

    private const int RetreatExtendedStyle = -20;
    private const int RetreatLayered = 0x00080000;
    private const int RetreatTransparent = 0x00000020;

    private static bool SetRetreatStyle(nint handle, int style)
    {
        Marshal.SetLastPInvokeError(0);
        var previous = RetreatSetWindowLong(handle, RetreatExtendedStyle, style);
        if (previous == 0 && Marshal.GetLastPInvokeError() != 0) return false;
        const uint FrameChangedWithoutMoveOrActivation = 0x0037;
        if (RetreatSetWindowPos(handle, 0, 0, 0, 0, 0, FrameChangedWithoutMoveOrActivation))
            return true;
        // Leave an invalid or closing window with the prior input style.
        _ = RetreatSetWindowLong(handle, RetreatExtendedStyle, previous);
        return false;
    }

    private static bool RetreatWindowIsCloaked(nint handle) =>
        RetreatDwmGetWindowAttribute(handle, 14, out var cloaked, sizeof(int)) == 0 && cloaked != 0;
    private static bool RetreatKeyDown(int vkey) => (RetreatGetAsyncKeyState(vkey) & 0x8000) != 0;
    private static bool RetreatMouseButtonDown() =>
        RetreatKeyDown(0x01) || RetreatKeyDown(0x02) || RetreatKeyDown(0x04) ||
        RetreatKeyDown(0x05) || RetreatKeyDown(0x06);

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct RetreatPoint(int x, int y)
    {
        public readonly int X = x;
        public readonly int Y = y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RetreatGuiThreadInfo
    {
        public int Size, Flags;
        public nint Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        public int Left, Top, Right, Bottom;
    }

    [ComImport, Guid("A5CD92FF-29BE-454C-8D04-D82879FB3F1B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IVirtualDesktopIdentity
    {
        [PreserveSig]
        int IsWindowOnCurrentVirtualDesktop(nint window, [MarshalAs(UnmanagedType.Bool)] out bool current);
        [PreserveSig]
        int GetWindowDesktopId(nint window, out Guid desktop);
    }

    [DllImport("user32.dll", EntryPoint = "GetAsyncKeyState", ExactSpelling = true)]
    private static extern short RetreatGetAsyncKeyState(int key);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW", ExactSpelling = true, SetLastError = true)]
    private static extern int RetreatGetWindowLong(nint window, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW", ExactSpelling = true, SetLastError = true)]
    private static extern int RetreatSetWindowLong(nint window, int index, int value);

    [DllImport("user32.dll", EntryPoint = "SetWindowPos", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RetreatSetWindowPos(nint window, nint insertAfter, int x, int y,
        int width, int height, uint flags);

    [DllImport("user32.dll", EntryPoint = "WindowFromPoint", ExactSpelling = true)]
    private static extern nint RetreatWindowFromPoint(RetreatPoint point);

    [DllImport("user32.dll", EntryPoint = "GetForegroundWindow", ExactSpelling = true)]
    private static extern nint GetRetreatForegroundWindow();

    [DllImport("user32.dll", EntryPoint = "GetGUIThreadInfo", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RetreatGetGuiThreadInfo(uint thread, ref RetreatGuiThreadInfo info);

    [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute", ExactSpelling = true)]
    private static extern int RetreatDwmGetWindowAttribute(nint window, int attribute, out int value, int size);

    [DllImport("wtsapi32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSRegisterSessionNotification(nint window, int flags);

    [DllImport("wtsapi32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSUnRegisterSessionNotification(nint window);
}
