using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace HagoromoChan.Desktop;

internal sealed class MotionPreviewWindow : Window
{
    private readonly MotionPreviewSpec _spec;
    private readonly BundledReactionDrawing _drawing;
    private readonly Image _image;
    private readonly double _assetHeight;
    private readonly Stopwatch _clock = new();
    private bool _frameSubmitted;

    public MotionPreviewWindow(MotionPreviewSpec spec)
    {
        _spec = spec;
        var original = BundledReactionDrawing.LoadBitmap("Mascot.png");
        _assetHeight = original.PixelHeight;
        _drawing = new BundledReactionDrawing(original);

        Title = $"羽衣ちゃん：{spec.Motion.JapaneseName}（単発確認）";
        SizeToContent = SizeToContent.WidthAndHeight;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = Brushes.WhiteSmoke;
        // The pre-DPI atlas frame is smaller. Never expose that initial frame,
        // and keep layout independent of the ImageSource that arrives next.
        Opacity = 0;
        UseLayoutRounding = true;
        const double height = 260;
        _image = new Image
        {
            Height = height,
            Width = height * original.PixelWidth / original.PixelHeight,
            Stretch = Stretch.Uniform,
            Margin = new Thickness(12)
        };
        RenderOptions.SetBitmapScalingMode(_image, BitmapScalingMode.HighQuality);
        Content = _image;
        ContentRendered += BeginPlayback;
        Closed += (_, _) => CompositionTarget.Rendering -= Render;
        PreviewKeyDown += (_, args) =>
        {
            if (args.Key != Key.Escape) return;
            args.Handled = true;
            Close();
        };
    }

    private void BeginPlayback(object? sender, EventArgs args)
    {
        ContentRendered -= BeginPlayback;
        try
        {
            // Load and compose all selected cells before starting the visible timing.
            _drawing.SetDisplayScale(Math.Min(1, _image.Height * VisualTreeHelper.GetDpi(_image).DpiScaleY / _assetHeight));
            _image.Source = _drawing.RestingImage;
            for (long t = 0; t < _spec.Motion.DurationMs; t += 8)
                _ = GetMotionFrame(t);
            CompositionTarget.Rendering += Render;
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or ArgumentException)
        {
            Console.Error.WriteLine($"[Desktop] Preview assets failed: {error.Message}");
            Application.Current.Shutdown(1);
        }
    }

    private ImageSource GetMotionFrame(long at)
    {
        var motion = _spec.Motion;
        var time = motion.TimelineTime(at);
        if (motion.Timeline.ShowsResting(time)) return _drawing.RestingImage;
        return _drawing.Frame(motion.Artwork, motion.Timeline.Progress(time), motion.GazeX, motion.GazeY,
            motion.Timeline.Cell(time));
    }

    private void Render(object? sender, EventArgs args)
    {
        if (!_frameSubmitted)
        {
            // The correct-DPI still is already assigned. Reveal only now and
            // give it a presentation pass before counting the visible pre-roll.
            Opacity = 1;
            _frameSubmitted = true;
            return;
        }
        if (!_clock.IsRunning) _clock.Start();
        var elapsed = _clock.ElapsedMilliseconds;
        if (elapsed >= _spec.DurationMs)
        {
            CompositionTarget.Rendering -= Render;
            Dispatcher.BeginInvoke(new Action(Close));
            return;
        }
        var frame = _spec.ShowingMotion(elapsed) ? GetMotionFrame(elapsed - _spec.BeforeMs) : _drawing.RestingImage;
        if (!ReferenceEquals(frame, _image.Source)) _image.Source = frame;
    }
}
