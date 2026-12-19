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
    private readonly Dictionary<int, ImageSource> _blinkDrawings = new();
    private readonly Dictionary<int, BitmapSource> _blinkCells = new();
    private readonly Dictionary<(int Eyes, int Face), ImageSource> _glanceDrawings = new();
    private readonly Dictionary<(int Eyes, int Face), BitmapSource> _glanceCells = new();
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
        _glanceDrawings.Clear();
    }

    // Keep the neutral canvas and alpha outside the two eye rectangles unchanged.
    // The old whole-body blink cell is a source of eye pixels only.
    internal ImageSource PreviewBlinkFrame(int level)
    {
        if (level is < 0 or > 1) return RestingImage;
        if (_blinkDrawings.TryGetValue(level, out var drawingImage)) return drawingImage;
        if (!_blinkCells.TryGetValue(level, out var eyeFrame))
        {
            var neutral = _cells[(int)Pose.Neutral];
            var closed = _cells[(int)Pose.Blink];
            if (neutral.PixelWidth != 288 || neutral.PixelHeight != 368)
                throw new InvalidDataException("瞬きプレビューの目元座標と素材寸法が一致しません。");
            const int stride = 288 * 4;
            byte[] openPixels = new byte[stride * 368], closedPixels = new byte[stride * 368];
            new FormatConvertedBitmap(neutral, PixelFormats.Pbgra32, null, 0).CopyPixels(openPixels, stride, 0);
            new FormatConvertedBitmap(closed, PixelFormats.Pbgra32, null, 0).CopyPixels(closedPixels, stride, 0);
            foreach (var (left, top, right, bottom) in new[] { (98, 127, 139, 165), (146, 124, 200, 165) })
            {
                for (int y = top; y < bottom; ++y)
                for (int x = left; x < right; ++x)
                {
                    var edge = Math.Min(Math.Min(x-left, right-1-x), Math.Min(y-top, bottom-1-y));
                    var strength = Math.Min(edge / 5d, 1) * (level == 0 ? .48 : 1);
                    var offset = y * stride + x * 4;
                    for (int channel = 0; channel < 4; ++channel)
                    {
                        int i = offset + channel;
                        openPixels[i] = (byte)Math.Round(openPixels[i] + (closedPixels[i] - openPixels[i]) * strength);
                    }
                }
            }
            eyeFrame = BitmapSource.Create(288, 368, neutral.DpiX, neutral.DpiY, PixelFormats.Pbgra32, null, openPixels, stride);
            eyeFrame.Freeze();
            _blinkCells[level] = eyeFrame;
        }

        drawingImage = DrawEyeFrame(eyeFrame);
        _blinkDrawings[level] = drawingImage;
        return drawingImage;
    }

    private ImageSource EyeGlanceFrame(double progress, double gazeX)
    {
        var (eyes, face) = GlanceExpression.At(progress);
        int direction = Math.Sign(gazeX);
        var key = (Eyes: (int)Math.Round(eyes * 12) * direction, Face: (int)Math.Round(face * 12) * direction);
        if (key == (0, 0)) return RestingImage;
        if (_glanceDrawings.TryGetValue(key, out var result)) return result;
        if (!_glanceCells.TryGetValue(key, out var frame))
        {
            var neutral = _cells[(int)Pose.Neutral];
            if (neutral.PixelWidth != 288 || neutral.PixelHeight != 368)
                throw new InvalidDataException("視線調整の基準と素材寸法が一致しません。");

            const int width = 288, height = 368, stride = width * 4;
            var source = new byte[stride * height];
            new FormatConvertedBitmap(neutral, PixelFormats.Pbgra32, null, 0).CopyPixels(source, stride, 0);
            var pixels = (byte[])source.Clone();
            double look = key.Eyes / 12d;
            double follow = key.Face / 12d;
            // Work in the same master coordinates as the fixed standing art.
            // The head turns by a few pixels, feathering to zero before the
            // head meets the outfit. Neither the canvas nor the body's anchor moves.
            for (int y = 0; y < 220; ++y)
            {
                var headWeight = Ease(Math.Clamp((220 - y) / 57d, 0, 1));
                for (int x = 0; x < width; ++x)
                {
                    var sx = x - follow * headWeight * (2.0 + .023 * (y - 145));
                    var sy = y + follow * headWeight * .023 * (x - 144);
                    for (int eye = 0; eye < 2; ++eye)
                    {
                        int cx = eye == 0 ? 120 : 173;
                        var nearSide = (cx < 144) == (direction < 0);
                        var iris = EllipseMask(sx, sy, cx, 146, 20, 14);
                        sx -= 3.7 * look * iris;
                        var upperLid = EllipseMask(sx, sy, cx, 136, 23, 10);
                        sy += Math.Abs(look) * (nearSide ? -1.2 : .75) * upperLid;
                        var brow = EllipseMask(sx, sy, cx, 124, 22, 8);
                        sy += Math.Abs(follow) * (nearSide ? 1.25 : .35) * brow;
                    }
                    var offset = y * stride + x * 4;
                    if (Math.Abs(sx - x) < .001 && Math.Abs(sy - y) < .001) continue;
                    sx = Math.Clamp(sx, 0, width - 1d);
                    sy = Math.Clamp(sy, 0, height - 1d);
                    int x0 = (int)sx, y0 = (int)sy;
                    int x1 = Math.Min(x0 + 1, width - 1), y1 = Math.Min(y0 + 1, height - 1);
                    var mixX = sx - x0;
                    var mixY = sy - y0;
                    for (int c = 0; c < 4; ++c)
                    {
                        var top = (1 - mixX) * source[y0 * stride + x0 * 4 + c] + mixX * source[y0 * stride + x1 * 4 + c];
                        var bottom = (1 - mixX) * source[y1 * stride + x0 * 4 + c] + mixX * source[y1 * stride + x1 * 4 + c];
                        pixels[offset + c] = (byte)Math.Round((1 - mixY) * top + mixY * bottom);
                    }
                }
            }
            frame = BitmapSource.Create(width, height, neutral.DpiX, neutral.DpiY, PixelFormats.Pbgra32, null, pixels, stride);
            frame.Freeze();
            _glanceCells[key] = frame;
        }
        result = DrawEyeFrame(frame);
        _glanceDrawings[key] = result;
        return result;
    }

    private static double Ease(double t) => t * t * (3 - 2 * t);

    private static double EllipseMask(double x, double y, int cx, int cy, int rx, int ry)
    {
        var dx = (x - cx) / rx;
        var dy = (y - cy) / ry;
        var radius = Math.Sqrt(dx * dx + dy * dy);
        return Ease(Math.Clamp((1 - radius) / .58, 0, 1));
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
        if (!LocalMotionCells.Contains(key) || index < 0 || index >= LocalMotionCells.Count)
            return RestingImage;
        if (_localDrawings.TryGetValue((key, index), out var artwork)) return artwork;
        if (!_localSheets.TryGetValue(key, out var cells))
        {
            var sheet = LoadBitmap($"LocalActions/{key}.png");
            if (sheet.PixelWidth != LocalMotionCells.Width * LocalMotionCells.Count ||
                sheet.PixelHeight != LocalMotionCells.Height)
                throw new InvalidDataException($"同梱の個別動作素材 {key} のセル寸法が不正です。");
            cells = new BitmapSource[LocalMotionCells.Count];
            for (var i = 0; i < cells.Length; ++i)
            {
                var cell = new CroppedBitmap(sheet, new Int32Rect(
                    i * LocalMotionCells.Width, 0, LocalMotionCells.Width, LocalMotionCells.Height));
                cell.Freeze();
                cells[i] = cell;
            }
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
        if (LocalMotionCells.Contains(action)) return LocalFrame(action, cell);
        if (action == "preview-blink") return PreviewBlinkFrame(cell);
        if (action == "eye-glance") return EyeGlanceFrame(progress, gazeX);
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
