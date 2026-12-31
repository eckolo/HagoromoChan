namespace HagoromoChan.Desktop;

// One declaration per migrated activation. Motion refs may be many-to-one;
// events own admission/coalescing, not artwork, time, or cadence.
internal enum MotionTriggerId { RestFallback, ConversationOpened, ConversationClosed, AssistantArrival, SendFailed, SendAccepted, AppShutdown, InitialReady, MenuOpened, MascotConversationOpened, MascotConversationClosed, IdleBackground, ThinkingBackground, UnreadBackground, IdleBlink, UnreadBlink, IdleDoubleBlink, IdleGlanceLeft, IdleGlanceRight, IdleBreeze, CursorLook, WindowLook, ReaderObserved }
// A standard-only early handoff is not a general yield point. The requested
// trigger records a source performance and named boundaries, not milliseconds.
internal sealed record MotionHandoff(MotionMarkerRef TrimTo, MotionMarkerRef YieldAt);
internal enum LookTargetKind { Cursor, Window }
internal readonly record struct CursorAdmission(double EnterDistanceDip,double LeaveDistanceDip,int DwellMs,int PanelHoldMs);
internal sealed record ReaderPlaybackPolicy(int StableMs,int CooldownMs,int VariationMs,int MaxLateMs,
    WorkActivityCells.Cell Entry,WorkActivityCells.Cell ReadTarget,WorkActivityCells.Cell Exit,
    IReadOnlyList<WorkActivityCells.Cell> Variations)
{
    // Explicit live-set limit; authoring graph also includes inspection-only
    // targets and must never turn them into real observed work.
    internal bool Allows(WorkActivityCells.Cell cell) => (int)cell is >=0 and <19 or 28 or 29 or 30;
}
internal sealed record MotionTrigger(MotionTriggerId Id, ReactionPose CompatibilityPose, MotionRef Motion,
    bool? Visible = null, bool Coalesce = false, ReactionPose? LegacyPreviewAlias = null,
    MotionRef? CustomMotion = null, bool WhileMenuOpen = false, int? ShutdownPlaybackLimitMs = null,
    int RestAfterMs = 0, string? PreviewKey = null, bool LegacyPreviewIncludesRest = false,
    MotionHandoff? EarlyHandoff = null, MotionRef? StandardRuntimeMotion = null,
    LookTargetKind? LookTarget = null, int? WindowHoldMs = null, CursorAdmission? CursorAdmission = null, ReaderPlaybackPolicy? Reader = null);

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
                                     new(new(MotionId.Curiosity),MotionMarkerId.GreetingStart))),
                new(MotionTriggerId.IdleBackground,ReactionPose.Idle,new(MotionId.IdleLegacy),
                    CustomMotion:new(MotionId.CustomIdle),StandardRuntimeMotion:new(MotionId.Rest)),
                new(MotionTriggerId.ThinkingBackground,ReactionPose.Thinking,new(MotionId.Thinking),CustomMotion:new(MotionId.CustomThinking)),
                new(MotionTriggerId.UnreadBackground,ReactionPose.Unread,new(MotionId.Unread),CustomMotion:new(MotionId.CustomUnread)),
                new(MotionTriggerId.IdleBlink,ReactionPose.EyeBlink,new(MotionId.EyeBlink)),
                new(MotionTriggerId.UnreadBlink,ReactionPose.EyeBlink,new(MotionId.UnreadBlink)),
                new(MotionTriggerId.IdleDoubleBlink,ReactionPose.EyeBlinkDouble,new(MotionId.DoubleBlink)),
                new(MotionTriggerId.IdleGlanceLeft,ReactionPose.EyeGlance,new(MotionId.Glance)),
                new(MotionTriggerId.IdleGlanceRight,ReactionPose.EyeGlance,new(MotionId.Glance)),
                new(MotionTriggerId.IdleBreeze,ReactionPose.Breeze,new(MotionId.Breeze)),
                new(MotionTriggerId.CursorLook,ReactionPose.Look,new(MotionId.Look),LookTarget:LookTargetKind.Cursor,
                    CursorAdmission:new(96,120,300,1000)),
                new(MotionTriggerId.WindowLook,ReactionPose.Look,new(MotionId.Look),LookTarget:LookTargetKind.Window,
                    WindowHoldMs:1600),
                new(MotionTriggerId.ReaderObserved,ReactionPose.WorkActivity,new(MotionId.Reader),
                    Reader:new(1000,10000,7000,3000,WorkActivityCells.Cell.ReachStart,WorkActivityCells.Cell.ReadDown,
                        WorkActivityCells.Cell.Idle,Array.AsReadOnly(new[]{
                            WorkActivityCells.Cell.GazeLeft,WorkActivityCells.Cell.Blink,
                            WorkActivityCells.Cell.GazeRight,WorkActivityCells.Cell.Point})))
            }.ToDictionary(t=>t.Id));

    internal static MotionTrigger Resolve(MotionTriggerId id)
    {
        if (!Triggers.TryGetValue(id,out var trigger))
            throw new InvalidOperationException($"Undefined motion trigger: {id}");
        var data=MotionCatalog.Resolve(trigger.Motion);
        if(data.InspectionOnly || (data.WorkGraph is not null && trigger.Reader is null) || (trigger.Reader is { } reader &&
            (data.WorkGraph is null || !reader.Allows(reader.Entry) || !reader.Allows(reader.ReadTarget) ||
             !reader.Allows(reader.Exit) || reader.Variations.Count==0 || reader.Variations.Any(c=>!reader.Allows(c)))))
            throw new InvalidOperationException("Inspection-only data or an invalid live graph target cannot be activated.");
        if(trigger.LookTarget.HasValue && (data.Look is null ||
           (trigger.LookTarget==LookTargetKind.Cursor && (trigger.CursorAdmission is null || trigger.WindowHoldMs.HasValue)) ||
           (trigger.LookTarget==LookTargetKind.Window && (trigger.WindowHoldMs is null || trigger.CursorAdmission.HasValue))))
            throw new InvalidOperationException("Look trigger must refer to dynamic gaze data and its respective target admission.");
        foreach(var variant in new[]{trigger.CustomMotion,trigger.StandardRuntimeMotion})
            if(variant is MotionRef reference && MotionCatalog.Resolve(reference) is { } variantData &&
                (variantData.InspectionOnly || variantData.WorkGraph is not null))
                throw new InvalidOperationException("Graph data cannot enter ordinary variant playback.");
        if (trigger.EarlyHandoff is { } rule &&
            (rule.TrimTo.Motion!=rule.YieldAt.Motion ||
             MotionCatalog.ResolveMarker(rule.TrimTo)>=MotionCatalog.ResolveMarker(rule.YieldAt)))
            throw new InvalidOperationException("Early handoff must use ordered markers from one motion.");
        return trigger;
    }
}
