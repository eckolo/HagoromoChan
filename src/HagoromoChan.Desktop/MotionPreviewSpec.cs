using System.Globalization;

namespace HagoromoChan.Desktop;

internal sealed record PreviewMotion(string Key, string JapaneseName, string Purpose, string Artwork,
    ReactionTimeline Timeline, int StartMs, int DurationMs, double GazeX = 0, double GazeY = 0)
{
    public long TimelineTime(long elapsedMs) => StartMs + Math.Clamp(elapsedMs, 0, DurationMs - 1);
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
