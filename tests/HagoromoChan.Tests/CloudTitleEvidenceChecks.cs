using HagoromoChan.Contracts;
using HagoromoChan.Relay;
using HagoromoChan.Desktop;
using Microsoft.Data.Sqlite;
using System.Text.Json;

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
    public static void LegacyPromotedRevision()
    {
        var path = Path.Combine(Path.GetTempPath(), "cloud-title-legacy-" + Guid.NewGuid().ToString("N") + ".db");
        var t = new DateTimeOffset(2026, 12, 25, 0, 0, 0, TimeSpan.Zero);
        var observed = new CloudConversationMetadata(new("chatgpt", "legacy-title-fixture", "id-a"),
            "chat", "タイトル", true, "project-a", "A", t, null, null,
            TitleSourceUpdatedAt: t.AddSeconds(5));
        try
        {
            string id;
            using (var store = new ChatStore(path))
            {
                // Previous catalog adapter promoted the title revision to the entire row.
                var legacy = observed with { SourceUpdatedAt = t.AddSeconds(5), TitleSourceUpdatedAt = null };
                id = store.UpsertCloudConversation(legacy).ThreadId;
            }
            // This standalone fixture owns the temporary database. Like ChatStore,
            // do not hold its Windows file handle in the connection pool after Dispose.
            using (var db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Pooling = false
            }.ToString()))
            {
                db.Open();
                using var cmd = db.CreateCommand();
                cmd.CommandText = "DELETE FROM cloud_title_comparison WHERE thread_id=$id";
                cmd.Parameters.AddWithValue("$id", id);
                cmd.ExecuteNonQuery();
            }
            using (var store = new ChatStore(path))
            {
                var row = store.UpsertCloudConversation(observed with { ProjectId="older-project", ProjectName="Older" });
                Check(row.ThreadId == id && row.Metadata.Title == "タイトル" && row.Metadata.TitleUnverified,
                    "An explicitly mismatching title observation must remain marked even when the prior list revision was promoted by the legacy adapter.");
                Check(row.Metadata.SourceUpdatedAt == t.AddSeconds(5) && row.Metadata.ProjectId == "project-a",
                    "Reconciliation must not roll back the stored conversation revision or project.");
                var view = new CloudReadView(Guid.NewGuid(), "chatgpt", "legacy-title-fixture", false, true, null, [row], [], []);
                var transport = new JsonSerializerOptions(JsonSerializerDefaults.Web);
                var received = JsonSerializer.Deserialize<CloudReadView>(JsonSerializer.Serialize(view, transport), transport)!;
                Check(received.Catalog.Single().Metadata.TitleUnverified && CloudSyncStatus.FromView(received).Summary.Contains("会話名未照合 1 件"),
                    "The local transport/status window must count the unresolved title even after the legacy migration.");
            }
            using (var store = new ChatStore(path))
            {
                var row = store.ListCloudConversations("chatgpt", "legacy-title-fixture").Single();
                Check(row.ThreadId == id && row.Metadata.TitleUnverified, "The mark must survive restart.");
                var current = observed with { SourceUpdatedAt=t.AddSeconds(5), TitleSourceUpdatedAt=null };
                Check(!store.UpsertCloudConversation(current).Metadata.TitleUnverified, "A consistent same-or-newer list/title observation clears the mark.");
                Check(!store.UpsertCloudConversation(observed).Metadata.TitleUnverified,
                    "Delayed stale listing must not reopen a genuinely checked title.");
                var newerTitle = observed with { Title = "新しい暫定名", TitleSourceUpdatedAt=t.AddSeconds(10) };
                var newer = store.UpsertCloudConversation(newerTitle);
                Check(newer.Metadata.TitleUnverified && newer.Metadata.Title == "新しい暫定名" &&
                    newer.Metadata.SourceUpdatedAt == t.AddSeconds(5), "Newer independent title evidence is visible without list rollback.");
                Check(store.UpsertCloudConversation(observed).Metadata == newer.Metadata, "Old provisional title cannot overwrite newer evidence.");
                var exact = newerTitle with { SourceUpdatedAt=t.AddSeconds(10), TitleSourceUpdatedAt=null };
                Check(!store.UpsertCloudConversation(exact).Metadata.TitleUnverified, "Exact newer evidence clears the mark.");
            }
        }
        finally { foreach (var ext in new[] { "", "-wal", "-shm" }) File.Delete(path + ext); }
    }

    public static void IndependentTitleMatch()
    {
        var path = Path.Combine(Path.GetTempPath(), "cloud-title-match-" + Guid.NewGuid().ToString("N") + ".db");
        var t = new DateTimeOffset(2026, 12, 25, 0, 0, 0, TimeSpan.Zero);
        var row = new CloudConversationMetadata(new("chatgpt", "match-fixture", "id-a"),
            "chat", "Same title", true, "project-a", "A", t, null, null,
            TitleSourceUpdatedAt: t.AddSeconds(5));
        try
        {
            using (var store = new ChatStore(path))
            {
                var before = store.UpsertCloudConversation(row);
                Check(before.Metadata.TitleUnverified, "Version difference alone cannot verify a title.");
                var matched = store.UpsertCloudConversation(row with { TitleVerifiedForListUpdatedAt = t });
                Check(matched.ThreadId == before.ThreadId && matched.Metadata.TitleVersionUnverified &&
                    !matched.Metadata.TitleUnverified && matched.Metadata.TitleSourceUpdatedAt == t.AddSeconds(5) &&
                    matched.Metadata.SourceUpdatedAt == t, "Matching title evidence does not replace either revision.");
                var view = new CloudReadView(Guid.NewGuid(), "chatgpt", "match-fixture", false, true, null, [matched], [], []);
                var status = CloudSyncStatus.FromView(view);
                Check(!status.Summary.Contains("会話名未照合") && status.Details.Contains("会話名照合済み・取得元版差"),
                    "Compact and detailed status distinguish a matched name from a source revision difference.");
                Check(!store.UpsertCloudConversation(row).Metadata.TitleUnverified, "A repeated row may not erase evidence.");
            }
            using (var store = new ChatStore(path))
            {
                var actual = store.ListCloudConversations("chatgpt", "match-fixture").Single();
                Check(!actual.Metadata.TitleUnverified && actual.Metadata.TitleVerifiedForListUpdatedAt == t,
                    "Match survives restart.");
                var advanced = store.UpsertCloudConversation(row with { SourceUpdatedAt = t.AddSeconds(1) });
                Check(advanced.Metadata.TitleUnverified, "A new list revision requires a new check.");
                var delayed = store.UpsertCloudConversation(row with { TitleVerifiedForListUpdatedAt = t });
                Check(delayed.Metadata.TitleUnverified, "Delayed proof cannot clear a newer list revision.");
                var checkedNew = store.UpsertCloudConversation(row with { SourceUpdatedAt = t.AddSeconds(1), TitleVerifiedForListUpdatedAt = t.AddSeconds(1) });
                Check(!checkedNew.Metadata.TitleUnverified, "Proof for exact new list revision accepted.");
                var renamed = store.UpsertCloudConversation(row with { SourceUpdatedAt = t.AddSeconds(1), Title = "Renamed", TitleSourceUpdatedAt = t.AddSeconds(7) });
                Check(renamed.Metadata.TitleUnverified && renamed.Metadata.Title == "Renamed", "A changed title invalidates old proof.");
                var rejected = false;
                try {store.UpsertCloudConversation(row with { TitleVerifiedForListUpdatedAt = t.AddSeconds(1) });}
                catch(ValidationException){rejected=true;}
                Check(rejected, "A proof cannot be bound to a different list revision.");
            }
        }
        finally { foreach (var ext in new[] { "", "-wal", "-shm" }) File.Delete(path + ext); }
    }
}
