namespace HagoromoChan.Desktop;

// Identity describes the performance, never the event which selected it.
// Additional IDs are migrated in stages; unmigrated recipes remain in the
// legacy activation adapter, not as duplicated entries in this catalog.
internal enum MotionId { Bow, CustomStartupBow, CustomCloseBow, Rest, Farewell, Wave, Jump, Failed, Review }
internal readonly record struct MotionRef(MotionId Id);

internal sealed record MotionPreviewBinding(string Key, string JapaneseName, string Purpose,
    bool FaceLeft = false, int StartMs = 0, int? LengthMs = null, double X = 0, double Y = 0);

internal sealed record MotionData(string Artwork, ReactionTimeline Timeline, int? PreferredIntervalMs,
    MotionPreviewBinding? Preview = null);

internal static class MotionCatalog
{
    private static ReactionTimeline Clip(int ms) => new(false, new ReactionTimeline.Part(ms, false, 0, 1));
    private static ReactionTimeline DrawnGesture(int enter, int hold, int exit) => new(false,
        new(enter, false, 0, 0, 0), new(hold, false, 0, 0, 1), new(exit, false, 0, 0, 2));

    private static readonly ReactionTimeline Bow = new(false,
        new(60, false, 0, 0, 0), new(65, false, 0, 0, 1), new(75, false, 0, 0, 2),
        new(600, false, 0, 0, 3), new(65, false, 0, 0, 2), new(85, false, 0, 0, 4),
        new(70, false, 0, 0, 5));

    internal static IReadOnlyDictionary<MotionId, MotionData> Data { get; } =
        new System.Collections.ObjectModel.ReadOnlyDictionary<MotionId, MotionData>(new Dictionary<MotionId, MotionData>
        {
            // Existing accepted shared bow and distinct custom recipes.
            [MotionId.Bow] = new(LocalMotionCells.Startup, Bow, 30),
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
                new("review", "内容確認", "中継が発言を受け付け、回答待ちに入るときに下を向く"))
        });

    internal static MotionData Resolve(MotionRef reference) =>
        Data.TryGetValue(reference.Id, out var data) ? data :
            throw new InvalidOperationException($"Undefined motion reference: {reference.Id}");
}
