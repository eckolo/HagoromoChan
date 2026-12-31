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
        "conversation-close", "idle-glance-left", "idle-glance-right", "idle-breeze", "context-confusion", "waving", "jumping", "look-continuity", "failed"
    ];
    private static readonly string[] PreviewKeys =
    [
        "rest", "idle-blink-legacy", "thinking", "unread-front", "unread-left",
        "unread-right", "unread-up", "unread-down", "look-left", "look-right",
        "look-up", "look-down", "wave", "farewell", "review", "failed", "jump",
        "startup-bow", "head-tilt", "head-tilt-left", "peek-right", "peek-left",
        "conversation-close", "blink", "glance-left", "glance-right", "double-blink", "breeze", "confusion", "work-research", "work-transitions"
    ];
    private static readonly string[] PoseNames =
    [
        "Still", "Idle", "Unread", "Thinking", "Look", "Farewell", "Wave", "Review",
        "Failed", "Jump", "Shutdown", "StartupBow", "MenuPeek", "ConversationOpen",
        "ConversationClose", "EyeBlink", "EyeGlance", "EyeBlinkDouble", "Breeze", "Confusion", "WorkActivity"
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
        LocalMotionCells.Count == 3 &&
        LocalKeys.All(key => LocalMotionCells.CountFor(key) == (key is "startup-bow" or "context-confusion" or "conversation-close" ? 6 : key is "peek-left" or "peek-right" ? 5 : key is "waving" or "jumping" ? 8 : key == "look-continuity" ? 13 : key == "failed" ? 10 : 3)) &&
        LocalKeys.All(key => LocalMotionCells.UsesLegacyPackProgress(key) == (key is "waving" or "jumping" or "failed")) &&
        LocalKeys.All(key => LocalMotionCells.HeightFor(key) == (key == "jumping" ? 408 : 368) &&
            LocalMotionCells.FootYFor(key) == (key == "jumping" ? 400 : 360)) &&
        CoversExactly(LocalMotionCells.StandardKeys, LocalKeys.Where(key => key != "conversation-close")) &&
        LocalMotionCells.StandardKeyFor("conversation-close") == "startup-bow" &&
        LocalMotionCells.Width == 288 &&
        LocalMotionCells.Height == 368 && LocalMotionCells.FootX == 144 &&
        LocalMotionCells.FootY == 360;

    internal static bool PreviewPatternsMatch() =>
        CoversExactly(CharacterReactionState.PreviewMotions.Keys, PreviewKeys);

    internal static bool PosePatternsMatch() =>
        CoversExactly(Enum.GetNames<ReactionPose>(), PoseNames);

    internal static void AssertMotionDefinitions()
    {
        // Preview enumeration alone cannot detect removal of an aliased
        // definition (such as Shutdown). The full registry is private, so
        // inspect its structure without invoking a method or changing production visibility.
        var field = typeof(CharacterReactionState).GetField("Motions",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic |
            System.Reflection.BindingFlags.DeclaredOnly)
            ?? throw new MissingFieldException("The motion definition registry field no longer exists.");
        if (!field.FieldType.IsGenericType ||
            field.FieldType.GetGenericTypeDefinition() != typeof(IReadOnlyDictionary<,>) ||
            field.FieldType.GetGenericArguments()[0] != typeof(ReactionPose) ||
            field.GetValue(null) is not System.Collections.IDictionary dictionary)
            throw new InvalidCastException("The motion definition registry is no longer a readable pose dictionary.");

        var keys = dictionary.Keys.Cast<object>().ToArray();
        if (keys.Any(key => key is not ReactionPose))
            throw new InvalidCastException("The motion definition registry contains a non-pose key.");
        if (!CoversExactly(keys.Cast<ReactionPose>().Select(pose => pose.ToString()), PoseNames))
            throw new InvalidOperationException("Motion definition keys changed; review all independently expected poses, including preview aliases.");
        // Bow activation entries must reference motion data IDs, with neither
        // a duplicated inline standard nor a copied inline custom recipe.
        var bow = dictionary[ReactionPose.StartupBow]!;
        var close = dictionary[ReactionPose.ConversationClose]!;
        object? Value(object obj,string name) => obj.GetType().GetProperty(name)!.GetValue(obj);
        if (Value(bow,"DataId")?.ToString()!="Bow" || Value(close,"DataId")?.ToString()!="Bow" ||
            Value(bow,"CustomDataId")?.ToString()!="CustomStartupBow" || Value(close,"CustomDataId")?.ToString()!="CustomCloseBow" ||
            new[]{bow,close}.Any(x=>Value(x,"InlineArtwork") is not null || Value(x,"InlineTimeline") is not null || Value(x,"CustomTimeline") is not null))
            throw new InvalidOperationException("Bow activations must reference IDs, not duplicate inline data.");
        var dataField=typeof(CharacterReactionState).GetField("MotionDataRegistry",System.Reflection.BindingFlags.Static|System.Reflection.BindingFlags.NonPublic);
        if(dataField?.GetValue(null) is not System.Collections.IDictionary data ||
           !CoversExactly(data.Keys.Cast<object>().Select(k=>k.ToString()!),new[]{"Bow","CustomStartupBow","CustomCloseBow"}))
            throw new InvalidOperationException("Independent motion data registry is not exact.");

    }

    internal static bool ResourcePatternsMatch(IEnumerable<string> keys) =>
        CoversExactly(keys, LocalKeys.Where(key => key != "conversation-close"));
}
