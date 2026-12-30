using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using HagoromoChan.Contracts;
using HagoromoChan.Desktop;
using HagoromoChan.Relay;

internal static class CloudConversationChecks
{
    private static readonly DateTimeOffset Epoch = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
    private static CloudConversationIdentity Key(string id, string scope = "fixture-owner") =>
        new("chatgpt", scope, id);
    private static CloudConversationMetadata Meta(string id, string kind = "chat", string scope = "fixture-owner") =>
        new(Key(id, scope), kind, "同じ会話名", true, "project-fixture", "試験プロジェクト",
            Epoch, Epoch, "試験");
    private static CloudHistoryEntry Entry(string id, int minute, string role = "assistant", long? order = null) =>
        new(id, role, "本文 " + id, Epoch.AddMinutes(minute), Epoch.AddMinutes(minute), order, true, role == "assistant");

    private static void Require(bool assertion, string message)
    {
        if (!assertion) throw new InvalidOperationException(message);
    }
    private static void Throws<T>(Action body) where T : Exception
    {
        try { body(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    public static void CatalogIdentityAndRestart()
    {
        var path = Path.Combine(Path.GetTempPath(), "cloud-catalog-" + Guid.NewGuid().ToString("N") + ".db");
        string id;
        try
        {
            using (var store = new ChatStore(path))
            {
                var local = store.AddUserMessage(new(Guid.NewGuid().ToString("D"), "Dot original", null));
                var main = store.UpsertCloudConversation(Meta("opaque-case-A"));
                id = main.ThreadId;
                Require(store.UpsertCloudConversation(Meta("opaque-case-A")).ThreadId == id, "Retry must reuse binding.");
                var peers = new string[20];
                Parallel.For(0, peers.Length, i => peers[i] = store.UpsertCloudConversation(Meta("opaque-case-A")).ThreadId);
                Require(peers.All(value => value == id), "Concurrent observations must reuse binding.");
                var sameTitle = store.UpsertCloudConversation(Meta("opaque-case-B", "work"));
                Require(sameTitle.ThreadId != id, "Same title never identifies another conversation.");
                var otherAccount = store.UpsertCloudConversation(Meta("opaque-case-A", scope: "different-owner"));
                Require(otherAccount.ThreadId != id, "Account scope may not alias.");
                var caseSensitive = store.UpsertCloudConversation(Meta("opaque-case-a"));
                Require(caseSensitive.ThreadId != id, "Source IDs are opaque and case-sensitive.");
                var latest = Meta("opaque-case-A") with
                {
                    Title = "改名された会話",
                    Kind = "work",
                    ProjectId = "other-project",
                    ProjectName = "別のプロジェクト",
                    SourceUpdatedAt = Epoch.AddMinutes(1)
                };
                var renamed = store.UpsertCloudConversation(latest);
                Require(renamed.ThreadId == id && renamed.Metadata.LatestMessageAt == Epoch, "Metadata must not reorder.");
                Require(store.UpsertCloudConversation(Meta("opaque-case-A")).Metadata == renamed.Metadata,
                    "Late old metadata must not undo a rename or project change.");
                var incomplete = latest with
                {
                    Title = null, ProjectKnown = false, ProjectId = null, ProjectName = null,
                    LatestMessageAt = null, LatestExcerpt = null,
                    SourceUpdatedAt = Epoch.AddMinutes(2)
                };
                var preserved = store.UpsertCloudConversation(incomplete);
                Require(preserved.Metadata.Title == latest.Title && preserved.Metadata.ProjectId == latest.ProjectId,
                    "Unknown metadata must not erase known values.");
                var noProject = incomplete with { ProjectKnown = true, SourceUpdatedAt = Epoch.AddMinutes(3) };
                Require(store.UpsertCloudConversation(noProject).Metadata is { ProjectKnown: true, ProjectId: null },
                    "Explicitly no project is distinct from unknown.");
                for (var i = 0; i < 400; i++) store.UpsertCloudConversation(Meta("fixture-" + i));
                Require(store.ListCloudConversations("chatgpt", "fixture-owner").Length == 403,
                    "Catalog must handle more than the old pilot's 250 sources.");
                Require(store.ListCloudConversations("chatgpt", "different-owner").Length == 1,
                    "Catalog reads require an account scope.");
                Require(store.ReadMessages().Messages.Single().Id == local.Id, "No synthetic Dot messages.");
                Require(store.GetStatus().QueuedCount == 1, "Catalog writes must not create Dot deliveries.");
                Throws<ValidationException>(() => store.AddUserMessage(new SendMessageRequest(
                    Guid.NewGuid().ToString("D"), "wrong destination", null) { Thread = new(false, id) }));
                Require(store.GetStatus().QueuedCount == 1, "Cloud destination may not fall back to Dot.");
            }
            using (var again = new ChatStore(path))
            {
                var found = again.ListCloudConversations("chatgpt", "fixture-owner").Single(x => x.ThreadId == id);
                Require(found.Metadata.Title == "改名された会話" && found.Metadata.ProjectId is null &&
                    found.Metadata.Kind == "work", "Binding and metadata survive restart.");
                Require(again.ReadMessages().Messages.Count == 1, "Local history is unchanged.");
            }
        }
        finally
        {
            foreach (var p in new[] { path, path + "-wal", path + "-shm" })
                if (File.Exists(p)) File.Delete(p);
        }
    }

    public static void HistoryEvidenceAndUnknownFinality()
    {
        var path = Path.Combine(Path.GetTempPath(), "cloud-evidence-" + Guid.NewGuid().ToString("N") + ".db");
        var key = Key("visible-evidence");
        var other = Key("visible-evidence", "other-owner");
        string omittedId, unknownId, verifiedId;
        var user = Entry("user", 1, "user");
        var omitted = Entry("omitted", 2) with
            { Text = "", BodyComplete = false, FinalAssistantAnswer = false, FinalityKnown = false, BodyPreview = "見える断片" };
        var unknown = Entry("unknown", 3) with { FinalAssistantAnswer = false, FinalityKnown = false };
        var interim = Entry("interim", 4) with { FinalAssistantAnswer = false, FinalityKnown = true };
        var verified = Entry("final", 5);
        try
        {
            using (var store = new ChatStore(path))
            {
                var thread = store.UpsertCloudConversation(Meta("visible-evidence"));
                store.UpsertCloudConversation(Meta("visible-evidence", scope: "other-owner"));
                store.ApplyObservedCloudHistory(key, [user, omitted, unknown, interim, verified], true, "older");
                var visible = store.ReadCloudSavedRange(key)!;
                Require(visible.Messages.Length == 5 && visible.PreviousNextOlderCursor == "older" &&
                    !visible.PreviouslyExhausted, "Identified range may include omitted bodies and uncertain finality.");
                var rows = visible.Messages.ToDictionary(m => m.Entry.SourceMessageId);
                omittedId = rows["omitted"].MessageId; unknownId = rows["unknown"].MessageId;
                verifiedId = rows["final"].MessageId;
                Require(rows["omitted"].Entry is { BodyComplete: false, Text: "", BodyPreview: "見える断片", FinalityKnown: false } &&
                    rows["unknown"].Entry is { BodyComplete: true, FinalAssistantAnswer: false, FinalityKnown: false } &&
                    rows["interim"].Entry is { BodyComplete: true, FinalAssistantAnswer: false, FinalityKnown: true },
                    "Observed body and finality are separate evidence rather than inferred values.");
                Require(store.ReadCloudUnread(key).SequenceEqual([verifiedId]),
                    "Only complete verified final answer is initially unread.");
                var projected = ConversationHistory.Project([], new HashSet<string>(store.ReadCloudUnread(key)), false,
                    thread.ThreadId, [thread], visible.Messages);
                var missing = projected.Single(r => r.Id == omittedId);
                Require(missing.CloudBodyUnavailable && missing.Message!.Text.Contains("提供元プレビュー") &&
                    missing.Message.Text.Contains("見える断片") && missing.CloudEntry!.Text == "",
                    "Show exact known preview with its unmistakable label, not a fabricated full body.");
                Require(projected.Single(r => r.Id == unknownId).CloudEntry is { FinalityKnown: false } &&
                    projected.Single(r => r.Id == unknownId).Message!.Text == unknown.Text,
                    "Full body may be visible without claiming finality.");
                Require(store.ReadCloudHistory(other).Messages.Length == 0, "Other account cannot see evidence.");
                // Earlier binary queries see only verified complete records.
                using var db = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + path + ";Pooling=False");
                db.Open();
                using var cmd = db.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM cloud_history";
                Require(Convert.ToInt64(cmd.ExecuteScalar()) == 2, "Legacy history never contains incomplete/uncertain rows.");
                cmd.CommandText = "SELECT COUNT(*) FROM cloud_verified_range";
                Require(Convert.ToInt64(cmd.ExecuteScalar()) == 0, "Legacy range cannot claim coverage of incomplete rows.");
                store.ApplyObservedCloudHistory(key, [Entry("older", 0, "user")], false, null);
                Require(store.ReadCloudSavedRange(key) is { PreviouslyExhausted: true, Messages.Length: 6 },
                    "Older page extends the identified range and persists real cursor terminal.");
            }
            using (var store = new ChatStore(path))
            {
                var saved = store.ReadCloudSavedRange(key)!;
                Require(saved.Messages.Single(m => m.MessageId == omittedId).Entry.BodyPreview == omitted.BodyPreview &&
                    saved.Messages.Single(m => m.MessageId == unknownId).Entry.FinalityKnown == false,
                    "Partial evidence and stable IDs survive database reopen.");
                // Same-revision verified full body or finality may enrich evidence.
                store.ApplyCloudHistory(key, [omitted with { BodyPreview = "見える断片追加" },
                    unknown with { FinalityKnown = true, FinalAssistantAnswer = true }]);
                Require(store.ReadCloudUnread(key).Contains(unknownId), "Promoting a newly observed answer to confirmed final registers unread once.");
                store.ApplyCloudHistory(key, [omitted with { BodyComplete = true, BodyPreview = null, Text = "完全な本文",
                    FinalAssistantAnswer = true, FinalityKnown = true }]);
                var promoted = store.ReadCloudHistoryEntries(key, ["omitted", "unknown"]);
                Require(promoted.All(m => m.Entry.HasCompleteFinalAnswer) &&
                    promoted.Select(m => m.MessageId).SequenceEqual([omittedId, unknownId]),
                    "Verified promotion keeps exact IDs.");
                Require(store.ReadCloudUnread(key).ToHashSet().SetEquals([omittedId, unknownId, verifiedId]),
                    "Previously uncertain assistant candidate becomes unread only when verified complete/final.");
                store.ApplyCloudHistory(key, [omitted, unknown]); // same revision omission/unknown must not degrade an established body/phase.
                Require(store.ReadCloudHistoryEntries(key, ["omitted", "unknown"]).All(m => m.Entry.HasCompleteFinalAnswer),
                    "Equivalent same-revision limited evidence cannot erase verified data.");
                Throws<ConflictException>(() => store.ApplyCloudHistory(key,
                    [unknown with { Text = "contradiction" }]));
                // Newer revision may have a missing body. Retain old known bytes
                // for rollback, but display new missing evidence and do not mark it read.
                store.ApplyCloudHistory(key, [verified with
                    { SourceUpdatedAt = verified.SourceUpdatedAt.AddMinutes(1), BodyComplete = false,
                        Text = "", FinalAssistantAnswer = false, FinalityKnown = false, BodyPreview = null }]);
                Require(store.ReadCloudHistoryEntries(key, ["final"]).Single().Entry.BodyComplete == false &&
                    !store.ReadCloudUnread(key).Contains(verifiedId), "Unavailable newer body does not masquerade as old full body.");
                store.MarkCloudRead(key, [verifiedId]);
                store.ApplyCloudHistory(key, [verified with { SourceUpdatedAt = verified.SourceUpdatedAt.AddMinutes(1), Text = "更新後全文" }]);
                Require(store.ReadCloudUnread(key).Contains(verifiedId), "A missing placeholder cannot clear the earlier unread receipt.");
            }
        }
        finally
        {
            foreach (var p in new[] { path, path + "-wal", path + "-shm" })
                if (File.Exists(p)) File.Delete(p);
        }
    }

    public static void HistoryPagesAndIsolation()
    {
        using var store = new ChatStore(":memory:");
        var key = Key("history");
        var catalog = store.UpsertCloudConversation(Meta("history"));
        store.UpsertCloudConversation(Meta("history", scope: "elsewhere"));
        var entries = new[] { Entry("m3", 3, "user"), Entry("m4", 4), Entry("m5", 5) };
        var first = store.ApplyCloudHistory(key, entries);
        Require(first == new CloudHistoryCacheReceipt(3, 0, 0), "Initial page should append exactly three.");
        Require(store.ApplyCloudHistory(key, entries) == new CloudHistoryCacheReceipt(0, 0, 3), "Same page is idempotent.");
        var recent = store.ReadCloudHistory(key, limit: 2);
        Require(recent.Messages.Select(m => m.Entry.SourceMessageId).SequenceEqual(["m4","m5"]) && recent.HasMoreCached,
            "Latest page must be chronological.");
        var anchor = recent.NextBeforeMessageId;
        var repaired = store.ApplyCloudHistory(key, [Entry("m1", 1), Entry("m2", 2), entries[0]]);
        Require(repaired.Added == 2 && repaired.Unchanged == 1, "Older page overlap remains unique.");
        store.ApplyCloudHistory(key, [Entry("m6", 6)]);
        var older = store.ReadCloudHistory(key, anchor, 2);
        Require(older.Messages.Select(m => m.Entry.SourceMessageId).SequenceEqual(["m2","m3"]),
            "Anchor survives new and old inserts.");
        Require(store.ReadCloudHistory(key, older.NextBeforeMessageId, 2).Messages.Single().Entry.SourceMessageId == "m1",
            "Oldest page reaches actual cached beginning.");
        Require(store.ReadCloudHistory(Key("history","elsewhere")).Messages.Length == 0, "History stays scoped.");
        Throws<KeyNotFoundException>(() => store.ReadCloudHistory(Key("history","elsewhere"), anchor));
        var edited = entries[1] with { Text = "改訂した本文", SourceUpdatedAt = Epoch.AddMinutes(8) };
        Require(store.ApplyCloudHistory(key,[edited]).Updated == 1, "A newer verified revision updates one entry.");
        Require(store.ApplyCloudHistory(key,[entries[1]]).Unchanged == 1, "An old page cannot replace the new edition.");
        Throws<ValidationException>(() => store.ApplyCloudHistory(key,[Entry("partial",7) with { FinalAssistantAnswer = false }]));
        Throws<ValidationException>(() => store.ApplyCloudHistory(key,[Entry("valid-first",7),Entry("partial",8) with { BodyComplete = false }]));
        Require(store.ReadCloudHistory(key,limit:50).Messages.Length == 6, "Incomplete page must not be partially inserted.");
        Throws<ConflictException>(() => store.ApplyCloudHistory(key,[Entry("valid-first",7),edited with { Text = "conflict" }]));
        Require(store.ReadCloudHistory(key,limit:50).Messages.Length == 6, "Conflicting page must roll back.");
        var newest = store.ListCloudConversations("chatgpt", "fixture-owner").Single();
        Require(newest.ThreadId == catalog.ThreadId && newest.Metadata.LatestMessageAt == Epoch.AddMinutes(6),
            "A body edit or backfill is not a new latest message.");
        Require(store.ReadMessages().Messages.Count == 0 && store.GetStatus().QueuedCount == 0,
            "External user and assistant messages must not enter Dot transport.");
    }

    public static void PersistedRangeAndUnread()
    {
        var path = Path.Combine(Path.GetTempPath(), "cloud-range-" + Guid.NewGuid().ToString("N") + ".db");
        var identity = Key("range");
        string unreadId;
        try
        {
            using (var store = new ChatStore(path))
            {
                store.UpsertCloudConversation(Meta("range") with { LatestMessageAt = Epoch.AddMinutes(3) });
                store.EnsureCloudObservation(identity);
                store.ApplyObservedCloudHistory(identity, [Entry("m3", 3)], true, "before-m3");
                store.ApplyObservedCloudHistory(identity, [Entry("m1", 1), Entry("m2", 2)], false, null);
                var range = store.ReadCloudSavedRange(identity)!;
                Require(range.Messages.Select(m => m.Entry.SourceMessageId).SequenceEqual(["m1", "m2", "m3"]) &&
                    range.PreviouslyExhausted && store.ReadCloudUnread(identity).Length == 0,
                    "Initial metadata baseline and older pages never create unread.");
                var incoming = new[] { Entry("m4", 4, "user"), Entry("m5", 5, order: 1) };
                store.ApplyObservedCloudHistory(identity, incoming, true, "before-m4");
                var latest = store.ReadCloudSavedRange(identity)!;
                Require(latest.Messages.Select(m => m.Entry.SourceMessageId).SequenceEqual(["m4", "m5"]) &&
                    latest.PreviousNextOlderCursor == "before-m4" && !latest.PreviouslyExhausted &&
                    store.ReadCloudHistory(identity).Messages.Length == 5, "New verified range leaves prior stored records intact.");
                unreadId = store.ReadCloudUnread(identity).Single();
                Require(unreadId == latest.Messages.Last().MessageId, "Only newly verified assistant answer is unread.");
                store.ApplyObservedCloudHistory(identity, incoming, true, "before-m4");
                Require(store.ReadCloudUnread(identity).SequenceEqual([unreadId]), "Identical current page does not duplicate unread.");
                // An inconsistent page must not advance the durable range or unread observation.
                Throws<ConflictException>(() => store.ApplyObservedCloudHistory(identity,
                    [Entry("m6", 6), incoming[1] with { Text = "conflict" }], true, null));
                Require(store.ReadCloudSavedRange(identity)!.PreviousNextOlderCursor == "before-m4" &&
                    store.ReadCloudUnread(identity).SequenceEqual([unreadId]), "Range and unread roll back atomically with cache.");
                var foreign = Key("range", "other");
                store.UpsertCloudConversation(Meta("range", scope: "other"));
                store.MarkCloudRead(foreign, [unreadId]);
                Require(store.ReadCloudUnread(identity).SequenceEqual([unreadId]), "Read gesture cannot cross account scope.");
            }
            using (var store = new ChatStore(path))
            {
                var saved = store.ReadCloudSavedRange(identity)!;
                Require(saved.Messages.Length == 2 && saved.PreviousNextOlderCursor == "before-m4" &&
                    store.ReadCloudUnread(identity).SequenceEqual([unreadId]),
                    "Former verified range, cursor and unread survive restart.");
                store.MarkCloudRead(identity, [unreadId]);
                store.ApplyObservedCloudHistory(identity,
                    [Entry("m5", 5, order: 1) with { Text = "edited", SourceUpdatedAt = Epoch.AddMinutes(7) }],
                    true, null);
                Require(store.ReadCloudUnread(identity).Length == 0, "Newer revision of a read answer is not a new answer.");
                store.ApplyObservedCloudHistory(identity, [Entry("m5b", 5, order: 2)], true, null);
                Require(store.ReadCloudUnread(identity).Length == 1, "Authoritative higher source order at same time is a new answer.");
            }
        }
        finally
        {
            foreach (var p in new[] { path, path + "-wal", path + "-shm" })
                if (File.Exists(p)) File.Delete(p);
        }
    }

    public static void UnreadOutsideRestoredWindow()
    {
        var path = Path.Combine(Path.GetTempPath(), "cloud-unread-window-" + Guid.NewGuid().ToString("N") + ".db");
        var identity = Key("unread-window");
        var meta = Meta("unread-window") with { LatestMessageAt = Epoch };
        string unreadId;
        try
        {
            using (var store = new ChatStore(path))
            {
                store.UpsertCloudConversation(meta);
                store.EnsureCloudObservation(identity);
                store.ApplyObservedCloudHistory(identity, [Entry("baseline", 0)], true, null);
                store.ApplyObservedCloudHistory(identity, [Entry("old-unread", 1)], true, "baseline-page");
                unreadId = store.ReadCloudUnread(identity).Single();
                // Newer user messages shift the unread outside the restored
                // 100-row saved range, but must never consume its receipt.
                var users = Enumerable.Range(2, 100).Select(i => Entry("user-" + i, i, "user")).ToArray();
                store.ApplyObservedCloudHistory(identity, users, true, "older-page");
                store.ApplyObservedCloudHistory(identity, [Entry("old-unread", 1), Entry("baseline", 0)], false, null);
                Require(store.ReadCloudSavedRange(identity)!.HasMoreCached &&
                    store.ReadCloudUnread(identity).SequenceEqual([unreadId]), "The durable unread and range are independent.");
                var other = Key("unobserved", "fixture-owner");
                store.UpsertCloudConversation(Meta("unobserved") with { LatestMessageAt = Epoch });
                store.EnsureCloudObservation(other);
                store.ApplyObservedCloudHistory(other, [Entry("foreign-unread", 2)], true, null);
            }
            using (var store = new ChatStore(path))
            {
                var reader = new AuthorizedReader("fixture-owner")
                {
                    Catalog = _ => Task.FromResult(new CloudConversationCatalogPage([meta], null)),
                    History = (key, cursor) => Task.FromResult(key == identity && cursor is null
                        ? new CloudReaderHistoryPage(key, null, Enumerable.Range(2, 100)
                            .Select(i => Entry("user-" + i, i, "user")).ToArray(), "older-page")
                        : key == identity && cursor == "older-page"
                            ? new CloudReaderHistoryPage(key, cursor, [Entry("old-unread", 1), Entry("baseline", 0)], null)
                            : throw new InvalidOperationException("Unexpected reader target."))
                };
                var sync = new CloudReadSession(store);
                var session = sync.AttachAuthorizedReader(reader);
                sync.EnumerateAsync(session, CancellationToken.None).GetAwaiter().GetResult();
                var before = sync.View();
                var thread = before.Catalog.Single();
                var outside = before.UnreadOutsideRange!.Single();
                Require(before.History.Length == 100 && !before.History.Any(m => m.MessageId == unreadId) &&
                    before.UnreadIds!.SequenceEqual([unreadId]) && outside == new CloudUnreadOutsideRange(
                        thread.ThreadId, 1, unreadId, Epoch.AddMinutes(1)),
                    "Only the exact observed unread position survives outside the restored window.");
                var projected = ConversationHistory.Project([], new HashSet<string>(), false, null,
                    before.Catalog, before.History, before.UnreadOutsideRange);
                Require(projected.Single().CloudUnreadOutsideRangeCount == 1 && projected.Single().Message is null,
                    "A summary count never invents a message row.");
                sync.MarkRead(session, [unreadId]);
                Require(store.ReadCloudUnread(identity).SequenceEqual([unreadId]), "Hidden unread cannot be marked read.");
                sync.RequestHistoryAsync(session, thread.ThreadId, null, CancellationToken.None).GetAwaiter().GetResult();
                var latest = sync.View();
                Require(latest.UnreadOutsideRange!.Single().OldestMessageId == unreadId &&
                    latest.States.Single().VerifiedRange && latest.States.Single().HasMoreOlder,
                    "Re-establish exact latest page, do not use the saved terminal as current authority.");
                sync.RequestHistoryAsync(session, thread.ThreadId, latest.History.First().MessageId, CancellationToken.None).GetAwaiter().GetResult();
                var loaded = sync.View();
                Require(loaded.UnreadOutsideRange!.Length == 0 && loaded.UnreadIds!.SequenceEqual([unreadId]) &&
                    loaded.History.Any(message => message.MessageId == unreadId),
                    "The exact older provider page moves the same unread into the visible window without consuming it.");
                sync.MarkRead(session, [unreadId]);
                Require(sync.View().UnreadIds!.Length == 0 && sync.View().UnreadOutsideRange!.Length == 0,
                    "Only the now-visible verified record can be read.");
                sync.Detach(session);
                Require(sync.View().UnreadOutsideRange is null && sync.View().UnreadIds is null,
                    "Authorization loss hides all unread positions.");
            }
        }
        finally
        {
            foreach (var file in new[] { path, path + "-wal", path + "-shm" })
                if (File.Exists(file)) File.Delete(file);
        }
    }

    public static void UnknownObservationDoesNotReplayHistory()
    {
        using var store = new ChatStore(":memory:");
        var identity = Key("unknown");
        store.UpsertCloudConversation(Meta("unknown") with { LatestMessageAt = null, LatestExcerpt = null });
        store.EnsureCloudObservation(identity);
        store.ApplyObservedCloudHistory(identity, [Entry("first-observed", 4)], true, "earlier");
        Require(store.ReadCloudUnread(identity).Length == 0, "Unknown initial timestamp establishes baseline without replaying history.");
        store.ApplyObservedCloudHistory(identity, [Entry("earlier", 1)], false, null);
        Require(store.ReadCloudUnread(identity).Length == 0, "Backfill older than observation is never new.");
        store.ApplyObservedCloudHistory(identity, [Entry("after", 5)], true, null);
        Require(store.ReadCloudUnread(identity).Length == 1, "Subsequent verified latest answer is new.");
    }

    private sealed class Reader(params CloudConversationCatalogPage[] pages) : ICloudConversationCatalogReader
    {
        public string Provider => "chatgpt";
        public string AccountScope => "fixture-owner";
        public int Calls { get; private set; }
        public Task<CloudConversationCatalogPage> ReadPageAsync(string? cursor, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (Calls > 0 && cursor != pages[Calls - 1].NextCursor)
                throw new InvalidOperationException("Cursor mismatch.");
            return Task.FromResult(pages[Calls++]);
        }
    }

    public static void IndependentProjectNameEvidence()
    {
        var path = Path.Combine(Path.GetTempPath(), "cloud-project-evidence-" + Guid.NewGuid().ToString("N") + ".db");
        var first = Meta("p-first");
        var peer = Meta("p-peer", "work");
        string id;
        try
        {
            using (var store = new ChatStore(path))
            {
                id = store.UpsertCloudConversation(first).ThreadId;
                store.UpsertCloudConversation(peer);
                store.UpsertCloudConversation(Meta("p-foreign", scope: "other") with
                    { ProjectName = "別アカウントのプロジェクト", ProjectNameUpdatedAt = Epoch.AddMinutes(1) });
                var reader = new AuthorizedReader("fixture-owner")
                    { Catalog = _ => Task.FromResult(new CloudConversationCatalogPage([first, peer], null)) };
                var sync = new CloudReadSession(store);
                var session = sync.AttachAuthorizedReader(reader);
                sync.EnumerateAsync(session, CancellationToken.None).GetAwaiter().GetResult();
                reader.Catalog = _ => Task.FromResult(new CloudConversationCatalogPage([first with
                    { ProjectName = "名称変更後", ProjectNameUpdatedAt = Epoch.AddMinutes(1) }], null));
                sync.RefreshRecentAsync(session, CancellationToken.None).GetAwaiter().GetResult();
                Require(sync.View().Catalog.All(t => t.Metadata.ProjectName == "名称変更後" &&
                        t.Metadata.SourceUpdatedAt == Epoch && t.Metadata.LatestMessageAt == Epoch) &&
                    sync.View().PendingRefreshCount == 0,
                    "An independent project name revision propagates to observed peers without moving either conversation or triggering a body refresh.");
                Require(store.ListCloudConversations("chatgpt", "other").Single().Metadata.ProjectName == "別アカウントのプロジェクト",
                    "Project evidence is isolated by the verified account scope.");
                Require(store.UpsertCloudConversation(first with { ProjectName = "旧名" }).Metadata.ProjectName == "名称変更後" &&
                    store.UpsertCloudConversation(first with { ProjectName = "古い版", ProjectNameUpdatedAt = Epoch }).Metadata.ProjectName == "名称変更後",
                    "Unversioned and earlier project names cannot undo the independent evidence.");
                Throws<ConflictException>(() => store.UpsertCloudConversation(first with
                    { ProjectName = "矛盾", ProjectNameUpdatedAt = Epoch.AddMinutes(1) }));
                store.UpsertCloudConversation(first with { ProjectId = "new-project", ProjectName = "別プロジェクト",
                    SourceUpdatedAt = Epoch.AddMinutes(2) });
                var moved = store.UpsertCloudConversation(first with
                    { ProjectName = "旧所属の改名", ProjectNameUpdatedAt = Epoch.AddMinutes(3) });
                Require(moved.ThreadId == id && moved.Metadata.ProjectId == "new-project" &&
                    moved.Metadata.ProjectName == "別プロジェクト" && moved.Metadata.LatestMessageAt == Epoch,
                    "Independent project rename cannot revert a newer conversation move.");
                Require(store.ListCloudConversations("chatgpt", "fixture-owner").Single(t => t.Metadata.Identity == peer.Identity)
                    .Metadata.ProjectName == "旧所属の改名", "The renamed old project still updates the peer that belongs to it.");
                store.UpsertCloudConversation(peer with { ProjectKnown = true, ProjectId = null, ProjectName = null,
                    SourceUpdatedAt = Epoch.AddMinutes(4) });
            }
            using (var store = new ChatStore(path))
            {
                var rows = store.ListCloudConversations("chatgpt", "fixture-owner");
                Require(rows.Single(t => t.ThreadId == id).Metadata.ProjectName == "別プロジェクト" &&
                    rows.Single(t => t.Metadata.Identity == peer.Identity).Metadata is
                        { ProjectKnown: true, ProjectId: null, ProjectName: null, ProjectNameUpdatedAt: null },
                    "Project membership and evidence remain correct after close/reopen.");
                var reopened = store.UpsertCloudConversation(peer with { SourceUpdatedAt = Epoch.AddMinutes(5), ProjectName = null });
                Require(reopened.Metadata.ProjectName == "旧所属の改名" && reopened.Metadata.ProjectNameUpdatedAt == Epoch.AddMinutes(3),
                    "Authorized membership can reuse independently observed name evidence after restart.");
            }
        }
        finally
        {
            foreach (var file in new[] { path, path + "-wal", path + "-shm" })
                if (File.Exists(file)) File.Delete(file);
        }
    }

    public static void CatalogPagination()
    {
        using var store = new ChatStore(":memory:");
        var first = Meta("first");
        var second = Meta("second", "work") with { Title = null };
        var sync = new CloudConversationCatalogSync(store);
        var reader = new Reader(new([first], "continue-a"), new([], "continue-b"),
            new([first, second], null));
        var result = sync.EnumerateAsync(reader, CancellationToken.None).GetAwaiter().GetResult();
        Require(result == new CloudConversationCatalogReceipt(3,3,2,true,1,2,2,1), "Empty and overlapping pages still enumerate to end.");
        var saved = store.ListCloudConversations("chatgpt", "fixture-owner");
        Require(saved.Length == 2, "A repeated page cannot create duplicate threads.");
        Throws<ValidationException>(() => sync.EnumerateAsync(new Reader(
            new([Meta("valid")], "repeat"), new([Meta("not-applied")], "repeat")),
            CancellationToken.None).GetAwaiter().GetResult());
        Require(store.ListCloudConversations("chatgpt", "fixture-owner").Length == 3,
            "Invalid continuation stops before the repeated page is applied.");
        Throws<ValidationException>(() => sync.EnumerateAsync(new Reader(
            new CloudConversationCatalogPage([Meta("same-scope"), Meta("wrong-scope", scope:"other")], null)),
            CancellationToken.None).GetAwaiter().GetResult());
        Require(store.ListCloudConversations("chatgpt", "fixture-owner").Length == 3 &&
            store.ListCloudConversations("chatgpt", "other").Length == 0, "Foreign scope must reject the whole page.");
    }

    public static void CatalogMetadataAndDisplayExcerpt()
    {
        using var store = new ChatStore(":memory:");
        var sync = new CloudConversationCatalogSync(store);
        var first = Meta("multiline") with { LatestExcerpt = "案A\n案B" };
        var unresolved = Meta("unresolved") with
        {
            Title = "不正\nタイトル", ProjectKnown = true, ProjectId = " ", ProjectName = "不明",
            LatestMessageAt = null, LatestExcerpt = "日時不明"
        };
        var later = Meta("later");
        var result = sync.EnumerateAsync(new Reader(
            new([first, unresolved], "next"), new([later], null)),
            CancellationToken.None).GetAwaiter().GetResult();
        Require(result.EnumerationComplete && result.DistinctConversations == 3 &&
            result.TitlesKnown == 2 && result.LatestMessageTimesKnown == 2 &&
            result.ProjectsKnown == 2 && result.MetadataComplete == 2 && result.MetadataPending == 1,
            "Enumeration coverage and metadata resolution are separate.");
        var saved = store.ListCloudConversations("chatgpt", "fixture-owner");
        var firstThread = saved.Single(x => x.Metadata.Identity.ConversationId == "multiline");
        var incomplete = saved.Single(x => x.Metadata.Identity.ConversationId == "unresolved");
        Require(firstThread.Metadata.LatestExcerpt == "案A" &&
            incomplete.Metadata.Title is null && !incomplete.Metadata.ProjectKnown &&
            incomplete.Metadata.LatestMessageAt is null,
            "Multiline preview is bounded and unavailable metadata is explicit.");
        Require(saved.Any(x => x.Metadata.Identity.ConversationId == "later"), "Following pages still register.");
        store.ApplyCloudHistory(first.Identity, [Entry("original",0) with { Text = "案A\n案B" }]);
        Require(store.ReadCloudHistory(first.Identity).Messages.Single().Entry.Text == "案A\n案B",
            "Display normalization never alters history bodies.");
        var finished = sync.EnumerateAsync(new Reader(new CloudConversationCatalogPage([
            unresolved with
            {
                Title = "解決", ProjectKnown = true, ProjectId = null, ProjectName = null,
                LatestMessageAt = Epoch.AddMinutes(1), LatestExcerpt = "新しい発言",
                SourceUpdatedAt = Epoch.AddMinutes(1)
            }, first with { Title = null, ProjectKnown = false, ProjectId = null, ProjectName = null,
                SourceUpdatedAt = Epoch.AddMinutes(1) }, later], null)),
            CancellationToken.None).GetAwaiter().GetResult();
        Require(finished.MetadataComplete == 2 && finished.MetadataPending == 1,
            "Later metadata pages can resolve missing values while retaining a marked title from an older version.");
        var reopened = store.ListCloudConversations("chatgpt", "fixture-owner");
        var retained = reopened.Single(x => x.Metadata.Identity.ConversationId == "multiline");
        Require(retained.Metadata.Title == first.Title && retained.Metadata.TitleUnverified &&
            retained.ThreadId == firstThread.ThreadId && retained.Metadata.ProjectKnown,
            "Missing newer title must retain the prior title, mark it unverified and preserve verified project information.");
        var resolved = reopened.Single(x => x.Metadata.Identity.ConversationId == "unresolved");
        Require(resolved.Metadata is { Title: "解決", TitleUnverified: false } &&
            resolved.ThreadId == incomplete.ThreadId,
            "Metadata resolution must keep the discovered identity.");
        var reconciled = sync.EnumerateAsync(new Reader(new CloudConversationCatalogPage([
            retained.Metadata with { TitleSourceUpdatedAt = null },
            resolved.Metadata, later], null)), CancellationToken.None).GetAwaiter().GetResult();
        Require(reconciled.MetadataComplete == 3 && reconciled.MetadataPending == 0 &&
            !store.ListCloudConversations("chatgpt", "fixture-owner").Single(x =>
                x.Metadata.Identity.ConversationId == "multiline").Metadata.TitleUnverified,
            "An exact title observation clears the provisional mark.");
    }

    private sealed class AuthorizedReader(string scope) : IAuthorizedCloudReader
    {
        public string Provider => "chatgpt";
        public string AccountScope => scope;
        public Func<string?, Task<CloudConversationCatalogPage>> Catalog { get; set; } =
            _ => Task.FromResult(new CloudConversationCatalogPage([], null));
        public Func<CloudConversationIdentity, string?, Task<CloudReaderHistoryPage>> History { get; set; } =
            (id, cursor) => Task.FromResult(new CloudReaderHistoryPage(id, cursor, [], null));
        public Task<CloudConversationCatalogPage> ReadPageAsync(string? cursor, CancellationToken ct) => Catalog(cursor);
        public Task<CloudReaderHistoryPage> ReadHistoryAsync(CloudConversationIdentity id, string? cursor,
            CancellationToken ct) => History(id, cursor);
    }

    public static void AuthorizedReadSession()
    {
        using var store = new ChatStore(":memory:");
        var cachedMeta = Meta("cached") with { LatestMessageAt = null, LatestExcerpt = null };
        var existing = store.UpsertCloudConversation(cachedMeta);
        store.EnsureCloudObservation(existing.Metadata.Identity);
        store.ApplyCloudHistory(existing.Metadata.Identity, [Entry("existing", 1)]);
        var hidden = store.UpsertCloudConversation(Meta("not-observed"));
        var reader = new AuthorizedReader("fixture-owner");
        var sync = new CloudReadSession(store);
        var session = sync.AttachAuthorizedReader(reader);
        Require(sync.View().Catalog.Length == 0, "An account label alone cannot expose stored content.");
        reader.Catalog = cursor => Task.FromResult(cursor is null
            ? new CloudConversationCatalogPage([cachedMeta], "empty")
            : cursor == "empty" ? new([], "end") : new([Meta("new", "work")], null));
        sync.EnumerateAsync(session, CancellationToken.None).GetAwaiter().GetResult();
        var first = sync.View();
        Require(first.SessionId == session && first.CatalogComplete && first.Catalog.Length == 2 &&
            first.History.Length == 0 && first.Catalog.All(t => t.ThreadId != hidden.ThreadId),
            "Expose only observed catalog identities; no history sweep.");
        Throws<KeyNotFoundException>(() => sync.RequestHistoryAsync(session, hidden.ThreadId, null,
            CancellationToken.None).GetAwaiter().GetResult());
        reader.History = (id, cursor) => Task.FromResult(cursor switch
        {
            null => new CloudReaderHistoryPage(id, null, [Entry("r3", 3)], "older"),
            "older" => new(id, cursor, [], "after-empty"),
            "after-empty" => new(id, cursor, [Entry("r0", 0), Entry("existing", 1)], null),
            _ => throw new InvalidOperationException()
        });
        var thread = first.Catalog.Single(t => t.ThreadId == existing.ThreadId);
        sync.RequestHistoryAsync(session, thread.ThreadId, null, CancellationToken.None).GetAwaiter().GetResult();
        var newest = sync.View();
        Require(newest.History.Select(m => m.Entry.SourceMessageId).SequenceEqual(["r3"]) &&
            newest.States.Single().HasMoreOlder && newest.States.Single().VerifiedRange,
            "Selection replaces the provisional cache with the current verified page.");
        Throws<ValidationException>(() => sync.RequestHistoryAsync(session, thread.ThreadId, "false-anchor",
            CancellationToken.None).GetAwaiter().GetResult());
        sync.RequestHistoryAsync(session, thread.ThreadId, newest.History.First().MessageId,
            CancellationToken.None).GetAwaiter().GetResult();
        var older = sync.View();
        Require(older.History.Select(m => m.Entry.SourceMessageId).SequenceEqual(["r0", "existing", "r3"]) &&
            !older.States.Single().HasMoreOlder, "Empty remote page follows real cursor and overlap deduplicates.");
        reader.History = (id, cursor) => Task.FromResult(new CloudReaderHistoryPage(Key("wrong"), cursor,
            [Entry("wrong", 5)], null));
        sync.RequestHistoryAsync(session, thread.ThreadId, null, CancellationToken.None).GetAwaiter().GetResult();
        Require(sync.View().History.Length == 3 && sync.View().States.Single().Notice is not null,
            "Mismatched reply does not enter cache or falsely complete the request.");
        reader.History = (id, cursor) => Task.FromException<CloudReaderHistoryPage>(new UnauthorizedAccessException());
        sync.RequestHistoryAsync(session, thread.ThreadId, null, CancellationToken.None).GetAwaiter().GetResult();
        Require(sync.View().SessionId is null && sync.View().History.Length == 0, "Revocation clears projection immediately.");
        Require(store.ReadCloudHistory(existing.Metadata.Identity).Messages.Length == 3 &&
            store.ReadMessages().Messages.Count == 0 && store.GetStatus().QueuedCount == 0,
            "Revocation retains only scoped durable cache and never touches Dot.");
    }

    public static void CatalogResumeAndAuthorizedRescan()
    {
        using var store = new ChatStore(":memory:");
        var reader = new AuthorizedReader("fixture-owner");
        var sync = new CloudReadSession(store);
        var session = sync.AttachAuthorizedReader(reader);
        var calls = new List<string?>();
        var transient = true;
        reader.Catalog = cursor =>
        {
            calls.Add(cursor);
            if (cursor == "p2" && transient) throw new IOException("temporary list failure");
            return Task.FromResult(cursor switch
            {
                null => new CloudConversationCatalogPage([Meta("a")], "p2"),
                "p2" => new CloudConversationCatalogPage([], "p3"),
                "p3" => new CloudConversationCatalogPage([Meta("b")], null),
                _ => throw new InvalidOperationException("Unexpected cursor.")
            });
        };
        sync.EnumerateAsync(session, CancellationToken.None).GetAwaiter().GetResult();
        var partial = sync.View();
        var a = partial.Catalog.Single();
        Require(!partial.CatalogComplete && partial.CatalogNotice?.Contains("取得位置") == true &&
            calls.SequenceEqual(new string?[] { null, "p2" }),
            "Transient failure preserves confirmed partial coverage and its exact boundary.");
        transient = false;
        sync.EnumerateAsync(session, CancellationToken.None).GetAwaiter().GetResult();
        Require(sync.View().CatalogComplete &&
            calls.SequenceEqual(new string?[] { null, "p2", "p2", "p3" }) &&
            sync.View().Catalog.Length == 2 && sync.View().Catalog.Any(t => t.ThreadId == a.ThreadId),
            "Resume follows exact provider cursor through an empty page and retains identities.");

        // The authorized provider may now know a full enumeration is
        // required. A recent page is not the scope's terminal proof.
        reader.Catalog = _ => Task.FromResult(new CloudConversationCatalogPage([Meta("a")], null, RequiresFullRescan: true));
        sync.RefreshRecentAsync(session, CancellationToken.None).GetAwaiter().GetResult();
        Require(!sync.View().CatalogComplete && sync.View().RecentScanState == "full_rescan_requested" &&
            sync.View().Catalog.Length == 2, "Rescan request retains the observed catalog without claiming enumeration complete.");
        reader.Catalog = cursor => Task.FromResult(cursor is null
            ? new CloudConversationCatalogPage([Meta("a"), Meta("c")], "end")
            : new CloudConversationCatalogPage([], null));
        sync.EnumerateAsync(session, CancellationToken.None).GetAwaiter().GetResult();
        Require(sync.View().CatalogComplete && sync.View().Catalog.Length == 2 &&
            sync.View().Catalog.Any(t => t.ThreadId == a.ThreadId) &&
            sync.View().Catalog.All(t => t.Metadata.Identity.ConversationId != "b") &&
            store.ListCloudConversations("chatgpt", "fixture-owner").Length == 3,
            "Only a completed full rescan changes the visible set; durable identities and ordinary behavior remain.");

        var loop = true;
        reader.Catalog = cursor => Task.FromResult(cursor is null ? new CloudConversationCatalogPage([Meta("a")], "loop") :
            loop ? new CloudConversationCatalogPage([], "loop") : new CloudConversationCatalogPage([], null));
        sync.EnumerateAsync(session, CancellationToken.None).GetAwaiter().GetResult();
        Require(!sync.View().CatalogComplete && sync.View().Catalog.Length == 2 &&
            sync.View().CatalogNotice?.Contains("先頭") == true,
            "Invalid cyclic cursor resets traversal, not the previously observed rows.");
        loop = false;
        sync.EnumerateAsync(session, CancellationToken.None).GetAwaiter().GetResult();
        Require(sync.View().CatalogComplete && sync.View().Catalog.Single().ThreadId == a.ThreadId,
            "A fresh terminal scan recovers without replacing a stable identity.");
    }

    public static void DisjointCacheDoesNotFakeContinuity()
    {
        using var store = new ChatStore(":memory:");
        var gapMeta = Meta("gap") with { LatestMessageAt = null, LatestExcerpt = null };
        var cached = store.UpsertCloudConversation(gapMeta);
        store.EnsureCloudObservation(cached.Metadata.Identity);
        store.ApplyCloudHistory(cached.Metadata.Identity, [Entry("m1", 1), Entry("m2", 2), Entry("m3", 3)]);
        var reader = new AuthorizedReader("fixture-owner")
        {
            Catalog = _ => Task.FromResult(new CloudConversationCatalogPage([gapMeta], null))
        };
        var sync = new CloudReadSession(store);
        var session = sync.AttachAuthorizedReader(reader);
        sync.EnumerateAsync(session, CancellationToken.None).GetAwaiter().GetResult();
        var tcs = new TaskCompletionSource<CloudReaderHistoryPage>(TaskCreationOptions.RunContinuationsAsynchronously);
        reader.History = (_, _) => tcs.Task;
        var first = sync.RequestHistoryAsync(session, cached.ThreadId, null, CancellationToken.None);
        var preview = sync.View();
        Require(preview.History.Length == 3 && preview.States.Single() is
            { Loading: true, VerifiedRange: false } && preview.States.Single().Notice is not null,
            "Saved history before read is explicitly provisional, not a verified current range.");
        tcs.SetResult(new(cached.Metadata.Identity, null, [Entry("m9", 9), Entry("m10", 10)], "C1"));
        first.GetAwaiter().GetResult();
        var newest = sync.View();
        Require(newest.History.Select(m => m.Entry.SourceMessageId).SequenceEqual(["m9", "m10"]) &&
            newest.States.Single() is { VerifiedRange: true, HasMoreOlder: true },
            "Disjoint old cache must not be projected as adjacent to the current page.");
        Throws<ValidationException>(() => sync.RequestHistoryAsync(session, cached.ThreadId,
            preview.History.First().MessageId, CancellationToken.None).GetAwaiter().GetResult());
        reader.History = (id, cursor) => Task.FromResult(new CloudReaderHistoryPage(id, cursor,
            [Entry("m7", 7), Entry("m8", 8)], "C2"));
        sync.RequestHistoryAsync(session, cached.ThreadId, newest.History.First().MessageId, CancellationToken.None)
            .GetAwaiter().GetResult();
        var older = sync.View();
        Require(older.History.Select(m => m.Entry.SourceMessageId).SequenceEqual(["m7", "m8", "m9", "m10"]),
            "Older paging inserts before the actual provider boundary, not inside a disjoint window.");
        reader.History = (id, cursor) => Task.FromResult(new CloudReaderHistoryPage(id, cursor,
            [Entry("late-between", 9, order: 1)], null));
        sync.RequestHistoryAsync(session, cached.ThreadId, older.History.First().MessageId, CancellationToken.None)
            .GetAwaiter().GetResult();
        Require(sync.View().History.Length == 4 && sync.View().States.Single().HasMoreOlder &&
            sync.View().States.Single().Notice is not null, "An unexpected newer row cannot falsely end older paging.");
        reader.History = (id, cursor) => Task.FromResult(new CloudReaderHistoryPage(id, cursor,
            [Entry("m3", 3), Entry("m4", 4), Entry("m5", 5), Entry("m6", 6)], "C3"));
        sync.RequestHistoryAsync(session, cached.ThreadId, older.History.First().MessageId, CancellationToken.None)
            .GetAwaiter().GetResult();
        Require(sync.View().History.First().Entry.SourceMessageId == "m3" &&
            store.ReadCloudHistory(cached.Metadata.Identity).Messages.Any(m => m.Entry.SourceMessageId == "m1"),
            "Only observed overlap is displayed; saved but unverified earlier IDs remain cached.");
    }

    public static void OlderPageTimestampTies()
    {
        // The authenticated cursor defines the page chain; an opaque source
        // ID is only a presentation tiebreaker, never proof of chronology.
        foreach (var id in new[] { "a", "z" })
        {
            using var store = new ChatStore(":memory:");
            var meta = Meta("tie") with { LatestMessageAt = null, LatestExcerpt = null };
            var reader = new AuthorizedReader("fixture-owner")
            {
                Catalog = _ => Task.FromResult(new CloudConversationCatalogPage([meta], null)),
                History = (key, cursor) => Task.FromResult(new CloudReaderHistoryPage(key, cursor,
                    cursor is null ? [Entry("b", 3)] : [Entry(id, 3)], cursor is null ? "older" : null))
            };
            var sync = new CloudReadSession(store);
            var session = sync.AttachAuthorizedReader(reader);
            sync.EnumerateAsync(session, CancellationToken.None).GetAwaiter().GetResult();
            var thread = sync.View().Catalog.Single();
            sync.RequestHistoryAsync(session, thread.ThreadId, null, CancellationToken.None).GetAwaiter().GetResult();
            var before = sync.View();
            var observation = store.ReadCloudObservation(meta.Identity);
            sync.RequestHistoryAsync(session, thread.ThreadId, before.History.Single().MessageId, CancellationToken.None)
                .GetAwaiter().GetResult();
            var after = sync.View();
            Require(after.History.Select(m => m.Entry.SourceMessageId).ToHashSet().SetEquals(["b", id]) &&
                after.States.Single() is { VerifiedRange: true, HasMoreOlder: false, Notice: null },
                "Exact older cursor with an unordered timestamp tie must accept either opaque ID: " + id);
            Require(store.ReadCloudObservation(meta.Identity) == observation &&
                store.ReadCloudUnread(meta.Identity).Length == 0, "Older timestamp tie cannot advance latest observation or unread.");
        }

        foreach (var (entry, next, accept) in new (CloudHistoryEntry, string?, bool)[]
        {
            (Entry("a", 4), null, false),
            (Entry("a", 3, order: 6), null, false),
            (Entry("a", 3, order: 5), null, false),
            (Entry("z", 3, order: 4), null, true),
            (Entry("z", 3), null, true),
            (Entry("a", 3), "older", false)
        })
        {
            using var store = new ChatStore(":memory:");
            var meta = Meta("tie-known") with { LatestMessageAt = null, LatestExcerpt = null };
            var reader = new AuthorizedReader("fixture-owner")
            {
                Catalog = _ => Task.FromResult(new CloudConversationCatalogPage([meta], null)),
                History = (key, cursor) => Task.FromResult(new CloudReaderHistoryPage(key, cursor,
                    cursor is null ? [Entry("b", 3), Entry("c", 3, order: 5)] : [entry],
                    cursor is null ? "older" : next))
            };
            var sync = new CloudReadSession(store);
            var session = sync.AttachAuthorizedReader(reader);
            sync.EnumerateAsync(session, CancellationToken.None).GetAwaiter().GetResult();
            var thread = sync.View().Catalog.Single();
            sync.RequestHistoryAsync(session, thread.ThreadId, null, CancellationToken.None).GetAwaiter().GetResult();
            var before = sync.View();
            var observation = store.ReadCloudObservation(meta.Identity);
            sync.RequestHistoryAsync(session, thread.ThreadId, before.History.First().MessageId, CancellationToken.None)
                .GetAwaiter().GetResult();
            var after = sync.View();
            Require(after.History.Length == (accept ? 3 : 2) &&
                after.States.Single().HasMoreOlder != accept &&
                (after.States.Single().Notice is null) == accept,
                "Explicit time/order contradiction or cyclic cursor must be rejected; incomparable ties follow the exact cursor.");
            Require(store.ReadCloudObservation(meta.Identity) == observation &&
                store.ReadCloudUnread(meta.Identity).Length == 0, "Older page must preserve the latest observation and unread.");
            Require(store.ReadCloudSavedRange(meta.Identity)!.PreviouslyExhausted == accept,
                "Only an accepted terminal page changes the persisted terminal.");
        }
    }

    public static void LateCloudReadAfterScopeChange()
    {
        using var store = new ChatStore(":memory:");
        var sync = new CloudReadSession(store);
        var oldReader = new AuthorizedReader("fixture-owner");
        var pending = new TaskCompletionSource<CloudConversationCatalogPage>(TaskCreationOptions.RunContinuationsAsynchronously);
        oldReader.Catalog = _ => pending.Task;
        var old = sync.AttachAuthorizedReader(oldReader);
        var task = sync.EnumerateAsync(old, CancellationToken.None);
        Require(sync.View().CatalogRunning, "Catalog running is shown while the provider awaits.");
        var current = sync.AttachAuthorizedReader(new AuthorizedReader("other"));
        pending.SetResult(new([Meta("stale")], null));
        task.GetAwaiter().GetResult();
        Require(sync.View().SessionId == current && sync.View().Catalog.Length == 0 &&
            store.ListCloudConversations("chatgpt", "fixture-owner").Length == 0,
            "Late catalog response must not change cache after scope change.");
        Throws<UnauthorizedAccessException>(() => sync.EnumerateAsync(old, CancellationToken.None).GetAwaiter().GetResult());
        sync.Detach(old);
        Require(sync.View().SessionId == current, "Stale disconnect cannot revoke new session.");
    }

    public static void CloudReaderMailboxContract()
    {
        using var store = new ChatStore(":memory:");
        using var mailbox = new CloudReaderMailbox("chatgpt", "fixture-owner");
        var coordinator = new CloudReadSession(store);
        var session = coordinator.AttachAuthorizedReader(mailbox);
        var enumeration = coordinator.EnumerateAsync(session, CancellationToken.None);
        var first = mailbox.PendingOperations().Single();
        Require(first.Kind == "catalog" && first.Identity is null && first.Cursor is null && first.CatalogMetadataVersion == 1 && first.TitleMatchVersion == 1,
            "Catalog request is bound to the reader without history details.");
        var foreign = new CloudReaderOutcome(first, "available",
            new([Meta("other", scope: "foreign")], null), null);
        Throws<ValidationException>(() => mailbox.Complete(foreign));
        Throws<ValidationException>(() => mailbox.Complete(new(first with { AccountScope = "other" },
            "available", new([], null), null)));
        Throws<ValidationException>(() => mailbox.Complete(new(first, "available", new([], null, RequiresFullRescan: true), null)));
        var row = Meta("mailbox");
        var nameMatch = row with { TitleSourceUpdatedAt = row.SourceUpdatedAt.AddSeconds(5),
            TitleVerifiedForListUpdatedAt = row.SourceUpdatedAt };
        Throws<ValidationException>(() => mailbox.Complete(new(first, "available",
            new([nameMatch with { TitleVerifiedForListUpdatedAt = row.SourceUpdatedAt.AddSeconds(1) }], null), null)));
        Throws<ValidationException>(() => mailbox.Complete(new(first, "available",
            new([nameMatch with { TitleSourceUpdatedAt = row.SourceUpdatedAt.AddSeconds(-1) }], null), null)));
        Throws<ValidationException>(() => mailbox.Complete(new(first with { TitleMatchVersion = null }, "available",
            new([nameMatch], null), null)));
        var response = new CloudReaderOutcome(first, "available", new([nameMatch], null), null);
        Require(mailbox.Complete(response) && !mailbox.Complete(response with
            { Catalog = new([nameMatch], null) }), "Exact duplicate response completes once.");
        Throws<ConflictException>(() => mailbox.Complete(response with { Catalog = new([Meta("conflict")], null) }));
        enumeration.GetAwaiter().GetResult();
        var thread = coordinator.View().Catalog.Single();
        Require(!thread.Metadata.TitleUnverified && thread.Metadata.TitleVersionUnverified &&
            thread.Metadata.TitleVerifiedForListUpdatedAt == row.SourceUpdatedAt,
            "Independent name evidence survives the authorized reader boundary without rewriting timestamps.");
        var history = coordinator.RequestHistoryAsync(session, thread.ThreadId, null, CancellationToken.None);
        var requested = mailbox.PendingOperations().Single();
        Require(requested.Kind == "history" && requested.Identity == thread.Metadata.Identity &&
            requested.Cursor is null && requested.HistoryEvidenceVersion == 2 && requested.HistoryGapVersion == 1,
            "History operation is exactly scoped and announces evidence capability.");
        Throws<ValidationException>(() => mailbox.Complete(new(requested, "available", null,
            new(Key("another"), null, [Entry("wrong", 0)], null))));
        mailbox.Complete(new(requested, "available", null,
            new(thread.Metadata.Identity, null, [Entry("result", 1)], null)));
        history.GetAwaiter().GetResult();
        Require(coordinator.View().History.Single().Entry.SourceMessageId == "result",
            "Mailbox-backed reader connects through the real coordinator and cache.");
        using var cts = new CancellationTokenSource();
        var cancelled = mailbox.ReadPageAsync(null, cts.Token);
        var abandoned = mailbox.PendingOperations().Single();
        cts.Cancel();
        Throws<OperationCanceledException>(() => cancelled.GetAwaiter().GetResult());
        Throws<KeyNotFoundException>(() => mailbox.Complete(new(abandoned, "available", new([], null), null)));
        var inFlight = coordinator.EnumerateAsync(session, CancellationToken.None);
        mailbox.Dispose();
        inFlight.GetAwaiter().GetResult();
        Require(coordinator.View().SessionId is null && coordinator.View().History.Length == 0,
            "Connection revocation with an in-flight request hides the old authorization.");
    }

    private sealed class ReaderClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = Epoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }
    public static void CloudSyncStatusPresentation()
    {
        var view = new CloudReadView(Guid.NewGuid(), "chatgpt", "fixture-owner", true, false, null,
            [new("t", Meta("one") with { Title = null, LatestMessageAt = null, LatestExcerpt = null })], [], []);
        var initial = CloudSyncStatus.FromView(view);
        Require(initial.NeedsAttention && initial.Summary == "Chat／Work\n一覧同期中" &&
            initial.Details.Contains("会話名未取得\n1 件"), "Initial progress is visible without expanding details.");
        var failedView = view with { CatalogRunning = false, CatalogReadFailed = true };
        var interrupted = CloudSyncStatus.FromView(failedView);
        Require(interrupted.NeedsAttention && interrupted.Summary.Contains("失敗\n再試行待ち") &&
            interrupted.Phase != initial.Phase, "Failure must not appear to be running or complete.");
        Require(CloudReaderGateway.ScanDelay(failedView, 1) == TimeSpan.FromMinutes(1) &&
            CloudReaderGateway.ScanDelay(failedView, 5) == TimeSpan.FromMinutes(10),
            "A failed scan retries with bounded backoff starting at one minute.");
        var continued = CloudSyncStatus.FromView(view with { CatalogRunning = false });
        Require(continued.Summary.Contains("続行待ち") && !continued.Summary.Contains("失敗"),
            "A bounded continuation is not a failure.");
        var updating = CloudSyncStatus.FromView(view with { CatalogComplete = true, PendingRefreshCount = 3,
            States = [new("t", true, true, null)] });
        Require(updating.Summary.Contains("更新確認中") && updating.Summary.Contains("履歴取得中 1 件") &&
            updating.Summary.Contains("履歴未照合 3 件"), "Catalog and history operations remain independent.");
        var complete = view with { CatalogRunning = false, CatalogComplete = true };
        Require(CloudReaderGateway.ScanDelay(view with { CatalogRunning = false }, 0) == TimeSpan.Zero &&
            CloudReaderGateway.ScanDelay(complete, 0) == TimeSpan.FromMinutes(5),
            "A bounded successful initial pass resumes promptly; normal recent scans do not spin.");
        Require(CloudSyncStatus.FromView(complete).NeedsAttention &&
            CloudSyncStatus.FromView(complete).Summary.Contains("会話名未取得\n1 件") &&
            !CloudSyncStatus.FromView(complete).Summary.Contains("取得済"),
            "Completed enumeration still displays unresolved titles, not a cumulative count.");
        var quiet = complete with { Catalog = [new("t", Meta("one"))] };
        var idle = CloudSyncStatus.FromView(quiet);
        Require(!idle.NeedsAttention && idle.Summary.Length == 0 && idle.Details.Contains("一覧取得完了") &&
            !idle.Details.Contains("取得済") && !idle.Details.Contains("0 件"),
            "A quiet completed reader hides the compact status and never displays total received or zero counts.");
        var unopened = quiet with { Catalog = [new("t", Meta("one") with { LatestMessageAt = null, LatestExcerpt = null })] };
        Require(CloudSyncStatus.FromView(unopened).Summary.Length == 0 &&
            CloudSyncStatus.FromView(unopened).Details.Contains("発言日時未確認"),
            "Unopened history timestamp is a detail, not permanent compact work.");
        var failedHistory = CloudSyncStatus.FromView(complete with { States = [new("t", false, true,
            "履歴の取得範囲を確定できません。", true, true)] });
        Require(failedHistory.NeedsAttention && failedHistory.Summary.Contains("履歴取得失敗 1 件"),
            "History errors are visible even if catalog enumeration is complete.");
        Require(CloudSyncStatus.FromView(quiet with { RecentScanState = "bounded" }).Summary.Length == 0 &&
            CloudSyncStatus.FromView(quiet with { RecentScanState = "bounded" }).Details.Contains("一部確認"),
            "Bounded recent coverage does not imply complete fresh metadata.");
    }

    public static void CloudReaderMailboxDeadline()
    {
        var clock = new ReaderClock();
        using (var delayed = new CloudReaderMailbox("chatgpt", "fixture-owner", clock))
        {
            var request = delayed.ReadPageAsync(null, CancellationToken.None);
            var pending = delayed.PendingOperations().Single();
            Require(pending.ExpiresAt == clock.Now.AddMinutes(5), "Default wake processing has a bounded five-minute lifetime.");
            clock.Now += TimeSpan.FromMinutes(3);
            Require(delayed.Complete(new(pending, "available", new([], null), null)) && request.GetAwaiter().GetResult().Conversations.Length == 0,
                "A delayed but exact authorized response must still be accepted before its deadline.");
        }
        using var mailbox = new CloudReaderMailbox("chatgpt", "fixture-owner", clock,
            requestLifetime: TimeSpan.FromMinutes(1));
        var task = mailbox.ReadPageAsync(null, CancellationToken.None);
        var op = mailbox.PendingOperations().Single();
        clock.Now += TimeSpan.FromMinutes(2);
        Require(mailbox.PendingOperations().Length == 0, "Expired work cannot be delivered.");
        Throws<TimeoutException>(() => task.GetAwaiter().GetResult());
        Throws<KeyNotFoundException>(() => mailbox.Complete(new(op, "available", new([], null), null)));
    }

    public static void CloudReaderChunkedResult()
    {
        var clock = new ReaderClock();
        using var mailbox = new CloudReaderMailbox("chatgpt", "fixture-owner", clock, TimeSpan.FromMinutes(1));
        var identity = Key("chunk");
        var task = mailbox.ReadHistoryAsync(identity, null, CancellationToken.None);
        var op = mailbox.PendingOperations().Single();
        var text = new string('あ', 44000) + "\n" + string.Concat(Enumerable.Repeat("🧵\\\r\n", 2000));
        var result = new CloudReaderOutcome(op, "available", null, new(identity, null,
            [Entry("long", 1) with { Text = text }, Entry("small", 2)], null));
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(result, json);
        var digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var pageSize = CloudReaderMailbox.ResultChunkBytes;
        byte[] Page(int offset) => bytes.AsSpan(offset, Math.Min(pageSize, bytes.Length - offset)).ToArray();
        Require(op.ResultChunkVersion == 1 && bytes.Length > ConversationTextLimits.LegacyHttpRequestBytes,
            "A long Japanese and supplemental-character JSON result exceeds the wire limit.");
        Throws<ValidationException>(() => mailbox.StageResult(op.RequestId, bytes.Length, digest, pageSize, Page(pageSize)));
        Throws<KeyNotFoundException>(() => mailbox.StageResult(Guid.NewGuid(), bytes.Length, digest, 0, Page(0)));
        var first = mailbox.StageResult(op.RequestId, bytes.Length, digest, 0, Page(0));
        Require(!first.Completed && !task.IsCompleted && first.ReceivedBytes == pageSize && mailbox.PendingOperations().Length == 1,
            "First exact fragment never completes a reader page or moves its cursor.");
        Require(mailbox.StageResult(op.RequestId, bytes.Length, digest, 0, Page(0)) == first,
            "Exact first fragment retry is harmless.");
        var changed = Page(0); changed[0] ^= 1;
        Throws<ConflictException>(() => mailbox.StageResult(op.RequestId, bytes.Length, digest, 0, changed));
        Throws<ConflictException>(() => mailbox.StageResult(op.RequestId, bytes.Length, new string('0', 64), 0, Page(0)));
        Throws<ConflictException>(() => mailbox.Complete(result));
        CloudReaderChunkReceipt? receipt = null;
        for (var offset = pageSize; offset < bytes.Length; offset += pageSize)
            receipt = mailbox.StageResult(op.RequestId, bytes.Length, digest, offset, Page(offset));
        Require(receipt is { Completed: true, FirstCompletion: true } &&
            task.GetAwaiter().GetResult().Entries.SequenceEqual(result.History!.Entries),
            "Complete digest and scoped JSON reproduce every original character exactly.");
        var last = (bytes.Length - 1) / pageSize * pageSize;
        Require(mailbox.StageResult(op.RequestId, bytes.Length, digest, last, Page(last)) is
            { Completed: true, FirstCompletion: false }, "Exact last retry cannot duplicate completion.");
        Require(!mailbox.Complete(result), "An exact full outcome can only reproduce the same completion receipt.");

        // Bad digest and incorrect operation cannot be made complete; an
        // explicit unavailable result ends the staged operation without reading.
        var bad = mailbox.ReadHistoryAsync(identity, null, CancellationToken.None);
        var badOp = mailbox.PendingOperations().Single();
        var badBytes = JsonSerializer.SerializeToUtf8Bytes(result with { Operation = badOp }, json);
        for (var offset = 0; offset < badBytes.Length; offset += pageSize)
        {
            var fragment = badBytes.AsSpan(offset, Math.Min(pageSize, badBytes.Length - offset)).ToArray();
            if (offset + fragment.Length == badBytes.Length)
                Throws<ValidationException>(() => mailbox.StageResult(badOp.RequestId, badBytes.Length, new string('0', 64), offset, fragment));
            else mailbox.StageResult(badOp.RequestId, badBytes.Length, new string('0', 64), offset, fragment);
        }
        Require(!bad.IsCompleted, "A bad digest must not complete the operation.");
        mailbox.Complete(new(badOp, "unavailable", null, null));
        Throws<IOException>(() => bad.GetAwaiter().GetResult());

        var different = mailbox.ReadHistoryAsync(identity, null, CancellationToken.None);
        var differentOp = mailbox.PendingOperations().Single();
        var wrongBytes = JsonSerializer.SerializeToUtf8Bytes(result with
            { History = new(identity, null, [Entry("short", 1)], null) }, json); // original operation, not differentOp
        Throws<ValidationException>(() => mailbox.StageResult(differentOp.RequestId, wrongBytes.Length,
            Convert.ToHexStringLower(SHA256.HashData(wrongBytes)), 0, wrongBytes));
        mailbox.Complete(new(differentOp, "unavailable", null, null));
        Throws<IOException>(() => different.GetAwaiter().GetResult());
        foreach (var invalid in new[] { new byte[] { 0xff }, Encoding.UTF8.GetBytes("{\"operation\":null,\"operation\":null}") })
        {
            var invalidTask = mailbox.ReadHistoryAsync(identity, null, CancellationToken.None);
            var invalidOp = mailbox.PendingOperations().Single();
            Throws<ValidationException>(() => mailbox.StageResult(invalidOp.RequestId, invalid.Length,
                Convert.ToHexStringLower(SHA256.HashData(invalid)), 0, invalid));
            mailbox.Complete(new(invalidOp, "unavailable", null, null));
            Throws<IOException>(() => invalidTask.GetAwaiter().GetResult());
        }

        // Expiry and cancellation discard staged bytes rather than
        // transferring them to a newer operation, even for the same identity.
        var expiring = mailbox.ReadHistoryAsync(identity, null, CancellationToken.None);
        var expiringOp = mailbox.PendingOperations().Single();
        mailbox.StageResult(expiringOp.RequestId, bytes.Length, digest, 0, Page(0));
        clock.Now += TimeSpan.FromMinutes(2);
        Require(mailbox.PendingOperations().Length == 0, "Expiry removes partial staging.");
        Throws<TimeoutException>(() => expiring.GetAwaiter().GetResult());
        Throws<KeyNotFoundException>(() => mailbox.StageResult(expiringOp.RequestId, bytes.Length, digest, 0, Page(0)));
        using var cts = new CancellationTokenSource();
        var cancelled = mailbox.ReadHistoryAsync(identity, null, cts.Token);
        var cancelledOp = mailbox.PendingOperations().Single();
        mailbox.StageResult(cancelledOp.RequestId, bytes.Length, digest, 0, Page(0));
        cts.Cancel();
        Throws<OperationCanceledException>(() => cancelled.GetAwaiter().GetResult());
        Throws<KeyNotFoundException>(() => mailbox.StageResult(cancelledOp.RequestId, bytes.Length, digest, 0, Page(0)));

        // Reservation caps include completed and pending stages, with
        // temporary bytes released on definitive failure or expiration.
        var cap1 = mailbox.ReadHistoryAsync(identity, null, CancellationToken.None);
        var cap2 = mailbox.ReadHistoryAsync(identity, null, CancellationToken.None);
        var cap3 = mailbox.ReadHistoryAsync(identity, null, CancellationToken.None);
        var ops = mailbox.PendingOperations();
        var buffer = new byte[pageSize]; var zeroDigest = new string('0', 64);
        mailbox.StageResult(ops[0].RequestId, CloudReaderMailbox.MaxResultBytes, zeroDigest, 0, buffer);
        mailbox.StageResult(ops[1].RequestId, CloudReaderMailbox.MaxResultBytes, zeroDigest, 0, buffer);
        Throws<ValidationException>(() => mailbox.StageResult(ops[2].RequestId, CloudReaderMailbox.MaxResultBytes, zeroDigest, 0, buffer));
        mailbox.Complete(new(ops[0], "unavailable", null, null));
        mailbox.StageResult(ops[2].RequestId, CloudReaderMailbox.MaxResultBytes, zeroDigest, 0, buffer);
        mailbox.Dispose();
        foreach (var pending in new[] { cap1, cap2, cap3 })
        {
            try { pending.GetAwaiter().GetResult(); throw new InvalidOperationException("Revoked request completed."); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        Throws<UnauthorizedAccessException>(() => mailbox.StageResult(ops[2].RequestId, CloudReaderMailbox.MaxResultBytes, zeroDigest, 0, buffer));
    }

    private sealed class FixtureReaderWebhook : WebhookClient
    {
        public bool Reject { get; set; }
        public int VerifyCount { get; private set; }
        public List<CloudReaderWake> Wakes { get; } = [];
        public override Task VerifyAsync(Subscription subscription, CancellationToken ct)
        {
            VerifyCount++;
            if (Reject) throw new WebhookDeliveryException("fixture_rejected", false);
            return Task.CompletedTask;
        }
        public override Task SendCloudReaderWakeAsync(Subscription subscription, CloudReaderWake wake, CancellationToken ct)
        {
            Wakes.Add(wake);
            return Task.CompletedTask;
        }
    }

    // Verify actual serialized MCP metadata, not merely implementation names.
    private static void CheckReaderToolAnnotations(JsonElement result)
    {
        var tools = result.GetProperty("result").GetProperty("tools").EnumerateArray()
            .ToDictionary(t => t.GetProperty("name").GetString()!);
        var get = tools["get_pending_cloud_read"].GetProperty("annotations");
        var complete = tools["complete_cloud_read"].GetProperty("annotations");
        var stage = tools["stage_cloud_read_chunk"].GetProperty("annotations");
        Require(get.GetProperty("readOnlyHint").GetBoolean() &&
            !get.GetProperty("destructiveHint").GetBoolean() &&
            get.GetProperty("idempotentHint").GetBoolean() &&
            !get.GetProperty("openWorldHint").GetBoolean(),
            "Pending operation inspection must be advertised as read-only, local and repeatable.");
        Require(!complete.GetProperty("readOnlyHint").GetBoolean() &&
            !complete.GetProperty("destructiveHint").GetBoolean() &&
            complete.GetProperty("idempotentHint").GetBoolean() &&
            !complete.GetProperty("openWorldHint").GetBoolean(),
            "Completing an operation is a local write with repeat-safe arguments, not read-only.");
        Require(!stage.GetProperty("readOnlyHint").GetBoolean() &&
            !stage.GetProperty("destructiveHint").GetBoolean() &&
            stage.GetProperty("idempotentHint").GetBoolean() &&
            !stage.GetProperty("openWorldHint").GetBoolean(),
            "Chunk staging is a local repeat-safe write.");
    }

    public static void IndependentReaderProtocol() => IndependentReaderProtocolAsync().GetAwaiter().GetResult();
    private static async Task IndependentReaderProtocolAsync()
    {
        using var store = new ChatStore(":memory:");
        var scope = "fixture-owner";
        var readerToken = new string('a', 64);
        var dotToken = new string('b', 64);
        var grant = new CloudReaderGrant(scope, readerToken, dotToken);
        Require(grant.Matches("Bearer " + readerToken) && !grant.Matches("Bearer " + dotToken) &&
            !grant.Matches(null), "Independent credential must not accept the Dot bearer.");
        Throws<InvalidDataException>(() => new CloudReaderGrant(scope, dotToken, dotToken));
        var coordinator = new CloudReadSession(store);
        using var gateway = new CloudReaderGateway(coordinator, grant);
        var verifier = new FixtureReaderWebhook();
        using var handler = new CloudReaderMcpHandler(gateway, verifier);
        var dispatcher = new CloudReaderWakeDispatcher(gateway, handler);
        async Task<JsonElement> Call(string method, object parameters)
        {
            using var request = JsonDocument.Parse(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1,
                method, @params = parameters }));
            return JsonSerializer.SerializeToElement(await handler.HandleAsync(request.RootElement, CancellationToken.None),
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
        }
        var advertised = await Call("tools/list", new { });
        CheckReaderToolAnnotations(advertised);
        var names = advertised.GetProperty("result").GetProperty("tools").EnumerateArray()
            .Select(t => t.GetProperty("name").GetString()).ToArray();
        Require(names.SequenceEqual(["get_pending_cloud_read", "complete_cloud_read", "stage_cloud_read_chunk"]),
            "Reader MCP advertises no ordinary message, reply or send tool.");
        var events = await Call("events/list", new { });
        Require(events.GetProperty("result").GetProperty("events").EnumerateArray().Single()
            .GetProperty("name").GetString() == CloudReaderMcpHandler.EventName, "Independent event only.");
        var callback = new { name = CloudReaderMcpHandler.EventName,
            arguments = new { channel_id = CloudReaderMcpHandler.ChannelId },
            delivery = new { mode = "webhook", url = "https://example.com/fixture-reader",
                secret = "whsec_" + Convert.ToBase64String(new byte[32]) } };
        verifier.Reject = true;
        var failed = await Call("events/subscribe", callback);
        Require(failed.TryGetProperty("error", out _) && coordinator.View().SessionId is null,
            "Unverified callback must not activate a reader session.");
        verifier.Reject = false;
        var accepted = await Call("events/subscribe", callback);
        Require(accepted.TryGetProperty("result", out _) && coordinator.View().SessionId is not null &&
            store.GetSubscription() is null, "Verified independent callback activates only the reader.");
        await dispatcher.DispatchOnceAsync(CancellationToken.None);
        var first = verifier.Wakes.Single();
        var pending = await Call("tools/call", new { name = names[0],
            arguments = new { session_id = first.SessionId, operation_id = first.OperationId } });
        var operation = pending.GetProperty("result").GetProperty("structuredContent").GetProperty("operation")
            .Deserialize<CloudReaderOperation>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Require(operation.Kind == "catalog" && operation.AccountScope == scope,
            "Wake exposes only exact pending operation through the authorized reader.");
        // A current provider catalog can include an independently versioned
        // project, a control-bearing title, and an omitted optional rescan flag.
        // Exercise the actual camel-case MCP object, including the exact
        // operation echoed with new capability fields.
        var metadata = Meta("mcp-fixture") with { Title = "試験会話\n", ProjectNameUpdatedAt = Epoch.AddTicks(1234567) };
        var outcome = new CloudReaderOutcome(operation, "available", new([metadata], null), null);
        var wrong = await Call("tools/call", new { name = names[1],
            arguments = new { session_id = Guid.NewGuid(), outcome } });
        Require(wrong.TryGetProperty("error", out _), "Another session must not complete actual pending operation.");
        var webJson = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var camelOutcome = JsonSerializer.SerializeToElement(new { operation, state = "available",
            catalog = new { conversations = new[] { metadata }, nextCursor = (string?)null }, history = (object?)null }, webJson);
        var completed = await Call("tools/call", new { name = names[1],
            arguments = new { session_id = first.SessionId, outcome = camelOutcome } });
        Require(completed.GetProperty("result").GetProperty("structuredContent").GetProperty("first_completion").GetBoolean(),
            "Verified response was accepted.");
        var duplicate = await Call("tools/call", new { name = names[1],
            arguments = new { session_id = first.SessionId, outcome } });
        Require(!duplicate.GetProperty("result").GetProperty("structuredContent").GetProperty("first_completion").GetBoolean(),
            "Identical callback retry not reapplied.");
        for (int i = 0; i < 100 && !coordinator.View().CatalogComplete; i++) await Task.Delay(5);
        var thread = coordinator.View().Catalog.Single();
        Require(thread.Metadata.Title is null && thread.Metadata.ProjectNameUpdatedAt == metadata.ProjectNameUpdatedAt,
            "An invalid optional title cannot prevent identity or independent project evidence from being displayed.");
        var history = coordinator.RequestHistoryAsync(first.SessionId, thread.ThreadId, null, CancellationToken.None);
        await dispatcher.DispatchOnceAsync(CancellationToken.None);
        var next = verifier.Wakes.Last();
        Require(next.OperationId != first.OperationId && next.SessionId == first.SessionId, "Selection triggers separate exact wake.");
        var historyPending = gateway.Pending(next.SessionId, next.OperationId)!;
        gateway.Complete(next.SessionId, new(historyPending, "available", null,
            new(thread.Metadata.Identity, null, [Entry("mcp-body", 1)], null)));
        await history;
        Require(coordinator.View().History.Single().Entry.SourceMessageId == "mcp-body",
            "Dedicated wake, pending, result and view are connected end-to-end.");
        await Call("events/unsubscribe", callback);
        Require(coordinator.View().SessionId is null && store.ReadMessages().Messages.Count == 0 &&
            store.GetSubscription() is null, "Unsubscribe detaches only the independent reader.");
    }

    public static void SharedReaderProtocol() => SharedReaderProtocolAsync().GetAwaiter().GetResult();
    private static async Task SharedReaderProtocolAsync()
    {
        using var store = new ChatStore(":memory:");
        var callback = "https://example.com/fixture-shared";
        var secret = "whsec_" + Convert.ToBase64String(new byte[32]);
        store.SaveSubscription(new("fixture-dot", callback, secret, DateTimeOffset.UtcNow.AddDays(1)));
        store.SaveWorkWakeSubscription(new("fixture-work", callback, secret, DateTimeOffset.UtcNow.AddDays(1)), DateTimeOffset.UtcNow);
        var originalDot = store.GetSubscription();
        var originalWork = store.GetWorkWakeRegistration();
        var message = store.AddUserMessage(new(Guid.NewGuid().ToString("D"), "normal fixture", null));
        bool enabled = false;
        var grant = new CloudReaderGrant("fixture-owner", new string('a', 64), new string('b', 64), sharedConnection: true);
        var coordinator = new CloudReadSession(store);
        using var gateway = new CloudReaderGateway(coordinator, grant, grantStillCurrent: () => enabled);
        var verifier = new FixtureReaderWebhook();
        using var reader = new CloudReaderMcpHandler(gateway, verifier);
        using var ordinaryWebhooks = new FixtureReaderWebhook();
        var handler = new McpHandler(store, ordinaryWebhooks, null, null, reader, () => enabled);
        async Task<JsonElement> Call(string method, object parameters)
        {
            using var request = JsonDocument.Parse(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1,
                method, @params = parameters }));
            return JsonSerializer.SerializeToElement(await handler.HandleAsync(request.RootElement, CancellationToken.None),
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
        }
        static string[] Names(JsonElement result, string collection) => result.GetProperty("result").GetProperty(collection)
            .EnumerateArray().Select(t => t.GetProperty("name").GetString()!).ToArray();
        var ordinaryDefinitions = await Call("tools/list", new { });
        CheckReaderToolAnnotations(ordinaryDefinitions);
        var ordinaryTools = Names(ordinaryDefinitions, "tools");
        var ordinaryEvents = Names(await Call("events/list", new { }), "events");
        object Subscribe(string channel) => new { name = CloudReaderMcpHandler.EventName,
            arguments = new { channel_id = channel }, delivery = new { mode = "webhook", url = callback, secret } };
        var disabled = await Call("events/subscribe", Subscribe(CloudReaderMcpHandler.ChannelId));
        Require(disabled.TryGetProperty("error", out _) && coordinator.View().SessionId is null && verifier.VerifyCount == 0,
            "Ordinary bearer and a subscribe call alone cannot provision shared cloud reading.");
        enabled = true;
        var sharedDefinitions = await Call("tools/list", new { });
        CheckReaderToolAnnotations(sharedDefinitions);
        var sharedTools = Names(sharedDefinitions, "tools");
        var sharedEvents = Names(await Call("events/list", new { }), "events");
        Require(sharedTools.SequenceEqual(ordinaryTools) && sharedEvents.SequenceEqual(ordinaryEvents) &&
            sharedTools.Contains("get_pending_cloud_read") && sharedTools.Contains("complete_cloud_read") &&
            sharedTools.Contains("stage_cloud_read_chunk") &&
            sharedEvents.Contains(CloudReaderMcpHandler.EventName),
            "Normal refresh discovers the same tool/event definitions whether reader permission is on or off.");
        Require((await Call("events/subscribe", Subscribe(store.ChannelId))).TryGetProperty("error", out _) &&
            coordinator.View().SessionId is null, "Reader event cannot use the ordinary message channel.");
        verifier.Reject = true;
        Require((await Call("events/subscribe", Subscribe(CloudReaderMcpHandler.ChannelId))).TryGetProperty("error", out _) &&
            coordinator.View().SessionId is null, "Shared reader callback still requires independent verification.");
        verifier.Reject = false;
        Require((await Call("events/subscribe", Subscribe(CloudReaderMcpHandler.ChannelId))).TryGetProperty("result", out _) &&
            store.GetSubscription() == originalDot && store.GetWorkWakeRegistration() == originalWork,
            "Verified shared reader registration does not alter the Dot or old Work subscription.");
        var dispatcher = new CloudReaderWakeDispatcher(gateway, reader);
        await dispatcher.DispatchOnceAsync(CancellationToken.None);
        var wake = verifier.Wakes.Single();
        var pending = await Call("tools/call", new { name = "get_pending_cloud_read",
            arguments = new { session_id = wake.SessionId, operation_id = wake.OperationId } });
        var operation = pending.GetProperty("result").GetProperty("structuredContent").GetProperty("operation")
            .Deserialize<CloudReaderOperation>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Require((await Call("tools/call", new { name = "complete_cloud_read", arguments = new
            { session_id = wake.SessionId, outcome = new CloudReaderOutcome(operation, "available", new([Meta("shared-fixture")], null), null) }
        })).TryGetProperty("result", out _), "Same MCP connection accepts the exact authorized reader result.");
        for (var i = 0; i < 100 && !coordinator.View().CatalogComplete; i++) await Task.Delay(5);
        Require(coordinator.View().Catalog.Single().Metadata.Identity.ConversationId == "shared-fixture",
            "Shared connection reaches the external catalog projection.");
        var selected = coordinator.View().Catalog.Single();
        var historyRead = coordinator.RequestHistoryAsync(wake.SessionId, selected.ThreadId, null, CancellationToken.None);
        await dispatcher.DispatchOnceAsync(CancellationToken.None);
        var historyWake = verifier.Wakes.Last();
        Require(historyWake.OperationId != wake.OperationId, "History is a separate operation.");
        var historyPending = await Call("tools/call", new { name = "get_pending_cloud_read",
            arguments = new { session_id = historyWake.SessionId, operation_id = historyWake.OperationId } });
        var historyOperation = historyPending.GetProperty("result").GetProperty("structuredContent").GetProperty("operation")
            .Deserialize<CloudReaderOperation>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Require(historyOperation.HistoryEvidenceVersion == 2, "Wire operation announces the new history evidence capability.");
        var incomplete = Entry("missing-body", 1) with
            { Text = "", BodyComplete = false, FinalAssistantAnswer = false, FinalityKnown = false, BodyPreview = "試験断片" };
        var unknown = Entry("visible-unknown", 2) with { FinalAssistantAnswer = false, FinalityKnown = false };
        Require((await Call("tools/call", new { name = "complete_cloud_read", arguments = new
            { session_id = historyWake.SessionId, outcome = new CloudReaderOutcome(historyOperation, "available", null,
                new(selected.Metadata.Identity, null, [incomplete with { Text = "not verified" }], null)) }
        })).TryGetProperty("error", out _), "Partial evidence cannot be passed off as a complete original.");
        Require((await Call("tools/call", new { name = "complete_cloud_read", arguments = new
            { session_id = historyWake.SessionId, outcome = new CloudReaderOutcome(historyOperation, "available", null,
                new(selected.Metadata.Identity, null, [incomplete, unknown], null)) }
        })).TryGetProperty("result", out _), "Verified identities with explicit limited body/finality evidence are accepted.");
        await historyRead;
        Require(coordinator.View().History.Select(m => m.Entry).SequenceEqual([incomplete, unknown]) &&
            coordinator.View().UnreadIds!.Length == 0, "Ordinary shared route publishes evidence without false finality or unread.");

        var longRead = coordinator.RequestHistoryAsync(wake.SessionId, selected.ThreadId, null, CancellationToken.None);
        await dispatcher.DispatchOnceAsync(CancellationToken.None);
        var longWake = verifier.Wakes.Last();
        var longPending = await Call("tools/call", new { name = "get_pending_cloud_read",
            arguments = new { session_id = longWake.SessionId, operation_id = longWake.OperationId } });
        var longOp = longPending.GetProperty("result").GetProperty("structuredContent").GetProperty("operation")
            .Deserialize<CloudReaderOperation>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var longEntry = Entry("large-real-body", 3) with { Text = new string('あ', 44000) + "\r\n🧵" };
        var longOutcome = new CloudReaderOutcome(longOp, "available", null,
            new(selected.Metadata.Identity, null, [incomplete, unknown, longEntry], null));
        var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var directRpc = JsonSerializer.SerializeToUtf8Bytes(new { jsonrpc = "2.0", id = 1, method = "tools/call",
            @params = new { name = "complete_cloud_read", arguments = new { session_id = longWake.SessionId, outcome = longOutcome } } }, jsonOptions);
        var bodyBytes = JsonSerializer.SerializeToUtf8Bytes(longOutcome, jsonOptions);
        var hash = Convert.ToHexStringLower(SHA256.HashData(bodyBytes));
        Require(directRpc.Length > ConversationTextLimits.LegacyHttpRequestBytes && longOp.ResultChunkVersion == 1,
            "The actual default JSON-RPC encoding of a Japanese body cannot use the legacy envelope.");
        object Chunk(Guid session, int offset)
        {
            var bytes = bodyBytes.AsSpan(offset, Math.Min(CloudReaderMailbox.ResultChunkBytes, bodyBytes.Length - offset)).ToArray();
            return new { name = "stage_cloud_read_chunk", arguments = new { session_id = session, operation_id = longOp.RequestId,
                total_bytes = bodyBytes.Length, sha256 = hash, offset,
                data_base64url = Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_') } };
        }
        Require((await Call("tools/call", Chunk(Guid.NewGuid(), 0))).TryGetProperty("error", out _),
            "Chunk tool cannot accept a different session.");
        for (var offset = 0; offset < bodyBytes.Length; offset += CloudReaderMailbox.ResultChunkBytes)
        {
            var args = Chunk(longWake.SessionId, offset);
            var envelope = JsonSerializer.SerializeToUtf8Bytes(new { jsonrpc = "2.0", id = 1, method = "tools/call", @params = args }, jsonOptions);
            Require(envelope.Length < ConversationTextLimits.LegacyHttpRequestBytes, "Every actual encoded fragment fits the stdio/HTTP limit.");
            var response = (await Call("tools/call", args)).GetProperty("result").GetProperty("structuredContent");
            var last = offset + CloudReaderMailbox.ResultChunkBytes >= bodyBytes.Length;
            Require(response.GetProperty("completed").GetBoolean() == last, "Only the final validated fragment completes.");
            if (!last) Require(!longRead.IsCompleted && coordinator.View().History.Length == 2,
                "Partial JSON cannot advance cache or unread.");
            var repeat = (await Call("tools/call", args)).GetProperty("result").GetProperty("structuredContent");
            Require(!repeat.GetProperty("first_completion").GetBoolean(), "Exact MCP fragment retry is idempotent.");
        }
        await longRead;
        Require(coordinator.View().History.Single(m => m.Entry.SourceMessageId == longEntry.SourceMessageId).Entry == longEntry,
            "The shared MCP path retains the complete long body with the original identity.");

        Require((await Call("tools/call", new { name = "reply", arguments = new { request_id = message.Id, text = "normal final" } }))
            .TryGetProperty("result", out _), "Existing Dot reply path remains usable while shared reader is active.");
        Require((await Call("events/unsubscribe", Subscribe(CloudReaderMcpHandler.ChannelId))).TryGetProperty("result", out _) &&
            coordinator.View().SessionId is null && store.GetSubscription() == originalDot &&
            store.GetWorkWakeRegistration() == originalWork && store.ReadMessages().Messages.Any(m => m.Text == "normal final"),
            "Unsubscribing cloud reader leaves ordinary final answer and subscriptions intact.");
        enabled = false;
        Require(Names(await Call("tools/list", new { }), "tools").SequenceEqual(ordinaryTools) &&
            Names(await Call("events/list", new { }), "events").SequenceEqual(ordinaryEvents),
            "Revocation leaves discovery stable but disables reader execution.");
        Require((await Call("events/subscribe", Subscribe(CloudReaderMcpHandler.ChannelId))).TryGetProperty("error", out _),
            "Stable schemas do not allow a revoked reader to subscribe.");
    }

    public static void ReaderGrantNormalStartup()
    {
        var root = Path.Combine(Path.GetTempPath(), "hagoromo-reader-startup-" + Guid.NewGuid().ToString("N"));
        var oldEnv = Environment.GetEnvironmentVariable("HAGOROMO_DATA_DIR");
        Directory.CreateDirectory(root);
        try
        {
            Environment.SetEnvironmentVariable("HAGOROMO_DATA_DIR", root);
            var settings = new RelaySettings();
            var dot = settings.GetOrCreateToken();
            var path = Path.Combine(root, CloudReaderGrant.FileName);
            Require(CloudReaderGrant.ForRuntime(settings, dot, false) is null && !File.Exists(path),
                "Explicit off creates no reader binding.");
            // The ordinary profile enables the local capability without editing
            // a settings file. A verified callback still must register separately.
            var defaults = RuntimeProfile.Resolve(root, null, null);
            var enabled = CloudReaderGrant.ForRuntime(settings, dot, defaults.CloudConversationsEnabled, Path.GetTempPath())!;
            var bytes = File.ReadAllBytes(path);
            Require(enabled.SharedConnection && enabled.IsStillConfigured(settings, dot) &&
                settings.ReadToken() == dot && !enabled.Matches("Bearer " + dot),
                "The ordinary default profile bootstraps the shared local binding without altering its Dot token.");
            Require(CloudReaderGrant.ForRuntime(settings, dot, true, Path.GetTempPath())!.AccountScope == enabled.AccountScope &&
                File.ReadAllBytes(path).SequenceEqual(bytes), "Repeated startup is idempotent.");
            Require(CloudReaderGrant.ForRuntime(settings, dot, false) is null &&
                File.ReadAllBytes(path).SequenceEqual(bytes), "Explicit off disables reading without deleting the grant or cache.");
            Require(CloudReaderGrant.ForRuntime(settings, dot, true, Path.GetTempPath())!.AccountScope == enabled.AccountScope,
                "Reenable retains the same explicitly bound account scope.");
            File.WriteAllText(path, JsonSerializer.Serialize(new { accountScope = "fixture-legacy", token = new string('a', 64) }));
            var independent = CloudReaderGrant.ForRuntime(settings, dot, null)!;
            Require(!independent.SharedConnection, "An old mixed-version launcher that has no setting preserves its explicit legacy grant.");
            var shared = CloudReaderGrant.ForRuntime(settings, dot, defaults.CloudConversationsEnabled, Path.GetTempPath())!;
            Require(shared.SharedConnection && shared.AccountScope == independent.AccountScope &&
                !independent.IsStillConfigured(settings, dot) && !shared.Matches("Bearer " + new string('a', 64)),
                "Default normal startup converts an old grant in the same profile and rotates only its reader key.");
            File.WriteAllText(path, "{invalid");
            try { CloudReaderGrant.ForRuntime(settings, dot, true, Path.GetTempPath()); throw new Exception("Invalid grant was accepted."); }
            catch (JsonException) { }
            Require(File.ReadAllText(path) == "{invalid" && settings.ReadToken() == dot, "Invalid existing grant remains unchanged.");
        }
        finally
        {
            Environment.SetEnvironmentVariable("HAGOROMO_DATA_DIR", oldEnv);
            Directory.Delete(root, true);
        }
    }

    public static void ReaderGrantConnectionModes()
    {
        var root = Path.Combine(Path.GetTempPath(), "hagoromo-reader-mode-" + Guid.NewGuid().ToString("N"));
        var original = Environment.GetEnvironmentVariable("HAGOROMO_DATA_DIR");
        Directory.CreateDirectory(root);
        try
        {
            Environment.SetEnvironmentVariable("HAGOROMO_DATA_DIR", root);
            var settings = new RelaySettings();
            var path = Path.Combine(root, CloudReaderGrant.FileName);
            var key = new string('a', 64);
            var dot = new string('b', 64);
            Require(CloudReaderGrant.Load(settings, dot) is null, "Absent grant does not enable shared or independent reader.");
            File.WriteAllText(path, JsonSerializer.Serialize(new { accountScope = "fixture-owner", token = key }));
            var independent = CloudReaderGrant.Load(settings, dot)!;
            Require(!independent.SharedConnection && independent.IsStillConfigured(settings, dot), "Legacy two-field grant remains independent.");
            File.WriteAllText(path, JsonSerializer.Serialize(new { accountScope = "fixture-owner", token = key, connectionMode = "shared" }));
            var shared = CloudReaderGrant.Load(settings, dot)!;
            Require(shared.SharedConnection && shared.IsStillConfigured(settings, dot) && !independent.IsStillConfigured(settings, dot),
                "Explicit mode change invalidates the old grant even if token and scope match.");
            File.WriteAllText(path, JsonSerializer.Serialize(new { accountScope = "fixture-owner", token = key, connectionMode = "unknown" }));
            Throws<InvalidDataException>(() => CloudReaderGrant.Load(settings, dot));
            Require(!shared.IsStillConfigured(settings, dot), "Malformed mode revokes shared reader only.");
        }
        finally
        {
            Environment.SetEnvironmentVariable("HAGOROMO_DATA_DIR", original);
            Directory.Delete(root, true);
        }
    }

    public static void ReaderRegistrationRestart() => ReaderRegistrationRestartAsync().GetAwaiter().GetResult();
    private static async Task ReaderRegistrationRestartAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "hagoromo-registration-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "fixture.db");
        var grant = new CloudReaderGrant("fixture-owner", new string('a', 64), new string('b', 64), true);
        var callback = "https://example.com/fixture-persist";
        var secret = "whsec_" + Convert.ToBase64String(new byte[32]);
        var args = new { name = CloudReaderMcpHandler.EventName, arguments = new { channel_id = CloudReaderMcpHandler.ChannelId },
            delivery = new { mode = "webhook", url = callback, secret } };
        var clock = new ReaderClock { Now = DateTimeOffset.UtcNow };
        var dot = new Subscription("fixture-dot", callback, secret, clock.Now.AddDays(1));
        var work = new Subscription("fixture-work", callback, secret, clock.Now.AddDays(1));
        CloudReaderWake first;
        CloudReaderSavedRegistration saved;
        try
        {
            using (var store = new ChatStore(path))
            {
                store.SaveSubscription(dot);
                store.SaveWorkWakeSubscription(work, clock.Now);
                var coordinator = new CloudReadSession(store);
                using var gateway = new CloudReaderGateway(coordinator, grant, clock, registrationStore: store);
                using var reader = new CloudReaderMcpHandler(gateway, new FixtureReaderWebhook());
                var req = JsonSerializer.SerializeToElement(new { jsonrpc = "2.0", id = 1, method = "events/subscribe", @params = args });
                var result = JsonSerializer.SerializeToElement(await reader.HandleAsync(req, CancellationToken.None));
                Require(result.TryGetProperty("result", out _), "Verified subscription registers normally.");
                saved = store.GetCloudReaderRegistration()!;
                Require(saved.Shared && saved.Binding == grant.RegistrationBinding, "Registration is saved only for the matching grant.");
                first = gateway.NextWake()!.Value.Wake;
                var operation = gateway.Pending(first.SessionId, first.OperationId)!;
                // Cache rows not observed in this registration and foreign rows must never surface.
                store.UpsertCloudConversation(Meta("unobserved-same"));
                store.UpsertCloudConversation(Meta("foreign", scope: "other-owner"));
                gateway.Complete(first.SessionId, new(operation, "available", new([Meta("persisted"), Meta("removed")], null), null));
                for (var i = 0; i < 100 && !coordinator.View().CatalogComplete; i++) await Task.Delay(5);
                Require(coordinator.View().CatalogComplete, "Initial fixture was observed.");
                store.ApplyCloudHistory(Key("removed"), [Entry("saved-body", 1)]);
                Require(store.ReadCloudHistory(Key("removed")).Messages.Length == 1, "A saved body exists before restart.");
            }
            using (var store = new ChatStore(path))
            {
                Require(store.GetCloudReaderRegistration() == saved, "Normal close and reopen retains exact verified registration and expiry.");
                var coordinator = new CloudReadSession(store);
                using var gateway = new CloudReaderGateway(coordinator, grant, clock, registrationStore: store);
                Require(coordinator.View().SessionId is null && coordinator.View().Catalog.Length == 0,
                    "Persisted cache is hidden before new active observation.");
                var resumed = gateway.NextWake()!.Value;
                Require(resumed.Subscription == saved.Subscription && resumed.Wake.SessionId != first.SessionId &&
                    resumed.Wake.OperationId != first.OperationId, "Resume uses same subscription but new session and operation, without extending expiry.");
                var provisional = coordinator.View();
                Require(gateway.Pending(resumed.Wake.SessionId, resumed.Wake.OperationId)?.Kind == "catalog" &&
                    !provisional.CatalogComplete && provisional.Catalog.Length == 2 &&
                    provisional.Catalog.All(t => t.Metadata.LatestExcerpt is null) &&
                    provisional.States.All(t => t.CatalogPending && !t.Loading) &&
                    provisional.History.Length == 0 && provisional.UnreadIds!.Length == 0 &&
                    provisional.Catalog.All(t => t.Metadata.Identity.ConversationId is "persisted" or "removed"),
                    "Same verified live registration restores prior membership metadata only, not history or unrelated cached rows.");
                var persisted = provisional.Catalog.Single(t => t.Metadata.Identity.ConversationId == "persisted");
                Throws<KeyNotFoundException>(() => coordinator.RequestHistoryAsync(resumed.Wake.SessionId,
                    persisted.ThreadId, null, CancellationToken.None).GetAwaiter().GetResult());
                var refresh = gateway.Pending(resumed.Wake.SessionId, resumed.Wake.OperationId)!;
                gateway.Complete(resumed.Wake.SessionId, new(refresh, "available", new([Meta("persisted")], null), null));
                for (var i = 0; i < 100 && !coordinator.View().CatalogComplete; i++) await Task.Delay(5);
                var current = coordinator.View();
                Require(current.CatalogComplete && current.Catalog.Length == 1 &&
                    current.Catalog[0].ThreadId == persisted.ThreadId && current.Catalog[0].Metadata.LatestExcerpt == "試験" &&
                    !current.States.Any(t => t.CatalogPending), "Terminal reconciliation removes no-longer-visible membership and confirms the surviving thread.");
                Require(store.ListCloudConversations("chatgpt", "fixture-owner").Length == 3 &&
                    store.ReadCloudHistory(Key("removed")).Messages.Length == 1,
                    "Scope reconciliation does not destroy persistent history or metadata.");
                Throws<UnauthorizedAccessException>(() => gateway.Pending(first.SessionId, first.OperationId));
                Require(store.GetSubscription() == dot && store.GetWorkWakeRegistration()!.Subscription == work,
                    "Ordinary and Work registrations are not altered by cloud restart.");
            }
            using (var store = new ChatStore(path))
            {
                var coordinator = new CloudReadSession(store);
                using var gateway = new CloudReaderGateway(coordinator, grant, clock, registrationStore: store);
                Require(gateway.NextWake() is not null && coordinator.View().Catalog.Length == 1 &&
                    coordinator.View().Catalog[0].Metadata.Identity.ConversationId == "persisted",
                    "Next restart restores only the last reconciled membership, not a removed thread.");
            }
            using (var store = new ChatStore(path))
            {
                var different = new CloudReaderGrant("fixture-owner", new string('c', 64), new string('b', 64), true);
                using var gateway = new CloudReaderGateway(new CloudReadSession(store), different, clock, registrationStore: store);
                Require(gateway.NextWake() is null, "Changed local key cannot restore registration.");
                using var mode = new CloudReaderGateway(new CloudReadSession(store),
                    new CloudReaderGrant("fixture-owner", new string('a', 64), new string('b', 64), false), clock, registrationStore: store);
                Require(mode.NextWake() is null, "Changed connection mode cannot restore registration.");
                using var scope = new CloudReaderGateway(new CloudReadSession(store),
                    new CloudReaderGrant("different-owner", new string('a', 64), new string('b', 64), true), clock, registrationStore: store);
                Require(scope.NextWake() is null, "Changed account scope cannot restore registration.");
                using var expired = new CloudReaderGateway(new CloudReadSession(store), grant,
                    new ReaderClock { Now = saved.Subscription.RefreshBefore.AddSeconds(1) }, registrationStore: store);
                Require(expired.NextWake() is null, "Expired callback cannot restart.");
                using var revoked = new CloudReaderGateway(new CloudReadSession(store), grant, clock, () => false, store);
                Require(revoked.NextWake() is null, "Disabled local grant cannot restart.");
                using var webhooks = new FixtureReaderWebhook();
                var handler = new McpHandler(store, webhooks);
                var unsub = JsonSerializer.SerializeToElement(new { jsonrpc = "2.0", id = 1, method = "events/unsubscribe", @params = args });
                var result = JsonSerializer.SerializeToElement(await handler.HandleAsync(unsub, CancellationToken.None));
                Require(result.TryGetProperty("result", out _) && store.GetCloudReaderRegistration() is null,
                    "Matching unsubscribe while disabled clears only the persisted shared registration.");
                Require(store.GetSubscription() == dot && store.GetWorkWakeRegistration()!.Subscription == work,
                    "Unsubscribe never touches normal or Work subscriptions.");
            }
            using (var store = new ChatStore(path))
            using (var gateway = new CloudReaderGateway(new CloudReadSession(store), grant, clock, registrationStore: store))
                Require(gateway.NextWake() is null, "Unsubscribed registration cannot reappear after restart.");
            using (var store = new ChatStore(path))
            {
                var coordinator = new CloudReadSession(store);
                using var gateway = new CloudReaderGateway(coordinator, grant, clock, registrationStore: store);
                gateway.RegisterVerified(saved.Subscription);
                Require(coordinator.View().Catalog.Length == 0,
                    "Fresh registration does not inherit the revoked registration's cached view.");
                var wake = gateway.NextWake()!.Value.Wake;
                gateway.WakeFailed(wake, false, callbackExpired: true);
                Require(store.GetCloudReaderRegistration() is null && coordinator.View().SessionId is null,
                    "Explicit callback expiry revokes persisted registration and the active view.");
            }
        }
        finally { Directory.Delete(root, true); }
    }

    public static void ReaderGrantRevocation()
    {
        using var store = new ChatStore(":memory:");
        var coordinator = new CloudReadSession(store);
        bool grantValid = true;
        var clock = new ReaderClock();
        using var gateway = new CloudReaderGateway(coordinator,
            new CloudReaderGrant("fixture-owner", new string('a', 64), new string('b', 64)),
            clock, () => grantValid);
        gateway.RegisterVerified(new Subscription("fixture-registration", "https://example.com/reader",
            "whsec_" + Convert.ToBase64String(new byte[32]), clock.Now.AddDays(1)));
        // Read-only fixture observation. CatalogComplete is published by the
        // coordinator before the gateway's complete scan Task has returned.
        // The dispatcher only sets NextScan after observing THAT Task complete.
        // Keep the real gateway and clock; await the exact Task, not a guessed
        // sleep or a retry of NextWake after moving the clock.
        var activeField = typeof(CloudReaderGateway).GetField("active",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Reader gateway active fixture inspection changed.");
        object ActiveScanState() => activeField.GetValue(gateway) ??
            throw new InvalidOperationException("The authorized gateway must have active scan state.");
        object? ScanProperty(string name)
        {
            var state = ActiveScanState();
            var property = state.GetType().GetProperty(name) ??
                throw new InvalidOperationException("Reader gateway scan fixture inspection changed: " + name);
            return property.GetValue(state);
        }
        Task RunningScan() => ScanProperty("Enumeration") as Task ??
            throw new InvalidOperationException("The requested reader scan must be running.");
        DateTimeOffset Due() => (DateTimeOffset)ScanProperty("NextScan")!;
        void AwaitScan(Task scan, string phase)
        {
            // Retain the old fixture's maximum 100 * 5ms wait without
            // retrying the real operation or advancing the simulated clock.
            try { scan.WaitAsync(TimeSpan.FromMilliseconds(500)).GetAwaiter().GetResult(); }
            catch (TimeoutException error)
            {
                throw new InvalidOperationException("Reader scan did not finish: " + phase, error);
            }
        }
        var wake = gateway.NextWake()!.Value.Wake;
        var operation = gateway.Pending(wake.SessionId, wake.OperationId)!;
        var initialScan = RunningScan();
        Require(!initialScan.IsCompleted && Due() == DateTimeOffset.MaxValue && gateway.NextWake() is null,
            "A still-pending initial scan has no scheduled successor or duplicate delivery.");
        var observedAt = clock.Now;
        Require(gateway.Complete(wake.SessionId, new(operation, "available", new([Meta("visible")], null), null)),
            "The initial scoped response must be accepted.");
        AwaitScan(initialScan, "initial catalog");
        Require(coordinator.View().CatalogComplete && coordinator.View().Catalog.Length == 1,
            "Authorized grant may show only current observed records.");
        Require(ReferenceEquals(ScanProperty("Enumeration"), initialScan) && Due() == DateTimeOffset.MaxValue &&
            clock.Now == observedAt, "Publishing catalog coverage must not silently advance the scheduler.");
        Require(gateway.NextWake() is null && ScanProperty("Enumeration") is null &&
            Due() == observedAt.AddMinutes(5),
            "Retiring the exact completed initial scan at fixed time must schedule the five-minute recent check.");
        clock.Now = observedAt.AddMinutes(5).AddTicks(-1);
        Require(gateway.NextWake() is null && ScanProperty("Enumeration") is null,
            "The next scan cannot start even one tick before the due time.");
        clock.Now = observedAt.AddMinutes(5);
        var recentWake = gateway.NextWake()?.Wake ??
            throw new InvalidOperationException("No recent reader wake at the exact scheduled due time.");
        var recent = gateway.Pending(recentWake.SessionId, recentWake.OperationId)!;
        Require(recentWake.SessionId == wake.SessionId && recentWake.OperationId != wake.OperationId &&
            recent.Kind == "catalog_recent" && recent.FullCatalogRescanVersion == 1,
            "A completed initial scan schedules a bounded recent check, not another initial sweep.");
        var recentScan = RunningScan();
        Require(!ReferenceEquals(initialScan, recentScan) && !recentScan.IsCompleted &&
            Due() == DateTimeOffset.MaxValue && gateway.NextWake() is null,
            "A claimed recent scan must not wake a second time while its exact provider request is pending.");
        Require(gateway.Complete(recentWake.SessionId, new(recent, "available", new([Meta("visible")], null, RequiresFullRescan: true), null)),
            "The full-rescan request in the recent response must be accepted.");
        AwaitScan(recentScan, "recent catalog");
        Require(coordinator.View().RecentScanState == "full_rescan_requested" && clock.Now == observedAt.AddMinutes(5) &&
            ReferenceEquals(ScanProperty("Enumeration"), recentScan),
            "A completed recent scan records the rescan request without any clock advance.");
        var rescan = gateway.NextWake()?.Wake;
        Require(rescan is { } actualRescan && actualRescan.SessionId == wake.SessionId &&
            gateway.Pending(actualRescan.SessionId, actualRescan.OperationId) is { Kind: "catalog", Cursor: null } &&
            coordinator.View().Catalog.Length == 1,
            "An explicitly authorized full rescan starts on the existing session without waiting, restarting or discarding observed rows.");
        grantValid = false;
        Require(gateway.NextWake() is null && coordinator.View().SessionId is null &&
            coordinator.View().Catalog.Length == 0, "Local grant removal independently revokes projection.");
        Throws<UnauthorizedAccessException>(() => gateway.Pending(wake.SessionId, wake.OperationId));
    }

    public static void BoundedRecentCatalogAndDurableCandidates()
    {
        using var store = new ChatStore(":memory:");
        var reader = new AuthorizedReader("fixture-owner")
        {
            Catalog = _ => Task.FromResult(new CloudConversationCatalogPage([Meta("one"), Meta("two")], null))
        };
        var coordinator = new CloudReadSession(store);
        var session = coordinator.AttachAuthorizedReader(reader);
        coordinator.EnumerateAsync(session, CancellationToken.None).GetAwaiter().GetResult();
        Require(coordinator.View().CatalogComplete && coordinator.View().PendingRefreshCount == 0,
            "Initial enrollment does not request all conversation bodies.");
        var changed = Meta("one") with { Title = "renamed", SourceUpdatedAt = Epoch.AddMinutes(5) };
        var pages = 0;
        reader.Catalog = cursor =>
        {
            pages++;
            return Task.FromResult(cursor switch
            {
                null => new CloudConversationCatalogPage([changed], "next"),
                "next" => new([Meta("new", "work")], "empty"),
                "empty" => new([], "more"),
                _ => throw new InvalidOperationException("Limited recent scan may not traverse the entire catalog.")
            });
        };
        coordinator.RefreshRecentAsync(session, CancellationToken.None).GetAwaiter().GetResult();
        var view = coordinator.View();
        Require(pages == 3 && view.Catalog.Length == 3 && view.CatalogComplete &&
            view.RecentScanState == "bounded" && view.PendingRefreshCount == 1 && view.History.Length == 0,
            "Recent observation updates and adds identities, retains unseen ones, and queues only changed existing metadata.");
        Require(store.ReadCloudRefreshCandidate(Key("one")) == changed.SourceUpdatedAt &&
            store.ReadCloudRefreshCandidate(Key("two")) is null &&
            store.ReadCloudUnread(Key("one")).Length == 0, "Candidate is not a verified new answer.");
        coordinator.Detach(session);
        reader.Catalog = _ => Task.FromResult(new CloudConversationCatalogPage([changed, Meta("two"), Meta("new", "work")], null));
        var nextSession = coordinator.AttachAuthorizedReader(reader);
        coordinator.EnumerateAsync(nextSession, CancellationToken.None).GetAwaiter().GetResult();
        Require(coordinator.View().PendingRefreshCount == 1,
            "An unexamined candidate survives the authorization session and unchanged metadata.");
        reader.Catalog = _ => Task.FromResult(new CloudConversationCatalogPage([Meta("one", scope:"other")], null));
        coordinator.RefreshRecentAsync(nextSession, CancellationToken.None).GetAwaiter().GetResult();
        Require(coordinator.View().RecentScanState == "failed" && coordinator.View().PendingRefreshCount == 1 &&
            store.ListCloudConversations("chatgpt", "other").Length == 0,
            "Foreign update is rejected without consuming previous candidate or deleting unseen rows.");
    }

    public static void CatchupStagesAndResolvesExactRevision()
    {
        using var store = new ChatStore(":memory:");
        var identity = Key("catchup");
        var meta = Meta("catchup") with { LatestMessageAt = Epoch.AddMinutes(1) };
        var reader = new AuthorizedReader("fixture-owner")
        {
            Catalog = _ => Task.FromResult(new CloudConversationCatalogPage([meta], null)),
            History = (id, cursor) => Task.FromResult(new CloudReaderHistoryPage(id, cursor,
                [Entry("m0", 0), Entry("m1", 1, order: 1)], null))
        };
        var sync = new CloudReadSession(store);
        var session = sync.AttachAuthorizedReader(reader);
        sync.EnumerateAsync(session, CancellationToken.None).GetAwaiter().GetResult();
        var thread = sync.View().Catalog.Single();
        sync.RequestHistoryAsync(session, thread.ThreadId, null, CancellationToken.None).GetAwaiter().GetResult();
        var revision = meta with { SourceUpdatedAt = Epoch.AddMinutes(12) };
        reader.Catalog = _ => Task.FromResult(new CloudConversationCatalogPage([revision], null));
        sync.RefreshRecentAsync(session, CancellationToken.None).GetAwaiter().GetResult();
        var requests = new List<string?>();
        reader.History = (id, cursor) =>
        {
            requests.Add(cursor);
            if (cursor == "c8") throw new IOException("temporary fixture failure");
            var n = cursor is null ? 11 : 11 - int.Parse(cursor[1..]);
            return Task.FromResult(new CloudReaderHistoryPage(id, cursor,
                n == 7 ? [] : [Entry("m" + n, n, order: n)], "c" + (12 - n)));
        };
        sync.RefreshPendingHistoryAsync(session, CancellationToken.None).GetAwaiter().GetResult();
        Require(requests.Count == 8 && sync.View().PendingRefreshCount == 1 &&
            sync.View().History.Length == 2 && store.ReadCloudUnread(identity).Length == 0,
            "Bounded incomplete pass may not advance observation, unread or verified range.");
        sync.RefreshPendingHistoryAsync(session, CancellationToken.None).GetAwaiter().GetResult();
        Require(requests.Last() == "c8" && store.ReadCloudRefreshCandidate(identity) == revision.SourceUpdatedAt,
            "Retryable failure keeps the same session cursor and unresolved candidate.");
        // A newer catalog revision must not be consumed by the earlier scan.
        var newer = revision with { SourceUpdatedAt = Epoch.AddMinutes(13) };
        reader.Catalog = _ => Task.FromResult(new CloudConversationCatalogPage([newer], null));
        sync.RefreshRecentAsync(session, CancellationToken.None).GetAwaiter().GetResult();
        reader.History = (id, cursor) =>
        {
            requests.Add(cursor);
            var n = 11 - int.Parse(cursor![1..]);
            return Task.FromResult(new CloudReaderHistoryPage(id, cursor,
                [Entry("m" + n, n, order: n)], "c" + (12 - n)));
        };
        sync.RefreshPendingHistoryAsync(session, CancellationToken.None).GetAwaiter().GetResult();
        var after = sync.View();
        Require(requests.Last() == "c10" && after.PendingRefreshCount == 1 &&
            store.ReadCloudRefreshCandidate(identity) == newer.SourceUpdatedAt &&
            store.ReadCloudUnread(identity).Length == 9 && after.History.Length == 11 &&
            after.History.First().Entry.SourceMessageId == "m0" && !after.States.Single().HasMoreOlder,
            "All intervening answers count once; exact overlap preserves older verified history and newer candidate.");
        reader.History = (id, cursor) => Task.FromResult(new CloudReaderHistoryPage(id, cursor,
            [Entry("m11", 11, order: 11), Entry("m12", 12, role: "user")], "next"));
        sync.RefreshPendingHistoryAsync(session, CancellationToken.None).GetAwaiter().GetResult();
        Require(sync.View().PendingRefreshCount == 0 && store.ReadCloudRefreshCandidate(identity) is null &&
            store.ReadCloudUnread(identity).Length == 9 && sync.View().History.Length == 12,
            "Matching revision clears atomically; known answer and new user message do not increase unread.");
    }

    public static void PartialHistoryKeepsVerifiedRangeAndRecovery()
    {
        using var store = new ChatStore(":memory:");
        var identity = Key("partial");
        var meta = Meta("partial") with { LatestMessageAt = Epoch.AddMinutes(1) };
        var reader = new AuthorizedReader("fixture-owner")
        {
            Catalog = _ => Task.FromResult(new CloudConversationCatalogPage([meta], null)),
            History = (id, cursor) => Task.FromResult(new CloudReaderHistoryPage(id, cursor,
                [Entry("baseline", 1, order: 1)], null))
        };
        var sync = new CloudReadSession(store);
        var session = sync.AttachAuthorizedReader(reader);
        sync.EnumerateAsync(session, CancellationToken.None).GetAwaiter().GetResult();
        var thread = sync.View().Catalog.Single();
        sync.RequestHistoryAsync(session, thread.ThreadId, null, CancellationToken.None).GetAwaiter().GetResult();
        var prior = store.ReadCloudSavedRange(identity)!;
        var revision = meta with { SourceUpdatedAt = Epoch.AddMinutes(9) };
        reader.Catalog = _ => Task.FromResult(new CloudConversationCatalogPage([revision], null));
        sync.RefreshRecentAsync(session, CancellationToken.None).GetAwaiter().GetResult();
        var requests = new List<string?>();
        reader.History = (id, cursor) =>
        {
            requests.Add(cursor);
            return Task.FromResult(cursor is null ? new CloudReaderHistoryPage(id, cursor,
                [Entry("baseline", 1, order: 1), Entry("newest", 8)], "partial-next", MayHaveGaps: true) :
                new CloudReaderHistoryPage(id, cursor, [Entry("older", 0)], null));
        };
        sync.RefreshPendingHistoryAsync(session, CancellationToken.None).GetAwaiter().GetResult();
        var partial = sync.View();
        Require(partial.History.Select(m => m.Entry.SourceMessageId).SequenceEqual(["baseline", "newest"]) &&
            partial.States.Single() is { HistoryMayHaveGaps: true, VerifiedRange: false, ReadFailed: false, HasMoreOlder: true } &&
            partial.PendingRefreshCount == 1 && store.ReadCloudHistoryGap(identity) &&
            store.ReadCloudUnread(identity).Length == 0 &&
            store.ReadCloudSavedRange(identity)!.Messages.SequenceEqual(prior.Messages) &&
            store.ReadCloudSavedRange(identity)!.PreviouslyExhausted == prior.PreviouslyExhausted,
            "Partial latest publishes only observed rows, retaining old cache, queue, unread and range.");
        Require(CloudSyncStatus.FromView(partial).Summary.Contains("履歴欠損可能性 1 件") &&
            !CloudSyncStatus.FromView(partial).Summary.Contains("履歴取得失敗"),
            "Known coverage uncertainty is reported separately from retrieval failure.");
        sync.RequestHistoryAsync(session, thread.ThreadId, partial.History.First().MessageId, CancellationToken.None).GetAwaiter().GetResult();
        Require(requests.SequenceEqual([null, "partial-next"]) &&
            sync.View().History.Select(m => m.Entry.SourceMessageId).SequenceEqual(["older", "baseline", "newest"]) &&
            sync.View().States.Single() is { HistoryMayHaveGaps: true, HasMoreOlder: false, VerifiedRange: false } &&
            store.ReadCloudUnread(identity).Length == 0 && store.ReadCloudRefreshCandidate(identity) == revision.SourceUpdatedAt,
            "Tentative continuation consumes available older rows without certifying its terminal.");
        sync.Detach(session);
        session = sync.AttachAuthorizedReader(reader);
        sync.EnumerateAsync(session, CancellationToken.None).GetAwaiter().GetResult();
        Require(sync.View().States.Single().HistoryMayHaveGaps && sync.View().PendingRefreshCount == 1 &&
            sync.View().History.Length == 3,
            "Durable marker and cached rows restore only after the identity is observed in the new session.");
        reader.History = (id, cursor) => Task.FromResult(new CloudReaderHistoryPage(id, cursor,
            [Entry("baseline", 1, order: 1), Entry("older", 0), Entry("newest", 8)], null));
        sync.RefreshPendingHistoryAsync(session, CancellationToken.None).GetAwaiter().GetResult();
        Require(!store.ReadCloudHistoryGap(identity) && sync.View().PendingRefreshCount == 0 &&
            sync.View().States.Single() is { HistoryMayHaveGaps: false, VerifiedRange: true, HasMoreOlder: false } &&
            store.ReadCloudUnread(identity).Length == 1 && sync.View().History.Length == 3,
            "Verified reconciliation clears gap, watermark and candidate only on its proved range, deciding deferred unread once.");
    }

    public static void SinglePartialHistoryCanPageAfterRepeatedRefresh()
    {
        using var store = new ChatStore(":memory:");
        var identity = Key("partial-single");
        var originalMeta = Meta("partial-single") with { LatestMessageAt = Epoch.AddMinutes(5) };
        var reader = new AuthorizedReader("fixture-owner")
        {
            Catalog = _ => Task.FromResult(new CloudConversationCatalogPage([originalMeta], null)),
            History = (id, cursor) => Task.FromResult(new CloudReaderHistoryPage(id, cursor,
                [Entry("latest", 5, order: 5)], null))
        };
        var sync = new CloudReadSession(store);
        var session = sync.AttachAuthorizedReader(reader);
        sync.EnumerateAsync(session, CancellationToken.None).GetAwaiter().GetResult();
        var threadId = sync.View().Catalog.Single().ThreadId;
        sync.RequestHistoryAsync(session, threadId, null, CancellationToken.None).GetAwaiter().GetResult();
        reader.Catalog = _ => Task.FromResult(new CloudConversationCatalogPage(
            [originalMeta with { SourceUpdatedAt = Epoch.AddMinutes(9) }], null));
        sync.RefreshRecentAsync(session, CancellationToken.None).GetAwaiter().GetResult();
        var requests = new List<string?>();
        reader.History = (id, cursor) =>
        {
            requests.Add(cursor);
            return Task.FromResult(cursor is null ? new CloudReaderHistoryPage(id, null,
                [Entry("latest", 5, order: 5)], "older-token", MayHaveGaps: true) :
                new CloudReaderHistoryPage(id, cursor, [Entry("older", 2)], null));
        };
        sync.RequestHistoryAsync(session, threadId, null, CancellationToken.None).GetAwaiter().GetResult();
        sync.RefreshPendingHistoryAsync(session, CancellationToken.None).GetAwaiter().GetResult();
        var partial = sync.View();
        Require(partial.History.Length == 1 && partial.States.Single() is
            { HistoryMayHaveGaps: true, HasMoreOlder: true, VerifiedRange: false },
            "A one-row partial history must not lose its genuine continuation after a latest refresh.");
        sync.RequestHistoryAsync(session, threadId, partial.History.Single().MessageId, CancellationToken.None).GetAwaiter().GetResult();
        Require(requests.SequenceEqual([null, null, "older-token"]) &&
            sync.View().History.Select(row => row.Entry.SourceMessageId).SequenceEqual(["older", "latest"]) &&
            sync.View().States.Single() is { HistoryMayHaveGaps: true, HasMoreOlder: false, VerifiedRange: false },
            "An explicit oldest anchor uses the provider cursor, not another latest fetch; a later terminal is not proof that the original gap is closed.");
        sync.RefreshPendingHistoryAsync(session, CancellationToken.None).GetAwaiter().GetResult();
        Require(sync.View().History.Length == 2 && sync.View().States.Single() is
            { HistoryMayHaveGaps: true, HasMoreOlder: false },
            "A repeated partial latest page may not undo older progress or fabricate a new cursor.");
    }

    public static void PartialCatchupContinuesAndRejectsForeignData()
    {
        using var store = new ChatStore(":memory:");
        var identity = Key("partial-empty");
        var reader = new AuthorizedReader("fixture-owner")
        {
            Catalog = _ => Task.FromResult(new CloudConversationCatalogPage([Meta("partial-empty")], null)),
        };
        var sync = new CloudReadSession(store);
        var session = sync.AttachAuthorizedReader(reader);
        sync.EnumerateAsync(session, CancellationToken.None).GetAwaiter().GetResult();
        var thread = sync.View().Catalog.Single();
        var requests = new List<string?>();
        reader.History = (id, cursor) =>
        {
            requests.Add(cursor);
            return Task.FromResult(cursor is null ? new CloudReaderHistoryPage(id, null, [], "next", MayHaveGaps: true) :
                new CloudReaderHistoryPage(id, cursor, [Entry("previous", 1)], null));
        };
        sync.RequestHistoryAsync(session, thread.ThreadId, null, CancellationToken.None).GetAwaiter().GetResult();
        Require(requests.SequenceEqual([null, "next"]) && sync.View().History.Single().Entry.SourceMessageId == "previous" &&
            sync.View().States.Single() is { HistoryMayHaveGaps: true, VerifiedRange: false } &&
            store.ReadCloudSavedRange(identity) is null && store.ReadCloudUnread(identity).Length == 0,
            "An empty truncated page follows its actual cursor and keeps identified subsequent data without a false terminal.");
        reader.History = (_, cursor) => Task.FromResult(new CloudReaderHistoryPage(Key("foreign"), cursor,
            [Entry("foreign", 8)], null, MayHaveGaps: true));
        sync.RefreshPendingHistoryAsync(session, CancellationToken.None).GetAwaiter().GetResult();
        Require(sync.View().States.Single() is { HistoryMayHaveGaps: true, ReadFailed: true } &&
            sync.View().History.Single().Entry.SourceMessageId == "previous",
            "Partial flag never relaxes identity validation.");
    }

    public static void CatchupRejectsIncompleteAndRestarts()
    {
        using var store = new ChatStore(":memory:");
        var identity = Key("catchup-restart");
        var meta = Meta("catchup-restart") with { LatestMessageAt = Epoch.AddMinutes(1) };
        var reader = new AuthorizedReader("fixture-owner")
        {
            Catalog = _ => Task.FromResult(new CloudConversationCatalogPage([meta], null)),
        };
        var sync = new CloudReadSession(store);
        var session = sync.AttachAuthorizedReader(reader);
        sync.EnumerateAsync(session, CancellationToken.None).GetAwaiter().GetResult();
        var revision = meta with { SourceUpdatedAt = Epoch.AddMinutes(12) };
        reader.Catalog = _ => Task.FromResult(new CloudConversationCatalogPage([revision], null));
        sync.RefreshRecentAsync(session, CancellationToken.None).GetAwaiter().GetResult();
        reader.History = (id, cursor) => Task.FromResult(cursor is null ?
            new CloudReaderHistoryPage(id, cursor, [Entry("m4", 4)], "older") :
            new CloudReaderHistoryPage(id, cursor, [Entry("incomplete", 3) with { FinalAssistantAnswer = false }], null));
        sync.RefreshPendingHistoryAsync(session, CancellationToken.None).GetAwaiter().GetResult();
        Require(sync.View().PendingRefreshCount == 1 && store.ReadCloudUnread(identity).Length == 0 &&
            store.ReadCloudHistory(identity).Messages.Length == 0, "Invalid middle page rolls back the entire staged catch-up.");
        sync.Detach(session);
        var next = sync.AttachAuthorizedReader(reader);
        sync.EnumerateAsync(next, CancellationToken.None).GetAwaiter().GetResult();
        var seen = new List<string?>();
        reader.History = (id, cursor) =>
        {
            seen.Add(cursor);
            return Task.FromResult(cursor is null ?
                new CloudReaderHistoryPage(id, cursor, [Entry("m4", 4)], "empty") :
                cursor == "empty" ? new(id, cursor, [], "older") :
                new(id, cursor, [Entry("m1", 1), Entry("m0", 0), Entry("m3", 3), Entry("m2", 2)], null));
        };
        sync.RefreshPendingHistoryAsync(next, CancellationToken.None).GetAwaiter().GetResult();
        Require(seen.SequenceEqual([null, "empty", "older"]) && sync.View().PendingRefreshCount == 0 &&
            store.ReadCloudUnread(identity).Length == 3 && sync.View().History.Length == 5,
            "Reauthorization starts at latest rather than a stale cursor and reads empty continuation.");
    }

    public static void ManualLatestCatchupBeforeCatalogChange()
    {
        using var store = new ChatStore(":memory:");
        var identity = Key("manual");
        var meta = Meta("manual") with { LatestMessageAt = Epoch.AddMinutes(1) };
        var reader = new AuthorizedReader("fixture-owner")
        {
            Catalog = _ => Task.FromResult(new CloudConversationCatalogPage([meta], null)),
            History = (id, cursor) => Task.FromResult(new CloudReaderHistoryPage(id, cursor,
                [Entry("m1", 1, order: 1)], null))
        };
        var sync = new CloudReadSession(store);
        var session = sync.AttachAuthorizedReader(reader);
        sync.EnumerateAsync(session, CancellationToken.None).GetAwaiter().GetResult();
        var thread = sync.View().Catalog.Single();
        sync.RequestHistoryAsync(session, thread.ThreadId, null, CancellationToken.None).GetAwaiter().GetResult();
        var calls = new List<string?>();
        reader.History = (id, cursor) =>
        {
            calls.Add(cursor);
            return Task.FromResult(cursor is null ?
                new CloudReaderHistoryPage(id, cursor, [Entry("m4", 4)], "before4") :
                new(id, cursor, [Entry("m3", 3), Entry("m2", 2), Entry("m1", 1, order: 1)], null));
        };
        sync.RequestHistoryAsync(session, thread.ThreadId, null, CancellationToken.None).GetAwaiter().GetResult();
        Require(calls.SequenceEqual([null, "before4"]) && store.ReadCloudUnread(identity).Length == 3 &&
            store.ReadCloudRefreshCandidate(identity) is null && sync.View().History.Length == 4,
            "Manual refresh before metadata change must not advance beyond unseen intervening answers.");
    }

    public static void CloudRecoveryRequiresSameSessionAndIntent()
    {
        var session = Guid.NewGuid();
        var saved = new CloudViewRecovery(session, "chatgpt", "owner", 123,
            "cloud-thread", "cloud-thread", "message", "return", null, null, false);
        Require(saved.Matches(session, "chatgpt", "owner", 123) &&
            !saved.Matches(Guid.NewGuid(), "chatgpt", "owner", 123) &&
            !saved.Matches(session, "chatgpt", "other", 123) &&
            !saved.Matches(session, "other", "owner", 123) &&
            !saved.Matches(session, "chatgpt", "owner", 124) &&
            !saved.Matches(session, null, null, 123), "Only the same fully revalidated session and unchanged user intent can resume.");
        var drafts = new ConversationDrafts();
        drafts.Write("ordinary draft");
        drafts.Observe(saved.DraftThread, explicitOpen: true);
        drafts.Write("cloud draft");
        drafts.Observe(null);
        drafts.Toggle();
        Require(drafts.Text == "ordinary draft" && drafts.Destination.StartNew,
            "Hiding the external draft must not copy it into the ordinary Dot buffer.");
        drafts.Observe(saved.DraftThread, explicitOpen: true);
        Require(drafts.Text == "cloud draft" && drafts.Destination.ThreadId == saved.DraftThread,
            "Reselection restores only the exact prior destination buffer.");
    }

    public static void CloudHistoryHttpAcceptsBeforeProviderCompletes() =>
        CloudHistoryHttpAcceptsBeforeProviderCompletesAsync().GetAwaiter().GetResult();

    private static async Task CloudHistoryHttpAcceptsBeforeProviderCompletesAsync()
    {
        using var store = new ChatStore(":memory:");
        var coordinator = new CloudReadSession(store);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(coordinator);
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        await using var app = builder.Build();
        app.MapCloudReadRoutes();
        await app.StartAsync();
        var delayed = new TaskCompletionSource<CloudReaderHistoryPage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reader = new AuthorizedReader("fixture-owner")
        {
            Catalog = _ => Task.FromResult(new CloudConversationCatalogPage([Meta("delayed")], null)),
            History = (_, _) => delayed.Task
        };
        try
        {
            var session = coordinator.AttachAuthorizedReader(reader);
            await coordinator.EnumerateAsync(session, CancellationToken.None);
            var thread = coordinator.View().Catalog.Single();
            using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false })
                { BaseAddress = new Uri(app.Urls.Single()), Timeout = TimeSpan.FromSeconds(2) };
            using var response = await client.PostAsJsonAsync(CloudReadHttp.Prefix + "/history",
                new CloudReadHistoryRequest(session, thread.ThreadId, null));
            Require(response.StatusCode == HttpStatusCode.Accepted &&
                coordinator.View().States.Single().Loading && !delayed.Task.IsCompleted,
                "History HTTP acceptance returns while the provider is still working.");
            using var duplicate = await client.PostAsJsonAsync(CloudReadHttp.Prefix + "/history",
                new CloudReadHistoryRequest(session, thread.ThreadId, null));
            Require(duplicate.StatusCode == HttpStatusCode.NoContent,
                "Duplicate selection does not launch another read.");
            delayed.SetResult(new(thread.Metadata.Identity, null, [Entry("delayed-reply", 1)], null));
            for (var i = 0; i < 200 && coordinator.View().States.Single().Loading; i++) await Task.Delay(5);
            Require(coordinator.View().History.Single().Entry.SourceMessageId == "delayed-reply",
                "Background result is persisted and exposed after the original HTTP request has finished.");
            using var invalid = await client.PostAsJsonAsync(CloudReadHttp.Prefix + "/history",
                new CloudReadHistoryRequest(session, thread.ThreadId, "invented-anchor"));
            Require(invalid.StatusCode == HttpStatusCode.BadRequest, "Invalid anchors are rejected before acceptance.");
        }
        finally
        {
            delayed.TrySetCanceled();
            await app.StopAsync();
        }
    }

    public static void BookmarkCacheAuthorization()
    {
        using var store = new ChatStore(":memory:");
        var owner = store.UpsertCloudConversation(Meta("bookmark-owner"));
        var hidden = store.UpsertCloudConversation(Meta("not-observed"));
        var foreign = store.UpsertCloudConversation(Meta("bookmark-owner", scope: "foreign"));
        var partial = Entry("unknown", 2) with { Text = "", BodyComplete = false, FinalAssistantAnswer = false,
            FinalityKnown = false, BodyPreview = "preview only" };
        var unknownFinality = Entry("not-final", 3) with { FinalAssistantAnswer = false, FinalityKnown = false };
        var formerlyComplete = Entry("revised", 4);
        store.ApplyCloudHistory(owner.Metadata.Identity, [Entry("complete", 1), partial, unknownFinality, formerlyComplete]);
        var revisedId = store.ReadCloudHistoryEntries(owner.Metadata.Identity, ["revised"]).Single().MessageId;
        store.ApplyCloudHistory(owner.Metadata.Identity, [formerlyComplete with
        {
            SourceUpdatedAt = formerlyComplete.SourceUpdatedAt.AddMinutes(1), Text = "", BodyComplete = false,
            FinalAssistantAnswer = false, FinalityKnown = false, BodyPreview = "newer preview"
        }]);
        Require(store.ReadCloudHistoryEntries(owner.Metadata.Identity, ["revised"]).Single() is
            { Entry: { BodyComplete: false, Text: "", BodyPreview: "newer preview" } } revised && revised.MessageId == revisedId,
            "A newer incomplete evidence row retains the stable ID but not the old complete display body.");
        store.ApplyCloudHistory(hidden.Metadata.Identity, [Entry("hidden", 1)]);
        store.ApplyCloudHistory(foreign.Metadata.Identity, [Entry("foreign", 1)]);
        var complete = store.ReadCloudHistoryEntries(owner.Metadata.Identity, ["complete"]).Single();
        var partialId = store.ReadCloudHistoryEntries(owner.Metadata.Identity, ["unknown"]).Single().MessageId;
        var unknownFinalityId = store.ReadCloudHistoryEntries(owner.Metadata.Identity, ["not-final"]).Single().MessageId;
        var hiddenId = store.ReadCloudHistoryEntries(hidden.Metadata.Identity, ["hidden"]).Single().MessageId;
        var foreignId = store.ReadCloudHistoryEntries(foreign.Metadata.Identity, ["foreign"]).Single().MessageId;
        string[] selected = [complete.MessageId, partialId, unknownFinalityId, revisedId, hiddenId, foreignId, "cloud_" + Guid.NewGuid().ToString("N")];
        var sync = new CloudReadSession(store);
        var reader = new AuthorizedReader("fixture-owner")
        {
            Catalog = _ => Task.FromResult(new CloudConversationCatalogPage([owner.Metadata], null)),
            History = (_, _) => throw new InvalidOperationException("A bookmark must never request provider history.")
        };
        var session = sync.AttachAuthorizedReader(reader);
        var provisional = sync.ViewIfChanged(null, null, selected)!;
        Require(provisional.BookmarkHistory?.Length == 0, "Unconfirmed catalog cannot reveal exact cached history.");
        sync.EnumerateAsync(session, CancellationToken.None).GetAwaiter().GetResult();
        var baseView = sync.View();
        var selectedView = sync.ViewIfChanged(session, baseView.Revision - 1, selected)!;
        Require(selectedView.BookmarkHistory!.Select(m => m.MessageId).SequenceEqual([complete.MessageId]),
            "Only exact complete IDs of currently observed, matching account conversations are visible.");
        Require(selectedView.History.Length == 0 && selectedView.States.Length == 0 &&
            selectedView.UnreadIds!.Length == 0 && selectedView.BookmarkUnreadIds!.Length == 0 &&
            selectedView.Revision == baseView.Revision, "Cache selection does not initialize a history window, cursor, read receipt or observation revision.");
        Require(sync.ViewIfChanged(session, selectedView.Revision, selected) is null, "Identical selection/revision is a no-op.");
        Require(sync.ViewIfChanged(session, selectedView.Revision, [])!.BookmarkHistory!.Length == 0,
            "A selection change is returned even without an observation revision change.");
        Throws<ValidationException>(() => sync.ViewIfChanged(session, baseView.Revision, ["invalid"]));
        var mark = new HashSet<string>(selected, StringComparer.Ordinal);
        var grouped = ConversationHistory.Project([], new HashSet<string>(), false, null, selectedView.Catalog,
            selectedView.History, bookmarks: mark, cloudBookmarkMessages: selectedView.BookmarkHistory);
        Require(grouped.Select(row => row.Id).SequenceEqual(["thread:" + owner.ThreadId, complete.MessageId]), "Exact cache mark appears once beneath its verified thread.");
        Require(ConversationHistory.Project([], new HashSet<string>(), true, null, selectedView.Catalog,
            selectedView.History, bookmarks: mark, cloudBookmarkMessages: selectedView.BookmarkHistory).Length == 0,
            "Out-of-range cached mark does not pretend continuity of chronological history.");
        var cached = ConversationHistory.Bookmarked([], mark, selectedView.Catalog, [], selectedView.BookmarkHistory!).Single();
        Require(cached.CloudBookmarkCacheOnly && cached.Id == complete.MessageId,
            "Bookmark mode can retrieve a saved exact row, explicitly provisional against the current provider revision.");
        var longProject = new string('名', 150);
        cached = cached with { CloudThread = cached.CloudThread! with
            { Metadata = cached.CloudThread!.Metadata with { ProjectName = longProject } } };
        var ordinaryLabel = CloudConversationLabels.Subtitle(cached.CloudThread!);
        Require(CloudConversationLabels.HistorySubtitle(cached) == "保存済み本文（現版未照合）　" + ordinaryLabel &&
            CloudConversationLabels.HistorySubtitle(cached with { CloudBookmarkCacheOnly = false }) == ordinaryLabel,
            "The evidence qualification must precede a long project label without changing ordinary label ordering.");
        sync.Detach(session);
        Require(sync.ViewIfChanged(session, baseView.Revision, selected)!.BookmarkHistory is null, "Revocation hides bookmarked content without deleting IDs.");
        var other = new AuthorizedReader("foreign") { Catalog = _ => Task.FromResult(new CloudConversationCatalogPage([foreign.Metadata], null)) };
        var replacement = sync.AttachAuthorizedReader(other);
        sync.EnumerateAsync(replacement, CancellationToken.None).GetAwaiter().GetResult();
        var switched = sync.ViewIfChanged(session, baseView.Revision, [complete.MessageId])!;
        Require(switched.SessionId == replacement && switched.BookmarkHistory!.Length == 0, "Old account selection cannot surface old-account body in new session.");
        Require(mark.Contains(complete.MessageId), "Authorization loss does not delete saved mark identity.");
    }

    public static void BookmarkUnreadReceiptBoundary()
    {
        using var store = new ChatStore(":memory:");
        var identity = Key("bookmark-unread");
        var meta = Meta("bookmark-unread") with { LatestMessageAt = Epoch };
        store.UpsertCloudConversation(meta);
        store.EnsureCloudObservation(identity);
        store.ApplyObservedCloudHistory(identity, [Entry("baseline", 0)], true, null);
        store.ApplyObservedCloudHistory(identity, [Entry("old-unread", 1)], true, "baseline-page");
        var old = store.ReadCloudUnread(identity).Single();
        var users = Enumerable.Range(2, 100).Select(i => Entry("user-" + i, i, "user")).ToArray();
        store.ApplyObservedCloudHistory(identity, users, true, "older-page");
        store.ApplyObservedCloudHistory(identity, [Entry("old-unread", 1), Entry("baseline", 0)], false, null);
        var reader = new AuthorizedReader("fixture-owner")
        {
            Catalog = _ => Task.FromResult(new CloudConversationCatalogPage([meta], null)),
            History = (_, _) => throw new InvalidOperationException("Bookmark selection is never provider retrieval.")
        };
        var sync = new CloudReadSession(store);
        var session = sync.AttachAuthorizedReader(reader);
        sync.EnumerateAsync(session, CancellationToken.None).GetAwaiter().GetResult();
        var before = sync.View();
        Require(before.UnreadOutsideRange?.Single().OldestMessageId == old && before.History.All(m => m.MessageId != old),
            "A persisted complete unread exists outside the restored normal range.");
        sync.MarkRead(session, [old], bookmark: true);
        Require(store.ReadCloudUnread(identity).SequenceEqual([old]), "Explicit bookmark read cannot consume an ID never offered.");
        var view = sync.ViewIfChanged(session, before.Revision, [old])!;
        Require(view.BookmarkHistory?.Single().MessageId == old && view.BookmarkUnreadIds!.SequenceEqual([old]) &&
            view.UnreadIds!.SequenceEqual([old]) && view.UnreadOutsideRange!.Single().Count == 1,
            "Selected exact bookmark exposes real already-counted unread without changing the normal range or count.");
        sync.MarkRead(session, [old]);
        Require(store.ReadCloudUnread(identity).SequenceEqual([old]), "Normal read receipts cannot consume out-of-range bookmarks.");
        sync.MarkRead(session, [old], bookmark: true);
        Require(store.ReadCloudUnread(identity).Length == 0 && sync.View().UnreadOutsideRange!.Length == 0,
            "Only explicitly selected exact verified bookmark read consumes the same existing unread once.");
        sync.MarkRead(session, [old], bookmark: true);
        Require(store.ReadCloudUnread(identity).Length == 0, "Repeated explicit read is harmless.");
    }

    public static void CloudReadLoopback() => CloudReadLoopbackAsync().GetAwaiter().GetResult();
    private static async Task CloudReadLoopbackAsync()
    {
        using var store = new ChatStore(":memory:");
        var sync = new CloudReadSession(store);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(sync);
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        await using var app = builder.Build();
        app.MapCloudReadRoutes();
        await app.StartAsync();
        try
        {
            using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false })
                { BaseAddress = new Uri(app.Urls.Single()) };
            var empty = await client.GetFromJsonAsync<CloudReadView>(CloudReadHttp.Prefix + "/view");
            Require(empty?.SessionId is null && empty?.Catalog.Length == 0,
                "Local HTTP cannot activate authorization or expose persisted records.");
            var emptyActivity = await client.GetFromJsonAsync<CloudReaderActivitySnapshot>(CloudReadHttp.Prefix + "/activity");
            Require(emptyActivity is { SessionId: null, Running.Length: 0 } && sync.Activity.BeginCount == 0,
                "Activity GET cannot create reader authority or work.");
            using var deniedActivity = await client.PostAsJsonAsync(CloudReadHttp.Prefix + "/activity",
                new { operationId = Guid.NewGuid(), kind = "research" });
            Require(deniedActivity.StatusCode == HttpStatusCode.MethodNotAllowed,
                "The local activity endpoint is read-only and cannot register an operation.");
            using var denied = await client.PostAsJsonAsync(CloudReadHttp.Prefix + "/history",
                new CloudReadHistoryRequest(Guid.NewGuid(), "invented-thread", null));
            Require(denied.StatusCode == HttpStatusCode.Forbidden, "Fake session cannot request history.");
            var reader = new AuthorizedReader("fixture-owner")
            {
                Catalog = _ => Task.FromResult(new CloudConversationCatalogPage([Meta("http")], null)),
                History = (id, cursor) => Task.FromResult(new CloudReaderHistoryPage(id, cursor, [Entry("http-msg", 1)], null))
            };
            var id = sync.AttachAuthorizedReader(reader);
            await sync.EnumerateAsync(id, CancellationToken.None);
            var catalog = await client.GetFromJsonAsync<CloudReadView>(CloudReadHttp.Prefix + "/view");
            Require(catalog?.SessionId == id && catalog.Catalog.Length == 1 && catalog.History.Length == 0,
                "Authorized catalog has metadata only on the local entry point.");
            // The HTTP fixture composes the real read-only route. Its fake
            // authority/execution scope is not evidence of live provider work;
            // the actual mailbox/coordinator path is tested independently.
            var grantValid = true;
            var expiry = DateTimeOffset.UtcNow.AddMinutes(1);
            sync.Activity.Authorize(id, "fixture-owner", expiry, () => grantValid);
            var operation = new CloudReaderOperation(Guid.NewGuid(), "chatgpt", "fixture-owner", "catalog",
                null, null, expiry.AddSeconds(-2));
            CloudReaderActivitySnapshot? runningActivity;
            using (sync.Activity.Begin(id, operation, null))
            {
                runningActivity = await client.GetFromJsonAsync<CloudReaderActivitySnapshot>(CloudReadHttp.Prefix + "/activity");
                Require(runningActivity?.SessionId == id &&
                    runningActivity.Actor == CloudReaderActivitySnapshot.LocalActor &&
                    runningActivity.Version == CloudReaderActivitySnapshot.ProtocolVersion &&
                    runningActivity.Running.Single().OperationId == operation.RequestId &&
                    runningActivity.Running.Single().OperationExpiresAt == operation.ExpiresAt,
                    "Exact running scope is exposed by the real local GET endpoint.");
            }
            var endedActivity = await client.GetFromJsonAsync<CloudReaderActivitySnapshot>(CloudReadHttp.Prefix + "/activity");
            Require(endedActivity?.SessionId == id && endedActivity.Running.Length == 0 &&
                endedActivity.Sequence > runningActivity!.Sequence && sync.Activity.BeginCount == 1,
                "Ended scope is empty and GET did not start or prolong work.");
            grantValid = false;
            var revokedActivity = await client.GetFromJsonAsync<CloudReaderActivitySnapshot>(CloudReadHttp.Prefix + "/activity");
            Require(revokedActivity is { SessionId: null, Running.Length: 0 },
                "An unverified authority never exposes prior activity.");
            using var accepted = await client.PostAsJsonAsync(CloudReadHttp.Prefix + "/history",
                new CloudReadHistoryRequest(id, catalog!.Catalog.Single().ThreadId, null));
            Require(accepted.StatusCode == HttpStatusCode.NoContent, "History read through the local entry point.");
            var detail = await client.GetFromJsonAsync<CloudReadView>(CloudReadHttp.Prefix + "/view");
            Require(detail?.History.Single().Entry.SourceMessageId == "http-msg" &&
                detail.States.Single().HasMoreOlder == false, "Actual scoped history returned through HTTP.");
            using var unchanged = await client.GetAsync(CloudReadHttp.Prefix +
                $"/view?sessionId={id:D}&revision={detail!.Revision}");
            Require(unchanged.StatusCode == HttpStatusCode.NoContent, "Unchanged authorized revision does not serialize history again.");
            var unread = detail.UnreadIds!.Single();
            using var bookmark = await client.PostAsJsonAsync(CloudReadHttp.Prefix + "/view",
                new CloudReadViewRequest(id, detail.Revision, [unread]));
            var bookView = await bookmark.Content.ReadFromJsonAsync<CloudReadView>();
            Require(bookmark.StatusCode == HttpStatusCode.OK && bookView?.BookmarkHistory?.Single().MessageId == unread &&
                bookView.BookmarkUnreadIds!.SequenceEqual([unread]) && bookView.Revision == detail.Revision,
                "Real local HTTP selection returns the exact bookmarked row without marking it read.");
            using var badBookmark = await client.PostAsJsonAsync(CloudReadHttp.Prefix + "/view",
                new CloudReadViewRequest(id, detail.Revision, ["bad-id"]));
            Require(badBookmark.StatusCode == HttpStatusCode.BadRequest, "Malformed bookmark IDs are rejected at the local entry point.");
            using var marked = await client.PostAsJsonAsync(CloudReadHttp.Prefix + "/read",
                new CloudReadMarkRequest(id, [unread]));
            Require(marked.StatusCode == HttpStatusCode.NoContent, "Visible external read gesture accepted.");
            var afterRead = await client.GetFromJsonAsync<CloudReadView>(CloudReadHttp.Prefix +
                $"/view?sessionId={id:D}&revision={detail.Revision}");
            Require(afterRead?.UnreadIds?.Length == 0 && afterRead.Revision > detail.Revision,
                "Unread changes publish a new revision and do not replay.");

            sync.Detach(id);
            var detached = await client.GetFromJsonAsync<CloudReadView>(CloudReadHttp.Prefix + "/view");
            Require(detached?.SessionId is null && detached?.History.Length == 0,
                "Detached local view contains no old conversation bodies.");
            grantValid = true;
            var detachedActivity = await client.GetFromJsonAsync<CloudReaderActivitySnapshot>(CloudReadHttp.Prefix + "/activity");
            Require(detachedActivity is { SessionId: null, Running.Length: 0 },
                "Detached generation cannot reappear after a grant is restored.");
        }
        finally { await app.StopAsync(); }
    }

    public static void ProjectionOrderingAndSelection()
    {
        using var store = new ChatStore(":memory:");
        var old = store.UpsertCloudConversation(Meta("old") with { LatestMessageAt = Epoch.AddMinutes(-1) });
        var newOne = store.UpsertCloudConversation(Meta("new", "work") with { LatestMessageAt = Epoch.AddMinutes(1) });
        var unknown = store.UpsertCloudConversation(Meta("unknown") with { LatestMessageAt = null, LatestExcerpt = null, Title = null });
        var dot = new ChatMessage(1, "dot-local", "assistant", "Dot", null, Epoch);
        var catalog = store.ListCloudConversations("chatgpt", "fixture-owner");
        var rows = ConversationHistory.Project([dot], new HashSet<string>(), false, null, catalog);
        Require(rows.Select(r => r.Id).SequenceEqual(["thread:" + old.ThreadId, "dot-local",
            "thread:" + unknown.ThreadId, "thread:" + newOne.ThreadId]),
            "Actual message times retain their order; a missing time has only a provisional list key.");
        Require(rows.Select(r => r.LatestMessageAt).SequenceEqual(
            new DateTimeOffset?[] { Epoch.AddMinutes(-1), null, null, Epoch.AddMinutes(1) }),
            "Known original message dates alone are display labels; provider update dates are not.");
        var unresolved = rows.Single(r => r.ThreadId == unknown.ThreadId);
        Require(unresolved.CloudThread?.Metadata.Title is null && unresolved.Message is null &&
            unresolved.CloudThread?.Metadata.LatestMessageAt is null && unresolved.CloudSortTimeProvisional &&
            unresolved.Excerpt == "", "Metadata-only rows are not fabricated messages or unavailable-history excerpts.");
        Require(unresolved.Title == "会話名未取得（unknown）" &&
            CloudConversationLabels.Title(newOne) == newOne.Metadata.Title,
            "Unknown title is explicitly distinguished by a stable source-ID suffix, not a fabricated conversation name.");

        // Model the production coverage: 387 metadata-only conversations
        // and two known message times. Unknown conversations must be
        // discoverable at their provisional recent positions, not all at the
        // far oldest edge. No fabricated timestamps or message rows.
        var many = Enumerable.Range(1, 387).Select(i => new CloudConversationThread($"unknown-{i}",
            Meta($"unknown-{i}") with { LatestMessageAt = null, LatestExcerpt = null,
                SourceUpdatedAt = Epoch.AddMinutes(i) })).Append(old).Append(newOne).ToArray();
        var manyRows = ConversationHistory.Project([dot], new HashSet<string>(), false, null, many);
        Require(manyRows.Count(r => r.CloudThread is not null) == 389 &&
            manyRows.Count(r => r.CloudSortTimeProvisional && r.Message is null && r.Excerpt == "" && r.LatestMessageAt is null) == 387 &&
            manyRows[^1].ThreadId == "unknown-387" && manyRows[^1].CloudThread!.Metadata.LatestMessageAt is null &&
            manyRows.Where(r => !r.CloudSortTimeProvisional).Select(r => r.Id).SequenceEqual(
                ["thread:" + old.ThreadId, "dot-local", "thread:" + newOne.ThreadId]),
            "A full list includes all discovered identities and retains the exact known-time order without claiming unknown dates.");
        Require(ConversationHistory.Project([dot], new HashSet<string>(), true, null, many).Single().Id == "dot-local",
            "A provisional list order never introduces chronological messages.");
        Require(rows[^1].CloudThread?.Metadata.ProjectName == "試験プロジェクト", "Project is separate display metadata.");
        Require(CloudConversationLabels.Subtitle(newOne) == "Work　プロジェクト：試験プロジェクト" &&
            CloudConversationLabels.Subtitle(old) == "Chat　プロジェクト：試験プロジェクト" &&
            CloudConversationLabels.Project(newOne with { Metadata = newOne.Metadata with { ProjectName = null } }) == "プロジェクト：名称未取得" &&
            CloudConversationLabels.Project(newOne with { Metadata = newOne.Metadata with { ProjectKnown = false, ProjectId = null, ProjectName = null } }) == "プロジェクト：所属未確認" &&
            CloudConversationLabels.Project(newOne with { Metadata = newOne.Metadata with { ProjectId = null, ProjectName = null } }) == "プロジェクトなし",
            "Project state is separately labeled, with genuinely unknown metadata distinguished from no project.");
        Require(CloudConversationLabels.Role(newOne, "user") == "依頼" &&
            CloudConversationLabels.RoleExplanation(newOne, "user").Contains("個人名は提供元で未確認") &&
            CloudConversationLabels.Role(newOne, "assistant") == "Work回答" &&
            CloudConversationLabels.Role(old, "assistant") == "Chat回答",
            "External roles identify request versus answer, without attributing a request to the desktop owner or Dot.");
        foreach (var scale in new[] { 1.0, 1.25, 1.5, 2.0 })
        foreach (var side in Enum.GetValues<OverlaySide>())
            Require(BubbleLayout.CloudHistoryChrome(side, 6, scale) >= BubbleLayout.HistoryChrome(side, 6, scale) +
                BubbleLayout.CloudMetadataHeight,
                "The independent cloud heading rows must have a full physical-pixel layout budget.");

        Require(ConversationHistory.Project([dot], new HashSet<string>(), true, null, catalog).Single().Id == "dot-local",
            "Chronology shows actual messages, not fake empty histories.");
        store.ApplyCloudHistory(newOne.Metadata.Identity,[Entry("r1",1,"user"),Entry("r2",2)]);
        var cached = store.ReadCloudHistory(newOne.Metadata.Identity).Messages;
        // Three independent actual-time sources: catalog, cache, or neither.
        // A refreshed provider revision/name cannot supply a missing date.
        var latestCatalog = newOne with { Metadata = newOne.Metadata with { LatestMessageAt = Epoch.AddMinutes(9) } };
        var staleCatalog = newOne with { Metadata = newOne.Metadata with { LatestMessageAt = Epoch.AddMinutes(-8) } };
        var renamedUnknown = unknown with { Metadata = unknown.Metadata with { Title = "改名", SourceUpdatedAt = Epoch.AddYears(5) } };
        var onlyCache = newOne with { Metadata = newOne.Metadata with { LatestMessageAt = null } };
        var discovered = renamedUnknown with { Metadata = renamedUnknown.Metadata with { LatestMessageAt = Epoch.AddMinutes(3) } };
        foreach (var (thread, expectedTime) in new[] {
            (latestCatalog, (DateTimeOffset?)Epoch.AddMinutes(9)),
            (staleCatalog, (DateTimeOffset?)Epoch.AddMinutes(2)),
            (onlyCache, (DateTimeOffset?)Epoch.AddMinutes(2)),
            (renamedUnknown, (DateTimeOffset?)null),
            (discovered, (DateTimeOffset?)Epoch.AddMinutes(3)) })
        {
            var projected = ConversationHistory.Project([], new HashSet<string>(), false, null, [thread], cached);
            Require(projected.Length == 1 && projected[0].IsSummary && projected[0].LatestMessageAt == expectedTime &&
                projected[0].CloudSortTimeProvisional == !expectedTime.HasValue,
                "Latest actual time uses known catalog/cache evidence without inventing any unread or actual message rows.");
        }
        var detail = ConversationHistory.Project([dot], new HashSet<string>(), false, newOne.ThreadId,
            store.ListCloudConversations("chatgpt", "fixture-owner"), cached);
        Require(detail.Length == 2 && detail.All(r => r.CloudThread?.ThreadId == newOne.ThreadId && r.LatestMessageAt is null) &&
            detail[0].Message!.Role == "user" && detail[1].Message!.Role == "assistant",
            "Selected cloud detail must share the history row model without including Dot.");
    }
}
