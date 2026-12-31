using HagoromoChan.Contracts;
using HagoromoChan.Desktop;

internal static class HistoryPresentationChecks
{
    public static void HeaderActionOrder()
    {
        // Independent normative inventory. Do not obtain expected actions,
        // classification or relative order from the product definitions.
        var expected = new (HistoryHeaderAction Action, HistoryHeaderVisibility Group)[]
        {
            (HistoryHeaderAction.Read, HistoryHeaderVisibility.TemporaryOnMatchingCards),
            (HistoryHeaderAction.Format, HistoryHeaderVisibility.PersistentOnMatchingCards),
            (HistoryHeaderAction.Images, HistoryHeaderVisibility.PersistentOnMatchingCards),
            (HistoryHeaderAction.Disclosure, HistoryHeaderVisibility.PersistentOnMatchingCards),
            (HistoryHeaderAction.Bookmark, HistoryHeaderVisibility.PersistentOnAllCards),
            (HistoryHeaderAction.Copy, HistoryHeaderVisibility.PersistentOnAllCards)
        };
        static void Require(bool condition, string detail)
        {
            if (!condition) throw new InvalidOperationException(detail);
        }
        Require(Enum.GetValues<HistoryHeaderVisibility>().SequenceEqual(new[]
        {
            HistoryHeaderVisibility.TemporaryOnMatchingCards,
            HistoryHeaderVisibility.TemporaryOnAllCards,
            HistoryHeaderVisibility.PersistentOnMatchingCards,
            HistoryHeaderVisibility.PersistentOnAllCards
        }), "All four placement classes must remain ordered.");
        var all = expected.Select(item => item.Action).ToArray();
        Require(Enum.GetValues<HistoryHeaderAction>().Order().SequenceEqual(all.Order()) &&
            all.Distinct().Count() == all.Length &&
            HistoryHeaderOrder.Definitions.SequenceEqual(expected),
            "Every right header icon must appear exactly once in its independent placement class and declared order.");
        // Exercise all subsets of the normative inventory, in reverse input
        // order. Hiding a control never changes remaining relative order.
        for (var mask = 0; mask < (1 << all.Length); mask++)
        {
            var included = all.Where((_, index) => (mask & (1 << index)) != 0).ToArray();
            Require(HistoryHeaderOrder.LeftToRight(included.Reverse()).SequenceEqual(included),
                "Incorrect common order for header subset " + mask);
        }
        var oldClassification = expected.Select(item => item.Action == HistoryHeaderAction.Bookmark
            ? (item.Action, HistoryHeaderVisibility.TemporaryOnAllCards) : item).ToArray();
        var swapped = all.ToArray();
        (swapped[1], swapped[4]) = (swapped[4], swapped[1]);
        Require(!oldClassification.SequenceEqual(expected) && !swapped.SequenceEqual(all),
            "The old bookmark classification and swapped control order are negative controls.");
    }

    public static void RecentRange()
    {
        var policy = new HistoryPresentation();
        string[] history = ["new", "next", "third", "fourth"];
        var empty = new HashSet<string>(StringComparer.Ordinal);
        double Height(string _, bool preview) => preview ? 30 : 100;
        void Update(IReadOnlySet<string> visible) => policy.Recalculate(history, Height, 235, visible);
        void Require(bool condition, string detail)
        {
            if (!condition) throw new InvalidOperationException(detail);
        }
        Update(empty);
        Require(!policy.IsCollapsed("new") && !policy.IsCollapsed("next") && policy.IsCollapsed("third"),
            "Only consecutive full-height cards fit in the initial protected range.");
        Require(policy.OldestProtectedId == "next", "Opening a conversation should start at the beginning of its protected range.");
        policy.Collapse("new");
        Update(empty);
        Require(policy.IsCollapsed("new") && !policy.IsCollapsed("third") && policy.IsCollapsed("fourth"),
            "A manual collapse already in the protected range admits the next full card only.");
        Require(policy.OldestProtectedId == "third", "A manual collapse can extend the initial visible range.");
        policy.Expand("new"); // restores its full budget
        Update(new HashSet<string>(["third"], StringComparer.Ordinal));
        Require(!policy.IsCollapsed("third"), "An on-screen card remains open when leaving protection.");
        policy.LeftDisplay(["third"]);
        Require(policy.IsCollapsed("third"), "An older card collapses once no longer displayed.");
        policy.Expand("third");
        Require(!policy.IsCollapsed("third") && policy.IsCollapsed("fourth"), "Manual expansion is local.");
        policy.LeftDisplay(["third", "new"]);
        Require(policy.IsCollapsed("third") && !policy.IsCollapsed("new"), "The protected card must not auto-collapse.");
        policy.Recalculate(history, Height, 45, empty);
        Require(!policy.IsCollapsed("new") && policy.IsCollapsed("next") && policy.OldestProtectedId == "new",
            "An oversized latest message remains the only protected opening card.");
        policy.Recalculate([], Height, 235, empty);
        Require(policy.OldestProtectedId is null, "An empty view must not retain a stale opening anchor.");
    }

    public static void ThreadedHistoryAndDrafts()
    {
        var time = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        ChatMessage Message(long seq, string id, string? topic, long position = 0, string? title = null) =>
            new ChatMessage(seq, id, "assistant", id + "\nsecond line", null, time.AddSeconds(seq / 2))
            {
                Thread = topic is null ? null : new ThreadMembership(topic, position),
                ThreadTitle = title
            };
        ChatMessage[] history =
        [
            Message(4, "B2", "B", 2, "Topic B"),
            Message(1, "A1", "A", 1, "Preliminary"),
            Message(2, "B1", "B", 1, "Topic B"),
            Message(3, "loose", null),
            Message(5, "A2", "A", 2, "Final A"),
            Message(6, "A3", "A", 3, "Final A")
        ];
        static void Require(bool state, string detail)
        {
            if (!state) throw new InvalidOperationException(detail);
        }
        var grouped = ConversationHistory.Project(history, new HashSet<string>(["A1", "A3", "loose"]), false, null);
        Require(grouped.Select(row => row.Id).SequenceEqual(["loose", "thread:B", "thread:A", "A1", "A3"]),
            "Rows must interleave by latest activity, then expand only unread messages.");
        Require(grouped[2].IsSummary && grouped[2].Title == "Final A" && grouped[2].Excerpt == "A3",
            "A summary has no message identity and uses the latest title and excerpt.");
        var read = ConversationHistory.Project(history, new HashSet<string>(["A3"]), false, null);
        Require(read.All(r => r.Id != "A1") && read.Any(r => r.Id == "A3"),
            "Clearing one unread never clears another.");
        var chronology = ConversationHistory.Project(history, new HashSet<string>(), true, null);
        Require(chronology.Select(row => row.Id).SequenceEqual(["A1", "B1", "loose", "B2", "A2", "A3"]) &&
            chronology[0].Title == "Final A" && chronology.All(r => !r.IsSummary),
            "Chronological view retains all IDs and labels the thread without summaries.");
        var detail = ConversationHistory.Project(history, new HashSet<string>(), false, "A");
        Require(detail.Select(row => row.Id).SequenceEqual(["A1", "A2", "A3"]),
            "Detail retains read cards and uses stable membership order.");

        var single = Message(7, "single", "C", 1, "Private title");
        var singleUnread = new HashSet<string>([single.Id]);
        var standalone = ConversationHistory.Project([..history, single], singleUnread, false, null);
        Require(standalone[^1] is { IsSummary: false, ShowsThreadTitle: true, IsStandaloneThreadCard: true,
            ThreadId: "C", Title: "Private title" } && standalone[^1].Message == single,
            "A singleton exposes its existing title on the original card, without a summary or lost membership.");
        Require(standalone.First(row => row.Id == "loose") is { ShowsThreadTitle: false, ThreadId: null },
            "An unassigned legacy message has no fabricated title or membership.");
        var readStandalone = ConversationHistory.Project([..history, single], new HashSet<string>(), false, null);
        Require(readStandalone[^1].Id == single.Id && readStandalone[^1].ShowsThreadTitle,
            "Reading a singleton does not remove it from the list.");
        var second = Message(8, "second", "C", 2, "Topic C");
        var joined = ConversationHistory.Project([..history, single, second], singleUnread, false, null);
        Require(joined[^2] is { Id: "thread:C", IsSummary: true } &&
            joined[^1] is { Id: "single", ShowsThreadTitle: true },
            "A second message promotes the singleton to one summary and the unread preview.");
        Require(ConversationHistory.Project([single], singleUnread, true, null)[0] is
                { ShowsThreadTitle: true, IsStandaloneThreadCard: false } &&
            ConversationHistory.Project([single], singleUnread, false, "C")[0] is
                { ShowsThreadTitle: true, IsStandaloneThreadCard: false },
            "Only the grouped-list singleton carries the standalone projection flag; detail and chronology keep their own read projection.");

        var drafts = new ConversationDrafts();
        drafts.Write("new note");
        drafts.Observe("A");
        Require(drafts.Target is null && drafts.LabelTarget == "A" && drafts.Destination.StartNew,
            "The disabled state offers a candidate without changing the new-message draft.");
        drafts.Toggle();
        Require(drafts.Target == "A" && drafts.Text.Length == 0, "Starting a reply uses the current target buffer.");
        drafts.Write("first draft");
        drafts.Observe("B");
        Require(drafts.Candidate == "B" && drafts.Target == "A" && drafts.Text == "first draft",
            "A new visible row cannot redirect the active draft.");
        drafts.Observe("B", explicitOpen: true);
        Require(drafts.Target == "B" && drafts.Text.Length == 0, "An explicit open switches reply destination.");
        drafts.Observe("A");
        Require(drafts.Target == "B" && drafts.Text.Length == 0, "Returning to a different list row must not redirect an empty fixed reply.");
        drafts.ReleaseEmptyReply();
        Require(drafts.Destination.StartNew && !drafts.ReplyEnabled && drafts.LabelTarget == "A" &&
            drafts.Text == "new note", "Returning to the list with an empty reply must restore the new-message draft and leave the candidate unfixed.");
        drafts.ReleaseEmptyReply();
        Require(drafts.Destination.StartNew && drafts.Text == "new note", "An additional list return must not pin a reply.");
        drafts.Observe(null);
        Require(drafts.LabelTarget is null, "An unfixed reply with no visible candidate has no label.");
        drafts.Observe("A");
        Require(drafts.LabelTarget == "A" && drafts.Destination.StartNew, "The visible thread updates the label without selecting a destination.");
        drafts.Toggle();
        Require(drafts.Target == "A" && drafts.ReplyEnabled, "Pin the current candidate, not the previously fixed reply.");
        drafts.Observe("B", explicitOpen: true);
        drafts.Write("second draft");
        drafts.Observe("A", explicitOpen: true);
        Require(drafts.Text == "first draft" && drafts.Destination.ThreadId == "A", "Per-thread draft recovery failed.");
        drafts.Toggle();
        Require(drafts.Text == "new note" && drafts.Destination.StartNew, "Turning reply off restores the new draft.");
        drafts.Observe("B", explicitOpen: true);
        Require(drafts.ReplyEnabled && drafts.Target == "B" && drafts.Text == "second draft",
            "Explicitly opening another thread enables replying and restores its own draft.");
        drafts.Toggle();
        Require(drafts.Text == "new note" && drafts.Destination.StartNew,
            "New-message draft remains intact after opening a thread with reply previously off.");
        drafts.Toggle();
        Require(drafts.Target == "B" && drafts.Text == "second draft", "Reenabling reply restores the selected thread draft.");
        drafts.Observe(null);
        drafts.ReleaseEmptyReply();
        Require(drafts.Target == "B" && drafts.Text == "second draft", "Returning to the list cannot redirect a nonempty draft.");
        drafts.Write("");
        Require(drafts.Target == "B" && !drafts.Destination.StartNew, "A fixed reply remains selected after clearing its draft.");
        drafts.Toggle();
        Require(drafts.LabelTarget is null && drafts.Destination.StartNew, "Only releasing the fixed reply clears its destination.");

        var fresh = new ThreadDestination(true, null);
        var topicB = new ThreadDestination(false, "B");
        drafts.ReleaseEmptyReply();
        drafts.Write("sent text");
        drafts.Observe("B", explicitOpen: true);
        drafts.Write("other topic draft");
        Require(drafts.ClearAccepted(fresh, "sent text") && drafts.Destination == topicB &&
            drafts.Text == "other topic draft", "Reconcile only the exact draft which was accepted.");
        drafts.Restore(fresh, "recovered text", select: false);
        Require(drafts.Destination == topicB && drafts.Text == "other topic draft",
            "Recovering a stored request must not redirect an already open detail.");
        Require(!drafts.ClearAccepted(fresh, "old text"),
            "A delayed receipt must not clear different text in the same destination.");
        drafts.Write("");
        drafts.ReleaseEmptyReply(hasAttachments: true);
        Require(drafts.Destination == topicB, "An attachment is enough to retain a fixed reply on list return.");
        drafts.ReleaseEmptyReply();
        Require(drafts.Destination == fresh && drafts.Text == "recovered text",
            "The new-message slot remains available without overwriting either reply draft.");
    }

    public static void ThreadSummaryTimes()
    {
        var epoch = new DateTimeOffset(2024, 12, 31, 23, 0, 0, TimeSpan.Zero);
        var times = new[] { epoch.AddMinutes(1), epoch.AddMinutes(2), epoch.AddHours(2), epoch.AddHours(3) };
        ChatMessage Make(long seq, string id, string? thread, long position, int at, string role, string? reply = null) =>
            new(seq, id, role, id, reply, times[at])
            {
                Thread = thread is null ? null : new ThreadMembership(thread, position),
                ThreadTitle = thread
            };
        void Require(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }

        // Independent cases: the most recent user request, reply, proactive
        // notification, and any additional role all count as real utterances.
        var cases = new[] { ("user", (string?)null), ("assistant", "request"), ("assistant", null), ("system", null) };
        foreach (var (role, reply) in cases)
        {
            var a1 = Make(90, "a1", "A", 2, 0, "user");
            var a2 = Make(1, "a2", "A", 1, 2, role, reply);
            var b1 = Make(3, "b1", "B", 1, 1, "assistant");
            var b2 = Make(4, "b2", "B", 2, 1, "assistant");
            var single = Make(5, "single", "S", 1, 3, "assistant");
            var loose = Make(6, "loose", null, 0, 0, "assistant");
            ChatMessage[] source = [a1, a2, b1, b2, single, loose];
            var unread = new HashSet<string>(["a1"]);
            void Check(ChatMessage[] input, (string Id, DateTimeOffset? Time)[] expected, string label)
            {
                var rows = ConversationHistory.Project(input, unread, false, null);
                Require(rows.Select(r => (r.Id, r.LatestMessageAt)).SequenceEqual(expected), label + ": " + role);
                Require(rows.Where(r => !r.IsSummary).All(r => r.LatestMessageAt is null),
                    "Individual cards never duplicate their original message date.");
            }
            (string, DateTimeOffset?)[] initial = [("loose", null), ("thread:B", times[1]), ("thread:A", times[2]), ("a1", null), ("single", null)];
            Check(source, initial, "Original time, regardless of sequence or membership position");
            Check(source.Reverse().ToArray(), initial, "Reprojection/restart order");
            Check([a1 with { ThreadTitle = "改名" }, a2 with { ThreadTitle = "改名" }, b1, b2, single, loose],
                initial, "Rename must not create a date or unread record");
            Check([a1, a2 with { Thread = new ThreadMembership("B", 3), ThreadTitle = "B" }, b1, b2, single, loose],
                [("loose", null), ("a1", null), ("thread:B", times[2]), ("single", null)], "Moving the latest message recomputes both memberships");
            var arrival = Make(100, "arrived", "A", 3, 3, "user");
            Check([..source, arrival],
                [("loose", null), ("thread:B", times[1]), ("single", null), ("thread:A", times[3]), ("a1", null)],
                "New utterance advances only its summary; equal time uses existing sequence ordering");
            Require(ConversationHistory.Project(source, unread, false, "A").All(r => r.LatestMessageAt is null) &&
                ConversationHistory.Project(source, unread, true, null).All(r => r.LatestMessageAt is null),
                "Detail and chronological views keep their existing date headers.");
        }

        var local = new DateTimeOffset(new DateTime(2026, 12, 25, 23, 45, 6, DateTimeKind.Local));
        Require(HistoryTimestampText.Message(local) == "12/25 23:45" &&
            HistoryTimestampText.Summary(local, 2026) == "12/25 23:45" &&
            HistoryTimestampText.Summary(local, 2027) == "2026/12/25 23:45" &&
            HistoryTimestampText.Full(local) == "2026/12/25 23:45:06",
            "Existing local format, different year and full tooltip must be deterministic.");
    }

    public static void IdleDisplay()
    {
        var timer = new HistoryIdlePresentation();
        void Require(bool condition, string detail)
        {
            if (!condition) throw new InvalidOperationException(detail);
        }

        ChatMessage Item(long order, string id, string? thread, string role = "assistant") =>
            new(order, id, role, id, null, DateTimeOffset.UnixEpoch.AddSeconds(order))
            { Thread = thread is null ? null : new ThreadMembership(thread, order) };

        ChatMessage[] messages =
        [
            Item(1, "loose-before", null, "user"),
            Item(2, "old-a", "A", "user"),
            Item(3, "new-b", "B"),
            Item(4, "loose-middle", null, "user"),
            Item(5, "new-a", "A"),
            Item(6, "loose-last", null, "user")
        ];
        var unread = new HashSet<string>(["new-b", "new-a"], StringComparer.Ordinal);
        var grouped = ConversationHistory.Project(messages, unread, false, null);
        var boundary = HistoryIdlePresentation.ProtectedStart(grouped, unread);
        Require(grouped.Skip(boundary).Select(row => row.Id).SequenceEqual(
            ["new-b", "loose-middle", "thread:A", "new-a", "loose-last"]),
            "An unread singleton must protect itself and the entire newer suffix without a summary.");
        var onlyGroupedUnread = new HashSet<string>(["new-a"], StringComparer.Ordinal);
        var multi = ConversationHistory.Project(messages, onlyGroupedUnread, false, null);
        Require(multi.Skip(HistoryIdlePresentation.ProtectedStart(multi, onlyGroupedUnread)).Select(row => row.Id)
            .SequenceEqual(["thread:A", "new-a", "loose-last"]),
            "The first unread in a multi-message thread still protects its summary and the newer suffix.");
        var detail = ConversationHistory.Project(messages, unread, false, "A");
        Require(HistoryIdlePresentation.ProtectedStart(detail, unread) == 1,
            "Only the current detail's unread contributes to its boundary.");
        unread.Remove("new-a");
        Require(HistoryIdlePresentation.ProtectedStart(detail, unread) == detail.Length,
            "With no local unread, all cards are eligible even if another thread is unread.");
        var chronological = ConversationHistory.Project(messages, unread, true, null);
        Require(HistoryIdlePresentation.ProtectedStart(chronological, unread) == 2,
            "Chronological history keeps the unread card and every later message.");
        Require(HistoryIdlePresentation.ProtectedStart(grouped, new HashSet<string>()) == grouped.Length,
            "An unread-free view has no protected suffix.");

        foreach (var minutes in HistoryIdlePresentation.Choices.Where(n => n > 0))
        {
            timer.Configure(minutes);
            var dim = TimeSpan.FromMinutes(minutes - 1);
            var hide = TimeSpan.FromMinutes(minutes);
            Require(!timer.Advance(dim - TimeSpan.FromMilliseconds(1)), "The stage must not change early.");
            Require(timer.Advance(dim) && timer.Stage == HistoryIdleStage.Dimmed, "The warning starts one minute before hiding.");
            timer.Interact();
            Require(timer.Stage == HistoryIdleStage.Normal, "Reading after warning clears the fade.");
            Require(timer.Advance(hide) && timer.Stage == HistoryIdleStage.Hidden, "The hide boundary must be inclusive.");
            timer.Interact();
            Require(timer.Stage == HistoryIdleStage.Hidden, "Input that is not navigation must not fetch the old page.");
            timer.Restart();
            Require(timer.Stage == HistoryIdleStage.Normal, "An explicit navigation restores normal presentation.");
        }
        timer.Configure(3);
        Require(timer.Advance(TimeSpan.FromMinutes(2), protectHistory: true) &&
            timer.Stage == HistoryIdleStage.Normal &&
            timer.ComposerStage(false, false, []) == HistoryIdleStage.Dimmed,
            "A selection holds only the history stage, not the elapsed clock.");
        Require(timer.Advance(TimeSpan.FromMinutes(3), protectHistory: true) &&
            timer.Stage == HistoryIdleStage.Normal &&
            timer.ComposerStage(true, true, []) == HistoryIdleStage.Normal &&
            timer.ComposerStage(false, false, []) == HistoryIdleStage.Hidden,
            "History and composer protection are separate from each other and elapsed time.");
        Require(timer.Advance(TimeSpan.FromMinutes(3), protectHistory: false) && timer.Stage == HistoryIdleStage.Hidden,
            "Releasing protection after expiry must not grant a new idle window.");
        timer.Configure(3);
        timer.Advance(TimeSpan.FromMinutes(2));
        var dimmed = timer.RowStage(0, 1);
        var normal = timer.RowStage(1, 1);
        Require(timer.ComposerStage(false, true, [dimmed, normal]) == HistoryIdleStage.Normal &&
            timer.ComposerStage(false, true, [dimmed]) == HistoryIdleStage.Dimmed &&
            timer.ComposerStage(false, false, []) == HistoryIdleStage.Dimmed,
            "Use the highest offered row, with the same timer when history is closed or empty.");
        timer.Advance(TimeSpan.FromMinutes(3));
        Require(timer.ComposerStage(true, true, []) == HistoryIdleStage.Normal &&
            timer.ComposerStage(false, true, []) == HistoryIdleStage.Hidden &&
            timer.ComposerStage(false, true, [timer.RowStage(1, 1)]) == HistoryIdleStage.Normal &&
            timer.ComposerStage(false, false, []) == HistoryIdleStage.Hidden,
            "Draft/activity protection precedes visible history, and only an offered protected row outranks expiry.");
        timer.Interact();
        Require(timer.ComposerStage(false, false, []) == HistoryIdleStage.Normal &&
            timer.ComposerStage(false, true, []) == HistoryIdleStage.Hidden,
            "The timer can rearm for input alone without revealing expired history.");
        timer.Configure(0);
        Require(!timer.Advance(TimeSpan.FromHours(1)) && timer.Stage == HistoryIdleStage.Normal,
            "The off setting must prevent both stages.");
        timer.Configure(-3);
        Require(timer.Minutes == 3, "An unsupported choice must use the default.");
    }

    public static void Bookmarks()
    {
        static void Require(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }
        ChatMessage M(long seq, string id, string role, string? thread = null) =>
            new(seq, id, role, "body " + id, null, DateTimeOffset.UnixEpoch.AddSeconds(seq))
            { Thread = thread is null ? null : new ThreadMembership(thread, seq), ThreadTitle = thread };
        var old = M(1, "old", "user", "A");
        var both = M(2, "both", "assistant", "A");
        var unreadOnly = M(3, "unread", "assistant", "A");
        var neither = M(4, "neither", "user", "A");
        var loose = M(5, "legacy", "assistant");
        var singleton = M(6, "single", "user", "B");
        ChatMessage[] messages = [old, both, unreadOnly, neither, loose, singleton];
        var directory = Path.Combine(Path.GetTempPath(), "history-marks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var store = new DesktopPreferencesStore(directory);
            var prefs = store.Load();
            Require(prefs.BookmarkIds.Count == 0, "Old settings default to no marks.");
            prefs.Observe(messages, 6);
            prefs.UnreadIds.UnionWith([both.Id, unreadOnly.Id]);
            prefs.BookmarkIds.UnionWith([old.Id, both.Id, loose.Id, singleton.Id, "not-loaded"]);
            store.Save(prefs);
            prefs = store.Load();
            Require(prefs.BookmarkIds.SetEquals(["old", "both", "legacy", "single", "not-loaded"]), "Marks survive restart by exact ID.");
            var grouped = ConversationHistory.Project(messages, prefs.UnreadIds, false, null, bookmarks: prefs.BookmarkIds);
            Require(grouped.Select(r => r.Id).SequenceEqual(["thread:A", "old", "both", "unread", "legacy", "single"]),
                "Grouped preview union must contain both marks once, including one-message and legacy history.");
            var marked = ConversationHistory.Bookmarked(messages, prefs.BookmarkIds, [], [], []);
            Require(marked.Select(r => r.Id).SequenceEqual(["old", "both", "legacy", "single"]),
                "Exact chronological mark view omits unread-only, summary and missing IDs.");
            bool Known(string id) => id is "A" or "B";
            foreach (var prior in new string?[] { null, "A", "B" })
            foreach (var chronological in new[] { false, true })
            {
                Require(ConversationHistory.ThreadCardTarget(marked, old.Id, true, chronological, prior, Known) == "A" &&
                    ConversationHistory.ThreadCardTarget(marked, singleton.Id, true, chronological, prior, Known) == "B" &&
                    ConversationHistory.ThreadCardTarget(marked, loose.Id, true, chronological, prior, Known) is null &&
                    ConversationHistory.ThreadCardTarget(marked, unreadOnly.Id, true, chronological, prior, Known) is null &&
                    ConversationHistory.ThreadCardTarget(marked, singleton.Id, true, chronological, prior, id => id == "A") is null,
                    "Bookmark target follows the current authoritative projected row, not the hidden prior thread, a filtered-out row or revoked authority.");
                Require(ConversationHistory.ThreadCardTarget(grouped, singleton.Id, false, chronological, prior, Known) ==
                    (!chronological && prior is null ? "B" : null),
                    "Ordinary list activation remains bounded to its actual source.");
            }
            prefs.UnreadIds.Remove(both.Id);
            prefs.Observe(messages, 6);
            Require(prefs.BookmarkIds.Contains(both.Id) && prefs.UnreadIds.SetEquals([unreadOnly.Id]), "Read and repeated observation cannot remove a bookmark.");
            var moved = old with { Thread = new ThreadMembership("B", 7), ThreadTitle = "renamed" };
            messages[0] = moved;
            Require(ConversationHistory.Bookmarked(messages, prefs.BookmarkIds, [], [], []).First().ThreadId == "B",
                "Move and rename change projection, never mark identity.");
            Require(prefs.BookmarkIds.Remove(old.Id) && prefs.UnreadIds.SetEquals([unreadOnly.Id]), "Explicit unmark never changes unread.");
            store.Save(prefs);
            Require(!store.Load().BookmarkIds.Contains(old.Id), "Unmark persists across restart.");
            var timer = new HistoryIdlePresentation();
            foreach (var minutes in new[] { 2, 3, 5 })
            {
                timer.Configure(minutes);
                var offered = new[] { both.Id };
                Require(HistoryIdlePresentation.HasVisibleBookmark(prefs.BookmarkIds, offered), "A currently offered marked card is protected.");
                timer.Advance(TimeSpan.FromMinutes(minutes), protectHistory: true);
                Require(timer.Stage == HistoryIdleStage.Normal && timer.RowStage(0, 1, true) == HistoryIdleStage.Hidden,
                    "Display hold keeps history normal without stopping elapsed input hide.");
                Require(!HistoryIdlePresentation.HasVisibleBookmark(prefs.BookmarkIds, [unreadOnly.Id]), "Remote/offscreen marks never hold the visible range.");
                timer.Advance(TimeSpan.FromMinutes(minutes), protectHistory: false);
                Require(timer.Stage == HistoryIdleStage.Hidden, "Leaving protection reuses elapsed expiry; no clock reset.");
                Require(timer.ProtectVisibleBookmark() && timer.Stage == HistoryIdleStage.Normal &&
                    timer.RowStage(0, 1, true) == HistoryIdleStage.Hidden,
                    "A mark already on-screen via unread suffix is protected during reprojection without extending clock.");
                timer.Advance(TimeSpan.FromMinutes(minutes), protectHistory: false);
                Require(timer.Stage == HistoryIdleStage.Hidden, "Losing that displayed mark immediately reapplies elapsed expiry.");
                timer.Restart();
                Require(timer.Stage == HistoryIdleStage.Normal, "Explicit navigation resumes normal presentation.");
            }
            var noUnread = new HashSet<string>();
            Require(HistoryIdlePresentation.ProtectedStart(marked, noUnread) == marked.Length,
                "Bookmark does not count as unread-suffix protection.");
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    public static void PreviewPreferences()
    {
        var root = Path.Combine(Path.GetTempPath(), "history-preview-settings-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var store = new DesktopPreferencesStore(root);
            var p = store.Load();
            if (p.HistoryPreviewLines != 3) throw new InvalidOperationException("The default and older files should use three preview lines.");
            if (!p.ConversationPaperTransparency) throw new InvalidOperationException("New profile must default to translucent paper.");
            // An actual legacy JSON shape has no key; the default must not
            // silently become false when deserializing an existing profile.
            File.WriteAllText(Path.Combine(root, "desktop-ui.json"), "{\"layoutVersion\":2,\"historyPreviewLines\":3}");
            p = new DesktopPreferencesStore(root).Load();
            if (!p.ConversationPaperTransparency) throw new InvalidOperationException("Legacy profile must default to translucent paper.");
            p.ConversationPaperTransparency = false;
            store.Save(p);
            p = new DesktopPreferencesStore(root).Load();
            if (p.ConversationPaperTransparency) throw new InvalidOperationException("Explicit OFF must survive a new store and load.");
            p.ConversationPaperTransparency = true;
            store.Save(p);
            if (!new DesktopPreferencesStore(root).Load().ConversationPaperTransparency) throw new InvalidOperationException("Explicit ON must survive a new store and load.");
            p.HistoryPreviewLines = 5;
            store.Save(p);
            if (store.Load().HistoryPreviewLines != 5) throw new InvalidOperationException("The user's choice did not survive restart.");
            if (p.HistoryAutoHideMinutes != 3) throw new InvalidOperationException("The default idle duration must be three minutes.");
            p.HistoryAutoHideMinutes = 0;
            store.Save(p);
            if (store.Load().HistoryAutoHideMinutes != 0) throw new InvalidOperationException("The off setting must survive restart.");
            p.HistoryAutoHideMinutes = 17;
            p.HistoryPreviewLines = 50;
            store.Save(p);
            if (store.Load().HistoryAutoHideMinutes != 3) throw new InvalidOperationException("The invalid idle duration was not normalized.");
            if (store.Load().HistoryPreviewLines != 3) throw new InvalidOperationException("An invalid preview count was not normalized.");
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
