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
        Require(finished.MetadataComplete == 3 && finished.MetadataPending == 0,
            "Later metadata pages can resolve previously missing values without removing verified ones.");
        Require(store.ListCloudConversations("chatgpt","fixture-owner").Single(x =>
            x.Metadata.Identity.ConversationId == "unresolved").ThreadId == incomplete.ThreadId,
            "Metadata resolution must keep the discovered identity.");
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
        Require(rows.Select(r => r.Id).SequenceEqual(["thread:" + unknown.ThreadId,
            "thread:" + old.ThreadId, "dot-local", "thread:" + newOne.ThreadId]), "Shared timeline uses actual dates, not scan order.");
        Require(rows[0].CloudThread?.Metadata.Title is null && rows[0].Message is null,
            "Metadata-only rows are not fabricated messages.");
        Require(rows[^1].CloudThread?.Metadata.ProjectName == "試験プロジェクト", "Project is separate display metadata.");
        Require(ConversationHistory.Project([dot], new HashSet<string>(), true, null, catalog).Single().Id == "dot-local",
            "Chronology shows actual messages, not fake empty histories.");
        store.ApplyCloudHistory(newOne.Metadata.Identity,[Entry("r1",1,"user"),Entry("r2",2)]);
        var cached = store.ReadCloudHistory(newOne.Metadata.Identity).Messages;
        var detail = ConversationHistory.Project([dot], new HashSet<string>(), false, newOne.ThreadId,
            store.ListCloudConversations("chatgpt", "fixture-owner"), cached);
        Require(detail.Length == 2 && detail.All(r => r.CloudThread?.ThreadId == newOne.ThreadId) &&
            detail[0].Message!.Role == "user" && detail[1].Message!.Role == "assistant",
            "Selected cloud detail must share the history row model without including Dot.");
    }
}
