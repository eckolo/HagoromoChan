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
        "conversation-close", "blink", "glance-left", "glance-right", "double-blink", "breeze", "work-research", "work-transitions"
    ];
    private static readonly string[] PoseNames =
    [
        "Still", "Idle", "Unread", "Thinking", "Look", "Farewell", "Wave", "Review",
        "Failed", "Jump", "Shutdown", "StartupBow", "MenuPeek", "ConversationOpen",
        "ConversationClose", "EyeBlink", "EyeGlance", "EyeBlinkDouble", "Breeze", "WorkActivity"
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
        LocalKeys.All(key => LocalMotionCells.CountFor(key) == (key is "startup-bow" or "conversation-close" ? 6 : key is "peek-left" or "peek-right" ? 4 : 3)) &&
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
        // No old inline recipe or pose-owned definition inventory survives.
        MotionActivationCatalog.ValidateAll();
        var dictionary=MotionActivationCatalog.Canonical;
        var data=MotionCatalog.Data;
        var activationMap=MotionActivationCatalog.ByTrigger;
        object? Value(object obj,string name) => obj.GetType().GetProperty(name)!.GetValue(obj);
        if(typeof(CharacterReactionState).GetNestedType("MotionDefinition",System.Reflection.BindingFlags.NonPublic) is not null ||
            new[]{"Motions","TriggerDefinitions","MotionDataRegistry"}.Any(name=>
                typeof(CharacterReactionState).GetField(name,System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Static) is not null)||
            typeof(ResolvedActivation).GetProperties().Any(p=>p.Name.StartsWith("Inline",StringComparison.Ordinal)))
            throw new InvalidOperationException("Legacy mixed definition still present.");
        if(!CoversExactly(dictionary.Keys.Select(k=>k.ToString()),PoseNames)||
            !CoversExactly(data.Keys.Select(k=>k.ToString()),new[]{"Bow","CustomStartupBow","CustomCloseBow","Rest","Farewell","Wave","Jump","Failed","Review","MenuTilt","Curiosity","CustomCuriosity","IdleLegacy","CustomIdle","Thinking","CustomThinking","Unread","CustomUnread","EyeBlink","UnreadBlink","DoubleBlink","Glance","Breeze","Look","Reader","WorkTransitions"}))
            throw new InvalidOperationException("Independent motion data and pose inventory not exact.");
        var bow=dictionary[ReactionPose.StartupBow];var close=dictionary[ReactionPose.ConversationClose];
        if(bow.DataId!=MotionId.Bow||close.DataId!=MotionId.Bow||
            bow.CustomDataId!=MotionId.CustomStartupBow||close.CustomDataId!=MotionId.CustomCloseBow||
            !ReferenceEquals(bow.Data,close.Data))
            throw new InvalidOperationException("Shared Bow must resolve to exactly one data object.");
        // Full physical resource inventory used by the actual renderer.
        var expectedResources=new[]{"MascotReactions.png","MascotHalfBlink.png","MascotThinkingBody.png",
            "MascotThinkingHead.png","MascotThinkingEyes.png","MascotThinkingHand.png","MascotFarewellBody.png",
            "MascotFarewellHand.png","MascotUnread.png","MascotUnreadEyes.png"}
            .Concat(LocalKeys.Where(k=>k!="conversation-close").Select(k=>"LocalActions/"+k+".png"))
            .Concat(new[]{"takeout","reading","onehand","writing","magic","bridges"}.Select(k=>"WorkActivity/"+k+".png"));
        if(!CoversExactly(MotionAssets.PhysicalFiles,expectedResources))
            throw new InvalidOperationException("Physical motion resource inventory mismatch.");
        try{_=MotionAssets.CellCount("unknown");throw new ArgumentException("Unknown artwork accepted.");}
        catch(InvalidOperationException){}
        try{MotionAssets.Validate(new MotionData("startup-bow",new ReactionTimeline(false,new ReactionTimeline.Part(1,false,0,0,99)),null));
            throw new ArgumentException("Out-of-range cell accepted.");}
        catch(InvalidOperationException){}

        var expected = new (MotionTriggerId Trigger, ReactionPose Pose, MotionId Motion)[]
        {
            (MotionTriggerId.RestFallback,ReactionPose.Still,MotionId.Rest),
            (MotionTriggerId.ConversationOpened,ReactionPose.Wave,MotionId.Wave),
            (MotionTriggerId.ConversationClosed,ReactionPose.Farewell,MotionId.Farewell),
            (MotionTriggerId.AssistantArrival,ReactionPose.Jump,MotionId.Jump),
            (MotionTriggerId.SendFailed,ReactionPose.Failed,MotionId.Failed),
            (MotionTriggerId.SendAccepted,ReactionPose.Review,MotionId.Review),
            (MotionTriggerId.AppShutdown,ReactionPose.Shutdown,MotionId.Farewell),
            (MotionTriggerId.InitialReady,ReactionPose.StartupBow,MotionId.Bow),
            (MotionTriggerId.MenuOpened,ReactionPose.MenuPeek,MotionId.MenuTilt),
            (MotionTriggerId.MascotConversationOpened,ReactionPose.ConversationOpen,MotionId.Curiosity),
            (MotionTriggerId.MascotConversationClosed,ReactionPose.ConversationClose,MotionId.Bow),
            (MotionTriggerId.IdleBackground,ReactionPose.Idle,MotionId.IdleLegacy),
            (MotionTriggerId.ThinkingBackground,ReactionPose.Thinking,MotionId.Thinking),
            (MotionTriggerId.UnreadBackground,ReactionPose.Unread,MotionId.Unread),
            (MotionTriggerId.IdleBlink,ReactionPose.EyeBlink,MotionId.EyeBlink),
            (MotionTriggerId.UnreadBlink,ReactionPose.EyeBlink,MotionId.UnreadBlink),
            (MotionTriggerId.IdleDoubleBlink,ReactionPose.EyeBlinkDouble,MotionId.DoubleBlink),
            (MotionTriggerId.IdleGlanceLeft,ReactionPose.EyeGlance,MotionId.Glance),
            (MotionTriggerId.IdleGlanceRight,ReactionPose.EyeGlance,MotionId.Glance),
            (MotionTriggerId.IdleBreeze,ReactionPose.Breeze,MotionId.Breeze),
            (MotionTriggerId.IdleTiltLeft,ReactionPose.MenuPeek,MotionId.MenuTilt),
            (MotionTriggerId.IdleTiltRight,ReactionPose.MenuPeek,MotionId.MenuTilt),
            (MotionTriggerId.CursorLook,ReactionPose.Look,MotionId.Look),
            (MotionTriggerId.WindowLook,ReactionPose.Look,MotionId.Look),
            (MotionTriggerId.ReaderObserved,ReactionPose.WorkActivity,MotionId.Reader)
        };
        if (!ReferenceEquals(data,MotionCatalog.Data) ||
            !CoversExactly(MotionTriggerCatalog.Triggers.Keys.Select(k=>k.ToString()),expected.Select(e=>e.Trigger.ToString())) ||
            !CoversExactly(Enum.GetNames<MotionTriggerId>(),expected.Select(e=>e.Trigger.ToString())) ||
            !CoversExactly(Enum.GetNames<MotionId>(),data.Keys.Select(x=>x.ToString())))
            throw new InvalidOperationException("Motion/trigger registry contains missing or unexpected IDs.");
        if(!CoversExactly(activationMap.Keys.Select(k=>k.ToString()),expected.Select(e=>e.Trigger.ToString())))
            throw new InvalidOperationException("All triggers must resolve exactly once.");
        foreach (var row in expected)
        {
            var trigger=MotionTriggerCatalog.Resolve(row.Trigger);
            var activation=activationMap[row.Trigger]!;
            if(row.Trigger is not MotionTriggerId.UnreadBlink and not MotionTriggerId.IdleGlanceLeft and not MotionTriggerId.WindowLook and not MotionTriggerId.IdleTiltLeft and not MotionTriggerId.IdleTiltRight &&
                !ReferenceEquals(activation,dictionary[row.Pose]))
                throw new InvalidOperationException("Canonical pose must reference its trigger adapter.");
            var recipe=MotionCatalog.Resolve(trigger.Motion);
            if(trigger.Id!=row.Trigger || trigger.CompatibilityPose!=row.Pose || trigger.Motion.Id!=row.Motion ||
                Value(activation,"TriggerId")?.ToString()!=row.Trigger.ToString() ||
                Value(activation,"DataId")?.ToString()!=row.Motion.ToString() ||
                !ReferenceEquals(activation.Trigger,trigger)||!ReferenceEquals(activation.Data,recipe)||
                (trigger.LegacyPreviewIncludesRest ? !ReferenceEquals(Value(activation,"Timeline"),Value(activation,"ProjectedTimeline"))
                    : !ReferenceEquals(Value(activation,"Timeline"),recipe.Timeline)) ||
                !Equals(Value(activation,"Artwork"),recipe.Artwork))
                throw new InvalidOperationException("Migrated activation must use exactly its independent expected reference.");
        }
        if (!ReferenceEquals(MotionCatalog.Resolve(MotionTriggerCatalog.Resolve(MotionTriggerId.ConversationClosed).Motion),
            MotionCatalog.Resolve(MotionTriggerCatalog.Resolve(MotionTriggerId.AppShutdown).Motion)) ||
            ReferenceEquals(MotionCatalog.Resolve(new(MotionId.Wave)),MotionCatalog.Resolve(new(MotionId.Farewell))))
            throw new InvalidOperationException("Farewell is a shared performance; Wave is distinct.");
        try { _=MotionCatalog.Resolve(new((MotionId)(-1))); throw new ArgumentException("Missing reference accepted."); }
        catch(InvalidOperationException) { }
        try { _=MotionTriggerCatalog.Resolve((MotionTriggerId)(-1)); throw new ArgumentException("Missing trigger accepted."); }
        catch(InvalidOperationException) { }

        var openTrigger=MotionTriggerCatalog.Resolve(MotionTriggerId.MascotConversationOpened);
        var closeTrigger=MotionTriggerCatalog.Resolve(MotionTriggerId.MascotConversationClosed);
        var readyTrigger=MotionTriggerCatalog.Resolve(MotionTriggerId.InitialReady);
        var menuTrigger=MotionTriggerCatalog.Resolve(MotionTriggerId.MenuOpened);
        if(openTrigger.CustomMotion!=new MotionRef(MotionId.CustomCuriosity) || openTrigger.RestAfterMs!=500 ||
            !openTrigger.LegacyPreviewIncludesRest || openTrigger.ShutdownPlaybackLimitMs!=440 ||
            closeTrigger.CustomMotion!=new MotionRef(MotionId.CustomCloseBow)||closeTrigger.RestAfterMs!=500||
            closeTrigger.ShutdownPlaybackLimitMs!=450 || closeTrigger.LegacyPreviewIncludesRest ||
            readyTrigger.CustomMotion!=new MotionRef(MotionId.CustomStartupBow)||readyTrigger.RestAfterMs!=0||
            readyTrigger.ShutdownPlaybackLimitMs!=710 || menuTrigger.ShutdownPlaybackLimitMs!=580 ||
            !menuTrigger.WhileMenuOpen || !menuTrigger.Coalesce || menuTrigger.CustomMotion is not null ||
            !ReferenceEquals(MotionCatalog.Resolve(readyTrigger.Motion),MotionCatalog.Resolve(closeTrigger.Motion)))
            throw new InvalidOperationException("Local activation, custom variants and event-specific rest/limits must remain independent.");
        var source=MotionCatalog.Resolve(openTrigger.Motion);
        var legacy=MotionCatalog.Resolve(openTrigger.CustomMotion!.Value);
        if(source.Timeline.Duration!=1300 || legacy.Timeline.Duration!=635 || source.LeftArtwork!="peek-left" ||
            legacy.LeftArtwork!="peek-left" || source.Artwork!="peek-right" || legacy.Artwork!="peek-right" ||
            source.Markers is null || !CoversExactly(source.Markers.Keys.Select(k=>k.ToString()),new[]{"NoticeHoldEnd","GreetingStart","GestureEnd"}) ||
            legacy.Markers is not null || !ReferenceEquals(source.Timeline,MotionCatalog.Resolve(new(MotionId.Curiosity)).Timeline))
            throw new InvalidOperationException("Curiosity data must retain directional variants and authored markers without an event rest.");
        var trim=new MotionMarkerRef(new(MotionId.Curiosity),MotionMarkerId.NoticeHoldEnd);
        var yield=new MotionMarkerRef(new(MotionId.Curiosity),MotionMarkerId.GreetingStart);
        var end=new MotionMarkerRef(new(MotionId.Curiosity),MotionMarkerId.GestureEnd);
        if(closeTrigger.EarlyHandoff!=new MotionHandoff(trim,yield) ||
            MotionCatalog.ResolveMarker(trim)!=420 || MotionCatalog.ResolveMarker(yield)!=520 ||
            MotionCatalog.ResolveMarker(end)!=1300 || source.Timeline.CanYieldAt(420)||source.Timeline.CanYieldAt(520)||
            MotionTriggerCatalog.Triggers.Values.Any(t=>t.Id!=closeTrigger.Id && t.EarlyHandoff is not null))
            throw new InvalidOperationException("Only explicit mascot close may use the semantic marker handoff.");
        try { _=MotionCatalog.ResolveMarker(new(new(MotionId.CustomCuriosity),MotionMarkerId.GreetingStart)); throw new ArgumentException("Missing marker accepted."); }
        catch(InvalidOperationException) { }
        try { _=MotionCatalog.ResolveMarker(new(new(MotionId.Curiosity),(MotionMarkerId)(-1))); throw new ArgumentException("Undefined marker accepted."); }
        catch(InvalidOperationException) { }
        var open=dictionary[ReactionPose.ConversationOpen]!;
        if(Value(open,"ProjectedTimeline") is not ReactionTimeline projected||projected.Duration!=1800||
            Value(open,"ProjectedCustomTimeline") is not ReactionTimeline projectedCustom||projectedCustom.Duration!=1135||
            !ReferenceEquals(CharacterReactionState.PreviewMotions["peek-left"].Timeline,projected)||
            !ReferenceEquals(CharacterReactionState.PreviewMotions["peek-right"].Timeline,projected)||
            CharacterReactionState.PreviewMotions["peek-left"].DurationMs!=1300||
            !ReferenceEquals(CharacterReactionState.PreviewMotions["startup-bow"].Timeline,CharacterReactionState.PreviewMotions["conversation-close"].Timeline))
            throw new InvalidOperationException("Legacy preview and runtime projection must share the authored data plus event rest.");

        // Separate policy, performance data and mutable playback. These
        // independent expectations are not obtained from the registry itself.
        var idle=MotionTriggerCatalog.Resolve(MotionTriggerId.IdleBackground);
        var thinking=MotionTriggerCatalog.Resolve(MotionTriggerId.ThinkingBackground);
        var unread=MotionTriggerCatalog.Resolve(MotionTriggerId.UnreadBackground);
        if(idle.CustomMotion!=new MotionRef(MotionId.CustomIdle) || idle.StandardRuntimeMotion!=new MotionRef(MotionId.Rest) ||
            thinking.CustomMotion!=new MotionRef(MotionId.CustomThinking) ||
            unread.CustomMotion!=new MotionRef(MotionId.CustomUnread) ||
            thinking.StandardRuntimeMotion is not null || unread.StandardRuntimeMotion is not null ||
            MotionCatalog.Resolve(idle.Motion).Timeline.Duration!=4800 ||
            MotionCatalog.Resolve(idle.CustomMotion!.Value).Timeline.Duration!=1000 ||
            MotionCatalog.Resolve(thinking.Motion).WaitingGaze!=new WaitingGazeProfile(1400,1000,6000) ||
            MotionCatalog.Resolve(thinking.CustomMotion!.Value).WaitingGaze!=new WaitingGazeProfile(1400,700,6000) ||
            MotionCatalog.UnreadCycleMs!=7000 || MotionCatalog.UnreadFrontMs!=6000 ||
            MotionCatalog.Resolve(unread.CustomMotion!.Value).Timeline.Duration!=7000)
            throw new InvalidOperationException("Background variants and clocks must remain independent.");
        var normalBlink=MotionCatalog.Resolve(new(MotionId.EyeBlink));var unreadBlink=MotionCatalog.Resolve(new(MotionId.UnreadBlink));
        if(!ReferenceEquals(normalBlink.Timeline,unreadBlink.Timeline)||normalBlink.Artwork!="eye-blink"||unreadBlink.Artwork!="unread-blink"||
            normalBlink.Timeline.Duration!=180||normalBlink.PreferredIntervalMs!=30||unreadBlink.PreferredIntervalMs!=30)
            throw new InvalidOperationException("Blink shares exact timing and preserves its two art variants.");
        var idleExpected=new (MotionTriggerId Id,int Weight,bool Left,bool Cooldown)[]
        {
            (MotionTriggerId.IdleBlink,2,false,false),(MotionTriggerId.IdleDoubleBlink,1,false,true),
            (MotionTriggerId.IdleGlanceLeft,1,true,true),(MotionTriggerId.IdleGlanceRight,1,false,true),
            (MotionTriggerId.IdleBreeze,1,false,true)
        };
        if(!MotionIdleCatalog.Normal.Select(c=>(c.Trigger,c.Weight,c.FaceLeft,c.HasCooldown)).SequenceEqual(idleExpected)||
            MotionIdleCatalog.Unread.Trigger!=MotionTriggerId.UnreadBlink||MotionIdleCatalog.Unread.Weight!=136||
            MotionIdleCatalog.Unread.HasCooldown||MotionIdleCatalog.Unread.FaceLeft||
            MotionIdleCatalog.UnreadTotalWeight!=200||MotionIdleCatalog.UnreadStillWeight!=64||MotionIdleCatalog.StillWeight!=1||
            MotionIdleCatalog.QuietMinMs!=5000||MotionIdleCatalog.QuietMaxExclusiveMs!=8001||
            MotionIdleCatalog.IndividualCooldownMs!=30000||MotionIdleCatalog.SharedCooldownMs!=10000)
            throw new InvalidOperationException("Idle selection policy no longer matches its independent slots, no-op or clocks.");

        var expandedExpected=idleExpected.Concat(new (MotionTriggerId,int,bool,bool)[]{
            (MotionTriggerId.IdleTiltLeft,1,true,true),(MotionTriggerId.IdleTiltRight,1,false,true)});
        if(!MotionIdleCatalog.Expanded.Select(c=>(c.Trigger,c.Weight,c.FaceLeft,c.HasCooldown)).SequenceEqual(expandedExpected)||
            MotionTriggerCatalog.Resolve(MotionTriggerId.IdleTiltLeft).WhileMenuOpen||
            MotionTriggerCatalog.Resolve(MotionTriggerId.IdleTiltRight).WhileMenuOpen||
            !menuTrigger.WhileMenuOpen)
            throw new InvalidOperationException("Optional test tilts must share the existing performance without impersonating menu events.");
        var direct=MotionTriggerCatalog.Resolve(MotionTriggerId.CursorLook);
        var passive=MotionTriggerCatalog.Resolve(MotionTriggerId.WindowLook);
        var lookData=MotionCatalog.Resolve(direct.Motion);
        var review=MotionCatalog.Resolve(new(MotionId.Review));
        if(direct.LookTarget!=LookTargetKind.Cursor||passive.LookTarget!=LookTargetKind.Window||
            direct.CursorAdmission!=new CursorAdmission(96,120,300,1000)||passive.WindowHoldMs!=1600||
            !ReferenceEquals(lookData,MotionCatalog.Resolve(passive.Motion))||lookData.Look!=new LookProfile(180,.18,.13)||
            lookData.Timeline.Duration!=181||lookData.Timeline.CanYieldAt(179)||!lookData.Timeline.CanYieldAt(180)||
            lookData.Artwork!="waiting"||lookData.DirectArtwork!="look"||review.FixedLook!=LookDirection.Down||
            review.Timeline.Duration!=800||review.Artwork!="review"||ReferenceEquals(review,lookData))
            throw new InvalidOperationException("Dynamic look shares its performance across two independent target entries; review remains a distinct finite performance.");
        var profile=lookData.Look!.Value;
        if(profile.StandardDirection(.179,0,LookDirection.Right)!=LookDirection.Neutral||
            profile.StandardDirection(.18,0,LookDirection.Neutral)!=LookDirection.Right||
            profile.StandardDirection(.65,.70,LookDirection.Left)!=LookDirection.Right||
            profile.StandardDirection(.70,.65,LookDirection.Up)!=LookDirection.Down||
            profile.StandardDirection(.75,.60,LookDirection.Up)!=LookDirection.Right||
            profile.StandardDirection(.65,.65,LookDirection.Neutral)!=LookDirection.Right||
            profile.StandardDirection(0,1,LookDirection.Neutral)!=review.FixedLook)
            throw new InvalidOperationException("Direction thresholds, prior axis and Review's shared Down drawing must match.");
        for(var i=0;i<16;i++)
        {
            var angle=i*Math.PI/8;
            if(profile.CustomDirection(Math.Cos(angle),Math.Sin(angle))!=i)
                throw new InvalidOperationException("Legacy sixteen direction order changed.");
        }
        foreach(var custom in new[]{false,true})
        {
            var gaze=new CharacterReactionState(custom);
            gaze.SendAccepted("gaze",0);
            _=gaze.Sample(800);
            gaze.ObserveWindow(-100,0,900);
            var first=gaze.Sample(900);
            if(first.Pose!=ReactionPose.Look||first.DirectGaze||first.GazeY!=-1||first.Artwork!="waiting")
                throw new InvalidOperationException("Passive gaze starts at the waiting direction.");
            gaze.ObserveCursor((0,1));
            var next=gaze.Sample(990);
            if(next.Pose!=ReactionPose.Look||!next.DirectGaze||next.GazeY!=.5||next.ElapsedMs!=90||next.Artwork!="look")
                throw new InvalidOperationException("Direct retarget preserves the active approach clock.");
            gaze.ObserveCursor(null);
            var back=gaze.Sample(1080);
            if(back.Pose!=ReactionPose.Look||back.DirectGaze||back.GazeX!=-1||back.Artwork!="waiting"||back.ElapsedMs!=180)
                throw new InvalidOperationException("Passive retarget preserves the active clock.");
            var fade=gaze.Sample(2590);
            if(fade.Pose!=ReactionPose.Look||fade.GazeX!=-.5||fade.GazeY!=-.5||
                gaze.Sample(2680).Pose!=ReactionPose.Thinking)
                throw new InvalidOperationException("Passive gaze holds for 1600ms then returns over 180ms.");
        }

        var readerTrigger=MotionTriggerCatalog.Resolve(MotionTriggerId.ReaderObserved);
        var readerData=MotionCatalog.Resolve(readerTrigger.Motion);
        var inspection=MotionCatalog.Resolve(new(MotionId.WorkTransitions));
        var readerPolicy=readerTrigger.Reader!;
        if(readerData.InspectionOnly || !inspection.InspectionOnly || readerData.WorkGraph is null ||
            !ReferenceEquals(readerData.WorkGraph,inspection.WorkGraph)||!ReferenceEquals(readerData.WorkGraph,WorkActivityCells.Graph)||
            readerData.Timeline.Duration!=12320||inspection.Timeline.Duration!=19100||
            readerData.PreferredIntervalMs!=30||inspection.PreferredIntervalMs!=30||
            readerPolicy.StableMs!=1000||readerPolicy.CooldownMs!=10000||readerPolicy.VariationMs!=7000||readerPolicy.MaxLateMs!=3000||
            (int)readerPolicy.Entry!=1||(int)readerPolicy.ReadTarget!=8||(int)readerPolicy.Exit!=0||
            !readerPolicy.Variations.Select(c=>(int)c).SequenceEqual(new[]{9,12,10,15})||readerPolicy.Allows((WorkActivityCells.Cell)(-1))||
            MotionTriggerCatalog.Triggers.Values.Count(t=>t.Reader is not null)!=1||
            MotionTriggerCatalog.Triggers.Values.Any(t=>t.Motion.Id==MotionId.WorkTransitions)||
            !ReferenceEquals(CharacterReactionState.PreviewMotions["work-research"].Timeline,readerData.Timeline)||
            !ReferenceEquals(CharacterReactionState.PreviewMotions["work-transitions"].Timeline,inspection.Timeline))
            throw new InvalidOperationException("Reader is the sole live graph trigger; writing/spell remain inspection-only on the same data graph.");

        // A live instance pins the chosen trigger and performance independently
        // of the legacy pose label. Test real event admission, not a fabricated instance.
        var live=new CharacterReactionState();
        live.ConversationChanged(false,true,0,mascotClick:false);
        var frame=live.Sample(20);
        var finite=typeof(CharacterReactionState).GetField("_finite",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.GetValue(live)!;
        if(frame.Pose!=ReactionPose.Wave || Value(finite,"TriggerId")?.ToString()!="ConversationOpened" ||
            Value(Value(finite,"ResolvedMotion")!,"Id")?.ToString()!="Wave" ||
            !ReferenceEquals(Value(finite,"Timeline"),MotionCatalog.Resolve(new(MotionId.Wave)).Timeline))
            throw new InvalidOperationException("Live playback did not preserve the resolved motion and trigger.");
        foreach(bool custom in new[]{false,true})
        {
            var local=new CharacterReactionState(custom);
            local.ConversationChanged(false,true,0,mascotClick:true,conversationOffsetX:-20);
            var observed=local.Sample(0);var instance=typeof(CharacterReactionState).GetField("_finite",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.GetValue(local)!;
            if(observed.Artwork!="peek-left" || observed.DurationMs!=(custom?1135:1800) ||
                Value(Value(instance,"ResolvedMotion")!,"Id")?.ToString()!=(custom?"CustomCuriosity":"Curiosity") ||
                Value(instance,"TriggerId")?.ToString()!="MascotConversationOpened")
                throw new InvalidOperationException("Resolved direction and custom variant must survive actual mascot opening.");
            local.ConversationChanged(true,false,300,mascotClick:true);
            var boundary=local.Sample(custom?635:400);
            if(boundary.Pose!=ReactionPose.ConversationClose || boundary.Artwork!=(custom?"conversation-close":"startup-bow"))
                throw new InvalidOperationException("Only standard early close hands off at semantic gaze return.");
        }


    }

    internal static bool ResourcePatternsMatch(IEnumerable<string> keys) =>
        CoversExactly(keys, LocalKeys.Where(key => key != "conversation-close"));
}
