using HagoromoChan.Contracts;
using HagoromoChan.Desktop;

internal static class HistoryPresentationChecks
{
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
        drafts.Observe(null);
        drafts.Toggle();
        Require(drafts.Destination.StartNew && drafts.LabelTarget is null, "Unpinning with no visible candidate must clear the outdated label.");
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
        Require(drafts.Target == "B", "An offscreen card cannot redirect a nonempty draft.");
        drafts.Write("");
        Require(drafts.Target == "B" && !drafts.Destination.StartNew, "A fixed reply remains selected after clearing its draft.");
        drafts.Toggle();
        Require(drafts.LabelTarget is null && drafts.Destination.StartNew, "Only releasing the fixed reply clears its destination.");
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
            p.HistoryPreviewLines = 5;
            store.Save(p);
            if (store.Load().HistoryPreviewLines != 5) throw new InvalidOperationException("The user's choice did not survive restart.");
            p.HistoryPreviewLines = 50;
            store.Save(p);
            if (store.Load().HistoryPreviewLines != 3) throw new InvalidOperationException("An invalid preview count was not normalized.");
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
