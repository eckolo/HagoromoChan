using HagoromoChan.Contracts;
using HagoromoChan.Desktop;
using HagoromoChan.Relay;

internal static class ReaderWorkActivityChecks
{
    private static readonly DateTimeOffset Epoch = new(2026, 12, 29, 10, 0, 0, TimeSpan.Zero);
    private const string Owner = "fixture-owner";
    private static readonly CloudConversationIdentity Identity = new("chatgpt", Owner, "reader-fixture");
    private static readonly string Thread = Guid.NewGuid().ToString("D");
    private static readonly string OtherThread = Guid.NewGuid().ToString("D");
    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now = Epoch;
        public override DateTimeOffset GetUtcNow() => Now;
        public override long GetTimestamp() => Now.UtcTicks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    }
    private static void Check(bool condition, string reason)
    {
        if (!condition) throw new InvalidOperationException(reason);
    }

    public static void Contract()
    {
        var clock = new Clock();
        var source = new CloudReaderActivityTracker(clock);
        var session = Guid.NewGuid();
        var nextSession = Guid.NewGuid();
        var op = new CloudReaderOperation(Guid.NewGuid(), "chatgpt", Owner, "history",
            Identity, null, Epoch.AddSeconds(10));
        var grant = true;
        source.Authorize(session, Owner, Epoch.AddSeconds(5), () => grant);
        Check(source.Snapshot().Running.Length == 0, "authorization does not start work");
        Check(source.Begin(nextSession, op, Thread, Identity) is null &&
              source.Begin(session, op with { Kind = "catalog_recent" }, null) is null &&
              source.Begin(session, op with { AccountScope = "foreign" }, Thread, Identity) is null &&
              source.Begin(session, op, Thread, Identity with { ConversationId = "another" }) is null &&
              source.Begin(session, op, "unbound-thread", Identity) is null &&
              source.Begin(session, op, "cloud_" + Guid.NewGuid().ToString("N"), Identity) is null,
            "wrong epoch, kind, scope, conversation and thread cannot start");
        using var lease = source.Begin(session, op, Thread, Identity);
        Check(lease is not null && source.Begin(session, op, Thread, Identity) is null,
            "only exact running operation; duplicate rejected");
        var preview = source.Snapshot();
        Check(preview.Running.Single().OperationId == op.RequestId &&
              preview.Running.Single().StartedAt == Epoch &&
              preview.Running.Single().OperationExpiresAt == Epoch.AddSeconds(5),
            "source time and original authority deadline exact");

        var desktop = new ReaderWorkActivityObservation();
        desktop.Observe(preview, session, Epoch, Epoch, 1000, 1000);
        Check(desktop.Current(session, Thread, 1000) is null, "short processing skipped");
        clock.Now = Epoch.AddMilliseconds(1000);
        var sample = source.Snapshot();
        desktop.Observe(sample, session, clock.Now.AddMilliseconds(-10), clock.Now, 1990, 2000);
        Check(desktop.Current(session, Thread, 2000)?.OperationId == op.RequestId.ToString("D") &&
              desktop.Current(session, OtherThread, 2000) is null &&
              desktop.Current(nextSession, Thread, 2000) is null, "fresh exact visible thread only");
        Check(desktop.Current(session, Thread, 2999) is not null &&
              desktop.Current(session, Thread, 3000) is null, "absolute observation lease is not perpetual");
        desktop.Observe(sample, session, clock.Now, clock.Now.AddMilliseconds(100), 2000, 2100);
        Check(desktop.Current(session, Thread, 3000) is null, "same version cannot extend lease");
        source.Authorize(session, Owner, Epoch.AddSeconds(30), () => grant);
        Check(source.Snapshot().Running.Single().OperationExpiresAt == Epoch.AddSeconds(5),
            "renewal cannot lengthen old operation authority");
        lease!.Dispose();
        var ended = source.Snapshot();
        Check(ended.Running.Length == 0 && source.Begin(session, op, Thread, Identity) is null,
            "actual end removes immediately; completed operation cannot resume");
        desktop.Observe(ended, session, clock.Now, clock.Now, 2100, 2100);
        desktop.Observe(sample, session, clock.Now, clock.Now, 2101, 2101);
        Check(desktop.Current(session, Thread, 2101) is null, "old running cannot revive after end");
        var faults = new ReaderWorkActivityObservation();
        var forged = sample with { Sequence = ended.Sequence + 1, Actor = "unverified-worker" };
        faults.Observe(forged, session, clock.Now, clock.Now, 2102, 2102);
        Check(faults.Current(session, Thread, 2102) is null, "wrong actor");
        faults.Observe(sample with { Sequence = ended.Sequence + 2 }, session,
            clock.Now, clock.Now.AddSeconds(2), 2100, 4100);
        Check(faults.Current(session, Thread, 4100) is null, "late receipt rejected");

        faults.Observe(sample with { Sequence = ended.Sequence + 3, Running = [sample.Running[0] with { ElapsedMs = 1 }] },
            session, clock.Now, clock.Now, 4200, 4200);
        Check(faults.Current(session, Thread, 4200) is null, "UTC-only age cannot substitute for monotonic elapsed");

        var catalog = new CloudReaderOperation(Guid.NewGuid(), "chatgpt", Owner, "catalog",
            null, null, Epoch.AddMinutes(1));
        using var catalogLease = source.Begin(session, catalog, null);
        clock.Now = clock.Now.AddSeconds(1);
        var catalogSample = source.Snapshot();
        desktop.Observe(catalogSample, session, clock.Now, clock.Now, 5000, 5000);
        Check(desktop.Current(session, null, 5000)?.OperationId == catalog.RequestId.ToString("D"),
            "initial list has legitimate account-wide evidence");
        grant = false;
        Check(source.Snapshot().SessionId is null && source.Snapshot().Running.Length == 0, "revoked grant fails closed");
        source.Revoke(session);
        source.Authorize(nextSession, Owner, Epoch.AddMinutes(1), () => true);
        Check(source.Snapshot().SessionId == nextSession && source.Snapshot().Running.Length == 0,
            "new generation does not inherit active old scope");
        catalogLease!.Dispose();
        desktop.Observe(catalogSample, nextSession, clock.Now, clock.Now, 5100, 5100);
        Check(desktop.Current(nextSession, null, 5100) is null, "old generation snapshot rejected");
    }

    public static void Coordinator()
    {
        var clock = new Clock();
        using var store = new ChatStore(":memory:");
        using var mailbox = new CloudReaderMailbox("chatgpt", Owner, clock);
        var sync = new CloudReadSession(store, clock);
        var session = sync.AttachAuthorizedReader(mailbox);
        sync.Activity.Authorize(session, Owner, Epoch.AddMinutes(10), () => true);
        var meta = new CloudConversationMetadata(Identity, "chat", "fixture", true, null, null,
            Epoch, Epoch, "fixture");
        var initial = sync.EnumerateAsync(session, CancellationToken.None);
        var pending = mailbox.PendingOperations().Single();
        Check(sync.Activity.BeginCount == 0 && sync.Activity.Snapshot().Running.Length == 0,
            "initial pending provider wait has no work evidence");
        mailbox.Complete(new(pending, "available", new([meta], null), null));
        initial.GetAwaiter().GetResult();
        Check(sync.Activity.BeginCount == 1 && sync.Activity.Snapshot().Running.Length == 0,
            "real initial response comparison ran, then ended");
        var id = sync.View().Catalog.Single().ThreadId;
        var firstHistory = sync.RequestHistoryAsync(session, id, null, CancellationToken.None, userInitiated: true);
        pending = mailbox.PendingOperations().Single();
        Check(sync.Activity.BeginCount == 1 && sync.Activity.Snapshot().Running.Length == 0,
            "explicit history IO wait has no work evidence");
        mailbox.Complete(new(pending, "available", null,
            new(Identity, null, [new("answer", "assistant", "fixture", Epoch, Epoch, null, true, true)], null)));
        firstHistory.GetAwaiter().GetResult();
        Check(sync.Activity.BeginCount == 2 && sync.Activity.Snapshot().Running.Length == 0,
            "real explicit history comparison used exact receipt and finished");
        var background = sync.RequestHistoryAsync(session, id, null, CancellationToken.None);
        pending = mailbox.PendingOperations().Single();
        mailbox.Complete(new(pending, "available", null,
            new(Identity, null, [new("answer", "assistant", "fixture", Epoch, Epoch, null, true, true)], null)));
        background.GetAwaiter().GetResult();
        Check(sync.Activity.BeginCount == 2, "unmarked history and automatic history do not activate");
        var rescan = sync.EnumerateAsync(session, CancellationToken.None);
        pending = mailbox.PendingOperations().Single();
        mailbox.Complete(new(pending, "available", new([meta], null), null));
        rescan.GetAwaiter().GetResult();
        Check(sync.Activity.BeginCount == 2, "subsequent catalog re-enumeration not initial work");
        sync.Detach(session);
        Check(sync.Activity.Snapshot().SessionId is null, "detaching invalidates actor generation");
    }

    public static void Playback()
    {
        CharacterReactionState Make(bool custom = false, bool available = true)
        {
            var state = new CharacterReactionState(custom, (min,max) => min,
                key => key != WorkActivityCells.Artwork || available);
            state.ObserveStartup(true, true, 0);
            state.Sample(1020);
            return state;
        }
        ReactionFrame Observe(CharacterReactionState s, long now, string? id = "fixture")
        {
            s.ObserveReaderActivity(id, id is null ? 0 : now + 1000, now);
            return s.Sample(now);
        }
        var state = Make();
        Check(Observe(state, 1100).Pose != ReactionPose.WorkActivity, "first evidence not enough");
        Check(Observe(state, 1600).Pose != ReactionPose.WorkActivity, "short observation not enough");
        // A fresh sample must precede expiry; exactly the old expiry cannot
        // silently grant an additional continuity interval.
        var started = Observe(state, 2100);
        Check(started.Pose == ReactionPose.WorkActivity && started.ArtworkCell == 1, "fresh sustained work starts once");
        var runtime=(WorkActivityPlayback)typeof(CharacterReactionState)
            .GetField("_workPlayback",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.GetValue(state)!;
        Check(runtime.ActiveTrigger==MotionTriggerId.ReaderObserved&&runtime.ActiveMotion==new MotionRef(MotionId.Reader)&&
            runtime.ActiveSource=="fixture","resolved motion, trigger and triggering operation pinned at actual entry");
        var switched=Make();
        Observe(switched,1100);Observe(switched,1600);Observe(switched,2100);
        var active=(WorkActivityPlayback)typeof(CharacterReactionState)
            .GetField("_workPlayback",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.GetValue(switched)!;
        var replacement=Observe(switched,2130,"other");
        Check(replacement.ArtworkCell==1&&replacement.ElapsedMs==30&&active.ActiveSource=="fixture",
            "new fresh operation updates eligibility without rewriting the active instance source or restarting it");
        for (long now = 2130; now <= 9500; now += 30)
        {
            var frame = Observe(state, now);
            Check(frame.Pose == ReactionPose.WorkActivity && (frame.ArtworkCell < 19 || frame.ArtworkCell is 28 or 29 or 30),
                "live Reader never draws creation or spell");
        }
        state.ObserveReaderActivity(null,0,9500);
        var cells = new HashSet<int>();
        for (long now = 9500; now < 13000; now += 30)
        {
            var f = state.Sample(now);
            if(f.Pose == ReactionPose.WorkActivity) cells.Add(f.ArtworkCell);
        }
        Check(cells.Contains(3) && cells.Contains(1) && state.Sample(13000).Pose != ReactionPose.WorkActivity,
            "expiry traverses authored stowing cells then normal");
        Check(runtime.ActiveTrigger is null&&runtime.ActiveMotion is null&&runtime.ActiveSource is null,
            "natural terminal clears resolved instance source");
        for(long now=13000; now<25000; now+=100)
            Check(Observe(state,now).Pose != ReactionPose.WorkActivity, "same operation never replays after end");
        foreach(var rejected in new[]{Make(custom:true),Make(available:false)})
            for(long now=1100;now<5000;now+=100)
                Check(Observe(rejected,now).Pose != ReactionPose.WorkActivity, "old custom pack or absent artwork falls back");
        CharacterReactionState Started()
        {
            var s=Make();
            Observe(s,1100); Observe(s,1600); Observe(s,2100);
            return s;
        }
        // Cross-check the two independently defined activities at actual
        // trigger boundaries: evidence cannot replace a protected bow,
        // and an explicit mascot close immediately selects the shared bow.
        var startup = new CharacterReactionState(false, (min,max)=>min, _=>true);
        startup.ObserveStartup(true,true,0);
        Check(Observe(startup,0).Pose==ReactionPose.StartupBow &&
              Observe(startup,500).ArtworkCell==3 &&
              Observe(startup,990).ArtworkCell==5,
              "reader observations cannot cut off the protected six-cell bow");
        Check(Observe(startup,1020).Pose==ReactionPose.WorkActivity,
              "sustained fresh Reader evidence starts only after bow boundary");
        var closing=Started();
        closing.ObserveVisibility(true);
        closing.ConversationChanged(true,false,2110,mascotClick:true);
        var closeStart=closing.Sample(2110);
        Check(closeStart is {Pose:ReactionPose.ConversationClose, Artwork:LocalMotionCells.Startup, ArtworkCell:0,
                  DurationMs:1520, SamplingIntervalMs:30},
              "explicit close immediately preempts reader and selects canonical shared bow");
        Check(closing.Sample(2170).ArtworkCell==1 && closing.Sample(2310).ArtworkCell==3 &&
              closing.Sample(3129).ArtworkCell==5 && closing.Sample(3130).Artwork=="frozen" &&
              closing.Sample(3629).Artwork=="frozen" && closing.Sample(3630).Pose!=ReactionPose.WorkActivity,
              "same old shared bow phases and close-only rest; no reader replay");
        var failure = Started();
        failure.Fail(2110);
        Check(failure.Sample(2110).Pose == ReactionPose.Failed,"finite event immediately preempts reader");
        var drag = Started();
        drag.Suspend(true,2110,dragging:true);
        Check(drag.Sample(2110).Pose != ReactionPose.WorkActivity,"drag cancels");
        var off=Started();
        off.SetEnabled(false,2110);
        Check(off.Sample(2110).Pose == ReactionPose.Still,"motion off cancels");
        var shutdown=Started();
        shutdown.BeginShutdown(2110,true);
        Check(shutdown.Sample(2110).Pose == ReactionPose.Shutdown,"shutdown not blocked by stowing");
        var held=Started();
        held.ObservePanelInputHeld(true);
        Check(held.Sample(2110).Pose != ReactionPose.WorkActivity,"actual input priority");
        var cursor=Started();
        cursor.ObserveReaderActivity("fixture",3000,2110,directCursor:true);
        Check(cursor.Sample(2110).Pose != ReactionPose.WorkActivity,"direct cursor priority");
        var unread=Started();
        unread.SetUnread(true,2110);
        Check(unread.Sample(2110).Pose != ReactionPose.WorkActivity,"unread priority");
        var stale=Make();
        Observe(stale,1100);
        Check(Observe(stale,2200).Pose != ReactionPose.WorkActivity,"expired continuity does not start");
    }
}
