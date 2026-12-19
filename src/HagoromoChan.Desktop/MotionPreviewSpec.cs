using System.Globalization;

namespace HagoromoChan.Desktop;

internal sealed record PreviewMotion(string Key, string JapaneseName, string Purpose, string Artwork,
    ReactionTimeline Timeline, int StartMs, int DurationMs, double GazeX = 0, double GazeY = 0)
{
    public long TimelineTime(long elapsedMs) => StartMs + Math.Clamp(elapsedMs, 0, DurationMs - 1);
}

// A deliberate glance leads with the eyes; the face follows and settles later.
internal static class GlanceExpression
{
    public const int DurationMs = 520;
    private static readonly (double At, double Eyes, double Face)[] Keyframes =
    [
        (0, 0, 0), (.16, 1, .16), (.35, 1, 1), (.65, 1, 1),
        (.80, .10, .65), (.87, 0, .28), (1, 0, 0)
    ];

    public static (double Eyes, double Face) At(double progress)
    {
        if (!double.IsFinite(progress) || progress <= 0 || progress >= 1) return (0, 0);
        for (int i = 1; i < Keyframes.Length; ++i)
        {
            var next = Keyframes[i];
            if (progress > next.At) continue;
            var prior = Keyframes[i - 1];
            var t = (progress - prior.At) / (next.At - prior.At);
            t = t * t * (3 - 2 * t);
            return (prior.Eyes + (next.Eyes - prior.Eyes) * t, prior.Face + (next.Face - prior.Face) * t);
        }
        return (0, 0);
    }
}

internal sealed record MotionPreviewSpec(PreviewMotion Motion, int BeforeMs, int AfterMs)
{
    internal const int DefaultPaddingMs = 1000;
    internal const int MaximumPaddingMs = 10000;

    public int DurationMs => BeforeMs + Motion.DurationMs + AfterMs;

    public bool ShowingMotion(long elapsedMs) =>
        elapsedMs >= BeforeMs && elapsedMs < BeforeMs + Motion.DurationMs;

    public static bool TryParse(string[] args, out MotionPreviewSpec? spec)
    {
        spec = null;
        if (args.Length < 2 || args[0] != "--preview-motion" ||
            !CharacterReactionState.PreviewMotions.TryGetValue(args[1], out var motion))
            return false;
        int? before = null, after = null;
        bool customPadding = false;
        for (int i = 2; i < args.Length; ++i)
        {
            switch (args[i])
            {
                case "--custom-padding" when !customPadding:
                    customPadding = true;
                    break;
                case "--before-ms" when before is null:
                    if (!TryDuration(args, ref i, out var beforeValue)) return false;
                    before = beforeValue;
                    break;
                case "--after-ms" when after is null:
                    if (!TryDuration(args, ref i, out var afterValue)) return false;
                    after = afterValue;
                    break;
                default:
                    return false;
            }
        }
        bool defaults = !customPadding && before is null && after is null;
        spec = new(motion, before ?? (defaults ? DefaultPaddingMs : 0),
            after ?? (defaults ? DefaultPaddingMs : 0));
        return true;
    }

    private static bool TryDuration(string[] args, ref int i, out int duration)
    {
        duration = 0;
        return ++i < args.Length &&
            int.TryParse(args[i], NumberStyles.None, CultureInfo.InvariantCulture, out duration) &&
            duration is > 0 and <= MaximumPaddingMs;
    }
}
