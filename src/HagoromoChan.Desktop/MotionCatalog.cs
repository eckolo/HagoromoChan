namespace HagoromoChan.Desktop;

// Identity describes the performance, never the event which selected it.
// Standard, legacy variants and inspection-only recipes have exactly one identity.
internal enum MotionId { Bow, CustomStartupBow, CustomCloseBow, Rest, Farewell, Wave, Jump, Failed, Review, MenuTilt, Curiosity, CustomCuriosity, IdleLegacy, CustomIdle, Thinking, CustomThinking, Unread, CustomUnread, EyeBlink, UnreadBlink, DoubleBlink, Glance, Breeze, Look, Reader, WorkTransitions }
internal readonly record struct MotionRef(MotionId Id);
internal enum MotionMarkerId { NoticeHoldEnd, GreetingStart, GestureEnd }
internal readonly record struct MotionMarkerRef(MotionRef Motion, MotionMarkerId Marker);
internal enum MotionAim { None, Wait, Cursor }
internal enum LookDirection { Neutral, Up, Down, Left, Right }
internal readonly record struct LookProfile(int IntroMs,double NeutralThreshold,double AxisHysteresis)
{
    internal bool IsNeutral(double x,double y) => Math.Max(Math.Abs(x),Math.Abs(y)) < NeutralThreshold;
    internal LookDirection StandardDirection(double x,double y,LookDirection previous)
    {
        var dx=Math.Abs(x);var dy=Math.Abs(y);
        if(IsNeutral(x,y)) return LookDirection.Neutral;
        var horizontal=Math.Abs(dx-dy)<AxisHysteresis && previous!=LookDirection.Neutral
            ? previous is LookDirection.Left or LookDirection.Right : dx>=dy;
        return horizontal ? (x<0?LookDirection.Left:LookDirection.Right) : (y<0?LookDirection.Up:LookDirection.Down);
    }
    internal int CustomDirection(double x,double y)
    {
        var angle=Math.Atan2(y,x)*(8/Math.PI);
        return ((int)Math.Round(angle,MidpointRounding.AwayFromZero)+16)%16;
    }
}
internal readonly record struct WaitingGazeProfile(int RestMs, int MotionMs, int CycleMs);

internal sealed record MotionPreviewBinding(string Key, string JapaneseName, string Purpose,
    bool FaceLeft = false, int StartMs = 0, int? LengthMs = null, double X = 0, double Y = 0);

internal sealed record MotionData(string Artwork, ReactionTimeline Timeline, int? PreferredIntervalMs,
    MotionPreviewBinding? Preview = null, IReadOnlyList<MotionPreviewBinding>? AdditionalPreviews = null,
    string? LeftArtwork = null, IReadOnlyDictionary<MotionMarkerId,int>? Markers = null,
    MotionAim Aim = MotionAim.None, WaitingGazeProfile? WaitingGaze = null, int? UnreadFrontMs = null,
    LookProfile? Look = null, string? DirectArtwork = null, LookDirection? FixedLook = null, WorkMotionGraph? WorkGraph = null, bool InspectionOnly = false)
{
    internal IEnumerable<MotionPreviewBinding> PreviewBindings =>
        (Preview is null ? Enumerable.Empty<MotionPreviewBinding>() : new[]{Preview}).Concat(AdditionalPreviews ?? []);
    internal string ArtworkFor(bool faceLeft) => faceLeft ? LeftArtwork ?? Artwork : Artwork;
}

internal static class MotionCatalog
{
    private static ReactionTimeline Clip(int ms) => new(false, new ReactionTimeline.Part(ms, false, 0, 1));
    private static ReactionTimeline DrawnGesture(int enter, int hold, int exit) => new(false,
        new(enter, false, 0, 0, 0), new(hold, false, 0, 0, 1), new(exit, false, 0, 0, 2));

    private static readonly ReactionTimeline Bow = new(false,
        new(60, false, 0, 0, 0), new(65, false, 0, 0, 1), new(75, false, 0, 0, 2),
        new(600, false, 0, 0, 3), new(65, false, 0, 0, 2), new(85, false, 0, 0, 4),
        new(70, false, 0, 0, 5));

    // Named stages are derived from the authored phases. The trigger controls
    // the event-only neutral rest and the exceptional close handoff.
    private static MotionData Curiosity()
    {
        ReactionTimeline.Part[] notice = [new(420,false,0,0,0),new(100,false,0,0,2)];
        ReactionTimeline.Part[] greeting = [new(640,false,0,0,1),new(140,false,0,0,3)];
        var timeline = new ReactionTimeline(false,[..notice,..greeting]);
        return new(LocalMotionCells.PeekRight,timeline,null,
            new("peek-right", "右の会話窓を見る", "キャラクターをクリックして右側の会話窓を開くとき"),
            Array.AsReadOnly(new MotionPreviewBinding[]{
                new("peek-left", "左の会話窓を見る", "キャラクターをクリックして左側の会話窓を開くとき",FaceLeft:true)}),
            LeftArtwork:LocalMotionCells.PeekLeft,
            Markers:new System.Collections.ObjectModel.ReadOnlyDictionary<MotionMarkerId,int>(new Dictionary<MotionMarkerId,int>
            {
                [MotionMarkerId.NoticeHoldEnd]=notice[0].Ms,
                [MotionMarkerId.GreetingStart]=notice.Sum(p=>p.Ms),
                [MotionMarkerId.GestureEnd]=timeline.Duration
            }));
    }

    internal const string EyeBlinkArtwork = "eye-blink", UnreadBlinkArtwork = "unread-blink";
    private static ReactionTimeline.Part[] BlinkCells(int closeMs,int closedMs,int openMs) =>
        [new(closeMs,false,0,0,0),new(closedMs,false,0,0,1),new(openMs,false,0,0,0)];
    private static readonly ReactionTimeline.Part[] SingleBlinkParts = BlinkCells(40,90,50);
    private static readonly ReactionTimeline SingleBlink = new(false,SingleBlinkParts);
    private static MotionData Thinking(bool custom)
    {
        const int rest=1400, cycle=6000;
        ReactionTimeline.Part[] motion = custom ? [new(700,false,0,1)] :
            [new(200,false,4d/48,20d/48),new(550,false,24d/48,24d/48),new(250,false,28d/48,44d/48)];
        var motionMs=motion.Sum(p=>p.Ms);
        var timeline = new ReactionTimeline(true,[new(rest,true,0,custom?0:4d/48),..motion,
            new(cycle-rest-motionMs,true,custom?0:44d/48,custom?0:1)]);
        return new("thinking",timeline,null,custom?null:new("thinking", "思案", "送った発言への回答を待っている間の思案",StartMs:rest,LengthMs:motionMs),
            Aim:MotionAim.Wait,WaitingGaze:new(rest,motionMs,timeline.Duration));
    }
    private static MotionData Unread(bool custom)
    {
        const int front=6000, glance=1000;
        var from=(double)front/(front+glance);
        var timeline=new ReactionTimeline(true,new(front,true,0,custom?0:from),new(glance,false,custom?0:from,1));
        return new("unread",timeline,null,custom?null:new("unread-front", "未読時の正面", "未読発言がある間の正面の待機姿勢",LengthMs:1000),
            custom?null:Array.AsReadOnly(new MotionPreviewBinding[]
            {
                new("unread-left", "未読を左に見る", "未読待機中、左側にある未読の表示へ視線を向ける",StartMs:5800,X:-1),
                new("unread-right", "未読を右に見る", "未読待機中、右側にある未読の表示へ視線を向ける",StartMs:5800,X:1),
                new("unread-up", "未読を上に見る", "未読待機中、上側にある未読の表示へ視線を向ける",StartMs:5800,Y:-1),
                new("unread-down", "未読を下に見る", "未読待機中、下側にある未読の表示へ視線を向ける",StartMs:5800,Y:1)
            }),UnreadFrontMs:front);
    }
    internal static int UnreadCycleMs => Resolve(new(MotionId.Unread)).Timeline.Duration;
    internal static int UnreadFrontMs => Resolve(new(MotionId.Unread)).UnreadFrontMs!.Value;
    internal static double UnreadGlanceStart => (double)UnreadFrontMs/UnreadCycleMs;

    private static MotionData Look()
    {
        var profile=new LookProfile(180,.18,.13);
        return new("waiting",new(false,new(profile.IntroMs,false,0,1),new(1,true,1,1)),null,
            new("look-left", "左への視線追従", "左側のカーソルや周囲のウィンドウを目で追う", X:-1),
            Array.AsReadOnly(new MotionPreviewBinding[]{
                new("look-right", "右への視線追従", "右側のカーソルや周囲のウィンドウを目で追う", X:1),
                new("look-up", "上への視線追従", "上側のカーソルや周囲のウィンドウを目で追う", Y:-1),
                new("look-down", "下への視線追従", "下側のカーソルや周囲のウィンドウを目で追う", Y:1)}),
            Aim:MotionAim.Cursor,Look:profile,DirectArtwork:"look");
    }
    internal static LookProfile DynamicLook => Resolve(new(MotionId.Look)).Look!.Value;

    internal static IReadOnlyDictionary<MotionId, MotionData> Data { get; } =
        new System.Collections.ObjectModel.ReadOnlyDictionary<MotionId, MotionData>(new Dictionary<MotionId, MotionData>
        {
            // Existing accepted shared bow and distinct custom recipes.
            { MotionId.Bow, new(LocalMotionCells.Startup, Bow, 30,
                new("startup-bow", "起動時のお辞儀", "アプリ起動後、最初の表示が整ったときの挨拶"),
                Array.AsReadOnly(new MotionPreviewBinding[]{
                    new("conversation-close", "会話窓を閉じる仕草", "キャラクターをクリックして会話窓を閉じるとき")})) },
            { MotionId.CustomStartupBow, new(LocalMotionCells.Startup, DrawnGesture(200,600,220), 50) },
            { MotionId.CustomCloseBow, new(LocalMotionCells.Close, DrawnGesture(115,400,120), 50) },
            { MotionId.Rest, new("frozen", new(true,new ReactionTimeline.Part(1000,true,0,0)), null,
                new("rest", "通常の静止", "演出がないときの基準姿勢。動作オフや一部の待機・切替でも表示")) },
            { MotionId.Farewell, new("farewell", Clip(700), null,
                new("farewell", "お別れ", "キャラクターのクリック以外で会話窓を閉じるとき、または通常終了時")) },
            { MotionId.Wave, new("waving", Clip(600), null,
                new("wave", "手振り", "キャラクターのクリック以外で会話窓を開いたときの挨拶")) },
            { MotionId.Jump, new("jumping", Clip(650), null,
                new("jump", "跳ねる", "新しいアシスタント発言が届いたときに跳ねる")) },
            { MotionId.Failed, new("failed", Clip(800), null,
                new("failed", "困り顔", "送信が拒否されたときなど、送信エラーを知らせる表情")) },
            { MotionId.Review, new("review", Clip(800), null,
                new("review", "内容確認", "中継が発言を受け付け、回答待ちに入るときに下を向く"),FixedLook:LookDirection.Down) },
            { MotionId.MenuTilt, new(LocalMotionCells.TiltRight, DrawnGesture(120,480,140), null,
                new("head-tilt", "右の首傾げ", "右クリックメニューまたは通常待機での右向きの首傾げ"),
                Array.AsReadOnly(new MotionPreviewBinding[]{
                    new("head-tilt-left", "左の首傾げ", "右クリックメニューまたは通常待機での左向きの首傾げ",FaceLeft:true)}),
                LeftArtwork:LocalMotionCells.TiltLeft) },
            { MotionId.Curiosity, Curiosity() },
            { MotionId.CustomCuriosity, new(LocalMotionCells.PeekRight,DrawnGesture(115,400,120),null,
                LeftArtwork:LocalMotionCells.PeekLeft) },
            { MotionId.IdleLegacy, new("idle",new(true,new(4650,true,0,4650d/4800),new(150,false,4650d/4800,1)),null,
                new("idle-blink-legacy", "従来の瞬き", "標準立ち絵の旧方式。通常待機では再生しない",StartMs:4650)) },
            { MotionId.CustomIdle, new("idle",new(true,new(800,true,0,0),new(200,false,0,1)),null) },
            { MotionId.Thinking, Thinking(false) },
            { MotionId.CustomThinking, Thinking(true) },
            { MotionId.Unread, Unread(false) },
            { MotionId.CustomUnread, Unread(true) },
            { MotionId.EyeBlink, new(EyeBlinkArtwork,SingleBlink,30,
                new("blink", "瞬き", "標準立ち絵の通常待機と新着ありの正面待機で、目元だけで一度瞬く")) },
            { MotionId.UnreadBlink, new(UnreadBlinkArtwork,SingleBlink,30) },
            { MotionId.DoubleBlink, new(EyeBlinkArtwork,new(false,[..SingleBlinkParts,new(130,true,0,0,ShowResting:true),..BlinkCells(35,65,45)]),30,
                new("double-blink", "二度瞬き", "通常待機でときどき、開眼を挟んで二度瞬く")) },
            { MotionId.Glance, new(LocalMotionCells.GlanceRight,new(false,new(65,false,0,0,0),new(85,false,0,0,1),new(850,true,0,0,2),new(85,false,0,0,1),new(65,false,0,0,0)),null,
                new("glance-left", "左へちらり", "通常待機で左に注意が向き、一拍見てから戻る",FaceLeft:true),
                Array.AsReadOnly(new MotionPreviewBinding[]{new("glance-right", "右へちらり", "通常待機で右に注意が向き、一拍見てから戻る")}),
                LeftArtwork:LocalMotionCells.GlanceLeft) },
            { MotionId.Breeze, new(LocalMotionCells.Breeze,new(false,new(200,false,0,0,0),new(520,true,0,0,1),new(260,false,0,0,2)),null,
                new("breeze", "そよ風に気づく", "通常待機で毛先の揺れに気づき、風上を見る")) },
            { MotionId.Look, Look() },
            { MotionId.Reader, new(WorkActivityCells.Artwork,WorkActivityCells.Graph.ResearchPreview(),30,
                new("work-research", "巻物で調査する", "確認済みの初回一覧や明示履歴の実照合が一定時間続くとき"),
                WorkGraph:WorkActivityCells.Graph) },
            { MotionId.WorkTransitions, new(WorkActivityCells.Artwork,WorkActivityCells.Graph.TransitionPreview(),30,
                new("work-transitions", "巻物を共有する作業姿勢", "作成・術式を含む候補。通常稼働では自動再生しない"),
                WorkGraph:WorkActivityCells.Graph,InspectionOnly:true) }
        });

    internal static int ResolveMarker(MotionMarkerRef reference)
    {
        var data = Resolve(reference.Motion);
        if (data.Markers is null || !data.Markers.TryGetValue(reference.Marker,out var at) ||
            !data.Timeline.IsPhaseBoundary(at))
            throw new InvalidOperationException($"Undefined or invalid motion marker: {reference}");
        return at;
    }

    internal static MotionData Resolve(MotionRef reference) =>
        Data.TryGetValue(reference.Id, out var data) ? data :
            throw new InvalidOperationException($"Undefined motion reference: {reference.Id}");
}


// Physical resource keys are derived from the same local/graph declarations
// consumed by the renderer. Legacy custom action strings remain unchanged.
internal static class MotionAssets
{
    internal const string Reactions="MascotReactions.png", HalfBlink="MascotHalfBlink.png",
        ThinkingBody="MascotThinkingBody.png", ThinkingHead="MascotThinkingHead.png",
        ThinkingEyes="MascotThinkingEyes.png", ThinkingHand="MascotThinkingHand.png",
        FarewellBody="MascotFarewellBody.png", FarewellHand="MascotFarewellHand.png",
        UnreadBody="MascotUnread.png", UnreadEyes="MascotUnreadEyes.png";
    internal static string LocalSheet(string key) => $"LocalActions/{LocalMotionCells.StandardKeyFor(key)}.png";
    internal static string WorkSheet(WorkActivityCells.Atlas atlas) => $"WorkActivity/{atlas.File}.png";
    internal static IEnumerable<string> PhysicalFiles =>
        new[]{Reactions,HalfBlink,ThinkingBody,ThinkingHead,ThinkingEyes,ThinkingHand,FarewellBody,FarewellHand,UnreadBody,UnreadEyes}
            .Concat(LocalMotionCells.StandardKeys.Select(LocalSheet)).Concat(WorkActivityCells.Atlases.Select(WorkSheet));
    // Indexed poses share their physical sheets; procedural/legacy progress
    // keys use the base/layered drawing instead of discrete cell indices.
    internal static int? CellCount(string key) => LocalMotionCells.Contains(key) ? LocalMotionCells.CountFor(key) :
        key==WorkActivityCells.Artwork ? WorkActivityCells.Count :
        key is MotionCatalog.EyeBlinkArtwork or MotionCatalog.UnreadBlinkArtwork ? 2 :
        key is "frozen" or "idle" or "thinking" or "unread" or "waiting" or "look" or
            "waving" or "farewell" or "jumping" or "failed" or "review" ? null :
        throw new InvalidOperationException($"Unknown motion artwork: {key}");
    internal static void Validate(MotionData data,bool legacyVariant=false)
    {
        foreach(var key in new[]{data.Artwork,data.LeftArtwork,data.DirectArtwork}.Where(k=>k is not null))
        {
            var count=CellCount(key!);
            if(legacyVariant && LocalMotionCells.Contains(key!)) count=LocalMotionCells.Count;
            for(var at=0;at<data.Timeline.Duration;at++)
            {
                var cell=data.Timeline.Cell(at);
                if(data.Timeline.ShowsResting(at)) continue;
                if(count is int n ? cell<0||cell>=n : cell!=-1)
                    throw new InvalidOperationException($"Motion cell {cell} out of range for {key}.");
            }
        }
    }
}
