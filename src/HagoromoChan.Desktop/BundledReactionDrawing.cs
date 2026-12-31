using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace HagoromoChan.Desktop;

// The first nine poses are stored row-major in the atlas. All poses share a foot anchor.
internal sealed class BundledReactionDrawing
{
    private enum Pose { Neutral, Up, Down, Left, Right, Blink, Wave, Jump, Concerned, Thinking, Unread, Farewell }
    // The four cells of the unread-eye atlas are ordered left, right, up, down.
    private enum UnreadGaze { Front, Left, Right, Up, Down }
    private const int ThinkingSteps = 48;

    private readonly BitmapSource[] _cells;
    private readonly BitmapSource _thinkingHead;
    private readonly BitmapSource _thinkingEyes;
    private readonly BitmapSource _thinkingHand;
    private readonly BitmapSource[] _unreadEyes = new BitmapSource[4];
    private readonly BitmapSource _farewellHand;
    private readonly Rect _canvas;
    private readonly Dictionary<(Pose Pose, int Level), ImageSource> _blinkDrawings = new();
    private readonly Dictionary<(Pose Pose, int Level), BitmapSource> _blinkCells = new();
    private BitmapSource? _halfBlink;
    private readonly Dictionary<(Pose Pose, int Step), ImageSource> _drawings = new();
    private readonly Dictionary<string, BitmapSource[]> _localSheets = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Key, int Cell), ImageSource> _localDrawings = new();
    private double _displayScale = 1;
    private Pose _lastLook = Pose.Neutral;

    public BundledReactionDrawing(BitmapSource original)
    {
        _canvas = new Rect(0, 0, original.PixelWidth, original.PixelHeight);
        var sheet = LoadBitmap("MascotReactions.png");
        if (sheet.PixelWidth < 3 || sheet.PixelHeight < 3 || sheet.PixelWidth % 3 != 0 || sheet.PixelHeight % 3 != 0)
            throw new InvalidDataException("同梱のアクション素材を9つの姿勢に分割できません。");

        var w = sheet.PixelWidth / 3;
        var h = sheet.PixelHeight / 3;
        _cells = new BitmapSource[(int)Pose.Farewell + 1];
        for (var i = 0; i < 9; i++)
        {
            var cell = new CroppedBitmap(sheet, new Int32Rect(i % 3 * w, i / 3 * h, w, h));
            cell.Freeze();
            _cells[i] = cell;
        }
        BitmapSource LoadLayer(string name, int columns = 1, int rows = 1)
        {
            var bitmap = LoadBitmap(name);
            if (bitmap.PixelWidth != w * columns || bitmap.PixelHeight != h * rows)
                throw new InvalidDataException($"立ち絵 {name} のサイズが他の姿勢と一致しません。");
            return bitmap;
        }

        _cells[(int)Pose.Thinking] = LoadLayer("MascotThinkingBody.png");
        _thinkingHead = LoadLayer("MascotThinkingHead.png");
        _thinkingEyes = LoadLayer("MascotThinkingEyes.png");
        _thinkingHand = LoadLayer("MascotThinkingHand.png");
        _cells[(int)Pose.Farewell] = LoadLayer("MascotFarewellBody.png");
        _farewellHand = LoadLayer("MascotFarewellHand.png");
        _cells[(int)Pose.Unread] = LoadLayer("MascotUnread.png");
        var eyes = LoadLayer("MascotUnreadEyes.png", 2, 2);
        for (var i = 0; i < _unreadEyes.Length; i++)
        {
            var eye = new CroppedBitmap(eyes, new Int32Rect(i % 2 * w, i / 2 * h, w, h));
            eye.Freeze();
            _unreadEyes[i] = eye;
        }
    }

    internal static BitmapSource LoadBitmap(string name)
    {
        var uri = new Uri($"pack://application:,,,/HagoromoChan.Desktop;component/Assets/{name}");
        var resource = Application.GetResourceStream(uri)
            ?? throw new InvalidDataException($"同梱のアクション素材 {name} が見つかりません。");
        using var stream = resource.Stream;
        var decoder = new PngBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        var bitmap = decoder.Frames[0];
        bitmap.Freeze();
        return bitmap;
    }

    public ImageSource RestingImage => Draw(Pose.Neutral);

    public void SetDisplayScale(double scale)
    {
        if (_displayScale == scale) return;
        _displayScale = scale;
        _drawings.Clear();
        _localDrawings.Clear();
        _blinkDrawings.Clear();
    }

    // Keep the respective neutral/unread canvas and alpha outside the two eye
    // rectangles unchanged. The half-closed drawing contains a physically
    // drawn lid over the original iris, not a blend of two expressions.
    // Preserve the established full closure (with spatial edge registration).
    private ImageSource EyeBlinkFrame(Pose pose, int level)
    {
        if (level is < 0 or > 1) return Draw(pose);
        var key = (pose, level);
        if (_blinkDrawings.TryGetValue(key, out var drawingImage)) return drawingImage;
        if (!_blinkCells.TryGetValue(key, out var eyeFrame))
        {
            var neutral = _cells[(int)pose];
            var replacement = level == 0 ? (_halfBlink ??= LoadBitmap("MascotHalfBlink.png")) : _cells[(int)Pose.Blink];
            if (neutral.PixelWidth != 288 || neutral.PixelHeight != 368 ||
                replacement.PixelWidth != 288 || replacement.PixelHeight != 368)
                throw new InvalidDataException("瞬きの目元座標と素材寸法が一致しません。");
            const int stride = 288 * 4;
            byte[] openPixels = new byte[stride * 368], replacementPixels = new byte[stride * 368];
            new FormatConvertedBitmap(neutral, PixelFormats.Pbgra32, null, 0).CopyPixels(openPixels, stride, 0);
            new FormatConvertedBitmap(replacement, PixelFormats.Pbgra32, null, 0).CopyPixels(replacementPixels, stride, 0);
            foreach (var (left, top, right, bottom) in new[] { (98, 127, 139, 165), (146, 124, 200, 165) })
            {
                for (int y = top; y < bottom; ++y)
                for (int x = left; x < right; ++x)
                {
                    var edge = Math.Min(Math.Min(x-left, right-1-x), Math.Min(y-top, bottom-1-y));
                    // The new half cell is already registered/antialiased in
                    // its source art. No second interpolation between poses.
                    var strength = Math.Min(edge / 5d, 1);
                    var offset = y * stride + x * 4;
                    for (int channel = 0; channel < 4; ++channel)
                    {
                        int i = offset + channel;
                        openPixels[i] = level == 0 ? replacementPixels[i] :
                            (byte)Math.Round(openPixels[i] + (replacementPixels[i] - openPixels[i]) * strength);
                    }
                }
            }
            eyeFrame = BitmapSource.Create(288, 368, neutral.DpiX, neutral.DpiY, PixelFormats.Pbgra32, null, openPixels, stride);
            eyeFrame.Freeze();
            _blinkCells[key] = eyeFrame;
        }

        drawingImage = DrawEyeFrame(eyeFrame);
        _blinkDrawings[key] = drawingImage;
        return drawingImage;
    }

    private ImageSource DrawEyeFrame(BitmapSource frame)
    {
        var drawing = new DrawingGroup();
        var scale = Math.Min(1 / _displayScale,
            Math.Min(_canvas.Width / frame.PixelWidth, _canvas.Height / frame.PixelHeight));
        var width = frame.PixelWidth * scale;
        var height = frame.PixelHeight * scale;
        using (var context = drawing.Open())
        {
            context.DrawRectangle(Brushes.Transparent, null, _canvas);
            context.DrawImage(frame, new Rect((_canvas.Width - width) / 2, _canvas.Height - height, width, height));
        }
        var result = new DrawingImage(drawing);
        result.Freeze();
        return result;
    }

    public ImageSource LocalFrame(string key, int index)
    {
        // Canonicalize before indexing and caching: both bow event names load
        // the very same bitmap cells and DrawingImage instances.
        key = LocalMotionCells.StandardKeyFor(key);
        var work = key == WorkActivityCells.Artwork;
        var count = work ? WorkActivityCells.Count : LocalMotionCells.CountFor(key);
        if ((!work && !LocalMotionCells.Contains(key)) || index < 0 || index >= count)
            return RestingImage;
        if (_localDrawings.TryGetValue((key, index), out var artwork)) return artwork;
        if (!_localSheets.TryGetValue(key, out var cells))
        {
            cells = new BitmapSource[count];
            void LoadCells(string path, int first, int length)
            {
                var sheet = LoadBitmap(path);
                if (sheet.PixelWidth != LocalMotionCells.Width * length || sheet.PixelHeight != LocalMotionCells.Height)
                    throw new InvalidDataException($"同梱の個別動作素材 {path} のセル寸法が不正です。");
                for (var i = 0; i < length; ++i)
                {
                    var cell = new CroppedBitmap(sheet, new Int32Rect(i * LocalMotionCells.Width, 0,
                        LocalMotionCells.Width, LocalMotionCells.Height));
                    cell.Freeze();
                    cells[first + i] = cell;
                }
            }
            if (work)
            {
                cells[0] = _cells[(int)Pose.Neutral];
                foreach (var atlas in WorkActivityCells.Atlases)
                    LoadCells($"WorkActivity/{atlas.File}.png", (int)atlas.First, atlas.Count);
            }
            else LoadCells($"LocalActions/{key}.png", 0, count);
            _localSheets.Add(key, cells);
        }

        var image = cells[index];
        var scale = Math.Min(1 / _displayScale,
            Math.Min(_canvas.Width / image.PixelWidth, _canvas.Height / image.PixelHeight));
        // The canvas and the sole baseline are identical to the bundled idle;
        // cell coordinates are never reflected, tilted or stretched.
        var anchor = new Point(_canvas.Width / 2,
            _canvas.Bottom - (image.PixelHeight - LocalMotionCells.FootY) * scale);
        var bounds = new Rect(anchor.X - LocalMotionCells.FootX * scale,
            anchor.Y - LocalMotionCells.FootY * scale,
            image.PixelWidth * scale, image.PixelHeight * scale);
        var drawing = new DrawingGroup();
        using (var context = drawing.Open())
        {
            context.DrawRectangle(Brushes.Transparent, null, _canvas);
            context.DrawImage(image, bounds);
        }
        var drawingImage = new DrawingImage(drawing);
        drawingImage.Freeze();
        _localDrawings.Add((key, index), drawingImage);
        return drawingImage;
    }

    public ImageSource Frame(string action, double progress, double gazeX, double gazeY, int cell = -1)
    {
        if (LocalMotionCells.Contains(action) || action == WorkActivityCells.Artwork) return LocalFrame(action, cell);
        if (action == CharacterReactionState.EyeBlinkArtwork) return EyeBlinkFrame(Pose.Neutral, cell);
        if (action == CharacterReactionState.UnreadBlinkArtwork) return EyeBlinkFrame(Pose.Unread, cell);
        if (action is "look" or "waiting")
        {
            _lastLook = SelectLook(gazeX, gazeY);
            return Draw(_lastLook);
        }
        _lastLook = Pose.Neutral;

        if (action == "thinking")
            return Draw(Pose.Thinking, (int)(progress * ThinkingSteps) % ThinkingSteps);
        if (action == "unread")
        {
            // The last second of the seven-second loop is a brief glance at the balloon.
            var gaze = UnreadGaze.Front;
            if (CharacterReactionState.ShowsUnreadGlance(progress) && (gazeX != 0 || gazeY != 0))
                gaze = Math.Abs(gazeX) >= Math.Abs(gazeY)
                    ? (gazeX < 0 ? UnreadGaze.Left : UnreadGaze.Right)
                    : (gazeY < 0 ? UnreadGaze.Up : UnreadGaze.Down);
            return Draw(Pose.Unread, (int)gaze);
        }

        // A blink is one brief, drawn expression. Keep the eyes open between blinks.
        if (action == "idle")
            return progress >= 4650d / 4800 ? Draw(Pose.Blink) : RestingImage;
        if (progress < .09 || progress >= .92)
            return RestingImage;

        var phase = (progress - .09) / .83;
        var arc = Math.Sin(phase * Math.PI);
        return action switch
        {
            "review" => Draw(Pose.Down),
            "failed" => Draw(Pose.Concerned),
            "waving" => Draw(Pose.Wave, (int)Math.Round(2 * arc)),
            "farewell" => Draw(Pose.Farewell, (int)Math.Round(9 * arc * arc)),
            "jumping" => Draw(Pose.Jump, (int)Math.Round(12 * arc)),
            _ => RestingImage
        };
    }

    private Pose SelectLook(double x, double y)
    {
        var dx = Math.Abs(x);
        var dy = Math.Abs(y);
        if (Math.Max(dx, dy) < .18) return Pose.Neutral;
        // Close to a diagonal, keep the previous axis until the other direction is clear.
        // This avoids toggling two complete drawings when a target moves by one pixel.
        var horizontal = Math.Abs(dx - dy) < .13 && _lastLook != Pose.Neutral
            ? _lastLook is Pose.Left or Pose.Right
            : dx >= dy;
        if (horizontal) return x < 0 ? Pose.Left : Pose.Right;
        return y < 0 ? Pose.Up : Pose.Down;
    }

    private ImageSource Draw(Pose pose, int step = 0)
    {
        var key = (pose, step);
        if (_drawings.TryGetValue(key, out var image)) return image;

        var cell = _cells[(int)pose];
        var scale = Math.Min(1 / _displayScale,
            Math.Min(_canvas.Width / cell.PixelWidth, _canvas.Height / cell.PixelHeight));
        var width = cell.PixelWidth * scale;
        var height = cell.PixelHeight * scale;
        var left = (_canvas.Width - width) / 2;
        var lift = pose is Pose.Jump or Pose.Wave ? step * _canvas.Height / 200 : 0;
        var top = Math.Max(0, _canvas.Height - height - lift);
        var drawing = new DrawingGroup();
        if (pose is Pose.Thinking or Pose.Farewell)
            drawing.ClipGeometry = new RectangleGeometry(_canvas);
        using (var context = drawing.Open())
        {
            context.DrawRectangle(Brushes.Transparent, null, _canvas);
            var bounds = new Rect(left, top, width, height);
            context.DrawImage(cell, bounds);
            if (pose == Pose.Thinking)
                DrawThinkingLayers(context, bounds, step);
            else if (pose == Pose.Unread && step != (int)UnreadGaze.Front)
                context.DrawImage(_unreadEyes[step - 1], bounds);
            else if (pose == Pose.Farewell)
            {
                // Rotate only the hand about the cuff in the 288 x 368 master artwork.
                var wristX = bounds.Left + bounds.Width * 90.8 / 288;
                var wristY = bounds.Top + bounds.Height * 231 / 368;
                context.PushTransform(new RotateTransform(-step, wristX, wristY));
                context.DrawImage(_farewellHand, bounds);
                context.Pop();
            }
        }
        image = new DrawingImage(drawing);
        image.Freeze();
        _drawings.Add(key, image);
        return image;
    }

    private void DrawThinkingLayers(DrawingContext context, Rect bounds, int step)
    {
        // Rest through phase 4, tilt through 20, hold through 28, and return by 44.
        var ramp = Math.Clamp(Math.Min(step - 4, 44 - step) / 16.0, 0, 1);
        var degrees = -5.5 * (1 - Math.Cos(Math.PI * ramp)) / 2;

        // Neck pivot and chin contact in the 288 x 368 master artwork.
        var neck = new Point(bounds.Left + bounds.Width * 145 / 288, bounds.Top + bounds.Height * 188 / 368);
        var chin = new Point(bounds.Left + bounds.Width * 138 / 288, bounds.Top + bounds.Height * 181 / 368);
        var tilt = new RotateTransform(degrees, neck.X, neck.Y);
        context.PushTransform(tilt);
        context.DrawImage(_thinkingHead, bounds);
        if (ramp >= 0.375)
            context.DrawImage(_thinkingEyes, bounds);
        context.Pop();

        // Track only the chin's displacement. The cuff stays within its overlap with the sleeve.
        var shift = tilt.Transform(chin) - chin;
        context.PushTransform(new TranslateTransform(shift.X, shift.Y));
        context.DrawImage(_thinkingHand, bounds);
        context.Pop();
    }
}
