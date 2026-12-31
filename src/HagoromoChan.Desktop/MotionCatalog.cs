namespace HagoromoChan.Desktop;

// Identity describes the performance, never the event which selected it.
// Additional IDs are migrated in stages; unmigrated recipes remain in the
// legacy activation adapter, not as duplicated entries in this catalog.
internal enum MotionId { Bow, CustomStartupBow, CustomCloseBow, Rest, Farewell, Wave, Jump, Failed, Review, MenuTilt, Curiosity, CustomCuriosity }
internal readonly record struct MotionRef(MotionId Id);
internal enum MotionMarkerId { NoticeHoldEnd, GreetingStart, GestureEnd }
internal readonly record struct MotionMarkerRef(MotionRef Motion, MotionMarkerId Marker);

internal sealed record MotionPreviewBinding(string Key, string JapaneseName, string Purpose,
    bool FaceLeft = false, int StartMs = 0, int? LengthMs = null, double X = 0, double Y = 0);

internal sealed record MotionData(string Artwork, ReactionTimeline Timeline, int? PreferredIntervalMs,
    MotionPreviewBinding? Preview = null, IReadOnlyList<MotionPreviewBinding>? AdditionalPreviews = null,
    string? LeftArtwork = null, IReadOnlyDictionary<MotionMarkerId,int>? Markers = null)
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

    internal static IReadOnlyDictionary<MotionId, MotionData> Data { get; } =
        new System.Collections.ObjectModel.ReadOnlyDictionary<MotionId, MotionData>(new Dictionary<MotionId, MotionData>
        {
            // Existing accepted shared bow and distinct custom recipes.
            [MotionId.Bow] = new(LocalMotionCells.Startup, Bow, 30,
                new("startup-bow", "起動時のお辞儀", "アプリ起動後、最初の表示が整ったときの挨拶"),
                Array.AsReadOnly(new MotionPreviewBinding[]{
                    new("conversation-close", "会話窓を閉じる仕草", "キャラクターをクリックして会話窓を閉じるとき")})),
            [MotionId.CustomStartupBow] = new(LocalMotionCells.Startup, DrawnGesture(200,600,220), 50),
            [MotionId.CustomCloseBow] = new(LocalMotionCells.Close, DrawnGesture(115,400,120), 50),
            [MotionId.Rest] = new("frozen", new(true,new ReactionTimeline.Part(1000,true,0,0)), null,
                new("rest", "通常の静止", "演出がないときの基準姿勢。動作オフや一部の待機・切替でも表示")),
            [MotionId.Farewell] = new("farewell", Clip(700), null,
                new("farewell", "お別れ", "キャラクターのクリック以外で会話窓を閉じるとき、または通常終了時")),
            [MotionId.Wave] = new("waving", Clip(600), null,
                new("wave", "手振り", "キャラクターのクリック以外で会話窓を開いたときの挨拶")),
            [MotionId.Jump] = new("jumping", Clip(650), null,
                new("jump", "跳ねる", "新しいアシスタント発言が届いたときに跳ねる")),
            [MotionId.Failed] = new("failed", Clip(800), null,
                new("failed", "困り顔", "送信が拒否されたときなど、送信エラーを知らせる表情")),
            [MotionId.Review] = new("review", Clip(800), null,
                new("review", "内容確認", "中継が発言を受け付け、回答待ちに入るときに下を向く")),
            [MotionId.MenuTilt] = new(LocalMotionCells.TiltRight, DrawnGesture(120,480,140), null,
                new("head-tilt", "右の首傾げ", "右クリックメニューを開いたときの右向きの首傾げ"),
                Array.AsReadOnly(new MotionPreviewBinding[]{
                    new("head-tilt-left", "左の首傾げ", "右クリックメニューを開いたときの左向きの首傾げ",FaceLeft:true)}),
                LeftArtwork:LocalMotionCells.TiltLeft),
            [MotionId.Curiosity] = Curiosity(),
            [MotionId.CustomCuriosity] = new(LocalMotionCells.PeekRight,DrawnGesture(115,400,120),null,
                LeftArtwork:LocalMotionCells.PeekLeft)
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
