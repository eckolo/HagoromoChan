using System;
using System.Collections.Generic;
using System.Linq;
using HagoromoChan.Desktop;

namespace HagoromoChan.Testing;

// Deliberately independent from the production registries. A new, renamed,
// removed or duplicated pattern must force a review of the test expectations.
internal static class MotionPatternCoverage
{
    private static readonly string[] LocalKeys =
    [
        "startup-bow", "head-tilt-left", "head-tilt-right", "peek-left", "peek-right",
        "conversation-close", "idle-glance-left", "idle-glance-right", "idle-breeze"
    ];
    private static readonly string[] PreviewKeys =
    [
        "rest", "idle-blink-legacy", "thinking", "unread-front", "unread-left",
        "unread-right", "unread-up", "unread-down", "look-left", "look-right",
        "look-up", "look-down", "wave", "farewell", "review", "failed", "jump",
        "startup-bow", "head-tilt", "head-tilt-left", "peek-right", "peek-left",
        "conversation-close", "blink", "glance-left", "glance-right", "double-blink", "breeze"
    ];
    private static readonly string[] PoseNames =
    [
        "Still", "Idle", "Unread", "Thinking", "Look", "Farewell", "Wave", "Review",
        "Failed", "Jump", "Shutdown", "StartupBow", "MenuPeek", "ConversationOpen",
        "ConversationClose", "EyeBlink", "EyeGlance", "EyeBlinkDouble", "Breeze"
    ];

    internal static bool CoversExactly(IEnumerable<string> actual, IEnumerable<string> expected)
    {
        var a = actual.ToArray();
        var e = expected.ToArray();
        var set = a.ToHashSet(StringComparer.Ordinal);
        return a.Length == e.Length && set.Count == a.Length &&
            e.Distinct(StringComparer.Ordinal).Count() == e.Length && set.SetEquals(e);
    }

    internal static bool LocalPatternsMatch() =>
        CoversExactly(LocalMotionCells.Keys, LocalKeys) &&
        LocalMotionCells.Count == 3 && LocalMotionCells.Width == 288 &&
        LocalMotionCells.Height == 368 && LocalMotionCells.FootX == 144 &&
        LocalMotionCells.FootY == 360;

    internal static bool PreviewPatternsMatch() =>
        CoversExactly(CharacterReactionState.PreviewMotions.Keys, PreviewKeys);

    internal static bool PosePatternsMatch() =>
        CoversExactly(Enum.GetNames<ReactionPose>(), PoseNames);

    internal static bool ResourcePatternsMatch(IEnumerable<string> keys) =>
        CoversExactly(keys, LocalKeys);
}
