using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace HagoromoChan.Desktop;

internal sealed class CharacterReactionArtwork
{
    private readonly BitmapSource _original;
    private readonly BundledReactionDrawing? _bundled;
    private readonly CharacterReactionPack? _pack;
    private readonly Dictionary<BitmapSource, DrawingImage> _packImages = new();
    private readonly Dictionary<string, bool> _idleArtwork = new(StringComparer.Ordinal);
    private double _displayScale = 1;

    public CharacterReactionArtwork(BitmapSource original, string dataDirectory, bool bundledArtwork)
    {
        _original = original;
        var packDirectory = Path.Combine(dataDirectory, "reactions", "default");
        try
        {
            if (File.Exists(Path.Combine(packDirectory, "pack.json")))
                _pack = CharacterReactionPack.Load(packDirectory, bundledArtwork,
                    Path.Combine(dataDirectory, "mascot.png"));
            else if (bundledArtwork)
                _bundled = new BundledReactionDrawing(original);
        }
        catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException
            or FormatException or NotSupportedException or ArgumentException or InvalidOperationException
            or OverflowException or System.Text.Json.JsonException or System.Runtime.InteropServices.COMException)
        {
            Warning = "アクション素材を読み込めないため、静止画で表示します。" + error.Message;
        }
    }

    public bool CanAnimate => _bundled is not null || _pack is not null;
    public bool UsesCustomPack => _pack is not null;
    public bool CanFarewell => _bundled is not null || _pack?.HasAction("farewell") == true;
    public ImageSource RestingImage => _pack is null
        ? _bundled?.RestingImage ?? _original
        : Frame("frozen", 0);
    public string? Warning { get; }

    public bool HasStandardIdleArtwork(string action)
    {
        action = LocalMotionCells.StandardKeyFor(action);
        if (_bundled is null) return false;
        if (_idleArtwork.TryGetValue(action, out var available)) return available;
        try
        {
            // An indexed atlas is validated on load. The standard blink also
            // has an independently drawn half lid; prepare both poses before
            // an idle/unread blink can be scheduled.
            if (action is CharacterReactionState.EyeBlinkArtwork or CharacterReactionState.UnreadBlinkArtwork)
                _ = Frame(action, 0, cell: 0);
            _ = Frame(action, 0, cell: 1);
            available = true;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
            or ArgumentException or InvalidOperationException or NotSupportedException or FormatException
            or System.Runtime.InteropServices.COMException)
        {
            System.Diagnostics.Trace.TraceWarning("Idle artwork unavailable: {0} ({1})", action, error.GetType().Name);
            available = false;
        }
        return _idleArtwork[action] = available;
    }

    // Prepare on the owning dispatcher before a time-critical gesture.
    // Startup decoding and indexed Drawings precede the playback clock;
    // contextual artwork can be prepared later during idle startup.
    internal void PrepareStandardLocalMotion(string action)
    {
        action = LocalMotionCells.StandardKeyFor(action);
        if (!LocalMotionCells.Contains(action) || !HasStandardIdleArtwork(action)) return;
        try
        {
            for (var i = 0; i < LocalMotionCells.CountFor(action); ++i) _ = Frame(action, 0, cell: i);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
            or ArgumentException or InvalidOperationException or NotSupportedException or FormatException
            or System.Runtime.InteropServices.COMException)
        {
            _idleArtwork[action] = false;
            System.Diagnostics.Trace.TraceWarning("Local motion preparation unavailable: {0} ({1})",action,error.GetType().Name);
        }
    }

    public void SetDisplayScale(double physicalPixelsPerArtworkPixel)
    {
        if (!double.IsFinite(physicalPixelsPerArtworkPixel) || physicalPixelsPerArtworkPixel <= 0)
            return;
        var scale = Math.Min(1, physicalPixelsPerArtworkPixel);
        if (_displayScale == scale) return;
        _displayScale = scale;
        _bundled?.SetDisplayScale(scale);
        _packImages.Clear();
    }

    // progress covers a complete action (or one cycle of an idle/wait loop).
    // Gaze uses screen coordinates, so (0, -1) looks straight up.
    public ImageSource Frame(string action, double progress, double gazeX = 0, double gazeY = -1, int cell = -1)
    {
        progress = double.IsFinite(progress) ? Math.Clamp(progress, 0, 1) : 0;
        gazeX = double.IsFinite(gazeX) ? Math.Clamp(gazeX, -1, 1) : 0;
        gazeY = double.IsFinite(gazeY) ? Math.Clamp(gazeY, -1, 1) : -1;
        var work = action == WorkActivityCells.Artwork;
        var local = LocalMotionCells.Contains(action) || work;
        if (_pack is null)
            return (local ? _bundled?.LocalFrame(action, cell) :
                _bundled?.Frame(action, progress, gazeX, gazeY, cell)) ?? _original;

        var bitmap = work ? _pack.Select("frozen", 0, 0, 0) :
            local && !LocalMotionCells.UsesLegacyPackProgress(action) ? _pack.SelectLocalCell(action, cell) : _pack.Select(action, progress, gazeX, gazeY);
        if (_packImages.TryGetValue(bitmap, out var result)) return result;
        double width = _original.PixelWidth, height = _original.PixelHeight;
        var size = Math.Min(1 / _displayScale, Math.Min(width / bitmap.PixelWidth, height / bitmap.PixelHeight));
        var scaledWidth = bitmap.PixelWidth * size;
        var scaledHeight = bitmap.PixelHeight * size;
        var left = Math.Clamp(width / 2 - size * _pack.AnchorX, 0, Math.Max(0, width - scaledWidth));
        // Align the shared character anchor across cells and keep all transparent margins.
        var top = Math.Clamp(height * (_pack.AnchorY / bitmap.PixelHeight) - size * _pack.AnchorY,
            0, Math.Max(0, height - scaledHeight));
        var drawing = new DrawingGroup();
        using (var context = drawing.Open())
        {
            context.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, width, height));
            context.DrawImage(bitmap, new Rect(left, top, scaledWidth, scaledHeight));
        }
        result = new DrawingImage(drawing);
        result.Freeze();
        _packImages.Add(bitmap, result);
        return result;
    }

    internal static int LookDirection(double x, double y)
    {
        var angle = Math.Atan2(y, x) * (8 / Math.PI);
        return ((int)Math.Round(angle, MidpointRounding.AwayFromZero) + 16) % 16;
    }
}
