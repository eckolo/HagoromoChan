using HagoromoChan.Desktop;
using HagoromoChan.Testing;



internal static class MotionPreviewChecks
{
    public static void Contract()
    {
        static void Check(bool value, string message)
        {
            if (!value) throw new InvalidOperationException(message);
        }

        static MotionPreviewSpec Parse(params string[] args) =>
            MotionPreviewSpec.TryParse(args, out var result) && result is not null
                ? result : throw new InvalidOperationException("Expected valid preview options.");

        var normal = Parse("--preview-motion", "blink");
        Check(normal.BeforeMs == 1000 && normal.AfterMs == 1000, "Default should hold both sides.");
        Check(!normal.ShowingMotion(999) && normal.ShowingMotion(1000), "Start boundary is wrong.");
        var last = 1000 + normal.Motion.Timeline.Duration;
        Check(normal.ShowingMotion(last - 1) && !normal.ShowingMotion(last), "The preview must play once.");
        Check(normal.DurationMs == last + 1000, "End is missing a neutral buffer.");

        var before = Parse("--preview-motion", "blink", "--before-ms", "300");
        Check(before.BeforeMs == 300 && before.AfterMs == 0, "Unspecified after buffer must be omitted in custom mode.");
        var after = Parse("--preview-motion", "blink", "--after-ms", "200");
        Check(after.BeforeMs == 0 && after.AfterMs == 200, "Unspecified before buffer must be omitted in custom mode.");
        var both = Parse("--preview-motion", "blink", "--after-ms", "10000", "--before-ms", "1");
        Check(both.BeforeMs == 1 && both.AfterMs == 10000, "Explicit values must be independent.");
        var bare = Parse("--preview-motion", "blink", "--custom-padding");
        Check(bare.BeforeMs == 0 && bare.AfterMs == 0, "Explicit custom mode without a buffer must omit both.");
        foreach (var invalid in new[] {
            new[] { "--preview-motion", "BLINK" },
            new[] { "--preview-motion", "unknown" },
            new[] { "--preview-motion", "blink", "--before-ms" },
            new[] { "--preview-motion", "blink", "--before-ms", "0" },
            new[] { "--preview-motion", "blink", "--before-ms", "10001" },
            new[] { "--preview-motion", "blink", "--before-ms", "1", "--before-ms", "2" },
            new[] { "--preview-motion", "blink", "--unknown" }
        }) Check(!MotionPreviewSpec.TryParse(invalid, out _), "Invalid options passed validation.");
    }

    public static void FirstClassDefinitions()
    {
        if (!MotionPatternCoverage.LocalPatternsMatch() || !MotionPatternCoverage.PreviewPatternsMatch() ||
            !MotionPatternCoverage.PosePatternsMatch())
            throw new InvalidOperationException("A motion pattern inventory or cell geometry changed; update its independent regression expectations.");
        MotionPatternCoverage.AssertMotionDefinitions();
        // Negative controls: changing the count or adding an unreviewed member
        // must not pass merely because the remaining known members still match.
        if (!MotionPatternCoverage.CoversExactly(["a", "b"], ["b", "a"]) ||
            MotionPatternCoverage.CoversExactly(["a"], ["a", "b"]) ||
            MotionPatternCoverage.CoversExactly(["a", "b", "c"], ["a", "b"]) ||
            MotionPatternCoverage.CoversExactly(["a", "a", "b"], ["a", "b"]) ||
            MotionPatternCoverage.CoversExactly(["a", "c"], ["a", "b"]))
            throw new InvalidOperationException("Pattern inventory checks must detect additions, removals, duplicates and replacements.");
        var motion = CharacterReactionState.PreviewMotions;
        var left = motion["glance-left"];
        var right = motion["glance-right"];
        if (!ReferenceEquals(left.Timeline, right.Timeline) || left.Artwork != LocalMotionCells.GlanceLeft ||
            right.Artwork != LocalMotionCells.GlanceRight || left.DurationMs != 1150 ||
            left.Timeline.Cell(64) != 0 || left.Timeline.Cell(65) != 1 ||
            left.Timeline.Cell(149) != 1 || left.Timeline.Cell(150) != 2 ||
            left.Timeline.Cell(999) != 2 || left.Timeline.Cell(1000) != 1 ||
            left.Timeline.Cell(1085) != 0 || left.Timeline.Cell(1150) != -1)
            throw new InvalidOperationException("Both independently drawn glances must hold for 850 ms before returning.");

        var blinkPair = motion["double-blink"];
        if (blinkPair.DurationMs != 455 || blinkPair.Timeline.Cell(40) != 1 ||
            !blinkPair.Timeline.ShowsResting(180) || !blinkPair.Timeline.ShowsResting(309) ||
            blinkPair.Timeline.Cell(345) != 1 || blinkPair.Timeline.Cell(455) != -1)
            throw new InvalidOperationException("Double blink must have two distinct closures with an open interval.");

        var breeze = motion["breeze"];
        if (breeze.Artwork != LocalMotionCells.Breeze || breeze.Timeline.Cell(199) != 0 ||
            breeze.Timeline.Cell(200) != 1 || breeze.Timeline.Cell(720) != 2 || breeze.DurationMs != 980)
            throw new InvalidOperationException("The breeze must lead with the hair, then react and settle.");
        var confusion = motion["confusion"];
        if (confusion.Artwork != LocalMotionCells.Confusion || confusion.DurationMs != 740 ||
            confusion.Timeline.Cell(99) != 0 || confusion.Timeline.Cell(100) != 1 ||
            confusion.Timeline.Cell(209) != 1 || confusion.Timeline.Cell(210) != 2 ||
            confusion.Timeline.Cell(319) != 2 || confusion.Timeline.Cell(320) != 3 ||
            confusion.Timeline.Cell(429) != 3 || confusion.Timeline.Cell(430) != 4 ||
            confusion.Timeline.Cell(559) != 4 || confusion.Timeline.Cell(560) != 5 ||
            confusion.Timeline.Cell(679) != 5 || !confusion.Timeline.ShowsResting(680) ||
            confusion.Timeline.Cell(740) != -1 ||
            new[] { 0, 99, 100, 210, 320, 430, 560, 679 }.Any(at => confusion.Timeline.CanYieldAt(at)) ||
            !confusion.Timeline.CanYieldAt(680))
            throw new InvalidOperationException("The contextual gesture must use all six authored gaze/raise/relax poses and exact neutral yield.");
        foreach (var (key, definition) in motion)
        {
            if (!MotionPreviewSpec.TryParse(["--preview-motion", key], out var spec) ||
                spec?.Motion != definition || definition.TimelineTime(0) != definition.StartMs ||
                definition.TimelineTime(definition.DurationMs - 1) >= definition.Timeline.Duration)
                throw new InvalidOperationException($"Unplayable or out-of-range preview definition: {key}");
        }
        var bow = motion["startup-bow"]; var close = motion["conversation-close"];
        if (!ReferenceEquals(bow.Timeline,close.Timeline) || bow.Artwork != LocalMotionCells.Startup || close.Artwork != bow.Artwork ||
            bow.DurationMs != 1020 || close.DurationMs != bow.DurationMs ||
            MotionPatternCoverage.ResourcePatternsMatch(LocalMotionCells.StandardKeys.Append(LocalMotionCells.Close)))
            throw new InvalidOperationException("The two bow events must share one standard timeline/asset, not copied data or an extra resource.");
        if (!LocalMotionCells.StandardKeys.All(key => motion.Values.Any(definition => definition.Artwork == key)))
            throw new InvalidOperationException("A bundled local motion is absent from the catalog.");
        var blink = motion["idle-blink-legacy"];
        if (blink.Timeline.Progress(blink.TimelineTime(0)) != 4650d / 4800 ||
            blink.DurationMs != 150 || motion["head-tilt"].Artwork == motion["head-tilt-left"].Artwork ||
            motion["unread-up"].GazeY != -1)
            throw new InvalidOperationException("A preview variant or cropped phase lost its live mapping.");
    }

    public static void Catalog()
    {
        var definitions = CharacterReactionState.PreviewMotions.Values;
        var lines = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "motion-preview.md"));
        if (!lines.Any(line => line.Contains("アプリ内での用途", StringComparison.Ordinal)))
            throw new InvalidOperationException("The catalog must label the in-app use, not the preview purpose.");
        var rows = lines
            .Where(line => line.StartsWith("| `", StringComparison.Ordinal))
            .Select(line => line.Split('|', StringSplitOptions.TrimEntries)[1..4])
            .Select(columns => (Key: columns[0].Trim('`'), Name: columns[1], Purpose: columns[2]))
            .ToArray();
        if (!MotionPatternCoverage.CoversExactly(rows.Select(row => row.Key), definitions.Select(d => d.Key)) || rows.Any(row => row.Purpose.EndsWith("を確認", StringComparison.Ordinal)) || rows.Length != definitions.Count() || definitions.Any(d => !rows.Contains((d.Key, d.JapaneseName, d.Purpose))))
            throw new InvalidOperationException("Preview definitions and the feature catalog disagree.");
    }
}
