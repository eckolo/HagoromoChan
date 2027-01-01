namespace HagoromoChan.Desktop;

// One declaration per migrated activation. Motion refs may be many-to-one;
// events own admission/coalescing, not artwork, time, or cadence.
internal enum MotionTriggerId { RestFallback, ConversationOpened, ConversationClosed, AssistantArrival, SendFailed, SendAccepted, AppShutdown, InitialReady, MenuOpened, MascotConversationOpened, MascotConversationClosed, IdleBackground, ThinkingBackground, UnreadBackground, IdleBlink, UnreadBlink, IdleDoubleBlink, IdleGlanceLeft, IdleGlanceRight, IdleBreeze, CursorLook, WindowLook, ReaderObserved, IdleTiltLeft, IdleTiltRight }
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
    bool? Visible = null, bool Coalesce = false, MotionTriggerId? PreviewAliasTrigger = null,
    MotionRef? CustomMotion = null, bool WhileMenuOpen = false, int? ShutdownPlaybackLimitMs = null,
    int RestAfterMs = 0, string? PreviewKey = null, bool LegacyPreviewIncludesRest = false,
    MotionHandoff? EarlyHandoff = null, MotionRef? StandardRuntimeMotion = null,
    LookTargetKind? LookTarget = null, int? WindowHoldMs = null, CursorAdmission? CursorAdmission = null, ReaderPlaybackPolicy? Reader = null, bool Canonical = true);

internal static class MotionTriggerCatalog
{
    internal static IReadOnlyDictionary<MotionTriggerId,MotionTrigger> Triggers { get; } =
        new System.Collections.ObjectModel.ReadOnlyDictionary<MotionTriggerId,MotionTrigger>(
            new MotionTrigger[]
            {
                new(MotionTriggerId.RestFallback, ReactionPose.Still, new(MotionId.Rest)),
                new(MotionTriggerId.IdleBackground,ReactionPose.Idle,new(MotionId.IdleLegacy),
                    CustomMotion:new(MotionId.CustomIdle),StandardRuntimeMotion:new(MotionId.Rest)),
                new(MotionTriggerId.ThinkingBackground,ReactionPose.Thinking,new(MotionId.Thinking),CustomMotion:new(MotionId.CustomThinking)),
                new(MotionTriggerId.UnreadBackground,ReactionPose.Unread,new(MotionId.Unread),CustomMotion:new(MotionId.CustomUnread)),
                new(MotionTriggerId.CursorLook,ReactionPose.Look,new(MotionId.Look),LookTarget:LookTargetKind.Cursor,
                    CursorAdmission:new(96,120,300,1000)),
                new(MotionTriggerId.ConversationOpened, ReactionPose.Wave, new(MotionId.Wave), Visible:true),
                new(MotionTriggerId.ConversationClosed, ReactionPose.Farewell, new(MotionId.Farewell), Visible:false),
                new(MotionTriggerId.SendAccepted, ReactionPose.Review, new(MotionId.Review)),
                new(MotionTriggerId.SendFailed, ReactionPose.Failed, new(MotionId.Failed)),
                new(MotionTriggerId.AssistantArrival, ReactionPose.Jump, new(MotionId.Jump), Coalesce:true),
                new(MotionTriggerId.AppShutdown, ReactionPose.Shutdown, new(MotionId.Farewell), PreviewAliasTrigger:MotionTriggerId.ConversationClosed),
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
                new(MotionTriggerId.IdleBlink,ReactionPose.EyeBlink,new(MotionId.EyeBlink)),
                new(MotionTriggerId.IdleGlanceRight,ReactionPose.EyeGlance,new(MotionId.Glance)),
                new(MotionTriggerId.IdleDoubleBlink,ReactionPose.EyeBlinkDouble,new(MotionId.DoubleBlink)),
                new(MotionTriggerId.IdleBreeze,ReactionPose.Breeze,new(MotionId.Breeze)),
                new(MotionTriggerId.ReaderObserved,ReactionPose.WorkActivity,new(MotionId.Reader),
                    Reader:new(1000,10000,7000,3000,WorkActivityCells.Cell.ReachStart,WorkActivityCells.Cell.ReadDown,
                        WorkActivityCells.Cell.Idle,Array.AsReadOnly(new[]{
                            WorkActivityCells.Cell.GazeLeft,WorkActivityCells.Cell.Blink,
                            WorkActivityCells.Cell.GazeRight,WorkActivityCells.Cell.Point}))),
                new(MotionTriggerId.UnreadBlink,ReactionPose.EyeBlink,new(MotionId.UnreadBlink),Canonical:false),
                new(MotionTriggerId.IdleGlanceLeft,ReactionPose.EyeGlance,new(MotionId.Glance),Canonical:false),
                // Test-only ordinary-idle admissions reference the existing tilt
                // performance, not a menu-open event or another authored asset.
                new(MotionTriggerId.IdleTiltLeft,ReactionPose.MenuPeek,new(MotionId.MenuTilt),Canonical:false),
                new(MotionTriggerId.IdleTiltRight,ReactionPose.MenuPeek,new(MotionId.MenuTilt),Canonical:false),
                new(MotionTriggerId.WindowLook,ReactionPose.Look,new(MotionId.Look),LookTarget:LookTargetKind.Window,
                    WindowHoldMs:1600,Canonical:false)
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


// Resolved views contain references, never another editable recipe or copied
// trigger parameters. Only the event-specific historical preview projection
// is materialized; it is generated once from the timeline and trigger rest.
internal sealed class ResolvedActivation(MotionTrigger trigger)
{
    internal MotionTrigger Trigger { get; }=trigger;
    internal MotionData Data => MotionCatalog.Resolve(Trigger.Motion);
    public MotionId DataId => Trigger.Motion.Id;
    public MotionId? CustomDataId => Trigger.CustomMotion?.Id;
    public MotionData? CustomData => Trigger.CustomMotion is MotionRef custom ? MotionCatalog.Resolve(custom) : null;
    public ReactionPose Pose => Trigger.CompatibilityPose;
    public MotionTriggerId TriggerId => Trigger.Id;
    public bool? Visible => Trigger.Visible;
    public bool Coalesce => Trigger.Coalesce;
    public bool WhileMenuOpen => Trigger.WhileMenuOpen;
    public int? ShutdownPlaybackLimitMs => Trigger.ShutdownPlaybackLimitMs;
    public bool RestingOnStandard => Trigger.StandardRuntimeMotion.HasValue;
    public MotionRef? StandardRuntimeMotion => Trigger.StandardRuntimeMotion;
    public MotionAim Aim => Data.Aim;
    public string Artwork => Data.Artwork;
    public string? LeftArtwork => Data.LeftArtwork;
    public string? DirectArtwork => Data.DirectArtwork;
    public double? UnreadLookFrom => Data.UnreadFrontMs is int front ? (double)front/Data.Timeline.Duration : null;
    public int? PreferredIntervalMs => Data.PreferredIntervalMs;
    public int? SamplingInterval(bool custom) => (custom ? CustomData?.PreferredIntervalMs : null) ?? Data.PreferredIntervalMs;
    public ReactionTimeline? ProjectedTimeline { get; }=trigger.LegacyPreviewIncludesRest
        ? MotionCatalog.Resolve(trigger.Motion).Timeline.WithRest(trigger.RestAfterMs) : null;
    public ReactionTimeline? ProjectedCustomTimeline { get; }=trigger.LegacyPreviewIncludesRest && trigger.CustomMotion is MotionRef custom
        ? MotionCatalog.Resolve(custom).Timeline.WithRest(trigger.RestAfterMs) : null;
    public ReactionTimeline Timeline => ProjectedTimeline ?? Data.Timeline;
    public int RestAfterMs => Trigger.LegacyPreviewIncludesRest ? 0 : Trigger.RestAfterMs;
    public ReactionPose? PreviewAlias => Trigger.PreviewAliasTrigger is MotionTriggerId alias
        ? MotionTriggerCatalog.Resolve(alias).CompatibilityPose : null;
    internal IEnumerable<MotionPreviewBinding> Bindings => Trigger.PreviewAliasTrigger is null
        ? Data.PreviewBindings.Where(p=>Trigger.PreviewKey is null || p.Key==Trigger.PreviewKey)
        : Enumerable.Empty<MotionPreviewBinding>();
}

internal static class MotionActivationCatalog
{
    internal static IReadOnlyDictionary<MotionTriggerId,ResolvedActivation> ByTrigger { get; }=
        new System.Collections.ObjectModel.ReadOnlyDictionary<MotionTriggerId,ResolvedActivation>(
            MotionTriggerCatalog.Triggers.Keys.ToDictionary(id=>id,id=>new ResolvedActivation(MotionTriggerCatalog.Resolve(id))));
    internal static IReadOnlyDictionary<ReactionPose,ResolvedActivation> Canonical { get; }=
        new System.Collections.ObjectModel.ReadOnlyDictionary<ReactionPose,ResolvedActivation>(
            ByTrigger.Values.Where(a=>a.Trigger.Canonical).ToDictionary(a=>a.Pose));
    // Fail closed for undefined, orphan, duplicate and misdirected references.
    // This checks the actual canonical inventory, not a parallel definition list.
    internal static void ValidateAll()
    {
        if(!MotionCatalog.Data.Keys.ToHashSet().SetEquals(Enum.GetValues<MotionId>()) ||
            !ByTrigger.Keys.ToHashSet().SetEquals(Enum.GetValues<MotionTriggerId>()) ||
            !Canonical.Keys.ToHashSet().SetEquals(Enum.GetValues<ReactionPose>()))
            throw new InvalidOperationException("Incomplete ID catalog.");
        var used=new HashSet<MotionId>();
        var previewKeys=new HashSet<string>(StringComparer.Ordinal);
        var consumedPreviewKeys=new HashSet<string>(StringComparer.Ordinal);
        foreach(var pair in MotionCatalog.Data)
        {
            MotionAssets.Validate(pair.Value,ByTrigger.Values.Any(a=>a.Trigger.CustomMotion?.Id==pair.Key));
            foreach(var binding in pair.Value.PreviewBindings)
                if(!previewKeys.Add(binding.Key)) throw new InvalidOperationException("Duplicate motion preview key.");
            if(pair.Value.InspectionOnly)
            {
                if(!pair.Value.PreviewBindings.Any()) throw new InvalidOperationException("Unused inspection data.");
                used.Add(pair.Key);
                foreach(var binding in pair.Value.PreviewBindings) consumedPreviewKeys.Add(binding.Key);
            }
            if(pair.Value.Markers is { } markers)
                foreach(var m in markers.Keys) _=MotionCatalog.ResolveMarker(new(new(pair.Key),m));
        }
        foreach(var activation in ByTrigger.Values)
        {
            var trigger=activation.Trigger;
            used.Add(trigger.Motion.Id);
            if(trigger.CustomMotion is MotionRef custom) used.Add(custom.Id);
            if(trigger.StandardRuntimeMotion is MotionRef standard) used.Add(standard.Id);
            if(trigger.EarlyHandoff is { } handoff) used.Add(handoff.TrimTo.Motion.Id);
            if(trigger.PreviewAliasTrigger is MotionTriggerId alias)
            {
                var target=Resolve(alias);
                if(!trigger.Canonical||!target.Trigger.Canonical||target.Trigger.PreviewAliasTrigger is not null||
                    !ReferenceEquals(activation.Data,target.Data)||!ReferenceEquals(activation.Timeline,target.Timeline))
                    throw new InvalidOperationException("Preview alias must reference the same canonical motion.");
            }
            else if(trigger.Canonical)
            {
                var bindings=activation.Bindings.ToArray();
                if(bindings.Length==0 || (trigger.PreviewKey is not null && bindings.Length!=1))
                    throw new InvalidOperationException("Unresolved canonical preview.");
                foreach(var binding in bindings)
                    if(!consumedPreviewKeys.Add(binding.Key)) throw new InvalidOperationException("Preview bound more than once.");
            }
        }
        if(!used.SetEquals(MotionCatalog.Data.Keys)||!previewKeys.SetEquals(consumedPreviewKeys))
            throw new InvalidOperationException("Unused motion or preview reference.");
        var resources=MotionAssets.PhysicalFiles.ToArray();
        if(resources.Length!=resources.Distinct(StringComparer.OrdinalIgnoreCase).Count())
            throw new InvalidOperationException("Duplicate physical motion resource key.");
    }

    internal static ResolvedActivation Resolve(MotionTriggerId id) => ByTrigger.TryGetValue(id,out var value)
        ? value : throw new InvalidOperationException($"Undefined activation {id}.");
}
