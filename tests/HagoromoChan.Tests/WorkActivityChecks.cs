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
        // Authored adjacency list, independently enumerated by cell ordinal
        // from the accepted graph. Floyd-Warshall distances plus first
        // reducing edge reconstruct the old stable shortest path without
        // using the production BFS implementation as its own oracle.
        int[][] edges=[
            [1],[2,0],[3,1],[4,2],[28,3],[6,28],[7,5],[8,6,13,11],
            [7,29,30,12],[29],[30],[7],[8],[14,7,16,19,31],[15,13],[14],
            [17],[18],[13],[20,13],[21,19],[22,20],[23],[21],[25,31],[26],
            [27],[24],[5,4],[9,8],[10,8],[24,13] ];
        var graph=WorkActivityCells.Graph;
        var policy=MotionTriggerCatalog.Resolve(MotionTriggerId.ReaderObserved).Reader!;
        var distance=new int[32,32];
        for(var i=0;i<32;i++)
        {
            Check(graph.Edges((C)i).Select(c=>(int)c).SequenceEqual(edges[i]),$"independent directed edges {i}");
            Check(policy.Allows((C)i)==(i<19||i is 28 or 29 or 30),$"live capability cell {i}");
            for(var j=0;j<32;j++) distance[i,j]=i==j?0:edges[i].Contains(j)?1:1000;
        }
        for(var k=0;k<32;k++)for(var i=0;i<32;i++)for(var j=0;j<32;j++)
            distance[i,j]=Math.Min(distance[i,j],distance[i,k]+distance[k,j]);
        for(var i=0;i<32;i++)for(var j=0;j<32;j++)
        {
            Check(distance[i,j]<1000,"all authored cells must reach every other");
            var expected=new List<C>();
            for(var at=i;at!=j;)
            {
                at=edges[at].First(n=>distance[n,j]==distance[at,j]-1);
                expected.Add((C)at);
            }
            Check(graph.Path((C)i,(C)j).SequenceEqual(expected),$"independent full path {i}->{j}");
            if(policy.Allows((C)i)&&policy.Allows((C)j))
                Check(expected.All(policy.Allows),$"live path excludes inspection-only cells {i}->{j}");
        }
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

}
