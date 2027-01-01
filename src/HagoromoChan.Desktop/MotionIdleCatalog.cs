namespace HagoromoChan.Desktop;

// The immutable selection policy contains trigger references, not assets or
// phase durations. No selection means no runtime playback instance.
internal static class MotionIdleCatalog
{
    internal const int QuietMinMs=5000, QuietMaxExclusiveMs=8001, StillWeight=1, UnreadStillWeight=64;
    internal const int IndividualCooldownMs=30000, SharedCooldownMs=10000;
    internal static IReadOnlyList<IdleReactionSelection.Candidate> Normal { get; } =
        Array.AsReadOnly(new IdleReactionSelection.Candidate[]
        {
            new(MotionTriggerId.IdleBlink,2,ContextualMotionFamily.Blink),
            new(MotionTriggerId.IdleDoubleBlink,1,ContextualMotionFamily.Blink,HasCooldown:true),
            new(MotionTriggerId.IdleGlanceLeft,1,ContextualMotionFamily.Glance,FaceLeft:true,HasCooldown:true),
            new(MotionTriggerId.IdleGlanceRight,1,ContextualMotionFamily.Glance,HasCooldown:true),
            new(MotionTriggerId.IdleBreeze,1,ContextualMotionFamily.Breeze,HasCooldown:true)
        });
    internal static IReadOnlyList<IdleReactionSelection.Candidate> Expanded { get; } =
        Array.AsReadOnly(Normal.Concat(new IdleReactionSelection.Candidate[]
        {
            new(MotionTriggerId.IdleTiltLeft,1,ContextualMotionFamily.Tilt,FaceLeft:true,HasCooldown:true),
            new(MotionTriggerId.IdleTiltRight,1,ContextualMotionFamily.Tilt,HasCooldown:true)
        }).ToArray());
    internal static bool IsExpanded(ContextualLocalSelectionMode mode) =>
        mode is ContextualLocalSelectionMode.ExpandedLegacy or ContextualLocalSelectionMode.HistoryRelativeExpanded;
    internal static IReadOnlyList<IdleReactionSelection.Candidate> ForMode(ContextualLocalSelectionMode mode) =>
        IsExpanded(mode) ? Expanded : Normal;
    internal static IdleReactionSelection.Candidate Unread { get; } = new(MotionTriggerId.UnreadBlink,136,ContextualMotionFamily.Blink);
    internal static int UnreadTotalWeight=>Unread.Weight+UnreadStillWeight;
    // Candidate meaning is derived from the registered optional repertoire.
    // Fixed events and unregistered/synthetic intentions are not ranked.
    internal static ContextualMotionFamily? FamilyOf(MotionTriggerId id) =>
        id == Unread.Trigger ? Unread.Family :
        Expanded.Where(c => c.Trigger == id).Select(c => (ContextualMotionFamily?)c.Family).FirstOrDefault();
}
