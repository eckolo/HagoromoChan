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
            new(MotionTriggerId.IdleBlink,2),
            new(MotionTriggerId.IdleDoubleBlink,1,HasCooldown:true),
            new(MotionTriggerId.IdleGlanceLeft,1,FaceLeft:true,HasCooldown:true),
            new(MotionTriggerId.IdleGlanceRight,1,HasCooldown:true),
            new(MotionTriggerId.IdleBreeze,1,HasCooldown:true)
        });
    internal static IdleReactionSelection.Candidate Unread { get; } = new(MotionTriggerId.UnreadBlink,136);
    internal static int UnreadTotalWeight=>Unread.Weight+UnreadStillWeight;
}
