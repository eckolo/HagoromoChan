namespace HagoromoChan.Desktop;

// One declaration per migrated activation. Motion refs may be many-to-one;
// events own admission/coalescing, not artwork, time, or cadence.
internal enum MotionTriggerId { RestFallback, ConversationOpened, ConversationClosed, AssistantArrival, SendFailed, SendAccepted, AppShutdown }
internal sealed record MotionTrigger(MotionTriggerId Id, ReactionPose CompatibilityPose, MotionRef Motion,
    bool? Visible = null, bool Coalesce = false, ReactionPose? LegacyPreviewAlias = null);

internal static class MotionTriggerCatalog
{
    internal static IReadOnlyDictionary<MotionTriggerId,MotionTrigger> Triggers { get; } =
        new System.Collections.ObjectModel.ReadOnlyDictionary<MotionTriggerId,MotionTrigger>(
            new MotionTrigger[]
            {
                new(MotionTriggerId.RestFallback, ReactionPose.Still, new(MotionId.Rest)),
                new(MotionTriggerId.ConversationOpened, ReactionPose.Wave, new(MotionId.Wave), Visible:true),
                new(MotionTriggerId.ConversationClosed, ReactionPose.Farewell, new(MotionId.Farewell), Visible:false),
                new(MotionTriggerId.AssistantArrival, ReactionPose.Jump, new(MotionId.Jump), Coalesce:true),
                new(MotionTriggerId.SendFailed, ReactionPose.Failed, new(MotionId.Failed)),
                new(MotionTriggerId.SendAccepted, ReactionPose.Review, new(MotionId.Review)),
                // Shutdown shares the authored farewell; its deadline and
                // admission still belong to the existing shutdown path.
                new(MotionTriggerId.AppShutdown, ReactionPose.Shutdown, new(MotionId.Farewell), LegacyPreviewAlias:ReactionPose.Farewell)
            }.ToDictionary(t=>t.Id));

    internal static MotionTrigger Resolve(MotionTriggerId id) => Triggers.TryGetValue(id,out var trigger)
        ? trigger : throw new InvalidOperationException($"Undefined motion trigger: {id}");
}
