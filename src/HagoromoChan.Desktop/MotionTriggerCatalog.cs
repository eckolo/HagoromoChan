namespace HagoromoChan.Desktop;

// One declaration per migrated activation. Motion refs may be many-to-one;
// events own admission/coalescing, not artwork, time, or cadence.
internal enum MotionTriggerId { RestFallback, ConversationOpened, ConversationClosed, AssistantArrival, SendFailed, SendAccepted, AppShutdown, InitialReady, MenuOpened, MascotConversationOpened, MascotConversationClosed }
// A standard-only early handoff is not a general yield point. The requested
// trigger records a source performance and named boundaries, not milliseconds.
internal sealed record MotionHandoff(MotionMarkerRef TrimTo, MotionMarkerRef YieldAt);
internal sealed record MotionTrigger(MotionTriggerId Id, ReactionPose CompatibilityPose, MotionRef Motion,
    bool? Visible = null, bool Coalesce = false, ReactionPose? LegacyPreviewAlias = null,
    MotionRef? CustomMotion = null, bool WhileMenuOpen = false, int? ShutdownPlaybackLimitMs = null,
    int RestAfterMs = 0, string? PreviewKey = null, bool LegacyPreviewIncludesRest = false,
    MotionHandoff? EarlyHandoff = null);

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
                new(MotionTriggerId.AppShutdown, ReactionPose.Shutdown, new(MotionId.Farewell), LegacyPreviewAlias:ReactionPose.Farewell),
                new(MotionTriggerId.InitialReady,ReactionPose.StartupBow,new(MotionId.Bow),
                    CustomMotion:new(MotionId.CustomStartupBow),ShutdownPlaybackLimitMs:710,PreviewKey:"startup-bow"),
                new(MotionTriggerId.MenuOpened,ReactionPose.MenuPeek,new(MotionId.MenuTilt),
                    Coalesce:true,WhileMenuOpen:true,ShutdownPlaybackLimitMs:580),
                new(MotionTriggerId.MascotConversationOpened,ReactionPose.ConversationOpen,new(MotionId.Curiosity),
                    Visible:true,CustomMotion:new(MotionId.CustomCuriosity),ShutdownPlaybackLimitMs:440,
                    RestAfterMs:500,LegacyPreviewIncludesRest:true),
                new(MotionTriggerId.MascotConversationClosed,ReactionPose.ConversationClose,new(MotionId.Bow),
                    Visible:false,CustomMotion:new(MotionId.CustomCloseBow),ShutdownPlaybackLimitMs:450,
                    RestAfterMs:500,PreviewKey:"conversation-close",
                    EarlyHandoff:new(new(new(MotionId.Curiosity),MotionMarkerId.NoticeHoldEnd),
                                     new(new(MotionId.Curiosity),MotionMarkerId.GreetingStart)))
            }.ToDictionary(t=>t.Id));

    internal static MotionTrigger Resolve(MotionTriggerId id)
    {
        if (!Triggers.TryGetValue(id,out var trigger))
            throw new InvalidOperationException($"Undefined motion trigger: {id}");
        _=MotionCatalog.Resolve(trigger.Motion);
        if (trigger.CustomMotion is MotionRef custom) _=MotionCatalog.Resolve(custom);
        if (trigger.EarlyHandoff is { } rule &&
            (rule.TrimTo.Motion!=rule.YieldAt.Motion ||
             MotionCatalog.ResolveMarker(rule.TrimTo)>=MotionCatalog.ResolveMarker(rule.YieldAt)))
            throw new InvalidOperationException("Early handoff must use ordered markers from one motion.");
        return trigger;
    }
}
