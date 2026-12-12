using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace HagoromoChan.Desktop;

// Opt-in, investigation-only. No message text, IDs, screen coordinates or
// settings are recorded. File writes are batched off the dispatcher.
internal static class ConversationLayoutTrace
{
    public static bool Enabled { get; } =
        Environment.GetEnvironmentVariable("HAGOROMO_LAYOUT_TRACE") == "1";

    private static readonly string FilePath =
        Path.Combine(Path.GetTempPath(), $"HagoromoChan-layout-{Environment.ProcessId}.log");
    private static readonly ConcurrentQueue<string> Pending = new();
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static int _sequence;
    private static int _draining;
    private const int MaxRecords = 1200;

    public static string Box(string label, FrameworkElement? element, FrameworkElement root)
    {
        if (element is not { IsVisible: true }) return label + "=hidden";
        try
        {
            var slot = LayoutInformation.GetLayoutSlot(element);
            var transform = element.TransformToAncestor(root);
            var painted = transform.TransformBounds(VisualTreeHelper.GetDescendantBounds(element));
            var client = transform.TransformBounds(new Rect(new Point(), element.RenderSize));
            var clip = VisualTreeHelper.GetClip(element)?.Bounds ?? Rect.Empty;
            return label + " slot=" + slot.ToString(CultureInfo.InvariantCulture) +
                " client=" + client.ToString(CultureInfo.InvariantCulture) +
                " inkBounds=" + painted.ToString(CultureInfo.InvariantCulture) +
                " localClip=" + clip.ToString(CultureInfo.InvariantCulture);
        }
        catch (InvalidOperationException)
        {
            return label + "=unattached";
        }
        catch (ArgumentException)
        {
            return label + "=invalid-layout";
        }
    }

    public static void Write(string value)
    {
        var sequence = Interlocked.Increment(ref _sequence);
        if (sequence > MaxRecords) return;
        Pending.Enqueue(FormattableString.Invariant($"{sequence:D4} {Clock.Elapsed.TotalMilliseconds:F1} {value}") +
            Environment.NewLine);
        ScheduleDrain();
    }

    public static string Complete()
    {
        SpinWait.SpinUntil(() => Volatile.Read(ref _draining) == 0 && Pending.IsEmpty, 2000);
        return FilePath;
    }

    private static void ScheduleDrain()
    {
        if (Interlocked.Exchange(ref _draining, 1) != 0) return;
        _ = Task.Run(() =>
        {
            try
            {
                var lines = new System.Text.StringBuilder();
                while (Pending.TryDequeue(out var next)) lines.Append(next);
                if (lines.Length > 0) File.AppendAllText(FilePath, lines.ToString());
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            finally
            {
                Interlocked.Exchange(ref _draining, 0);
                if (!Pending.IsEmpty) ScheduleDrain();
            }
        });
    }
}
