using HagoromoChan.Contracts;
using HagoromoChan.Relay;
using HagoromoChan.Desktop;

internal static class CloudTitleEvidenceChecks
{
    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    public static void ProvisionalTitleAndProject()
    {
        var path = Path.Combine(Path.GetTempPath(), "cloud-title-evidence-" + Guid.NewGuid().ToString("N") + ".db");
        var t = new DateTimeOffset(2026, 12, 25, 0, 0, 0, TimeSpan.Zero);
        var initial = new CloudConversationMetadata(new("chatgpt", "title-fixture", "id-a"),
            "chat", "暫定名称", true, "project-a", "A", t, null, null,
            TitleSourceUpdatedAt: t.AddSeconds(5));
        try
        {
            string id;
            using (var store = new ChatStore(path))
            {
                var a = store.UpsertCloudConversation(initial);
                id = a.ThreadId;
                Check(a.Metadata.TitleUnverified && a.Metadata.Title == "暫定名称" && a.Metadata.SourceUpdatedAt == t &&
                    a.Metadata.ProjectId == "project-a", "Independent title may not promote the list revision.");
                Check(CloudConversationLabels.Subtitle(a).Contains("会話名未照合"), "Provisional title is labelled.");
                var status = CloudSyncStatus.FromView(new(Guid.NewGuid(), "chatgpt", "title-fixture", false, true, null, [a], [], []));
                Check(status.Summary.Contains("会話名未照合 1 件") && !status.Summary.Contains("会話名未取得"), "Provisional is not missing.");
            }
            using (var store = new ChatStore(path))
            {
                var prior = store.ListCloudConversations("chatgpt", "title-fixture").Single();
                Check(prior.ThreadId == id && prior.Metadata.TitleUnverified, "Provisional title mark survives restart.");
                var later = initial with { ProjectId = "project-b", ProjectName = "B", SourceUpdatedAt = t.AddSeconds(5),
                    Title = "確定名称", TitleSourceUpdatedAt = null };
                var b = store.UpsertCloudConversation(later);
                Check(b.ThreadId == id && b.Metadata.ProjectId == "project-b" && b.Metadata.Title == "確定名称" &&
                    !b.Metadata.TitleUnverified, "Exact later title/list and real project move reconcile without conflict.");
                var rejected = false;
                try { store.UpsertCloudConversation(later with { ProjectId = "project-c" }); }
                catch (ConflictException) { rejected = true; }
                Check(rejected, "Real equal-revision project conflict must still fail.");
                rejected = false;
                try { store.UpsertCloudConversation(later with { Title = "矛盾した確定名称" }); }
                catch (ConflictException) { rejected = true; }
                Check(rejected, "Real equal-revision title conflict must still fail.");
                var stale = later with { Title = "古い別名称", TitleSourceUpdatedAt = t };
                Check(store.UpsertCloudConversation(stale).Metadata.Title == "確定名称", "Older provisional cannot erase newer confirmed title.");
                var future = later with { Title = "新しい暫定名称", TitleSourceUpdatedAt = t.AddSeconds(10) };
                var c = store.UpsertCloudConversation(future);
                Check(c.Metadata.TitleUnverified && c.Metadata.Title == "新しい暫定名称" &&
                    c.Metadata.SourceUpdatedAt == t.AddSeconds(5), "Newer provisional title is visible without promoting row.");
                Check(store.UpsertCloudConversation(later).Metadata == c.Metadata, "Older listing cannot erase newer provisional title.");
                var verified = later with { Title = "新しい確定名称", SourceUpdatedAt = t.AddSeconds(10) };
                Check(!store.UpsertCloudConversation(verified).Metadata.TitleUnverified, "New matching list clears mark.");
                var behind = initial with { Identity = new("chatgpt", "title-fixture", "id-b"),
                    Title = "取得済み名称", TitleSourceUpdatedAt = t.AddSeconds(-4) };
                Check(store.UpsertCloudConversation(behind).Metadata.TitleUnverified, "Behind-list title remains visible and marked.");
                var corrected = behind with { Title = "照合された名称", TitleSourceUpdatedAt = null };
                Check(store.UpsertCloudConversation(corrected).Metadata is { Title: "照合された名称", TitleUnverified: false },
                    "A later verified title at the same list revision replaces a provisional name.");
                var advancedWithoutName = corrected with { Title = null, SourceUpdatedAt = t.AddSeconds(11) };
                var retained = store.UpsertCloudConversation(advancedWithoutName);
                Check(retained.Metadata.Title == "照合された名称" && retained.Metadata.TitleUnverified,
                    "Retained known title is marked when the list advances without observing a title.");
                Check(store.ListCloudConversations("chatgpt", "other-owner").Length == 0, "Metadata remains scope-isolated.");
            }
        }
        finally { foreach (var ext in new[] { "", "-wal", "-shm" }) File.Delete(path + ext); }
    }
}
