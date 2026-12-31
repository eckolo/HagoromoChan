using HagoromoChan.Contracts;
using HagoromoChan.Desktop;
using C = HagoromoChan.Desktop.WorkActivityCells.Cell;

internal static class WorkActivityChecks
{
    private static void Check(bool value, string reason) { if (!value) throw new InvalidOperationException(reason); }
    public static void Paths()
    {
        Check(WorkActivityCells.Count == 32 && WorkActivityCells.Atlases.Select(a => (a.File, (int)a.First,a.Count))
            .SequenceEqual(new[]{("takeout",1,7),("reading",8,5),("onehand",13,6),("writing",19,5),("magic",24,4),("bridges",28,4)}), "independent atlas registration");
        void Path(C from,C to,params C[] expected) => Check(WorkActivityCells.Path(from,to).SequenceEqual(expected),$"authored path {from}->{to}");
        C[] intoBrush=[C.BrushReach,C.BrushLift,C.BrushReady,C.BrushTouch,C.BrushStroke];
        C[] outBrush=[C.BrushReady,C.BrushLift,C.BrushReach,C.ReleaseStart];
        C[] intoSpell=[C.SpellRaiseBridge,C.SpellHand,C.SpellForm,C.SpellHold];
        C[] outSpell=[C.SpellDisperse,C.SpellHand,C.SpellRaiseBridge,C.ReleaseStart];
        C[] stow=[C.OpenScroll,C.HalfOpen,C.ClosedScroll,C.CenterScroll,C.LiftScroll,C.Extract,C.ReachSleeve,C.ReachStart,C.Idle];
        Path(C.ReadDown,C.BrushStroke,[C.OpenScroll,C.ReleaseStart,..intoBrush]);
        Path(C.BrushStroke,C.ReadDown,[..outBrush,C.OpenScroll,C.ReadDown]);
        Path(C.SpellForm,C.ReadDown,[C.SpellHold,..outSpell,C.OpenScroll,C.ReadDown]);
        Path(C.BrushTouch,C.SpellHold,[C.BrushStroke,..outBrush,..intoSpell]);
        Path(C.SpellHold,C.BrushStroke,[..outSpell,..intoBrush]);
        Path(C.BrushTouch,C.GazeUp,[C.BrushStroke,..outBrush,C.OpenScroll,C.GazeUp]);
        Path(C.SpellForm,C.GazeUp,[C.SpellHold,..outSpell,C.OpenScroll,C.GazeUp]);
        Path(C.ReadDown,C.Idle,stow);
        Path(C.BrushReady,C.Idle,[C.BrushLift,C.BrushReach,C.ReleaseStart,..stow]);
        Path(C.SpellHold,C.Idle,[..outSpell,..stow]);
        Path(C.Point,C.ThinkApex,C.ReleaseExtend,C.ReleaseStart,C.ThinkEntry,C.ThinkApex);
        Path(C.ThinkApex,C.Idle,[C.ThinkReturn,C.ReleaseStart,..stow]);
        Path(C.ReadDown,C.OpenScroll,C.OpenScroll);
        Path(C.OpenScroll,C.GazeUp,C.GazeUp);
        Path(C.GazeUp,C.ReadDown,C.OpenScroll,C.ReadDown);
        Path(C.ReadDown,C.GazeLeft,C.GlanceLeftBridge,C.GazeLeft);
        Path(C.GazeLeft,C.ReadDown,C.GlanceLeftBridge,C.ReadDown);
        Path(C.ReadDown,C.GazeRight,C.GlanceRightBridge,C.GazeRight);
        Path(C.GazeRight,C.ReadDown,C.GlanceRightBridge,C.ReadDown);
        Check(!WorkActivityCells.CanYield(C.BrushTouch) && !WorkActivityCells.CanYield(C.BrushStroke) &&
            !WorkActivityCells.CanYield(C.SpellForm) && WorkActivityCells.CanYield(C.SpellHold) &&
            WorkActivityCells.CanYield(C.ReadDown),"contact and forming protected; settled pose yields");
        var expectedDurations = new[]{1,105,115,140,130,140,140,160,1000,640,640,560,120,120,120,600,120,520,140,120,130,180,140,180,210,300,1050,280,90,120,120,150};
        Check(Enum.GetValues<C>().Select(WorkActivityCells.Duration).SequenceEqual(expectedDurations),"independent frame exposures");
        var research = CharacterReactionState.PreviewMotions["work-research"];
        var transitions = CharacterReactionState.PreviewMotions["work-transitions"];
        Check(research.Artwork==WorkActivityCells.Artwork && transitions.Artwork==research.Artwork &&
            Enumerable.Range(0,research.DurationMs).Select(i=>research.Timeline.Cell(i)).Where(i=>i>=0).All(i=>i<19 || i is 28 or 29 or 30),
            "research preview never adds brush or spell");
        Check(Enumerable.Range(0,transitions.DurationMs).Select(i=>transitions.Timeline.Cell(i)).ToHashSet().Contains((int)C.SpellForm) &&
            Enumerable.Range(0,transitions.DurationMs).Select(i=>transitions.Timeline.Cell(i)).ToHashSet().Contains((int)C.BrushTouch),
            "approved special poses available to one-shot preview");

        // The actual preview catalog must preserve anticipation, settled holds,
        // return and interruption boundaries at every time sample, not only
        // make the corresponding cells reachable.
        void Segment(ReactionTimeline clip, int start, params (C Cell,int Ms,bool Yield)[] phases)
        {
            foreach(var phase in phases)
            {
                for(var ms=start;ms<start+phase.Ms;ms++)
                    Check(clip.Cell(ms)==(int)phase.Cell && clip.CanYieldAt(ms)==phase.Yield,
                        $"preview phase {phase.Cell} at {ms}: authored exposure and handoff");
                start+=phase.Ms;
            }
        }
        Segment(research.Timeline,2020,(C.GlanceLeftBridge,120,false),(C.GazeLeft,640,true),
            (C.GlanceLeftBridge,120,false),(C.ReadDown,1000,true));
        Segment(research.Timeline,5020,(C.GlanceRightBridge,120,false),(C.GazeRight,640,true),
            (C.GlanceRightBridge,120,false),(C.ReadDown,1000,true));
        Segment(transitions.Timeline,5040,(C.SpellRaiseBridge,150,false),(C.SpellHand,210,false),
            (C.SpellForm,300,false),(C.SpellHold,1050,true),(C.SpellDisperse,280,false),
            (C.SpellHand,210,false),(C.SpellRaiseBridge,150,false),(C.ReleaseStart,120,true));
        Check(research.DurationMs==12320 && transitions.DurationMs==19100,
            "both product clips use intentional phases; no extra duplicate/hold");
    }

    public static void Playback()
    {
        CharacterReactionState New(bool custom=false,bool available=true)
        {
            var s = new CharacterReactionState(custom,(min,max)=>min,key=>available||key!=WorkActivityCells.Artwork);
            s.ObserveStartup(true,true,0);
            s.Sample(1020);
            return s;
        }
        // Use the live playback, not the preview timeline, to exercise the
        // same corrected eye-led phases and its existing priority latch.
        WorkActivityPlayback ReachLeftBridge()
        {
            var live = new WorkActivityPlayback();
            live.Start(0);
            for(long ms=1;ms<=7020;ms++) live.Advance(ms,true,false);
            Check(live.Frame(7020).ArtworkCell==(int)C.GlanceLeftBridge,"first variation after 7 s dwell");
            return live;
        }
        var held=ReachLeftBridge();
        held.Advance(7139,true,false);
        Check(held.Frame(7139).ArtworkCell==(int)C.GlanceLeftBridge,"bridge retains exposure");
        held.Advance(7140,true,false);
        held.Advance(7779,true,false);
        Check(held.Frame(7779).ArtworkCell==(int)C.GazeLeft,"left settled reading hold");
        held.Advance(7780,true,false);
        Check(held.Frame(7780).ArtworkCell==(int)C.GlanceLeftBridge,"ordinary gaze returns at the authored boundary");
        // Priority can cut the long settled hold instead of waiting for it.
        var midHold=ReachLeftBridge();
        midHold.Advance(7140,true,false);
        midHold.Advance(7300,true,true);
        Check(midHold.Frame(7300).ArtworkCell==(int)C.GlanceLeftBridge,"priority immediately leaves the settled gaze");
        var interrupted=ReachLeftBridge();
        interrupted.Advance(7040,true,true);
        Check(interrupted.Frame(7040).ArtworkCell==(int)C.GlanceLeftBridge,"priority preserves protected bridge");
        interrupted.Advance(7139,true,false);
        Check(interrupted.Frame(7139).ArtworkCell==(int)C.GlanceLeftBridge,"latched until safe return");
        interrupted.Advance(7140,true,false);
        Check(interrupted.Frame(7140).ArtworkCell==(int)C.ReadDown,"priority exits via center even if eligibility returns");
        for(long ms=7141;ms<=9500;ms++) interrupted.Advance(ms,true,false);
        Check(!interrupted.Active,"priority cancellation reaches idle with no restart");
        var state=New();
        state.ObserveReaderActivity("op",2100,1100);
        state.ObserveReaderActivity("op",2600,1600);
        Check(state.Sample(2099).Pose!=ReactionPose.WorkActivity,"continuous dwell not reached");
        state.ObserveReaderActivity("op",3100,2100);
        Check(state.Sample(2100) is { Pose:ReactionPose.WorkActivity, ArtworkCell:(int)C.ReachStart },"actual offer starts authored reach");
        var seen=new List<int>();
        for(long t=2100;t<=5200;t+=10)
        {
            if(t%500==100)state.ObserveReaderActivity("op",t+1000,t);
            var frame=state.Sample(t);
            Check(frame.Pose==ReactionPose.WorkActivity,"continued current operation retains scroll");
            if(seen.Count==0||seen[^1]!=frame.ArtworkCell)seen.Add(frame.ArtworkCell);
        }
        Check(seen.SequenceEqual(new[]{1,2,3,4,28,5,6,7,8}),"takeout once then settled reading");
        state.Receive([new ChatMessage(1,"arrival","assistant","arrived",null,DateTimeOffset.UnixEpoch)],5210);
        var stowing=new List<int>();
        var jumped=false;
        for(long t=5210;t<7200;t+=10)
        {
            var frame=state.Sample(t);
            if(frame.Pose==ReactionPose.Jump){jumped=true;break;}
            if(frame.Pose==ReactionPose.WorkActivity && (stowing.Count==0||stowing[^1]!=frame.ArtworkCell))stowing.Add(frame.ArtworkCell);
        }
        Check(jumped && stowing.SequenceEqual(new[]{7,6,5,28,4,3,2,1}),"arrival queued immediately, draw safe storage once then jump");
        state.ObserveReaderActivity("other",9000,8000);
        state.ObserveReaderActivity("other",9500,8500);
        state.ObserveReaderActivity("other",10000,9000);
        Check(state.Sample(9000).Pose!=ReactionPose.WorkActivity,"end-based cooldown");

        foreach(var custom in new[]{false,true})
        {
            var missing=New(custom,false);
            missing.ObserveReaderActivity("op",4000,1100);
            Check(missing.Sample(2200).Pose!=ReactionPose.WorkActivity,"missing/custom art declines evidence");
        }
        var unknown=New();
        unknown.ObserveReaderActivity("old",2000,1100);
        Check(unknown.Sample(2100).Pose!=ReactionPose.WorkActivity,"expired before dwell");
        unknown.ObserveReaderActivity("new",4000,2200);
        unknown.ObserveReaderActivity(null,0,3000);
        Check(unknown.Sample(3200).Pose!=ReactionPose.WorkActivity,"terminal unavailable");
        var direct=New();
        direct.ObserveReaderActivity("op",4000,1100);
        direct.ObserveCursor((1,0));
        Check(direct.Sample(2200).Pose!=ReactionPose.WorkActivity,"real cursor priority");
        var quick=New();
        quick.ObserveReaderActivity("op",4000,1100);
        Check(quick.Sample(2200).Pose==ReactionPose.WorkActivity,"work available");
        quick.Suspend(true,2220);
        Check(quick.Sample(2300).Pose==ReactionPose.WorkActivity,"short hold freezes drawing");
        quick.Suspend(true,2310,dragging:true);
        Check(quick.Sample(2320).Pose==ReactionPose.Still,"drag cancels prop");
        quick.Suspend(false,2330);
        quick.SetEnabled(false,2340);
        Check(quick.Sample(2350).Pose==ReactionPose.Still,"motion-off authoritative");
    }
}
