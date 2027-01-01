using HagoromoChan.Contracts;
using HagoromoChan.Desktop;

internal static class CharacterReactionTests
{
    public static void MotionPreferences()
    {
        var directory = Directory.CreateTempSubdirectory("hagoromo-motion-");
        try
        {
            var file = Path.Combine(directory.FullName, "desktop-ui.json");
            var store = new DesktopPreferencesStore(directory.FullName);
            var defaults = store.Load();
            Check(!defaults.ShouldAnimate(false) && defaults.ShouldAnimate(true), "new installation follows Windows");
            File.WriteAllText(file, """{"reactionsEnabled":false}""");
            Check(!store.Load().ShouldAnimate(true), "old explicit off remains off");
            File.WriteAllText(file, """{"reactionsEnabled":true,"screenX":71}""");
            var settings = store.Load();
            Check(!settings.ShouldAnimate(false) && settings.ShouldAnimate(true), "old on follows Windows");
            settings.FollowWindowsAnimations = false;
            store.Save(settings);
            settings = store.Load();
            Check(settings.ShouldAnimate(false) && settings.ShouldAnimate(true) && settings.ScreenX == 71,
                "app-only override survives restart and preserves other settings");
            settings.ReactionsEnabled = false;
            Check(!settings.ShouldAnimate(false) && !settings.ShouldAnimate(true), "explicit off wins");
        }
        finally
        {
            directory.Delete(true);
        }
    }

    public static void Inbox()
    {
        var inbox = new ReactionInbox();
        var history = new List<ChatMessage> { Row(1, "old"), Row(2, "older") };
        // Entries already inserted by a failed initial read become part of the first baseline.
        Check(inbox.ObserveCompletedRead(history, 2).Count == 0, "initial history");
        history.Add(Row(3, "answer", "request"));
        history.Add(Row(4, "proactive_new"));
        history.Add(new ChatMessage(7, "ahead", "user", "", null, DateTimeOffset.UnixEpoch));
        var fresh = inbox.ObserveCompletedRead(history, 4);
        Check(fresh.Select(r => r.Id).SequenceEqual(new[] { "answer", "proactive_new" }),
            "both newly confirmed assistant IDs, including the page inserted before a retry");
        Check(inbox.ObserveCompletedRead(history, 4).Count == 0, "repeated complete read");
        history.Insert(4, Row(5, "answer"));
        history.Insert(5, Row(6, "arrived-after-post"));
        Check(inbox.ObserveCompletedRead(history, 7).Single().Id == "arrived-after-post",
            "same ID is deduplicated, earlier POST does not advance the committed cursor");

        history[^1] = Row(7, "different-history");
        history.Add(Row(8, "already-present"));
        Check(inbox.ObserveCompletedRead(history, 8).Count == 0, "replaced baseline identifier");
        Check(inbox.ObserveCompletedRead(history, 2).Count == 0, "regressed cursor resets baseline");
        Check(inbox.ObserveCompletedRead(history, 9).Count == 0, "cursor absent from the snapshot");
        Check(inbox.ObserveCompletedRead(history, 8).Count == 0, "recovery establishes a baseline");
        var empty = new ReactionInbox();
        Check(empty.ObserveCompletedRead([], 0).Count == 0, "empty initial history");
        Check(empty.ObserveCompletedRead([Row(1, "first-live")], 1).Count == 1, "first live reply");
    }

    public static void Playback()
    {
        var state = new CharacterReactionState();
        Check(state.Sample(0).Pose == ReactionPose.Idle, "initial idle");
        state.ConversationChanged(false, true, 10);
        state.SendAccepted("own-1", 30);
        state.Fail(40);
        state.Receive([Row(1, "reply", "own-1"), Row(2, "proactive-1")], 50);
        state.Receive([Row(3, "burst")], 60);
        Check(!state.WaitingForReply, "message bookkeeping is immediate despite the animation queue");
        Check(state.Sample(609).Pose == ReactionPose.Wave, "opening completes before a later event");
        Check(state.Sample(610).Pose == ReactionPose.Review, "send accepted in event order");
        Check(state.Sample(1409).Pose == ReactionPose.Review, "a failure and a new reply do not interrupt");
        Check(state.Sample(1410).Pose == ReactionPose.Failed, "failure next");
        Check(state.Sample(2210).Pose == ReactionPose.Jump, "one jump for a full batch and pending burst");
        Check(state.Sample(2860).Pose == ReactionPose.Idle, "no duplicate jump");
        state.SendAccepted("own-1", 3000);
        Check(state.Sample(3000).Pose == ReactionPose.Idle && !state.WaitingForReply, "acceptance deduplicates through completion");

        var pending = new CharacterReactionState();
        pending.Suspend(true, 0);
        pending.ConversationChanged(false, true, 10);
        pending.SendAccepted("full", 20);
        pending.Fail(30);
        pending.Receive([Row(4, "one")], 40);
        pending.Fail(50); // drop old queued greeting before dropping an event
        pending.Fail(60); // now full; skip only this incoming animation
        Check(pending.Sample(90).Pose == ReactionPose.Still, "interaction renders still");
        pending.Suspend(false, 100);
        Check(pending.Sample(100).Pose == ReactionPose.Review, "older greeting is the overflow victim");
        Check(pending.Sample(900).Pose == ReactionPose.Failed, "remaining order is stable");
        Check(pending.Sample(1700).Pose == ReactionPose.Jump, "jump remains queued");
        Check(pending.Sample(2350).Pose == ReactionPose.Failed, "fourth event retained");
        Check(pending.Sample(3150).Pose == ReactionPose.Thinking, "extra finite event was not replayed");
        pending.Stop();
        pending.SendAccepted("late", 4000);
        Check(!pending.WaitingForReply && pending.Sample(4001).Pose == ReactionPose.Still, "shutdown ignores callbacks");

        var aging = new CharacterReactionState();
        aging.Suspend(true, 0);
        aging.Receive([Row(5, "original")], 10);
        aging.Receive([Row(6, "coalesced")], 1500);
        aging.Suspend(false, 3010);
        Check(aging.Sample(3010).Pose == ReactionPose.Idle, "coalescing never extends the original queue lifetime");
    }

    public static void ConversationGestures()
    {
        var state = new CharacterReactionState();
        state.ConversationChanged(false, false, 0);
        Check(state.Sample(20).Pose == ReactionPose.Idle, "a no-op does not greet");
        state.ConversationChanged(false, true, 50);
        var wave = state.Sample(149);
        state.Suspend(true, 150);
        Check(state.Sample(180) is { Pose: ReactionPose.Wave, ElapsedMs: 100 },
            "press on a playing wave retains its visible frame");
        state.Suspend(false, 190);
        state.ConversationChanged(true, false, 200);
        Check(state.Sample(205).Pose == ReactionPose.Wave, "closing does not cut an active finite wave");
        state.ConversationChanged(false, true, 300, waveOnOpen: false);
        Check(wave is { Pose: ReactionPose.Wave, Artwork: "waving", ElapsedMs: 99 }, "wave artwork is defined with the timeline");
        Check(state.Sample(689) is { Pose: ReactionPose.Wave, ElapsedMs: 599 }, "opening wave still completes");
        Check(state.Sample(690).Pose == ReactionPose.Idle, "reopening discards the stale queued closing animation");

        var again = new CharacterReactionState();
        again.ConversationChanged(false, true, 0);
        again.Suspend(true, 110);
        Check(again.Sample(129) is { Pose: ReactionPose.Wave, ElapsedMs: 110 }, "first press retains the wave frame");
        again.Suspend(false, 130);
        again.ConversationChanged(true, false, 130);
        again.Suspend(true, 150);
        Check(again.Sample(179) is { Pose: ReactionPose.Wave, ElapsedMs: 130 }, "second press retains the current wave frame");
        again.Suspend(false, 180);
        again.ConversationChanged(false, true, 180);
        Check(again.Sample(181) is { Pose: ReactionPose.Wave, ElapsedMs: 131 }, "opening again does not restart the current wave");
        Check(again.Sample(649) is { Pose: ReactionPose.Wave, ElapsedMs: 599 } &&
              again.Sample(650) is { Pose: ReactionPose.Wave, ElapsedMs: 0 },
            "the second wave starts only after the first ends");

        state.SetUnread(true, 1000);
        state.ConversationChanged(true, false, 1050);
        state.ConversationChanged(true, false, 1060);
        Check(state.Sample(1749).Pose == ReactionPose.Farewell && state.Sample(1750).Pose == ReactionPose.Unread,
            "one closing animation does not acknowledge unread");
        state.SendAccepted("awaited", 1800);
        state.ConversationChanged(false, true, 1900);
        state.ObserveVisibility(false); // a non-greeting path closes it before the queued opening plays
        Check(state.Sample(2600).Pose == ReactionPose.Thinking, "passive visibility is also a stale-greeting guard");
        state.SetEnabled(false, 2650);
        state.ConversationChanged(true, false, 2700);
        Check(state.Sample(2701).Pose == ReactionPose.Still, "animation off");
        state.SetEnabled(true, 2800);
        Check(state.Sample(2800).Pose == ReactionPose.Thinking, "message state remains, queued reactions are gone");
    }

    public static void CloseDuringMessage()
    {
        foreach (var expected in new[] { ReactionPose.Jump, ReactionPose.Review, ReactionPose.Failed })
        {
            var state = new CharacterReactionState();
            if (expected == ReactionPose.Jump) state.Receive([Row(1, "incoming")], 100);
            else if (expected == ReactionPose.Review) state.SendAccepted("own", 100);
            else state.Fail(100);
            var before = state.Sample(200);
            state.Suspend(true, 200);
            Check(state.Sample(250) == before && before.Pose == expected,
                "short hold keeps the active protected frame instead of rendering the idle pose");
            state.Suspend(false, 300);
            state.ConversationChanged(true, false, 300);
            var resumed = state.Sample(325);
            Check(resumed.Pose == expected && resumed.ElapsedMs == 125, "resumes the same animation frame, not the wall clock");
            Check(state.Sample(200 + resumed.DurationMs).Pose == ReactionPose.Farewell, "closure can only animate afterward");
        }

        var drag = new CharacterReactionState();
        drag.SendAccepted("own", 0);
        drag.Fail(50);
        drag.Suspend(true, 100);
        drag.Suspend(true, 125, dragging: true);
        Check(drag.Sample(200).Pose == ReactionPose.Still, "drag cancels instantly");
        drag.Suspend(false, 250);
        Check(drag.Sample(251).Pose == ReactionPose.Thinking && drag.WaitingForReply, "no stale animation or request loss after drag");

        var expired = new CharacterReactionState();
        expired.Fail(0);
        expired.Suspend(true, 100);
        expired.Suspend(false, 1101);
        Check(expired.Sample(1102).Pose == ReactionPose.Idle, "hold beyond one second does not replay");
        var disabled = new CharacterReactionState();
        disabled.Fail(0);
        disabled.Receive([Row(1, "queued")], 10);
        disabled.SetEnabled(false, 20);
        disabled.SetEnabled(true, 30);
        Check(disabled.Sample(31).Pose == ReactionPose.Idle, "motion off discards queue as well as active playback");
    }

    public static void LocalMascotActions()
    {
        var startup = new CharacterReactionState();
        startup.ObserveStartup(initialized: true, firstFrameRendered: false, 0);
        Check(startup.Sample(1).Pose == ReactionPose.Idle, "a loaded but not yet painted mascot never bows");
        startup.ObserveStartup(initialized: true, firstFrameRendered: true, 2);
        // Independent expected sequence and every inclusive/exclusive boundary.
        // The standard bow gains true in-betweens while keeping the old protected duration.
        var expectedBow = new (int Start, int End, int Cell)[]
        { (0,60,0), (60,125,1), (125,200,2), (200,800,3), (800,865,2), (865,950,4), (950,1020,5) };
        foreach (var (start, end, cell) in expectedBow)
        {
            foreach (var at in new[] { start, end - 1 })
                Check(startup.Sample(2 + at) is { Pose: ReactionPose.StartupBow, Artwork: LocalMotionCells.Startup,
                    DurationMs: 1020, SamplingIntervalMs: 30 } frame && frame.ArtworkCell == cell,
                    $"Standard bow at {at}ms must show the independently expected cell {cell}");
        }
        Check(CharacterReactionState.PreviewMotions["startup-bow"].DurationMs == 1020,
            "single preview retains whole updated standard bow");
        var customBow = new CharacterReactionState(customArtwork: true);
        customBow.ObserveStartup(true, true, 0);
        Check(customBow.Sample(199) is { Artwork: LocalMotionCells.Startup, ArtworkCell: 0, SamplingIntervalMs: 50 } &&
              customBow.Sample(200) is { ArtworkCell: 1, SamplingIntervalMs: 50 } &&
              customBow.Sample(799).ArtworkCell == 1 && customBow.Sample(800).ArtworkCell == 2 &&
              customBow.Sample(1019).ArtworkCell == 2 && customBow.Sample(1020).Pose == ReactionPose.Idle,
              "custom pack retains its three-cell bow timeline and old 50ms cadence");
        startup.ObserveStartup(initialized: true, firstFrameRendered: true, 1022);
        Check(startup.Sample(1022).Pose == ReactionPose.Idle && !startup.WaitingForReply,
            "repeated first-frame callbacks do not bow or mutate the relay");
        var off = new CharacterReactionState();
        off.SetEnabled(false, 0);
        off.ObserveStartup(true, true, 1);
        off.SetEnabled(true, 2);
        off.ObserveStartup(true, true, 3);
        Check(off.Sample(3).Pose == ReactionPose.Idle, "motion-off suppresses startup without delayed replay");

        var longBow = new CharacterReactionState();
        longBow.ObserveStartup(true, true, 0);
        longBow.ObserveMenu(true, 20, 10);
        longBow.Suspend(true, 100);
        longBow.Suspend(false, 1100); // a legal hold delays the boundary without canceling the live menu
        Check(longBow.Sample(2019).Pose == ReactionPose.StartupBow &&
              longBow.Sample(2020) is { Pose: ReactionPose.MenuPeek, Artwork: LocalMotionCells.TiltLeft },
            "the immediate menu's peek survives the long bow and starts at its boundary");
        var earlyOpen = new CharacterReactionState();
        earlyOpen.ObserveStartup(true, true, 0);
        earlyOpen.ConversationChanged(false, true, 100, mascotClick: true, conversationOffsetX: -20);
        earlyOpen.Suspend(true, 200);
        earlyOpen.Suspend(false, 700);
        Check(earlyOpen.Sample(1519).Pose == ReactionPose.StartupBow &&
              earlyOpen.Sample(1520) is { Pose: ReactionPose.ConversationOpen, Artwork: LocalMotionCells.PeekLeft },
            "an early open survives a short input hold and plays after the bow before queue expiry");
        var closedDuringBow = new CharacterReactionState();
        closedDuringBow.ObserveStartup(true, true, 0);
        closedDuringBow.ObserveMenu(true, -20, 10);
        closedDuringBow.Receive([Row(1, "unrelated arrival")], 20);
        closedDuringBow.Suspend(true, 50);
        closedDuringBow.ObserveMenu(false, 0, 100);
        closedDuringBow.Suspend(false, 1050);
        Check(closedDuringBow.Sample(3840).Pose == ReactionPose.Idle,
            "a closed menu is discarded and unrelated queued arrivals still expire");
        var closingBow = new CharacterReactionState();
        closingBow.ObserveStartup(true, true, 0);
        closingBow.BeginShutdown(0, animate: true);
        Check(closingBow.Sample(709).Pose == ReactionPose.StartupBow &&
              closingBow.Sample(710).Pose == ReactionPose.Shutdown,
            "shutdown waits no longer for the bow than before");
        closingBow.Sample(1410);
        Check(closingBow.ShutdownReady, "the pre-extension shutdown deadline still holds");
        off.SetEnabled(false, 10);
        off.ObserveMenu(true, 1, 11);
        Check(off.Sample(11).Pose == ReactionPose.Still, "motion-off suppresses a menu peek");
        off.SetEnabled(true, 12);
        Check(off.Sample(12).Pose == ReactionPose.Still, "enabling motion does not replay the open menu");

        foreach (var (offset, key) in new[] { (-20d, LocalMotionCells.TiltRight), (-.25, LocalMotionCells.TiltRight),
                                            (0d, LocalMotionCells.TiltLeft), (.25, LocalMotionCells.TiltLeft),
                                            (20d, LocalMotionCells.TiltLeft) })
        {
            var placedMenu = new CharacterReactionState();
            placedMenu.ObserveMenu(true, offset, 0);
            Check(placedMenu.Sample(0) is { DurationMs: 740 } frame && frame.Artwork == key,
                "menu tilt uses the side opposite its actual placement and keeps the tilt tempo");
        }

        var menu = new CharacterReactionState();
        menu.ObserveMenu(true, -1, 10);
        menu.Receive([Row(1, "new")], 20);
        var peek = menu.Sample(250);
        Check(peek is { Pose: ReactionPose.MenuPeek, Artwork: LocalMotionCells.TiltRight, ArtworkCell: 1 },
            "one short reaction visibly leans away from the open menu");
        Check(menu.Sample(750).Pose == ReactionPose.Still && menu.Sample(3100).Pose == ReactionPose.Still,
            "a long-open menu does not replay or run normal background actions");
        menu.ObserveMenu(false, 0, 3101);
        Check(menu.Sample(3101).Pose == ReactionPose.Idle, "no stale menu or expired arrival");
        var reopen = new CharacterReactionState();
        reopen.ObserveMenu(true, -1, 0);
        reopen.ObserveMenu(false, 0, 150);
        reopen.ObserveMenu(true, 1, 160);
        Check(reopen.Sample(200).Artwork == LocalMotionCells.TiltRight, "a new target cannot flip a protected visual");
        Check(reopen.Sample(740).Pose == ReactionPose.MenuPeek && reopen.Sample(920).Artwork == LocalMotionCells.TiltLeft,
            "the next peek uses the next menu side only after the first ends");
        var quickMenu = new CharacterReactionState();
        quickMenu.Fail(0);
        quickMenu.ObserveMenu(true, 1, 10);
        quickMenu.ObserveMenu(false, 0, 40);
        Check(quickMenu.Sample(799).Pose == ReactionPose.Failed && quickMenu.Sample(800).Pose == ReactionPose.Idle,
            "a menu that closes before a safe boundary never triggers a late peek");

        foreach (var (offset, key) in new[] { (-20d, LocalMotionCells.PeekLeft), (0d, LocalMotionCells.PeekRight),
                                            (20d, LocalMotionCells.PeekRight) })
        {
            var opened = new CharacterReactionState();
            opened.ConversationChanged(false, true, 0, mascotClick: true, conversationOffsetX: offset);
            Check(opened.Sample(300) is { Pose: ReactionPose.ConversationOpen, DurationMs: 1800, ArtworkCell: 0 } frame
                  && frame.Artwork == key, "the visible conversation gets a peek in its direction");
        }
        var queuedOpen = new CharacterReactionState();
        queuedOpen.Fail(0);
        queuedOpen.ConversationChanged(false, true, 20, mascotClick: true, conversationOffsetX: -20);
        queuedOpen.ObserveMenu(true, -20, 30);
        queuedOpen.ObserveMenu(false, 0, 50);
        Check(queuedOpen.Sample(800).Artwork == LocalMotionCells.PeekLeft,
            "a menu on the opposite side cannot change a queued conversation's direction");
        var otherOpen = new CharacterReactionState();
        otherOpen.ConversationChanged(false, true, 0, waveOnOpen: false, conversationOffsetX: -20);
        Check(otherOpen.Sample(0).Pose == ReactionPose.Idle, "non-mascot opening does not peek");
        otherOpen.SetEnabled(false, 10);
        otherOpen.ObserveVisibility(false);
        otherOpen.ConversationChanged(false, true, 20, mascotClick: true, conversationOffsetX: -20);
        Check(otherOpen.Sample(20).Pose == ReactionPose.Still, "motion-off suppresses the conversation peek");
        otherOpen.SetEnabled(true, 30);
        Check(otherOpen.Sample(30).Pose == ReactionPose.Idle, "enabling motion does not replay the conversation peek");

        var window = new CharacterReactionState();
        window.ObserveVisibility(true); // automatic display
        window.ConversationChanged(true, true, 1, mascotClick: true);
        Check(window.Sample(1).Pose == ReactionPose.Idle, "no open reaction for automatic or unchanged visibility");
        window.ObserveVisibility(false);
        window.ConversationChanged(false, true, 10, mascotClick: true);
        Check(window.Sample(600) is { Pose: ReactionPose.ConversationOpen, Artwork: LocalMotionCells.PeekRight, ArtworkCell: 1 }, "person-facing chest greeting");
        window.Suspend(true, 810);
        var held = window.Sample(830);
        window.Suspend(false, 850);
        window.ConversationChanged(true, false, 850, mascotClick: true);
        Check(held.Pose == ReactionPose.ConversationOpen && window.Sample(1349).Pose == ReactionPose.ConversationOpen,
            "closing does not cut off the already-started protected chest greeting");
        Check(window.Sample(1350).Pose == ReactionPose.ConversationClose, "close follows the completed open");
        Check(window.Sample(1565) is { Pose: ReactionPose.ConversationClose, Artwork: LocalMotionCells.Startup, ArtworkCell: 3 },
            "close uses the shared bow instead of a shutdown farewell");
        window.BeginShutdown(2370, true);
        Check(window.Sample(2370).Pose == ReactionPose.Shutdown, "normal shutdown retains its existing dedicated farewell");

        CheckConversationRest();

        var definitions = new (string Key, int DrawnMs, int RestMs, Action<CharacterReactionState> Start)[]
        {
            (LocalMotionCells.Startup, 1020, 0, x => x.ObserveStartup(true, true, 0)),
            (LocalMotionCells.TiltRight, 740, 0, x => x.ObserveMenu(true, -1, 0)),
            (LocalMotionCells.TiltLeft, 740, 0, x => x.ObserveMenu(true, 1, 0)),
            (LocalMotionCells.PeekLeft, 1300, 500, x => x.ConversationChanged(false, true, 0, mascotClick: true, conversationOffsetX: -20)),
            (LocalMotionCells.PeekRight, 1300, 500, x => x.ConversationChanged(false, true, 0, mascotClick: true)),
            (LocalMotionCells.Startup, 1020, 500, x => x.ConversationChanged(true, false, 0, mascotClick: true))
        };
        foreach (var (key, drawnMs, restMs, start) in definitions)
        {
            var motion = new CharacterReactionState();
            start(motion);
            Check(motion.Sample(0).DurationMs == drawnMs + restMs, $"complete motion duration: {key}");
            var curiosity = key is LocalMotionCells.PeekLeft or LocalMotionCells.PeekRight;
            var exposures = new int[curiosity ? 4 : key == LocalMotionCells.Startup ? 6 : 3];
            for (var ms = 0; ms < drawnMs; ms++)
            {
                var frame = motion.Sample(ms);
                Check(frame.Artwork == key && frame.ArtworkCell >= 0 && frame.ArtworkCell < exposures.Length, "gesture uses only authored cells");
                exposures[frame.ArtworkCell]++;
            }
            if (curiosity)
            {
                Check(exposures.SequenceEqual(new[] {420,640,100,140}),
                    "curiosity notices window, returns gaze, greets front-facing and settles with distinct exposures");
                var preview = CharacterReactionState.PreviewMotions[key];
                Check(preview.DurationMs == 1300 && preview.Timeline.Duration == 1800,
                    "conversation-open preview and actual event share the same drawn sequence");
                int[] cells = [0,2,1,3];
                int[] starts = [0,420,520,1160,1300];
                for (var i=0; i<cells.Length; i++)
                {
                    Check(preview.Timeline.Cell(starts[i]) == cells[i] &&
                          preview.Timeline.Cell(starts[i+1]-1) == cells[i],
                        "preview exactly exposes each purposeful intermediate");
                }
            }
            else if (key == LocalMotionCells.Startup)
                Check(exposures.SequenceEqual(new[] {60,65,140,600,85,70}), "bow exact exposure");
            else Check(exposures[0] is >= 100 and <= 220 && exposures[2] is >= 100 and <= 220 &&
                  exposures[1] >= 400 && exposures[1] > Math.Max(exposures[0], exposures[2]),
                $"moving drawings remain brief but visible, with a distinct held pose: {key}");
        }
        // Observe every possible nominal 30 ms timer offset, including one missed
        // tick (60 ms maximum gap). A Background-priority dispatcher can stall
        // longer than that; this proves the schedule, not actual WPF presentation.
        for (int offset = 0; offset < 30; ++offset)
        for (int missed = -1; missed < 35; ++missed)
        foreach (bool closing in new[]{false,true})
        {
            var motion = new CharacterReactionState();
            if (closing) motion.ConversationChanged(true,false,0,mascotClick:true);
            else motion.ObserveStartup(true,true,0);
            var observed = new List<int>(); int n = 0;
            for (int t = offset; t < 1020; t += 30, ++n)
            {
                if (n == missed) continue;
                var f = motion.Sample(t);
                if (f.Artwork != LocalMotionCells.Startup) continue;
                if (observed.Count == 0 || observed[^1] != f.ArtworkCell) observed.Add(f.ArtworkCell);
            }
            Check(observed.SequenceEqual(new[] {0,1,2,3,2,4,5}),
                $"bow at nominal sampling offset {offset}, missed tick {missed}");
        }
        var startupShared=new CharacterReactionState();startupShared.ObserveStartup(true,true,0);
        var closingShared=new CharacterReactionState();closingShared.ConversationChanged(true,false,0,mascotClick:true);
        for(int ms=0;ms<1020;++ms)
        {
            var a=startupShared.Sample(ms);var b=closingShared.Sample(ms);
            Check(a.Pose==ReactionPose.StartupBow && b.Pose==ReactionPose.ConversationClose &&
                a.Artwork==LocalMotionCells.Startup && b.Artwork==a.Artwork && b.ArtworkCell==a.ArtworkCell &&
                a.SamplingIntervalMs==30 && b.SamplingIntervalMs==30,"same standard bow phase on distinct event");
        }
        Check(closingShared.Sample(1020).Artwork=="frozen" && closingShared.Sample(1519).Artwork=="frozen" &&
            closingShared.Sample(1520).Pose==ReactionPose.Idle,"close keeps its separate neutral rest");
        var closeAfterStartup=new CharacterReactionState();closeAfterStartup.ObserveStartup(true,true,0);
        closeAfterStartup.ConversationChanged(true,false,10,mascotClick:true);
        Check(closeAfterStartup.Sample(1019).Pose==ReactionPose.StartupBow &&
            closeAfterStartup.Sample(1020) is {Pose:ReactionPose.ConversationClose,Artwork:LocalMotionCells.Startup,ArtworkCell:0},
            "shared artwork does not coalesce distinct startup and user close events");
        var quickReopen=new CharacterReactionState();quickReopen.ConversationChanged(false,true,0,mascotClick:true);
        quickReopen.ConversationChanged(true,false,20,mascotClick:true);
        quickReopen.ConversationChanged(false,true,40,mascotClick:true);
        Check(quickReopen.Sample(634).Pose==ReactionPose.ConversationOpen && quickReopen.Sample(635).Pose!=ReactionPose.ConversationClose,
            "reopening before a queued close expires suppresses the stale close event despite shared artwork");
        var customClose=new CharacterReactionState(customArtwork:true);
        customClose.ConversationChanged(true,false,0,mascotClick:true);
        Check(customClose.Sample(114) is {Artwork:LocalMotionCells.Close,ArtworkCell:0,SamplingIntervalMs:50} &&
            customClose.Sample(115).ArtworkCell==1 && customClose.Sample(514).ArtworkCell==1 &&
            customClose.Sample(515).ArtworkCell==2 && customClose.Sample(634).ArtworkCell==2 &&
            customClose.Sample(635).Artwork=="frozen" && customClose.Sample(1135).Pose==ReactionPose.Idle,
            "custom close preserves old key, three-cell timing, 50ms cadence and rest");
        var closingLimit=new CharacterReactionState();closingLimit.ConversationChanged(true,false,0,mascotClick:true);
        closingLimit.BeginShutdown(0,true);
        Check(closingLimit.Sample(449).Pose==ReactionPose.ConversationClose && closingLimit.Sample(450).Pose==ReactionPose.Shutdown,
            "separate close shutdown bound of 450ms is not extended to startup's 710");
        // Negative timing control: a required 20 ms intermediate pose at
        // 25--45 ms is invisible at the old 0/50/100 ms sampling cadence.
        var tooFast = new ReactionTimeline(false, new ReactionTimeline.Part(25,false,0,0,0),
            new ReactionTimeline.Part(20,false,0,0,1),new ReactionTimeline.Part(55,false,0,0,2));
        Check(new[] {0,50,100}.Select(t => tooFast.Cell(t)).Where(c=>c>=0).SequenceEqual(new[] {0,2}) &&
              !new[] {0,50,100}.Select(t=>tooFast.Cell(t)).Contains(1),
              "the skipped-20-ms intermediate timing counterexample must be detected");
        foreach (var (key, _, _, start) in definitions)
        foreach (var skippedTick in Enumerable.Range(-1, key == LocalMotionCells.Startup ? 37 : 30))
        {
            var motion = new CharacterReactionState();
            start(motion);
            var frames = new List<int>();
            var interval = key == LocalMotionCells.Startup ? 30 : 50;
            for (var tick = 0; tick <= 1350; tick += interval)
            {
                if (tick / interval == skippedTick) continue; // one missed nominal render
                var frame = motion.Sample(tick);
                if (frame.Artwork == key && (frames.Count == 0 || frames[^1] != frame.ArtworkCell))
                    frames.Add(frame.ArtworkCell);
            }
            Check(frames.SequenceEqual(key == LocalMotionCells.Startup ? new[] {0,1,2,3,2,4,5} : key is LocalMotionCells.PeekLeft or LocalMotionCells.PeekRight ? new[] { 0, 2, 1, 3 } : new[] { 0, 1, 2 }), $"all drawn phases remain visible in order: {key}");
        }
    }

    public static void QuickCloseUnstartedGreeting()
    {
        CharacterReactionState Open(bool custom = false)
        {
            var state = new CharacterReactionState(customArtwork:custom);
            state.ConversationChanged(false,true,0,mascotClick:true,conversationOffsetX:-20);
            state.Sample(0);
            return state;
        }
        // No general early yield: only explicit standard close may trim
        // the questioning hold, preserving the existing eye return.
        var preview = CharacterReactionState.PreviewMotions["peek-left"];
        Check(!preview.Timeline.CanYieldAt(420) && !preview.Timeline.CanYieldAt(520) &&
              !preview.Timeline.CanYieldAt(1299) && preview.Timeline.CanYieldAt(1300),
            "no new general M124 handoff boundary");
        foreach(long closedAt in new long[] { 100,300,419,420,519 })
        {
            var state = Open();
            state.ConversationChanged(true,false,closedAt,mascotClick:true);
            var handoff = closedAt < 420 ? closedAt+100 : 520;
            Check(state.Sample(handoff-1) is {Pose:ReactionPose.ConversationOpen,ArtworkCell:2},
                "early close trims only the remaining questioning hold and returns eyes");
            Check(state.Sample(handoff) is {Pose:ReactionPose.ConversationClose,Artwork:LocalMotionCells.Startup,ArtworkCell:0,ElapsedMs:0},
                "explicit early close yields after the existing 100ms centered return");
            Check(state.Sample(handoff+100).Pose==ReactionPose.ConversationClose,
                "the omitted chest greeting is never replayed");
        }
        var lateTick=Open();lateTick.ConversationChanged(true,false,300,mascotClick:true);
        Check(lateTick.Sample(500) is {Pose:ReactionPose.ConversationClose,Artwork:LocalMotionCells.Startup,ArtworkCell:0},
            "a late sample can never publish the omitted chest gesture");
        foreach(long closedAt in new long[]{520,900,1160})
        {
            var state=Open();state.Sample(closedAt);
            state.ConversationChanged(true,false,closedAt,mascotClick:true);
            Check(state.Sample(1299) is {Pose:ReactionPose.ConversationOpen,ArtworkCell:3} &&
                  state.Sample(1300).Pose==ReactionPose.ConversationClose,
                "once chest greeting begins, preserve its protected tail");
        }
        var reopened=Open();reopened.ConversationChanged(true,false,300,mascotClick:true);
        reopened.ConversationChanged(false,true,350,mascotClick:true,conversationOffsetX:20);
        Check(reopened.Sample(399) is {Pose:ReactionPose.ConversationOpen,Artwork:"peek-left",ArtworkCell:2} &&
              reopened.Sample(400) is {Pose:ReactionPose.ConversationOpen,Artwork:"peek-left",ArtworkCell:1} &&
              reopened.Sample(1180) is {Pose:ReactionPose.ConversationOpen,Artwork:"peek-right",ArtworkCell:0} &&
              reopened.Sample(2480).Artwork=="frozen",
            "reopening prunes the queued close, retains existing greeting ordering, plays no stale nod");
        var held=Open();held.Suspend(true,280);
        Check(held.Sample(299).ArtworkCell==0,"pointer hold keeps the straight side questioning drawing");
        held.Suspend(false,300);held.ConversationChanged(true,false,300,mascotClick:true);
        Check(held.Sample(399) is {Pose:ReactionPose.ConversationOpen,ArtworkCell:2} &&
              held.Sample(400).Pose==ReactionPose.ConversationClose,
            "after release early close uses full centered return, not time spent holding pointer");
        var repeatedHold=Open();repeatedHold.ConversationChanged(true,false,300,mascotClick:true);
        repeatedHold.Suspend(true,310);
        Check(repeatedHold.Sample(429).ArtworkCell==2,"held input suppresses the early handoff");
        repeatedHold.Suspend(false,430);
        Check(repeatedHold.Sample(519).ArtworkCell==2 &&
              repeatedHold.Sample(520).Pose==ReactionPose.ConversationClose,
            "early close classification survives later pause without shortening protected input");
        var holdAfterGreeting=Open();holdAfterGreeting.Sample(530);
        holdAfterGreeting.ConversationChanged(true,false,530,mascotClick:true);
        holdAfterGreeting.Suspend(true,540);holdAfterGreeting.Sample(839);holdAfterGreeting.Suspend(false,840);
        Check(holdAfterGreeting.Sample(1599).Pose==ReactionPose.ConversationOpen &&
              holdAfterGreeting.Sample(1600).Pose==ReactionPose.ConversationClose,
            "later hold never misclassifies a previously started greeting as unstarted");
        var arrival=Open();arrival.Receive([Row(1,"arrival")],300);
        Check(arrival.Sample(520).ArtworkCell==1 && arrival.Sample(1300).Pose==ReactionPose.Jump,
            "arrival alone cannot use the special close handoff");
        var ordered=Open();ordered.Receive([Row(1,"first")],290);
        ordered.ConversationChanged(true,false,300,mascotClick:true);
        Check(ordered.Sample(520).ArtworkCell==1 && ordered.Sample(1300).Pose==ReactionPose.Jump &&
              ordered.Sample(1950).Pose==ReactionPose.ConversationClose,
            "an earlier queued event is never reordered or given a new general yield");
        var nonMascot=Open();nonMascot.ConversationChanged(true,false,300,mascotClick:false);
        Check(nonMascot.Sample(520).ArtworkCell==1 && nonMascot.Sample(1300).Pose==ReactionPose.Farewell,
            "non-mascot close retains its prior behavior");
        var legacy=Open(custom:true);legacy.ConversationChanged(true,false,300,mascotClick:true);
        Check(legacy.Sample(380).ArtworkCell==1 && legacy.Sample(634).ArtworkCell==2 &&
              legacy.Sample(635) is {Pose:ReactionPose.ConversationClose,Artwork:LocalMotionCells.Close,ArtworkCell:0,SamplingIntervalMs:50},
            "custom-pack original three-cell timeline retains its first yield");
    }

    private static void CheckConversationRest()
    {
        var bounds = new ScreenRect(0, 0, 176, 260);
        foreach (var opened in new[] { true, false })
        {
            var state = new CharacterReactionState();
            var cursor = new CursorGaze();
            state.ObserveVisibility(!opened);
            state.Suspend(true, 0);
            state.Suspend(false, 10);
            state.ConversationChanged(!opened, opened, 10, mascotClick: true);

            ReactionFrame At(int elapsed)
            {
                var now = 10L + elapsed;
                // The pointer remains over the character below eye level after release.
                state.ObserveCursor(cursor.Sample(bounds, 1, 88, 200, now));
                return state.Sample(now);
            }

            var key = opened ? LocalMotionCells.PeekRight : LocalMotionCells.Startup;
            var restStart = opened ? 1300 : 1020;
            Check(At(0).Artwork == key && At(300).ArtworkCell == (opened ? 0 : 3) &&
                  At(restStart-1).ArtworkCell == (opened ? 3 : 5),
                $"the click starts the {key} motion while the pointer qualifies for downward gaze");
            foreach (var elapsed in new[] { restStart, restStart+15, restStart+65, restStart+215, restStart+365, restStart+465, restStart+499 })
                Check(At(elapsed) is { Artwork: "frozen", ArtworkCell: -1, GazeX: 0, GazeY: 0 },
                    $"neutral between the last {key} drawing and cursor tracking at {elapsed} ms");
            Check(At(restStart+500) is { Pose: ReactionPose.Look, GazeY: 0 } &&
                  At(restStart+680) is { Pose: ReactionPose.Look, DirectGaze: true, GazeY: 1 },
                $"the still-present downward cursor resumes through the normal gaze intro after {key}");
        }

        var followUp = new CharacterReactionState();
        followUp.ConversationChanged(false, true, 0, mascotClick: true);
        followUp.Receive([Row(1, "incoming")], 600);
        Check(followUp.Sample(1299).ArtworkCell == 3 && followUp.Sample(1300).Pose == ReactionPose.Jump,
            "already queued arrivals start at the return drawing's boundary");

        var reply = new CharacterReactionState();
        reply.SendAccepted("request", 0);
        reply.ConversationChanged(true, false, 100, mascotClick: true);
        Check(reply.Sample(800).Artwork == LocalMotionCells.Startup && reply.WaitingForReply,
            "a close queued behind send acceptance starts when review finishes");
        Check(reply.Sample(1820).Artwork == "frozen", "the rest starts when this queued nod finishes drawing");
        reply.Receive([Row(1, "received", "request")], 1900);
        Check(!reply.WaitingForReply && reply.Sample(1900).Pose == ReactionPose.Jump,
            "reply bookkeeping and its incoming animation take priority during a neutral rest");

        var repeatedClick = new CharacterReactionState();
        repeatedClick.ConversationChanged(false, true, 0, mascotClick: true);
        Check(repeatedClick.Sample(1365).Artwork == "frozen", "neutral before a second click");
        repeatedClick.Suspend(true, 1375);
        repeatedClick.Suspend(false, 1385);
        repeatedClick.ConversationChanged(true, false, 1385, mascotClick: true);
        Check(repeatedClick.Sample(1385) is { Pose: ReactionPose.ConversationClose, ArtworkCell: 0 },
            "a second click can close the conversation and start its nod during the neutral rest");

        var interrupted = new CharacterReactionState();
        interrupted.ConversationChanged(false, true, 0, mascotClick: true);
        interrupted.Sample(1365);
        interrupted.Suspend(true, 1375);
        interrupted.Suspend(true, 1385, dragging: true);
        Check(interrupted.Sample(1390).Pose == ReactionPose.Still, "drag takes over during neutral rest");
        interrupted.Suspend(false, 1395);
        Check(interrupted.Sample(1395).Pose == ReactionPose.Idle, "drag release has no stale neutral rest or greeting");

        var disabled = new CharacterReactionState();
        disabled.ConversationChanged(false, true, 0, mascotClick: true);
        disabled.Sample(1365);
        disabled.SetEnabled(false, 1375);
        disabled.SetEnabled(true, 1385);
        Check(disabled.Sample(1385).Pose == ReactionPose.Idle, "enabling motion does not replay a canceled neutral rest");

        var left = new CharacterReactionState();
        left.ConversationChanged(true, false, 0, mascotClick: true);
        left.ObserveCursor((0, 1));
        left.Sample(700);
        left.ObserveCursor(null);
        Check(left.Sample(1520).Pose == ReactionPose.Idle, "a departed cursor cannot force a downward look after rest");

        var exiting = new CharacterReactionState();
        exiting.ConversationChanged(true, false, 0, mascotClick: true);
        Check(exiting.Sample(1020).Artwork == "frozen", "neutral before an exit request");
        exiting.BeginShutdown(1075, animate: true);
        Check(exiting.Sample(1075).Pose == ReactionPose.Shutdown, "normal exit immediately owns the neutral boundary");
        exiting.Sample(1775);
        Check(exiting.ShutdownReady, "the farewell finishes on its original deadline");
    }

    public static void Unread()
    {
        var state = new CharacterReactionState();
        var inbox = new ReactionInbox();
        var saved = new DesktopPreferences { ObservedSequence = 1, ObservedId = "old", UnreadIds = ["old"] };
        var history = new List<ChatMessage> { Row(1, "old") };
        void Read(long ms)
        {
            var cursor = history[^1].Sequence;
            saved.Observe(history, cursor);
            state.Receive(inbox.ObserveCompletedRead(history, cursor), ms);
            state.SetUnread(saved.UnreadIds.Count > 0, ms);
        }
        Read(100);
        Check(state.Sample(100) is { Pose: ReactionPose.Unread, ElapsedMs: 0 }, "restore unread without replay");
        Read(1400);
        Check(state.Sample(1470).ElapsedMs == 1370, "unchanged polling does not restart");
        history.Add(Row(2, "proactive"));
        Read(1500);
        Check(state.Sample(1501).Pose == ReactionPose.Jump, "quiet unread yields now");
        Check(state.Sample(2150) is { Pose: ReactionPose.Unread, ElapsedMs: 0 }, "fresh loop after finite reaction");
        saved.UnreadIds.Remove("old");
        state.SetUnread(saved.UnreadIds.Count > 0, 2300);
        Check(state.Sample(2350).ElapsedMs == 200, "reading one of several does not reset a loop");
        saved.UnreadIds.Clear();
        Read(2400);
        Check(state.Sample(2400).Pose == ReactionPose.Idle, "fully read returns to idle");

        var glance = new CharacterReactionState();
        glance.SetUnread(true, 0);
        var moving = glance.Sample(6000);
        Check(moving.Pose == ReactionPose.Unread && moving.LooksAtUnread,
            "only the final second is the unread glance");
        glance.Fail(6200);
        Check(glance.Sample(6999).Pose == ReactionPose.Unread, "glance does not break early");
        Check(glance.Sample(7010).Pose == ReactionPose.Failed, "next neutral phase hands off");
        var custom = new CharacterReactionState(customArtwork: true);
        custom.SetUnread(true, 0);
        Check(custom.Sample(5000).ArtworkProgress == 0, "custom pack rests on designated neutral frame");
        custom.Fail(6250);
        Check(custom.Sample(6500).Pose == ReactionPose.Unread && custom.Sample(7000).Pose == ReactionPose.Failed,
            "the same phase policy applies to custom pack expressions");
    }

    public static void Waiting()
    {
        var loop = new CharacterReactionState();
        loop.SendAccepted("test", 0);
        loop.Sample(800);
        ReactionFrame At(int ms) => loop.Sample(800 + ms);
        Check(At(0).DurationMs == 6000 && At(1499).ArtworkProgress < At(1599).ArtworkProgress,
            "thinking approaches through advancing drawings in a longer cycle");
        Check(At(1600).ArtworkProgress == .5 && At(2149).ArtworkProgress == .5,
            "thinking holds only the fully tilted pose");
        Check(At(2250).ArtworkProgress < At(2399).ArtworkProgress && At(2400).ArtworkProgress == 44d / 48 &&
              At(6000).ElapsedMs == 0, "thinking returns promptly and rests before the next cycle");
        var custom = new CharacterReactionState(customArtwork: true);
        custom.SendAccepted("custom", 0);
        custom.Sample(800);
        Check(custom.Sample(2250).DurationMs == 6000 && custom.Sample(2250).ArtworkProgress > 0 &&
              custom.Sample(2899).ArtworkProgress < 1 && custom.Sample(2900).ArtworkProgress == 0,
            "a custom sequence keeps its authored active timing and gets a longer rest");

        var state = new CharacterReactionState();
        state.SendAccepted("own-a", 0);
        state.SendAccepted("own-a", 500);
        Check(state.Sample(800) is { Pose: ReactionPose.Thinking, ElapsedMs: 0 }, "deduplicated acceptance followed by thinking");
        state.ObserveWindow(-240, 0, 900);
        Check(state.Sample(900).Pose == ReactionPose.Look, "moving desktop window can draw attention");
        state.ObserveWindow(-220, 0, 1020);
        Check(state.Sample(1150).GazeX < -.99, "updates do not restart approach");
        state.ObserveWindow(0, 0, 1200);
        Check(state.Sample(1400) is { Pose: ReactionPose.Thinking, ElapsedMs: 0 }, "target removal restores a fresh thinking cycle");
        Check(state.Sample(3300).GazeX > .25, "legacy direction-only pack has a natural fallback glance");
        state.SendAccepted("own-b", 3400);
        Check(state.Sample(3799).Pose == ReactionPose.Thinking, "active thinking tilt must reach neutral");
        Check(state.Sample(3805).Pose == ReactionPose.Review, "delayed draw hands off after the neutral boundary");
        state.Receive([Row(1, "reply-b", "own-b")], 4000);
        Check(state.WaitingForReply, "one matched reply does not settle another request");
        Check(state.Sample(4605).Pose == ReactionPose.Jump, "acknowledgment completes before arrival");
        state.Receive([Row(2, "reply-a", "own-a")], 4800);
        Check(!state.WaitingForReply, "the matching reply settles request immediately");
        Check(state.Sample(5255).Pose == ReactionPose.Jump && state.Sample(5905).Pose == ReactionPose.Idle,
            "later arrival after active jump coalesces separately");

        var gaze = new CharacterReactionState();
        gaze.Sample(0);
        gaze.ObserveCursor((1, 0));
        Check(gaze.Sample(20) is { Pose: ReactionPose.Look, ElapsedMs: 0 }, "new direct gaze has an introduction");
        gaze.ObserveCursor((0, 1));
        Check(gaze.Sample(100) is { Pose: ReactionPose.Look, ElapsedMs: 80 }, "direction updates never reset elapsed intro");
        gaze.Receive([Row(3, "finite")], 110);
        Check(gaze.Sample(199).Pose == ReactionPose.Look && gaze.Sample(200).Pose == ReactionPose.Jump,
            "protected look introduction then finite reaction");
        Check(gaze.Sample(850) is { Pose: ReactionPose.Look, ElapsedMs: 0, GazeY: 0 }, "qualified gaze restarts from neutral");
        gaze.Receive([Row(4, "finite-2")], 1040);
        Check(gaze.Sample(1040).Pose == ReactionPose.Jump, "established tracking yields immediately");
        gaze.ObserveCursor(null);
        Check(gaze.Sample(1690).Pose == ReactionPose.Idle, "unqualified gaze does not restart");

        foreach (var target in new (double X, double Y)[] { (1, 0), (-1, 0), (0, 1), (0, -1) })
        {
            var thinking = new CharacterReactionState();
            thinking.SendAccepted("pending", 0);
            Check(thinking.Sample(800).Pose == ReactionPose.Thinking, "start in thinking before a direct cursor target");
            thinking.ObserveCursor(target);
            Check(thinking.Sample(810) is { Pose: ReactionPose.Look, DirectGaze: true, GazeX: 0, GazeY: 0 },
                "a direct target during reply wait must not inherit an upward first frame");
            var moving = thinking.Sample(900);
            Check(moving.GazeX == target.X / 2 && moving.GazeY == target.Y / 2,
                "the first movement must be toward the actual cursor, not toward the thinking pose");
        }

        var muted = new CharacterReactionState();
        muted.SetEnabled(false, 0);
        muted.SendAccepted("mute", 10);
        muted.Receive([Row(5, "r", "mute")], 20);
        muted.SetEnabled(true, 30);
        Check(!muted.WaitingForReply && muted.Sample(31).Pose == ReactionPose.Idle, "muted callbacks reconcile without a replay");
    }

    public static void ActionBoundariesAndShutdown()
    {
        var indexed = new ReactionTimeline(true, new(80, false, 0, .8), new(20, true, .8, 1));
        Check(!indexed.CanYieldBetween(10, 79) && indexed.CanYieldBetween(10, 120),
            "a late draw that lands in a protected phase of a new cycle still observes the preceding boundary");
        Check(indexed.CanYieldBetween(80, 80) && !indexed.CanYieldBetween(100, 179), "exact indexed boundary behavior");

        var blink = new CharacterReactionState(customArtwork: true);
        blink.Sample(0);
        var expression = blink.Sample(810);
        Check(expression is { Pose: ReactionPose.Idle, Artwork: "idle" } && expression.ArtworkProgress > 0,
            "custom idle retains the original indexed timeline");
        blink.Fail(820);
        Check(blink.Sample(999).Pose == ReactionPose.Idle && blink.Sample(1000).Pose == ReactionPose.Failed,
            "custom idle expression finishes before a new finite unit");

        var finite = new ReactionTimeline(false, new ReactionTimeline.Part(100, false, 0, 1));
        Check(!finite.CanYieldAt(99) && finite.CanYieldAt(100) && finite.CanYieldBetween(99, 101),
            "a protected finite clip has an implicit terminal boundary");
        ReactionTimeline.Part[] mutable = [new(100, true, 0, 1)];
        var immutable = new ReactionTimeline(true, mutable);
        mutable[0] = new(1, false, 1, 0);
        Check(immutable.Duration == 100 && immutable.CanYieldAt(20), "wave phases cannot change after registration");
        try
        {
            _ = new ReactionTimeline(true, new ReactionTimeline.Part(100, false, 0, 1));
            throw new InvalidOperationException("A repeating motion without a boundary must be rejected.");
        }
        catch (ArgumentException) { }

        var paused = new CharacterReactionState(customArtwork: true);
        paused.Sample(0);
        var blinkBefore = paused.Sample(810);
        paused.Suspend(true, 810);
        paused.Fail(840);
        Check(paused.Sample(860) == blinkBefore, "a protected custom background phase keeps its exact frame");
        paused.Suspend(false, 870);
        Check(paused.Sample(1059).Pose == ReactionPose.Idle && paused.Sample(1060).Pose == ReactionPose.Failed,
            "hold time does not count or expose an earlier safe background phase");

        var close = new CharacterReactionState();
        close.SendAccepted("closing", 0);
        close.Fail(100);
        close.BeginShutdown(200, animate: true);
        close.Receive([Row(1, "late", "closing")], 250);
        close.BeginShutdown(300, animate: true);
        Check(close.IsClosing && !close.WaitingForReply, "closure does not delay or discard data bookkeeping");
        Check(close.Sample(799).Pose == ReactionPose.Review, "wait only for the current protected playback");
        Check(close.Sample(800) is { Pose: ReactionPose.Shutdown, ElapsedMs: 0 }, "one dedicated farewell, not pending failure");
        close.BeginShutdown(1200, animate: true);
        Check(close.Sample(1200) is { Pose: ReactionPose.Shutdown, ElapsedMs: 400 }, "duplicate stop does not restart");
        Check(close.Sample(1500).Pose == ReactionPose.Still && close.ShutdownReady, "stop proceeds after farewell");
        var limit = new CharacterReactionState();
        limit.SetUnread(true, 0);
        limit.Sample(6000);
        limit.BeginShutdown(6001, true);
        Check(limit.Sample(6800).Pose == ReactionPose.Unread && limit.Sample(6801).Pose == ReactionPose.Shutdown,
              "normal boundary wait has a strict 800ms cap");
        Check(limit.Sample(7601).Pose == ReactionPose.Still && limit.ShutdownReady, "absolute deadline survives skipped timer ticks");

        var skip = new CharacterReactionState();
        skip.BeginShutdown(0, animate: false); // unavailable, explicitly restarting, or no visible artwork
        Check(skip.ShutdownReady && skip.Sample(1).Pose == ReactionPose.Still, "no usable farewell means immediate exit");
        var disabled = new CharacterReactionState();
        disabled.BeginShutdown(0, true);
        disabled.SetEnabled(false, 50);
        Check(disabled.ShutdownReady, "failed or disabled drawing releases shutdown immediately");
    }

    public static void StandardIdleSelection()
    {
        var blink = (Pose: ReactionPose.EyeBlink, Left: false);
        var motions = new (ReactionPose Pose, bool Left)[]
        {
            (ReactionPose.EyeBlinkDouble, false), (ReactionPose.EyeGlance, true),
            (ReactionPose.EyeGlance, false), (ReactionPose.Breeze, false)
        };
        static (ReactionPose, bool)? Key(IdleReactionSelection.Candidate? action) =>
            action is { } c ? (c.Pose, c.FaceLeft) : null;

        // Enumerate every draw in every availability mask, including missing blink
        // art and the explicit still choice with no playable motion.
        for (int mask = 0; mask < 32; mask++)
        {
            var available = new[] { blink }.Concat(motions).Where((_, i) => (mask & (1 << i)) != 0).ToArray();
            var expected = available.SelectMany(m => m == blink ? new[] { m, m } : new[] { m })
                .Select(m => ((ReactionPose, bool)?)m).Append(null).ToArray();
            for (int slot = 0; slot < expected.Length; slot++)
            {
                int draws = 0;
                var state = new IdleReactionSelection((min, max) =>
                {
                    if (min != 0) return min;
                    draws++;
                    Check(max == expected.Length, "the draw uses exactly the available slots");
                    return slot;
                });
                bool Available(IdleReactionSelection.Candidate c) => available.Contains((c.Pose, c.FaceLeft));
                Check(state.Choose(0, Available) is null && state.Choose(4999, Available) is null && draws == 0,
                    "no draw before the five-second quiet interval");
                Check(Key(state.Choose(5000, Available)) == expected[slot] && draws == 1,
                    "eligible blink has two slots, every other motion and still have one");
            }
        }

        for (int slot = 0; slot < 200; slot++)
        {
            var state = new IdleReactionSelection((min, max) =>
            {
                if (min != 0) return min;
                Check(max == 200, "new arrivals retain the 200 half-percent slots");
                return slot;
            });
            state.Choose(0, _ => true, unread: true);
            Check(state.Choose(5000, _ => true, unread: true)?.Pose ==
                (slot < 136 ? ReactionPose.EyeBlink : (ReactionPose?)null),
                "unread keeps 68% single blink and 32% still");
        }

        int quietDraws = 0;
        var quiet = new IdleReactionSelection((min, max) => min == 0 ? (++quietDraws == 1 ? max - 1 : 0) : max - 1);
        quiet.Choose(0, _ => true);
        Check(quiet.Choose(7999, _ => true) is null && quietDraws == 0, "the quiet interval can reach eight seconds");
        Check(quiet.Choose(8000, _ => true) is null && quietDraws == 1, "still consumes exactly one draw");
        Check(quiet.Choose(15999, _ => true) is null && quietDraws == 1 &&
            quiet.Choose(16000, _ => true)?.Pose == ReactionPose.EyeBlink, "still starts a fresh full interval");

        foreach (bool interrupted in new[] { false, true })
        for (int first = 0; first < motions.Length; first++)
        {
            long ended = interrupted ? 5150 : 6150;
            var shared = new (ReactionPose, bool)?[] { blink, blink, null };
            var individual = new[] { blink, blink }.Concat(motions.Where((_, i) => i != first))
                .Select(m => ((ReactionPose, bool)?)m).Append(null).ToArray();
            var all = new[] { blink, blink }.Concat(motions)
                .Select(m => ((ReactionPose, bool)?)m).Append(null).ToArray();
            foreach (var (elapsed, expected) in new[]
                { (5000, shared), (9999, shared), (10000, individual), (29999, individual), (30000, all) })
            for (int slot = 0; slot < expected.Length; slot++)
            {
                int calls = 0;
                var state = new IdleReactionSelection((min, max) =>
                {
                    if (min != 0) return min;
                    if (++calls == 1) return first + 2;
                    Check(max == expected.Length, "shared and individual timers remove only the affected slots");
                    return slot;
                });
                state.Choose(0, _ => true);
                Check(Key(state.Choose(5000, _ => true)) == motions[first], "a non-basic motion starts normally");
                state.End(interrupted ? 5150 : 6300, 6150);
                state.Choose(ended + elapsed - 5000, _ => true);
                Check(Key(state.Choose(ended + elapsed, _ => true)) == expected[slot] && calls == 2,
                    "exact cooldown boundary and slot mapping after natural end or cut");
            }
        }

        int index = 2;
        var pacing = new IdleReactionSelection((min, _) => min == 0 ? index : min);
        pacing.Choose(0, _ => true);
        Check(pacing.Choose(5000, _ => true)?.Pose == ReactionPose.EyeBlinkDouble, "non-basic motion starts");
        pacing.End(6000, 6000);
        index = 0;
        pacing.Choose(6000, _ => true);
        Check(pacing.Choose(11000, _ => true)?.Pose == ReactionPose.EyeBlink, "blink is playable during shared cooldown");
        pacing.End(11180, 11180);
        index = 2;
        pacing.Choose(11180, _ => true);
        Check(Key(pacing.Choose(16180, _ => true)) == motions[1], "single blink does not restart either cooldown");
    }

    // Controlled completion, not real model inference or a sleep-based timing verdict.
    private sealed class ContextualTestProvider : IContextualInference
    {
        internal readonly TaskCompletionSource<ContextualInferenceSnapshot> Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<ContextualInferenceDecision> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Calls;
        public ValueTask<ContextualInferenceDecision> InferAsync(ContextualInferenceSnapshot snapshot, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            Started.TrySetResult(snapshot);
            // Intentionally ignore cancellation. The boundary must still fence it.
            return new(Result.Task);
        }
        internal ContextualInferenceSnapshot WaitStarted()
        {
            Check(Started.Task.Wait(5000), "evaluation started off the caller thread");
            return Started.Task.Result;
        }
        internal void Complete(ContextualInferenceSnapshot snapshot, MotionTriggerId? choice) =>
            Result.TrySetResult(new(snapshot.RequestId, snapshot.Version, choice));
    }

    public static void ContextualInferenceContract()
    {
        MotionTriggerId?[] allowed = [MotionTriggerId.IdleBlink, MotionTriggerId.IdleBreeze, null];
        var baseline = MotionTriggerId.IdleBlink;
        var context = ContextualSelectionContext.NormalIdle;
        Check(new ContextualInferenceBoundary().Select(100, 1, 1000, context, baseline, allowed) == new ContextualSelectionResult(true, baseline),
            "the baseline resolves immediately without a model");
        foreach (var bad in new MotionTriggerId?[][] { [], [baseline], [baseline, baseline, null], [(MotionTriggerId)999, null] })
            Check(new ContextualInferenceBoundary().Select(100, 1, 1000, context, baseline, bad) == new ContextualSelectionResult(true, null),
                "ill-formed or unoffered baseline fails closed");
        foreach (var (choice, badIdentity, expected) in new (MotionTriggerId?, bool, MotionTriggerId?)[] {
            (MotionTriggerId.IdleBreeze, false, MotionTriggerId.IdleBreeze),
            (null, false, null),
            (MotionTriggerId.AssistantArrival, false, baseline),
            (MotionTriggerId.IdleBreeze, true, baseline) })
        {
            var provider = new ContextualTestProvider();
            var gate = new ContextualInferenceBoundary(provider);
            Check(!gate.Select(100, 1, 1000, context, baseline, allowed).Resolved, "optional evaluation is unresolved, not no-action");
            var snap = provider.WaitStarted();
            Check(snap.Candidates.SequenceEqual(allowed) && snap.Deadline == 200 && snap.Context == context,
                "only the exact bounded allowed choices and context are exposed");
            provider.Result.TrySetResult(new(snap.RequestId+(badIdentity?1:0),snap.Version,choice));
            Check(SpinWait.SpinUntil(() => gate.HasCompletedInference, 5000), "controlled response completed");
            Check(gate.Select(101, 1, 1000, context, baseline, allowed) == new ContextualSelectionResult(true, expected),
                "only fresh allowed outcomes replace baseline, including explicit no-action");
            gate.Discard();
        }
        var slow = new ContextualTestProvider();
        var limited = new ContextualInferenceBoundary(slow, 1500);
        Check(!limited.Select(100, 2, 400, context, baseline, allowed).Resolved, "validity caps extended budget");
        var first = slow.WaitStarted();
        Check(first.Deadline == 400, "absolute expiry wins over configured budget");
        Check(limited.Select(400, 2, 400, context, baseline, allowed) == new ContextualSelectionResult(true, null),
            "expired evidence does not even return the former baseline");
        Check(limited.Select(401, 3, 2400, context, baseline, allowed) == new ContextualSelectionResult(true, baseline) && slow.Calls == 1,
            "a canceled but unresolved adapter cannot create a second flight");
        slow.Complete(first, MotionTriggerId.IdleBreeze);
        Check(SpinWait.SpinUntil(() => limited.HasCompletedInference, 5000), "old response completed");
        limited.Discard();

        var timeout = new ContextualTestProvider();
        var timed = new ContextualInferenceBoundary(timeout);
        timed.Select(100, 4, 1000, context, baseline, allowed);
        var old = timeout.WaitStarted();
        timeout.Complete(old, MotionTriggerId.IdleBreeze);
        Check(SpinWait.SpinUntil(() => timed.HasCompletedInference, 5000), "late-result control completed");
        Check(timed.Select(200, 4, 1000, context, baseline, allowed) == new ContextualSelectionResult(true, baseline),
            "deadline wins even when completion is observed on its boundary");
        foreach (var invalid in new[] {0, 2001})
        {
            bool rejected=false;
            try { _=new ContextualInferenceBoundary(null,invalid); } catch (ArgumentOutOfRangeException) { rejected=true; }
            Check(rejected, "invalid configured budgets are rejected");
        }
    }

    public static void ContextualObservationEvidence()
    {
        Check(Enum.GetNames<ContextualFeature>().SequenceEqual(new[] {"None","RapidVisibleHistory","MultipleConfirmedReplies"}),
            "independent meaning-feature coverage");
        static ContextualObservation Scroll(int count=6,int stride=80,double units=1)
        {
            var evidence=new ContextualObservation();
            for(int i=0;i<count;i++) evidence.ObserveMovement(100+i*stride,101+i*stride,units);
            return evidence;
        }
        static bool Rapid(ContextualObservation e,long now)=>e.Snapshot(now).Features.HasFlag(ContextualFeature.RapidVisibleHistory);
        static bool Await(ContextualObservation e,long now)=>e.Snapshot(now).Features.HasFlag(ContextualFeature.MultipleConfirmedReplies);

        Check(HistoryMotionConfirmation.CardUnits(4, 5, 5, true) == 1 &&
              HistoryMotionConfirmation.CardUnits(5, 4, 4, true) == -1, "committed adjacent visible rows count");
        Check(HistoryMotionConfirmation.CardUnits(4, 5, 4, true) == 0 &&
              HistoryMotionConfirmation.CardUnits(4, 5, 5, false) == 0 &&
              HistoryMotionConfirmation.CardUnits(4, 9, 9, true) == 0, "no-op, hidden or unrelated jump rejected");

        // Deferred and coalesced WPF callbacks are not raw wheel counts.
        // Six commands against an unchanged actual offset can only yield
        // one real 48-DIP step; a final offset that committed across several
        // successive requests is counted from the last confirmed anchor.
        var body = new HistoryBodyMotionLedger();
        body.Request(10,20,0);
        Check(body.Observe(0,11) is { Units: var edge } && Math.Abs(edge + 20d/48) < .0001,
            "clamped body travel contributes only actual displacement");
        body.Request(20,0,48);
        Check(body.Observe(double.NaN,21) is null && !body.Pending, "nonfinite actual body observation rejects pending");
        for(int i=0;i<6;i++) body.Request(100+i*10,0,48);
        Check(body.Observe(0,160) is null, "uncommitted input is not history evidence");
        Check(body.Observe(48,161) is { InputAt:150, Units:1 } &&
              body.Observe(48,162) is null, "coalesced duplicate requests count only actual observed offset once");
        body.Request(200,0,48); body.Request(210,48,96); body.Request(220,96,144);
        Check(body.Observe(144,230) is { InputAt:220, Units:3 }, "coalesced different offsets retain earliest actual anchor");
        body.Request(300,0,48); body.Request(310,48,96); body.Request(320,96,144);
        Check(body.Observe(48,330) is { InputAt:300, Units:1 } &&
            body.Observe(144,340) is { InputAt:320, Units:2 } &&
            body.Observe(144,341) is null,"intermediate and coalesced final actual offsets are counted once");
        body.Request(500,0,48);
        Check(body.Observe(97,510) is null && !body.Pending && body.Observe(48,511) is null,
            "unrelated actual offset invalidates pending evidence");
        body.Request(600,0,48);body.Clear();
        Check(body.Observe(48,610) is null,"surface reset prevents programmatic offset evidence");
        body.Request(700,0,48);
        Check(body.Observe(48,2200) is null,"late observation expires without confirmation");
        body.Request(2300,0,48);body.Request(2310,48,0);
        Check(body.Observe(0,2320) is { InputAt:2310, Units:-1 }, "reversal begins with its own actual anchor");

        var source=Scroll();
        Check(!Rapid(source,849) && Rapid(source,850) && Rapid(source,1999) && !Rapid(source,2000),
            "confirmed movement has exact quiet and absolute expiry boundaries");
        Check(!Rapid(Scroll(5),850) && Rapid(Scroll(12,70,.5),1220) &&
            !Rapid(Scroll(6,201),1455) && !Rapid(Scroll(6,350),2300),
            "independent thresholds for actual displacement, rolling window and separate bursts");
        source.ObserveMovement(600,601,-1);
        Check(!Rapid(source,950),"direction reversal resets burst");
        source=Scroll();source.ResetMovement();
        Check(!Rapid(source,850),"projection or surface reset invalidates evidence");
        source=new();
        source.ObserveMovement(100,1600,6);source.ObserveMovement(200,199,6);
        source.ObserveMovement(300,300,double.PositiveInfinity);
        Check(!Rapid(source,1850),"delayed, future and nonfinite observations do not create evidence");

        var wait=new ContextualObservation();
        wait.ObserveAwaiting(2,100,200);
        Check(!Await(wait,2199)&&Await(wait,2200),"confirmed count has two-second dwell");
        wait.ObserveAwaiting(2,2100,2200);
        Check(Await(wait,3099)&&Await(wait,7099)&&!Await(wait,7100),"absolute request-time freshness");
        wait.ObserveAwaiting(2,7200,7201);
        Check(!Await(wait,7201)&&Await(wait,9201),"observed gap restarts dwell");
        wait.ObserveAwaiting(null,9300,9300);wait.ObserveAwaiting(3,9200,9301);
        Check(!Await(wait,9500),"unknown invalidates and stale data cannot resurrect");
        wait.ObserveAwaiting(3,9400,14400);
        Check(!Await(wait,16500),"late result cannot renew evidence");
        wait.ObserveAwaiting(2,16600,16600);wait.ObserveAwaiting(null,16600,16600);
        Check(!Await(wait,18600),"failure on same monotonic tick invalidates the preceding count");
        wait.ObserveAwaiting(2,16600,16601);
        Check(!Await(wait,18601),"equal-request replay cannot restore invalidated count");
        wait.ObserveAwaiting(2,20000,20000);
        wait.InvalidateAwaitingAfterReply(22000);
        wait.ObserveAwaiting(2,21999,22001);
        Check(!Await(wait,22001),"reply fences old in-flight status requests");
        wait.ObserveAwaiting(2,22001,22001);
        Check(!Await(wait,24000)&&Await(wait,24001),"fresh count starts new dwell instead of inferred decrement");

        source=Scroll();source.ObserveAwaiting(2,0,0);
        source.ObserveMovement(510,511,1);
        var flags=source.Snapshot(2000);
        Check(flags.Features==(ContextualFeature.RapidVisibleHistory|ContextualFeature.MultipleConfirmedReplies) && flags.ValidUntil==2010,
            "independent concurrent evidence combines with earliest expiry, no duplicate action");
        var oldVersion=flags.Version;
        source.Reset(2001);
        source.ObserveMovement(1999,2002,8);source.ObserveAwaiting(2,1999,2003);
        Check(source.Snapshot(2400).Features==ContextualFeature.None && source.Snapshot(2400).Version!=oldVersion,
            "explicit reset fences earlier WPF confirmations and status requests");

        foreach(var custom in new[]{false,true})
        {
            var state=new CharacterReactionState(custom, (min,_)=>min, _=>true);
            state.ObserveStartup(true,true,0);state.Sample(1020);
            state.ObserveAwaitingReplies(2,1100,1110);
            for(int i=0;i<6;i++)state.ObserveHistoryMovement(2500+i*70,2501+i*70,1);
            state.ObservePanelInput(2850);
            Check(state.CurrentContextualEvidence(3200).Features==(ContextualFeature.RapidVisibleHistory|ContextualFeature.MultipleConfirmedReplies),
                "actual reaction entry accepts both observations");
            Check(state.Sample(3200).Pose==ReactionPose.Idle,
                "facts do not fabricate an approved confusion action or an unrelated waiting pose");
            state.ObserveCursor((1,0));
            Check(state.Sample(3300).Pose==ReactionPose.Look,"normal gaze is unchanged absent a viable contextual trigger");
            state.Receive([Row(1,"proactive")],3400);
            Check(state.CurrentContextualEvidence(3400).Features.HasFlag(ContextualFeature.MultipleConfirmedReplies),
                "proactive message is not a reply and does not falsely invalidate authoritative count");
            Check(state.Sample(3500).Pose==ReactionPose.Jump,"normal arrival uses established priority");
            state.Receive([Row(2,"reply","request")],3510);
            Check(!state.CurrentContextualEvidence(3510).Features.HasFlag(ContextualFeature.MultipleConfirmedReplies),
                "confirmed reply invalidates authoritative count");
            state.SetEnabled(false,3600);
            Check(state.Sample(3601).Pose==ReactionPose.Still&&state.CurrentContextualEvidence(3601).Features==ContextualFeature.None,
                "OFF remains authoritative for selection and evidence");
        }

        var provider=new ContextualTestProvider();
        var selector=new IdleReactionSelection((min,_)=>min,provider);
        selector.Choose(0,_=>true);
        var fresh=new ContextualEvidence(20,ContextualFeature.MultipleConfirmedReplies,5080);
        selector.Choose(5000,_=>true,evidence:fresh);
        var offer=provider.WaitStarted();
        Check(offer.Features==ContextualFeature.MultipleConfirmedReplies&&offer.Deadline==5080 &&
            !offer.Candidates.Contains(MotionTriggerId.AssistantArrival),"semantic features and bounded expiry only, no mandatory or unregistered action");
        provider.Complete(offer,MotionTriggerId.IdleBreeze);
        Check(SpinWait.SpinUntil(()=>selector.ContextualInferenceCompleted,5000),"controlled response completed");
        Check(selector.Choose(5001,_=>true,evidence:new ContextualEvidence(21,ContextualFeature.None,long.MaxValue)) is null,
            "updated evidence invalidates old selection even when eligible artwork is unchanged");
    }

    public static void ContextualIdlePlayback()
    {
        // Use the ordinary production entry, actual existing trigger catalog,
        // unchanged standard artwork/time, no special preview or confusion pose.
        var provider=new ContextualTestProvider();
        var state=new CharacterReactionState(nextRandom:(min,_)=>min,contextualInference:provider);
        state.ObserveStartup(true,true,60000);
        state.Sample(60000);
        state.Sample(61020);
        Check(state.Sample(66020).Pose==ReactionPose.Idle, "waiting for model never starts an unapproved action");
        var offered=provider.WaitStarted();
        MotionTriggerId?[] independent=[MotionTriggerId.IdleBlink,MotionTriggerId.IdleDoubleBlink,
            MotionTriggerId.IdleGlanceLeft,MotionTriggerId.IdleGlanceRight,MotionTriggerId.IdleBreeze,null];
        Check(offered.Candidates.SequenceEqual(independent) && offered.Context==ContextualSelectionContext.NormalIdle,
            "all five existing available optional triggers plus no-action, no fixed event or unaccepted art");
        provider.Complete(offered,MotionTriggerId.IdleBreeze);
        Check(SpinWait.SpinUntil(()=>state.ContextualInferenceCompleted,5000),"controlled production request completed");
        Check(state.Sample(66021) is {Pose:ReactionPose.Breeze,Artwork:LocalMotionCells.Breeze},"valid model choice reaches ordinary shared renderer");

        // Expired/changed state never uses the former result. Input and
        // arrival remain governed by existing priorities; no model workload
        // can delay or fabricate a reply or mandatory reaction.
        var held=new ContextualTestProvider();
        var input=new CharacterReactionState(nextRandom:(min,_)=>min,contextualInference:held);
        input.ObserveStartup(true,true,60000);input.Sample(60000);input.Sample(61020);input.Sample(66020);
        var prior=held.WaitStarted();
        input.ObservePanelInputHeld(true);
        Check(input.Sample(66021).Pose==ReactionPose.Idle,"held input cancels pending optional choice");
        input.Receive([Row(1,"incoming")],66022);
        Check(input.Sample(66022).Pose==ReactionPose.Jump,"mandatory arrival not delayed by inference");
        held.Complete(prior,MotionTriggerId.IdleBreeze);
        Check(input.Sample(66680).Pose!=ReactionPose.Breeze,"discarded result cannot fire afterward");

        var missing=new ContextualTestProvider();
        var selector=new IdleReactionSelection((min,_)=>min,missing);
        selector.Choose(0,_=>true);selector.Choose(5000,_=>true);
        var before=missing.WaitStarted();
        missing.Complete(before,MotionTriggerId.IdleBreeze);
        Check(SpinWait.SpinUntil(()=>selector.ContextualInferenceCompleted,5000),"availability-change response completed");
        Check(selector.Choose(5001,c=>c.Trigger!=MotionTriggerId.IdleBreeze) is null,
            "losing a candidate invalidates the old evaluation and schedules new quiet time");
        var unreadProvider=new ContextualTestProvider();
        var unread=new IdleReactionSelection((min,_)=>min,unreadProvider);
        unread.Choose(0,_=>true,unread:true);unread.Choose(5000,_=>true,unread:true);
        var unreadOffer=unreadProvider.WaitStarted();
        Check(unreadOffer.Context==ContextualSelectionContext.UnreadIdle &&
            unreadOffer.Candidates.SequenceEqual(new MotionTriggerId?[]{MotionTriggerId.UnreadBlink,null}),
            "unread never offers ordinary glance/breeze or other contexts");
        unreadProvider.Complete(unreadOffer,MotionTriggerId.IdleBreeze);
        Check(SpinWait.SpinUntil(()=>unread.ContextualInferenceCompleted,5000),"invalid unread response completed");
        Check(unread.Choose(5001,_=>true,unread:true)?.Trigger==MotionTriggerId.UnreadBlink,
            "unoffered response falls back to the current deterministic baseline");

        var timeoutProvider=new ContextualTestProvider();
        int actualDraws=0;
        var timeouts=new IdleReactionSelection((min,max)=>min==0?(++actualDraws>0?max-1:0):min,timeoutProvider);
        timeouts.Choose(0,_=>true);
        Check(timeouts.Choose(5000,_=>true) is null,"optional request is pending");
        var timed=timeoutProvider.WaitStarted();
        Check(timeouts.Choose(5050,_=>true) is null && actualDraws==1,"pending evaluation does not redraw random choice");
        Check(timeouts.Choose(5100,_=>true) is null && actualDraws==1,"timeout preserves the preselected explicit still baseline");
        timeoutProvider.Complete(timed,MotionTriggerId.IdleBreeze);
        Check(timeouts.Choose(10099,_=>true) is null && actualDraws==1,"timeout starts a fresh full quiet interval");
    }

    public static void ContextualRankOnlyInference()
    {
        // Independent expectations: normal repertoire before expanded tilt,
        // and the unread-front blink from the unread artwork, not from a
        // model-generated list. A controlled backend is not a real LLM run.
        MotionTriggerId[] ordinary = [MotionTriggerId.IdleBlink, MotionTriggerId.IdleDoubleBlink,
            MotionTriggerId.IdleGlanceLeft, MotionTriggerId.IdleGlanceRight, MotionTriggerId.IdleBreeze];
        foreach(var sole in ordinary)
        {
            var unused = new ContextualTestProvider();
            int draws = 0;
            var selection = new IdleReactionSelection((min,_)=>{if(min==0)++draws;return min;}, unused,
                inferencePurpose:ContextualInferencePurpose.RankOnly);
            selection.Choose(0,c=>c.Trigger==sole);
            Check(selection.Choose(5000,c=>c.Trigger==sole)?.Trigger==sole && draws==1 && unused.Calls==0,
                "one eligible motion is synchronous, even with an installed rank-only adapter");
        }
        {
            var unused = new ContextualTestProvider();
            var none = new IdleReactionSelection((min,_)=>min,unused,inferencePurpose:ContextualInferencePurpose.RankOnly);
            none.Choose(0,_=>false);
            Check(none.Choose(5000,_=>false)==null && unused.Calls==0,"unavailable artwork stays local no-action");
        }
        {
            // The first local draw is explicitly still. A model must not
            // create a gesture from that result, even with five assets.
            var controlled = new ContextualTestProvider();
            int draws=0;
            var selection = new IdleReactionSelection((min,max)=>min==0 && ++draws==1?max-1:min,controlled,
                inferencePurpose:ContextualInferencePurpose.RankOnly);
            selection.Choose(0,_=>true);
            Check(selection.Choose(5000,_=>true)==null && draws==1 && controlled.Calls==0,"local still is not offered");
            Check(selection.Choose(9999,_=>true)==null && draws==1,"still restarts the existing interval");
            Check(selection.Choose(10000,_=>true)==null && draws==2,"a later admitted motion can be ranked");
            var offer=controlled.WaitStarted();
            Check(offer.Purpose==ContextualInferencePurpose.RankOnly &&
                offer.Candidates.SequenceEqual(ordinary.Select(x=>(MotionTriggerId?)x)),"rank request contains only playable alternatives");
            controlled.Complete(offer,MotionTriggerId.IdleGlanceRight);
            Check(SpinWait.SpinUntil(()=>selection.ContextualInferenceCompleted,5000),"rank response completed");
            Check(selection.Choose(10001,_=>true)?.Trigger==MotionTriggerId.IdleGlanceRight && draws==2,
                "eligible ranking changes only the admitted motion, with no redraw");
        }
        {
            var controlled=new ContextualTestProvider();int draws=0;
            var selection=new IdleReactionSelection((min,_)=>min==0&&++draws==1?2:min,controlled,
                inferencePurpose:ContextualInferencePurpose.RankOnly);
            selection.Choose(0,_=>true);selection.Choose(5000,_=>true);
            var offer=controlled.WaitStarted();controlled.Complete(offer,MotionTriggerId.IdleDoubleBlink);
            Check(SpinWait.SpinUntil(()=>selection.ContextualInferenceCompleted,5000),"cooldown setup ranking completed");
            Check(selection.Choose(5001,_=>true)?.Trigger==MotionTriggerId.IdleDoubleBlink,"real non-basic motion admitted");
            selection.End(5456,5456);selection.Choose(5456,_=>true);
            Check(selection.Choose(10456,_=>true)?.Trigger==MotionTriggerId.IdleBlink&&controlled.Calls==1&&draws==2,
                "shared cooldown leaves a single blink and never submits a second rank offer");
        }
        {
            var unused=new ContextualTestProvider();
            var boundary=new ContextualInferenceBoundary(unused,purpose:ContextualInferencePurpose.RankOnly);
            Check(boundary.Select(100,1,1000,ContextualSelectionContext.UnreadIdle,MotionTriggerId.UnreadBlink,
                [MotionTriggerId.UnreadBlink])==new ContextualSelectionResult(true,MotionTriggerId.UnreadBlink)&&unused.Calls==0,
                "boundary independently refuses to query for a sole motion");
            Check(boundary.Select(100,1,1000,ContextualSelectionContext.NormalIdle,null,
                [MotionTriggerId.IdleBlink,null])==new ContextualSelectionResult(true,null)&&unused.Calls==0,
                "malformed rank offer cannot make a local still choice actionable");
        }
        foreach(MotionTriggerId? invalid in new MotionTriggerId?[]{null,MotionTriggerId.AssistantArrival,MotionTriggerId.UnreadBlink})
        {
            var controlled=new ContextualTestProvider();
            var selection=new IdleReactionSelection((min,_)=>min,controlled,inferencePurpose:ContextualInferencePurpose.RankOnly);
            selection.Choose(0,_=>true);selection.Choose(5000,_=>true);
            var offer=controlled.WaitStarted();controlled.Complete(offer,invalid);
            Check(SpinWait.SpinUntil(()=>selection.ContextualInferenceCompleted,5000),"invalid rank response completed");
            Check(selection.Choose(5001,_=>true)?.Trigger==MotionTriggerId.IdleBlink,
                "null and out-of-repertoire rank responses cannot suppress or replace the local choice");
        }
        {
            var slow=new ContextualTestProvider();
            var selection=new IdleReactionSelection((min,_)=>min,slow,inferencePurpose:ContextualInferencePurpose.RankOnly);
            selection.Choose(0,_=>true);selection.Choose(5000,_=>true);
            var offer=slow.WaitStarted();
            Check(selection.Choose(5100,_=>true)?.Trigger==MotionTriggerId.IdleBlink,"rank timeout retains the local motion");
            slow.Complete(offer,MotionTriggerId.IdleBreeze);
        }
        {
            // Actual CharacterReactionState entry for unread: only a single
            // optional blink; even if the provider exists, all existing timing
            // and the next gaze stay exactly local. No normal-idle ranking.
            var unused=new ContextualTestProvider();
            var state=new CharacterReactionState(nextRandom:(min,max)=>min==0?min:max-1,
                idleArtworkAvailable:art=>art==CharacterReactionState.UnreadBlinkArtwork,
                contextualInference:unused,inferencePurpose:ContextualInferencePurpose.RankOnly);
            state.ObserveStartup(true,true,0);state.SetUnread(true,1020);
            Check(state.Sample(7020) is {Pose:ReactionPose.Unread,LooksAtUnread:true},"unread gaze remains fixed");
            Check(state.Sample(9019).Pose==ReactionPose.Unread&&
                state.Sample(9020).Artwork==CharacterReactionState.UnreadBlinkArtwork&&unused.Calls==0,
                "actual unread blink needs no rank query");
            Check(state.Sample(9200).Pose==ReactionPose.Unread&&state.Sample(14020).LooksAtUnread,
                "rank opt-in does not change unread schedule");
            Check(state.Sample(17200).Artwork==CharacterReactionState.UnreadBlinkArtwork,"next unread blink is unchanged");
            state.Receive([Row(2,"arrived")],17205);
            Check(state.Sample(17380).Pose==ReactionPose.Jump&&unused.Calls==0,
                "fixed arrival starts at the established blink boundary with no rank query");
        }
        {
            // Actual normal playback, expanded repertoire. Cancel an offer
            // while it is in flight; a required event must not await it.
            var controlled=new ContextualTestProvider();
            var state=new CharacterReactionState(nextRandom:(min,_)=>min,contextualInference:controlled,
                localSelectionMode:ContextualLocalSelectionMode.HistoryRelativeExpanded,
                inferencePurpose:ContextualInferencePurpose.RankOnly);
            state.ObserveStartup(true,true,60000);state.Sample(60000);state.Sample(61020);
            Check(state.Sample(66020).Pose==ReactionPose.Idle,"rank request retains background until resolved");
            var offer=controlled.WaitStarted();
            Check(offer.Candidates.SequenceEqual(ordinary.Concat(new[]{MotionTriggerId.IdleTiltLeft,MotionTriggerId.IdleTiltRight})
                .Select(x=>(MotionTriggerId?)x)),"the accepted expanded repertoire, no null or mandatory event");
            state.ObservePanelInputHeld(true);state.Sample(66021);state.Receive([Row(1,"incoming")],66022);
            Check(state.Sample(66022).Pose==ReactionPose.Jump,"input invalidates the offer and fixed arrival wins immediately");
            controlled.Complete(offer,MotionTriggerId.IdleTiltRight);
            Check(state.Sample(66680).Pose!=ReactionPose.MenuPeek,"discarded rank response never acts later");
        }
    }

    public static void ContextualNonIdleOpportunities()
    {
        CharacterReactionState Make(ContextualTestProvider? provider=null)
        {
            var state=new CharacterReactionState(nextRandom:(min,_)=>min,idleArtworkAvailable:_=>true,
                contextualInference:provider,inferencePurpose:ContextualInferencePurpose.RankOnly);
            state.ObserveStartup(true,true,0);state.Sample(1020);return state;
        }
        // The actual WPF entry supplies both real panel input and committed
        // movement. These are their monotonic confirmed inputs, not simulated
        // screen rendering or an assertion about real user input timing.
        var historyModel=new ContextualTestProvider();var history=Make(historyModel);
        history.ObservePanelInput(2000);history.ObserveHistoryMovement(2000,2001,3);history.Sample(2001);
        history.ObservePanelInput(2100);history.ObserveHistoryMovement(2100,2101,3);history.Sample(2101);
        Check(history.Sample(2450).Pose==ReactionPose.Idle&&
            history.CurrentContextualEvidence(2450).Features==ContextualFeature.RapidVisibleHistory&&historyModel.Calls==0,
            "confirmed rapid history is real, but the local post-input rest does not offer a motion");
        Check(history.CurrentContextualEvidence(3600).Features==ContextualFeature.None&&history.Sample(7449).Pose==ReactionPose.Idle,
            "rapid-history evidence expires before a fresh five-second quiet interval ends");
        history.Sample(7450);var historyOffer=historyModel.WaitStarted();
        Check(historyOffer.Features==ContextualFeature.None,"do not resurrect rapid browsing as a current motion context");
        historyModel.Complete(historyOffer,MotionTriggerId.IdleBlink);
        // Real local waiting state and authoritative count are different
        // inputs. Repeated fresh count evidence must not invent confusion or
        // add an idle gesture to the established waiting animation.
        var waitingModel=new ContextualTestProvider();var waiting=Make(waitingModel);var waitingControl=Make();
        foreach(var state in new[]{waiting,waitingControl})
        {
            state.SendAccepted("a",2000);state.Sample(2800);state.SendAccepted("b",3000);
            state.ObserveAwaitingReplies(2,3100,3100);state.Sample(3100);
            state.ObserveAwaitingReplies(2,5000,5000);
        }
        Check(waiting.WaitingForReply&&waiting.CurrentContextualEvidence(5100).Features==ContextualFeature.MultipleConfirmedReplies,
            "confirmed multiple replies are independent of animation choice");
        for(long now=5100;now<=8000;now+=100)
            Check(waiting.Sample(now)==waitingControl.Sample(now),"rank adapter leaves waiting and its finite event timing identical");
        Check(waitingModel.Calls==0,"awaiting replies has no alternate rankable motion");
        foreach(var state in new[]{waiting,waitingControl})state.ObserveCursor((1,0));
        for(long now=8100;now<=8600;now+=100)
            Check(waiting.Sample(now)==waitingControl.Sample(now),"actual target gaze is not ranked against unrelated candidates");
        Check(waitingModel.Calls==0,"target gaze is a fixed priority, not an optional ranking");

        // Reader activation is independently verified and has an authored
        // variation sequence. Its observed operation does not establish a
        // semantic reason to prefer pointing, blinking or a particular side.
        var readerModel=new ContextualTestProvider();var reader=Make(readerModel);var readerControl=Make();
        foreach(var now in new long[]{1100,1600,2100})
        {
            foreach(var state in new[]{reader,readerControl})state.ObserveReaderActivity("fixture",now+1000,now);
            Check(reader.Sample(now)==readerControl.Sample(now),"Reader admission stays local and identical");
        }
        Check(reader.Sample(2100).Pose==ReactionPose.WorkActivity,"confirmed Reader really starts");
        for(long now=2130;now<=9500;now+=30)
        {
            foreach(var state in new[]{reader,readerControl})state.ObserveReaderActivity("fixture",now+1000,now);
            Check(reader.Sample(now)==readerControl.Sample(now),"Reader graph, variation order and timings unchanged");
        }
        Check(readerModel.Calls==0,"Reader variations are not passed to the model without distinct verified meanings");
    }

    private sealed class HistoryChoiceProbe : IContextualInference
    {
        internal readonly System.Collections.Concurrent.ConcurrentQueue<ContextualInferenceSnapshot> Offers = new();
        public ValueTask<ContextualInferenceDecision> InferAsync(ContextualInferenceSnapshot snapshot, CancellationToken cancellationToken)
        {
            Offers.Enqueue(snapshot);
            // Synthetic adapter: demonstrates distinct choices on the ordinary
            // runtime path. This is not a claim about the naturalness of either.
            MotionTriggerId? choice = snapshot.Context == ContextualSelectionContext.UnreadIdle
                ? MotionTriggerId.UnreadBlink
                : snapshot.RecentActions.FirstOrDefault().Trigger == MotionTriggerId.IdleBlink
                    ? MotionTriggerId.IdleBreeze : MotionTriggerId.IdleBlink;
            if (!snapshot.Candidates.Contains(choice)) choice = null;
            return ValueTask.FromResult(new ContextualInferenceDecision(snapshot.RequestId,snapshot.Version,choice));
        }
    }

    public static void ContextualRecentPlaybackHistory()
    {
        var history = new ContextualActionHistory();
        history.Started(MotionTriggerId.InitialReady,0);
        history.Started(MotionTriggerId.IdleBlink,10000);
        history.Started(MotionTriggerId.IdleBreeze,30000);
        history.Started(MotionTriggerId.IdleBreeze,30000); // duplicate observation
        history.Started(MotionTriggerId.IdleBackground,31000);
        history.Started(MotionTriggerId.RestFallback,32000);
        history.Started((MotionTriggerId)999,33000);
        var snapshot = history.Snapshot(40000);
        Check(snapshot.SequenceEqual(new ContextualRecentAction[] {
            new(MotionTriggerId.IdleBreeze,ContextualActionAge.WithinThirtySeconds),
            new(MotionTriggerId.IdleBlink,ContextualActionAge.WithinNinetySeconds),
            new(MotionTriggerId.InitialReady,ContextualActionAge.WithinNinetySeconds) }),
            "history is newest first with coarse age boundaries, no duplicate/fallback/background noise");
        Check(history.Snapshot(90000).Count==2 && history.Snapshot(120000).Count==0,
            "90s retention expires exactly, prior immutable snapshot remains intact");
        Check(snapshot.Count==3,"published snapshot must not change on expiry");
        for(int i=0;i<10;i++)history.Started(i%2==0?MotionTriggerId.IdleBlink:MotionTriggerId.IdleDoubleBlink,130000+i);
        Check(history.Snapshot(130009).Count==8 && history.Snapshot(130009)[0].Trigger==MotionTriggerId.IdleDoubleBlink,
            "bounded recent starts retain most recent eight");
        Check(history.Snapshot(129999).Count==0,"clock reversal fences all prior starts");

        var invalid = new ContextualTestProvider();
        MotionTriggerId?[] options=[MotionTriggerId.IdleBlink,MotionTriggerId.IdleBreeze,null];
        var gate = new ContextualInferenceBoundary(invalid);
        foreach(var bad in new IReadOnlyList<ContextualRecentAction>[] {
            new ContextualRecentAction[]{new(MotionTriggerId.RestFallback,ContextualActionAge.WithinTenSeconds)},
            new ContextualRecentAction[]{new(MotionTriggerId.IdleBlink,(ContextualActionAge)99)},
            new ContextualRecentAction[]{new(MotionTriggerId.IdleBlink,ContextualActionAge.WithinNinetySeconds),new(MotionTriggerId.IdleBreeze,ContextualActionAge.WithinTenSeconds)},
            Enumerable.Repeat(new ContextualRecentAction(MotionTriggerId.IdleBlink,ContextualActionAge.WithinTenSeconds),9).ToArray() })
            Check(gate.Select(100,1,1000,ContextualSelectionContext.NormalIdle,MotionTriggerId.IdleBlink,options,
                recentActions:bad)==new ContextualSelectionResult(true,null),"malformed history cannot start an inference");
        Check(invalid.Calls==0,"invalid evidence did not call provider");

        var held = new ContextualTestProvider();
        var selector = new IdleReactionSelection((min,_)=>min,held);
        history.Clear();
        history.Started(MotionTriggerId.IdleBlink,100);
        selector.Choose(100,_=>true,history:history);
        selector.Choose(5100,_=>true,history:history);
        var offer=held.WaitStarted();
        Check(offer.RecentActions.SequenceEqual(new ContextualRecentAction[]{new(MotionTriggerId.IdleBlink,ContextualActionAge.WithinTenSeconds)}),
            "model sees actual prior playback even with unchanged allowed candidates");
        history.Started(MotionTriggerId.AssistantArrival,5101);
        held.Complete(offer,MotionTriggerId.IdleBreeze);
        Check(SpinWait.SpinUntil(()=>selector.ContextualInferenceCompleted,5000),"old inference completes in test");
        Check(selector.Choose(5101,_=>true,history:history)==null && offer.RecentActions.Count==1,
            "changed history rejects old response, immutable prior message does not grow");

        // A real ordinary runtime trajectory, not a direct call to the policy,
        // with the same normal candidates but a different actual recent action.
        var probe=new HistoryChoiceProbe();
        var state=new CharacterReactionState(nextRandom:(min,_)=>min,contextualInference:probe);
        ContextualInferenceSnapshot FinishOffer(long due, ReactionPose before, ReactionPose after)
        {
            Check(state.Sample(due).Pose==before,"prior visual state remains ready while evaluating");
            Check(SpinWait.SpinUntil(()=>state.ContextualInferenceCompleted,5000),"history-aware probe completed");
            Check(probe.Offers.TryDequeue(out var result),"probe recorded exactly one offer");
            Check(state.Sample(due+1).Pose==after,"probe choice reaches ordinary playback");
            return result;
        }
        state.ObserveStartup(true,true,60000);state.Sample(60000);state.Sample(61020);
        var first=FinishOffer(66020,ReactionPose.Idle,ReactionPose.EyeBlink);
        Check(first.RecentActions.Select(x=>x.Trigger).SequenceEqual(new[]{MotionTriggerId.InitialReady}),
            "startup recorded once, repeated sample and idle base not counted");
        state.Sample(66201);
        var second=FinishOffer(71201,ReactionPose.Idle,ReactionPose.Breeze);
        Check(second.Candidates.SequenceEqual(first.Candidates) && second.Context==first.Context &&
            second.RecentActions.SequenceEqual(new ContextualRecentAction[] {
                new(MotionTriggerId.IdleBlink,ContextualActionAge.WithinTenSeconds),
                new(MotionTriggerId.InitialReady,ContextualActionAge.WithinThirtySeconds) }),
            "same candidates, same context, different playback history produces distinct valid choice");
        state.Sample(72182);
        state.SetUnread(true,73000);state.Receive([Row(1,"incoming")],73000);
        Check(state.Sample(73001).Pose==ReactionPose.Jump,"arrival remains actual mandatory event");
        state.Sample(73650);
        var third=FinishOffer(78650,ReactionPose.Unread,ReactionPose.EyeBlink);
        Check(third.Context==ContextualSelectionContext.UnreadIdle &&
            third.Candidates.SequenceEqual(new MotionTriggerId?[]{MotionTriggerId.UnreadBlink,null}) &&
            third.RecentActions[0].Trigger==MotionTriggerId.UnreadBackground &&
            third.RecentActions.Any(x=>x.Trigger==MotionTriggerId.AssistantArrival) &&
            third.RecentActions.Any(x=>x.Trigger==MotionTriggerId.IdleBreeze),
            "real state transition records meaningful activity while restricting unread choices");
        state.SetEnabled(false,79000);
        Check(state.Sample(79001).Pose==ReactionPose.Still,"OFF stays authoritative");
        state.SetUnread(false,79002);
        state.SetEnabled(true,79003);
        var afterOff=FinishOffer(84003,ReactionPose.Idle,ReactionPose.EyeBlink);
        Check(afterOff.RecentActions.Count==0,"OFF resets optional history, does not rehydrate old activity");
        Check(probe.Offers.IsEmpty,"no extra unsolicited offers");
    }

    public static void ContextualAdmissionAndRelativeWeights()
    {
        // Explicit priority inventory, including contradictory test inputs:
        // a required event wins, then an actually admitted Reader, then the
        // verified background/optional decision. No optional context is inferred.
        foreach(var demand in Enum.GetValues<ReactionPose>())
        foreach(bool required in new[]{false,true})
        foreach(bool reader in new[]{false,true})
        foreach(bool optional in new[]{false,true})
        {
            var plan=ContextualAdmissionPlan.Resolve(demand,required,reader,optional);
            var expected = required ? ContextualAdmissionKind.RequiredEvent :
                reader ? ContextualAdmissionKind.ObservedReader :
                demand==ReactionPose.Look ? ContextualAdmissionKind.DirectedLook :
                demand==ReactionPose.Thinking ? ContextualAdmissionKind.AwaitingReply :
                optional&&demand==ReactionPose.Idle ? ContextualAdmissionKind.NormalIdle :
                optional&&demand==ReactionPose.Unread ? ContextualAdmissionKind.UnreadIdle :
                ContextualAdmissionKind.Suppressed;
            Check(plan.Kind==expected && plan.Background==demand &&
                plan.AllowsOptional==(!required&&!reader&&optional&&(demand==ReactionPose.Idle||demand==ReactionPose.Unread)),
                "typed admission keeps required, reader, gaze, waiting and optional boundaries");
        }
        var expectedFamilies=new (MotionTriggerId,ContextualMotionFamily,int)[]{
            (MotionTriggerId.IdleBlink,ContextualMotionFamily.Blink,2),
            (MotionTriggerId.IdleDoubleBlink,ContextualMotionFamily.Blink,1),
            (MotionTriggerId.IdleGlanceLeft,ContextualMotionFamily.Glance,1),
            (MotionTriggerId.IdleGlanceRight,ContextualMotionFamily.Glance,1),
            (MotionTriggerId.IdleBreeze,ContextualMotionFamily.Breeze,1),
            (MotionTriggerId.UnreadBlink,ContextualMotionFamily.Blink,136)};
        Check(MotionIdleCatalog.Normal.Append(MotionIdleCatalog.Unread).Select(c=>(c.Trigger,c.Family,c.Weight)).SequenceEqual(expectedFamilies),
            "independent actual six-candidate family inventory");
        var expectedExpanded=expectedFamilies.Take(5).Concat(new (MotionTriggerId,ContextualMotionFamily,int)[]{
            (MotionTriggerId.IdleTiltLeft,ContextualMotionFamily.Tilt,1),
            (MotionTriggerId.IdleTiltRight,ContextualMotionFamily.Tilt,1)}).ToArray();
        Check(MotionIdleCatalog.Expanded.Select(c=>(c.Trigger,c.Family,c.Weight)).SequenceEqual(expectedExpanded),
            "only the two ordinary-idle test tilt aliases expand the repertoire");
        Check(Enum.GetValues<MotionTriggerId>().Where(t=>!expectedFamilies.Any(x=>x.Item1==t)&&
            !expectedExpanded.Any(x=>x.Item1==t)).All(t=>MotionIdleCatalog.FamilyOf(t)==null),
            "fixed trigger or nonexistent semantic family cannot influence optional frequency");
        ContextualRecentAction H(MotionTriggerId trigger,ContextualActionAge age=ContextualActionAge.WithinTenSeconds)=>new(trigger,age);
        IReadOnlyList<ContextualRecentAction>[] histories=[
            [], [H(MotionTriggerId.InitialReady)], [H(MotionTriggerId.IdleBlink)], [H(MotionTriggerId.IdleDoubleBlink)],
            [H(MotionTriggerId.IdleGlanceLeft),H(MotionTriggerId.IdleGlanceRight,ContextualActionAge.WithinThirtySeconds)],
            [H(MotionTriggerId.IdleBreeze),H(MotionTriggerId.IdleBlink,ContextualActionAge.WithinNinetySeconds)],
            Enumerable.Repeat(H(MotionTriggerId.UnreadBlink),8).ToArray(),
            [H(MotionTriggerId.IdleBlink,ContextualActionAge.WithinNinetySeconds),H(MotionTriggerId.IdleBreeze)] // invalid order
        ];
        int masks=0;
        for(int mask=0;mask<32;mask++)
        foreach(var history in histories)
        foreach(var mode in new[]{ContextualLocalSelectionMode.HistoryRelative,ContextualLocalSelectionMode.HistoryRelativeModerated})
        {
            var eligible=MotionIdleCatalog.Normal.Where((_,i)=>(mask&(1<<i))!=0).ToArray();
            var baseSlots=eligible.Sum(c=>c.Weight)+1;
            var simple=ContextualRelativeWeights.Build(eligible,ContextualLocalSelectionMode.Legacy,history);
            Check(simple.StillSlots==1 && simple.TotalSlots==baseSlots && simple.MotionSlots.SequenceEqual(eligible.Select(c=>c.Weight)),
                "legacy exact weights and RNG denominator independent of history");
            var ranked=ContextualRelativeWeights.Build(eligible,mode,history);
            Check(ranked.StillSlots is 1 or ContextualRelativeWeights.Scale && ranked.TotalSlots==ranked.StillSlots*baseSlots &&
                  ranked.MotionSlots.Count==eligible.Length && ranked.MotionSlots.All(w=>w>0),
                "relative weighting conserves exact still ratio and retains every eligible motion");
            if (history.Count==0 || !ContextualActionHistory.ValidSnapshot(history) ||
                history.All(h=>h.Trigger==MotionTriggerId.InitialReady) || eligible.Length<2)
                Check(ranked.StillSlots==1&&ranked.MotionSlots.SequenceEqual(simple.MotionSlots),"uninformative or invalid history retains legacy");
            masks++;
        }
        Check(masks==512,"32 exact availability masks × 8 histories × 2 relative modes");
        int expandedMasks=0;
        foreach(var history in histories.Append(new[]{H(MotionTriggerId.IdleTiltRight)}))
        for(int mask=0;mask<128;mask++)
        {
            var eligible=MotionIdleCatalog.Expanded.Where((_,i)=>(mask&(1<<i))!=0).ToArray();
            var oldMass=eligible.Where(c=>MotionIdleCatalog.Normal.Contains(c)).Sum(c=>c.Weight);
            var targetMass=oldMass>0?oldMass:eligible.Sum(c=>c.Weight);
            var flat=ContextualRelativeWeights.Build(eligible,ContextualLocalSelectionMode.ExpandedLegacy,history);
            var full=ContextualRelativeWeights.Build(eligible,ContextualLocalSelectionMode.HistoryRelativeExpanded,history);
            foreach(var plan in new[]{flat,full})
                Check(plan.TotalSlots==plan.StillSlots*(targetMass+1)&&
                    plan.MotionSlots.Count==eligible.Length&&plan.MotionSlots.All(w=>w>0),
                    "expanded candidates reuse the original idle motion mass, every eligible motion remains selectable");
            expandedMasks++;
        }
        Check(expandedMasks==1152,"128 availability masks × 9 histories in both expanded modes");
        var tilts=MotionIdleCatalog.Expanded.Skip(5).ToArray();
        var blocked=ContextualRelativeWeights.Build(tilts,ContextualLocalSelectionMode.HistoryRelative,[]);
        Check(blocked.TotalSlots==1&&blocked.MotionSlots.All(w=>w==0),"ordinary full correction must reject an extra-only repertoire");
        var all=MotionIdleCatalog.Normal.ToArray();
        var baseline=ContextualRelativeWeights.Build(all,ContextualLocalSelectionMode.Legacy,[]);
        var repeat=ContextualRelativeWeights.Build(all,ContextualLocalSelectionMode.HistoryRelative,
            [H(MotionTriggerId.IdleBlink),H(MotionTriggerId.IdleBlink,ContextualActionAge.WithinThirtySeconds)]);
        Check(repeat.StillSlots==4096&&repeat.TotalSlots==7*4096&&
            repeat.MotionSlots[0]+repeat.MotionSlots[1]<(baseline.MotionSlots[0]+baseline.MotionSlots[1])*4096&&
            repeat.MotionSlots[2]>baseline.MotionSlots[2]*4096,
            "repeated same family downweights both sibling blink candidates, transfers motion mass to alternatives");
        var glances=ContextualRelativeWeights.Build(all,ContextualLocalSelectionMode.HistoryRelative,
            [H(MotionTriggerId.IdleGlanceLeft,ContextualActionAge.WithinThirtySeconds)]);
        Check(glances.MotionSlots[2]==glances.MotionSlots[3]&&glances.MotionSlots[2]<4096&&glances.MotionSlots[0]>8192,
            "direction is not invented: both sibling glances receive the same family adjustment");
        var unknown=ContextualRelativeWeights.Build([MotionIdleCatalog.Unread],ContextualLocalSelectionMode.HistoryRelative,[]);
        Check(unknown.TotalSlots==1&&unknown.MotionSlots.SequenceEqual(new[]{0}),"wrong-context candidate fails closed");
    }

    public static void ContextualRelativeRuntime()
    {
        // The actual CharacterReactionState playback path, no fabricated
        // history, and the same RNG quantile for both strategies.
        CharacterReactionState State(ContextualLocalSelectionMode mode)=> new(nextRandom:(min,max)=>
            min==0 ? max/4 : min,localSelectionMode:mode);
        var ordinary=State(ContextualLocalSelectionMode.Legacy);
        var relative=State(ContextualLocalSelectionMode.HistoryRelative);
        foreach(var state in new[]{ordinary,relative})
        {
            state.ObserveStartup(true,true,60000);state.Sample(60000);state.Sample(61020);
            Check(state.Sample(66020).Pose==ReactionPose.EyeBlink,"no rank difference without optional playback history");
            state.Sample(66200);
        }
        Check(ordinary.Sample(71200).Pose==ReactionPose.EyeBlink,"legacy identical candidate slots");
        Check(relative.Sample(71200).Pose==ReactionPose.EyeGlance,"same slot quantile, actual recent Blink makes another family naturally eligible");
        // Wait for the optional action to end, then verify the same required
        // event and unread context in both modes.
        foreach(var state in new[]{ordinary,relative})
        {
            state.Sample(72350);state.SetUnread(true,72500);state.Receive([Row(1,"incoming")],72500);
            Check(state.Sample(72501).Pose==ReactionPose.Jump,"arrival is always mandatory");
            state.Sample(73150);
            Check(state.Sample(78150).Pose==ReactionPose.EyeBlink,"unread exact legacy 68/32 remains separate");
            state.SetEnabled(false,78350);
            Check(state.Sample(78351).Pose==ReactionPose.Still,"OFF suppresses both policies");
        }

        int draws=0;
        var missing=new CharacterReactionState(nextRandom:(min,max)=>{if(min==0){draws++;Check(max==1,"missing art produces the single still slot");}return min;},
            idleArtworkAvailable:_=>false,localSelectionMode:ContextualLocalSelectionMode.HistoryRelative);
        missing.ObserveStartup(true,true,10000);missing.Sample(11020);missing.Sample(16020);
        Check(missing.Sample(16021).Pose==ReactionPose.Idle&&draws==1,"no playable alternative, one explicit still draw");
        var held=new CharacterReactionState(nextRandom:(min,max)=>{if(min==0)draws++;return min;},localSelectionMode:ContextualLocalSelectionMode.HistoryRelative);
        held.ObserveStartup(true,true,10000);held.Sample(11020);held.ObservePanelInputHeld(true);
        var initial=draws;held.Sample(16020);
        Check(draws==initial,"panel input prevents any optional draw");
        held.ObservePanelInputHeld(false);held.Sample(16021);
        Check(held.Sample(21020).Pose==ReactionPose.Idle&&draws==initial,"release starts a fresh full quiet interval");
        Check(held.Sample(21021).Pose==ReactionPose.EyeBlink&&draws==initial+1,"exact one draw after resumed quiet interval");

        // Independent fixed clock, same seed and opportunity times, using the
        // actual local selector and actual recent playback ledger. Duration
        // assumptions are the already registered ordinary animations.
        (int Repeated,int FamilyRepeated,int Still,int LongestStill,int LongestSame) Sim(ContextualLocalSelectionMode mode)
        {
            var repeated=0;var familyRepeated=0;var still=0;var longestStill=0;var longestSame=0;
            var counts=MotionIdleCatalog.ForMode(mode).ToDictionary(c=>c.Trigger,_=>0);
            for(int seed=0;seed<100;seed++)
            {
                var rng=new Random(seed);
                var selector=new IdleReactionSelection((min,max)=>min==0?rng.Next(min,max):min,localSelectionMode:mode);
                var history=new ContextualActionHistory();
                MotionTriggerId? previous=null;
                var stillRun=0;var sameRun=0;
                selector.Choose(0,_=>true,history:history);
                for(int index=1;index<=60;index++)
                {
                    long now=index*6500L;
                    var picked=selector.Choose(now,_=>true,history:history);
                    if(picked is { } candidate)
                    {
                        var trigger=candidate.Trigger;
                        counts[trigger]++;
                        if(previous==trigger){repeated++;sameRun++;}else sameRun=1;
                        if(previous is { } prev&&MotionIdleCatalog.FamilyOf(prev)==candidate.Family)familyRepeated++;
                        longestSame=Math.Max(longestSame,sameRun);
                        stillRun=0;previous=trigger;
                        var duration=MotionActivationCatalog.Resolve(trigger).Timeline.Duration;
                        history.Started(trigger,now);
                        selector.End(now+duration,now+duration);
                        selector.Choose(now+duration,_=>true,history:history);
                    }
                    else
                    {
                        still++;stillRun++;longestStill=Math.Max(longestStill,stillRun);
                        previous=null;sameRun=0;
                    }
                }
            }
            Check(counts.Values.Sum()+still==6000,"long trace opportunities are fully accounted for");
            Console.WriteLine($"Contextual trajectory {mode}: {string.Join(", ", counts.Select(p=>$"{p.Key}={p.Value}"))}, still={still}");
            return (repeated,familyRepeated,still,longestStill,longestSame);
        }
        var legacy=Sim(ContextualLocalSelectionMode.Legacy);
        var changed=Sim(ContextualLocalSelectionMode.HistoryRelative);
        var moderated=Sim(ContextualLocalSelectionMode.HistoryRelativeModerated);
        var expandedFlat=Sim(ContextualLocalSelectionMode.ExpandedLegacy);
        var expandedFull=Sim(ContextualLocalSelectionMode.HistoryRelativeExpanded);
        Console.WriteLine($"Contextual trajectory (6000 opportunities each) legacy={legacy}; relative={changed}; moderated={moderated}; expanded-legacy={expandedFlat}; expanded-relative={expandedFull}");
        Check(expandedFull.Repeated<expandedFlat.Repeated&&expandedFull.FamilyRepeated<expandedFlat.FamilyRepeated,
            "full correction reduces repetition independently of introducing the two test tilts");
        foreach(var trial in new[]{changed,moderated})
        {
            Check(trial.Repeated<legacy.Repeated&&trial.FamilyRepeated<legacy.FamilyRepeated,
                "relative strategy reduces same motion and family repetition on fixed long traces");
            Check(Math.Abs(trial.Still-legacy.Still)<300,
                "no broad still inflation; per-opportunity same-set exact still conservation checked separately");
        }
    }

    public static void ContextualDesktopRuntimeBinding()
    {
        var desktop=CharacterReactionState.CreateDesktopRuntime(false,art=>art is not LocalMotionCells.TiltLeft and not LocalMotionCells.TiltRight,(min,max)=>min==0?max/4:min);
        var control=new CharacterReactionState(nextRandom:(min,max)=>min==0?max/4:min);
        foreach(var state in new[]{desktop,control})
        {
            state.ObserveStartup(true,true,60000);state.Sample(60000);state.Sample(61020);
            Check(state.Sample(66020).Pose==ReactionPose.EyeBlink,"ordinary desktop starts with the same permitted choice");
            state.Sample(66200);
        }
        Check(desktop.Sample(71200).Pose==ReactionPose.EyeGlance &&
            control.Sample(71200).Pose==ReactionPose.EyeBlink,
            "desktop factory actually enables relative policy while explicit legacy control remains available");
        var custom=CharacterReactionState.CreateDesktopRuntime(true,_=>true,(min,max)=>min==0?
            throw new InvalidOperationException("custom pack must not run standard optional selector"):min);
        custom.ObserveStartup(true,true,60000);custom.Sample(61020);
        Check(custom.Sample(70000).Pose==ReactionPose.Idle,"desktop runtime custom pack retains legacy waiting path");
    }


    public static void ContextualExpandedIdleTiltRuntime()
    {
        CharacterReactionState Runtime(int numerator) => CharacterReactionState.CreateDesktopRuntime(false,_=>true,
            (min,max)=>min==0?(int)((long)max*numerator/100):min);
        CharacterReactionState Ready(int fraction)
        {
            var state=Runtime(fraction);
            state.ObserveStartup(true,true,60000);state.Sample(60000);state.Sample(61020);
            return state;
        }
        foreach(var (fraction,art) in new[]{(70,LocalMotionCells.TiltLeft),(80,LocalMotionCells.TiltRight)})
        {
            var state=Ready(fraction);
            Check(state.Sample(66019).Pose==ReactionPose.Idle,"expanded gesture does not shorten quiet interval");
            Check(state.Sample(66020) is {Pose:ReactionPose.MenuPeek,ArtworkCell:0} entry&&entry.Artwork==art,
                "actual desktop factory selects existing tilt art without opening the menu");
            Check(state.Sample(66140) is {ArtworkCell:1} held&&held.Artwork==art,"existing three-cell tilt timeline unchanged");
            Check(state.Sample(66620) is {ArtworkCell:2} exit&&exit.Artwork==art,"existing tilt exit cell");
            Check(state.Sample(66760).Pose==ReactionPose.Idle,"idle tilt ends normally even with menu closed");
            Check(state.Sample(71760).Pose!=ReactionPose.MenuPeek,"shared cooldown prevents an immediate second tilt");
        }
        var available=Ready(70);
        available.ObserveMenu(true,0,66010);
        Check(available.Sample(66020).Pose==ReactionPose.MenuPeek&&available.Sample(68000).Pose==ReactionPose.Still,
            "real menu event wins and stays held, rather than being replaced with an optional tilt");
        available.ObserveMenu(false,0,68001);
        Check(available.Sample(73000).Pose==ReactionPose.Idle,"menu close preserves fresh quiet interval");

        var missing=CharacterReactionState.CreateDesktopRuntime(false,art=>art is not LocalMotionCells.TiltLeft and not LocalMotionCells.TiltRight,
            (min,max)=>min==0?Math.Min(6,max-1):min);
        missing.ObserveStartup(true,true,60000);missing.Sample(61020);
        Check(missing.Sample(66020).Pose!=ReactionPose.MenuPeek,"missing tilt artwork never begins optional tilt");
        var blocked=Ready(70);
        blocked.ObservePanelInputHeld(true);
        Check(blocked.Sample(66020).Pose==ReactionPose.Idle,"input prevents optional tilt");
        blocked.SetEnabled(false,66021);
        Check(blocked.Sample(70000).Pose==ReactionPose.Still,"disabled motion prevents optional tilt");
    }

    public static void StandardIdlePlayback()
    {
        static CharacterReactionState Setup(int slot, Func<string, bool>? available = null)
        {
            var state = new CharacterReactionState(nextRandom: (min, max) => min == 0 ? Math.Min(slot, max - 1) : min,
                idleArtworkAvailable: available);
            Check(state.Sample(60000) is { Pose: ReactionPose.Idle, Artwork: "frozen" },
                "standard legacy blink is never active before display setup");
            state.ObserveStartup(true, true, 60000);
            Check(state.Sample(60000).Pose == ReactionPose.StartupBow, "the established startup gesture retains priority");
            Check(state.Sample(61020) is { Pose: ReactionPose.Idle, Artwork: "frozen" }, "quiet time starts after the bow");
            return state;
        }

        var single = Setup(0);
        Check(single.Sample(66019) is { Pose: ReactionPose.Idle, Artwork: "frozen" } &&
            single.Sample(66020) is { Pose: ReactionPose.EyeBlink, ArtworkCell: 0, SamplingIntervalMs: 30 } &&
            single.Sample(66060) is { Pose: ReactionPose.EyeBlink, ArtworkCell: 1 } &&
            single.Sample(66200).Pose == ReactionPose.Idle, "blink uses the shared eye-only timing, then returns to rest");

        // Same timed path as the native raster checks, but independently
        // executable on Core. The normal and unread poses share the authored
        // eyelid cells, retain their own rest, and return via half on reopening.
        foreach (bool unread in new[] {false,true})
        {
            var state = new CharacterReactionState(nextRandom: (min,_)=>min);
            state.ObserveStartup(true,true,0);
            if(unread) state.SetUnread(true,1020);
            var resting = state.Sample(1020);
            string blink = unread ? CharacterReactionState.UnreadBlinkArtwork : CharacterReactionState.EyeBlinkArtwork;
            int[] times=[6020,6060,6150]; int[] expected=[0,1,0];
            for(int i=0;i<times.Length;++i)
            {
                var frame=state.Sample(times[i]);
                Check(frame.Artwork==blink && frame.ArtworkCell==expected[i],$"{blink} exact phase {i}");
            }
            var returned=state.Sample(6200);
            Check(returned.Pose==resting.Pose && returned.Artwork==resting.Artwork && !returned.LooksAtUnread,
                $"{blink} returns to its own rest unchanged");
        }
        var twice=CharacterReactionState.PreviewMotions["double-blink"];
        int[] times2=[0,40,130,180,310,345,410]; int[] expected2=[0,1,0,-1,0,1,0];
        Check(twice.DurationMs==455,"double blink retains 180/130/145 ms timing");
        for(int i=0;i<times2.Length;++i)
        {
            var at=twice.TimelineTime(times2[i]);
            Check((twice.Timeline.ShowsResting(at)?-1:twice.Timeline.Cell(at))==expected2[i],
                $"double blink preview phase {i}");
        }
        var legacy=CharacterReactionState.PreviewMotions["idle-blink-legacy"];
        Check(legacy.Artwork=="idle" && legacy.StartMs==4650 && legacy.DurationMs==150,
            "legacy whole-body preview retains its independent old definition");

        var glance = Setup(3);
        glance.ObserveVisibility(true);
        Check(glance.Sample(66020) is { Pose: ReactionPose.EyeGlance, Artwork: LocalMotionCells.GlanceLeft },
            "an open, inactive conversation window does not block the left glance");
        glance.SetUnread(true, 66085);
        Check(glance.Sample(66169).Pose == ReactionPose.EyeGlance &&
            glance.Sample(66170).Pose == ReactionPose.Unread, "a new unread priority yields at the start of the held pose");
        glance.Receive([Row(1, "incoming")], 66180);
        Check(glance.Sample(66180).Pose == ReactionPose.Jump, "arrival still uses the same jump queue");
        glance.SetUnread(false, 66190);
        Check(glance.Sample(66830).Pose == ReactionPose.Idle &&
            glance.Sample(71830).Pose == ReactionPose.Idle, "interrupted motion is not requeued and its own cooldown is retained");

        int sharedSlot = 3;
        var paced = new CharacterReactionState(nextRandom: (min, max) => min == 0 ? Math.Min(sharedSlot, max - 1) : min);
        paced.ObserveStartup(true, true, 60000);
        paced.Sample(60000);
        paced.Sample(61020);
        Check(paced.Sample(66020) is { Pose: ReactionPose.EyeGlance, Artwork: LocalMotionCells.GlanceLeft },
            "regular playback starts the left glance");
        sharedSlot = 4;
        Check(paced.Sample(67170).Pose == ReactionPose.Idle &&
            paced.Sample(72170).Pose == ReactionPose.Idle &&
            paced.Sample(77169).Pose == ReactionPose.Idle &&
            paced.Sample(77170) is { Pose: ReactionPose.Breeze, Artwork: LocalMotionCells.Breeze },
            "regular playback holds a different motion for ten seconds after the glance ends");

        var doubleBlink = Setup(2);
        Check(doubleBlink.Sample(66020).Pose == ReactionPose.EyeBlinkDouble &&
            doubleBlink.Sample(66200).Pose == ReactionPose.Still &&
            doubleBlink.Sample(66330).Pose == ReactionPose.EyeBlinkDouble,
            "two pulses have a visible open gap");
        doubleBlink.Suspend(true, 66360, dragging: true);
        Check(doubleBlink.Sample(66360).Pose == ReactionPose.Still, "drag drops the idle frame immediately");
        doubleBlink.Suspend(false, 66400);
        Check(doubleBlink.Sample(71399).Pose == ReactionPose.Idle, "drag release needs a new quiet interval");
        doubleBlink.SetEnabled(false, 71400);
        doubleBlink.SetEnabled(true, 71401);
        Check(doubleBlink.Sample(76400).Pose == ReactionPose.Idle, "motion off and on do not resume a stale selection");

        var active = Setup(0);
        active.ObservePanelInput(66000);
        active.ObservePanelInputHeld(true);
        Check(active.Sample(66020).Pose == ReactionPose.Idle && active.Sample(68000).Pose == ReactionPose.Idle,
            "actual input or IME stops the waiting draw, even with an inactive cursor");
        active.ObservePanelInputHeld(false);
        Check(active.Sample(68001).Pose == ReactionPose.Idle && active.Sample(73000).Pose == ReactionPose.Idle &&
            active.Sample(73001).Pose == ReactionPose.EyeBlink, "input ends with a new full interval");
        active.SendAccepted("q", 73045);
        Check(active.WaitingForReply && active.Sample(73181).Pose == ReactionPose.Review, "data updates before visual yield");
        Check(active.Sample(73981).Pose == ReactionPose.Thinking, "reply waiting is distinct from ordinary idle");

        string? missingArtwork = null;
        var missing = Setup(5, art => { if (art == LocalMotionCells.Breeze) missingArtwork = art; return false; });
        Check(missing.Sample(66020) is { Pose: ReactionPose.Idle, Artwork: "frozen" } &&
            missingArtwork == LocalMotionCells.Breeze, "unavailable atlas falls back without stopping standard animation");
        missing.ObserveCursor((1, 0));
        Check(missing.Sample(66030).Pose == ReactionPose.Look, "the normal gaze remains available after a missing idle atlas");

        var menu = Setup(0);
        menu.ObserveMenu(true, 0, 66010);
        Check(menu.Sample(66020).Pose == ReactionPose.MenuPeek &&
            menu.Sample(68000).Pose == ReactionPose.Still, "opening the menu suppresses a due idle draw");
        menu.ObserveMenu(false, 0, 68001);
        Check(menu.Sample(73000).Pose == ReactionPose.Idle &&
            menu.Sample(73001).Pose == ReactionPose.EyeBlink, "closing the menu starts a fresh interval");

        var closing = Setup(5);
        Check(closing.Sample(66020).Pose == ReactionPose.Breeze, "wind uses the normal background playback");
        closing.BeginShutdown(66045, animate: true);
        Check(closing.Sample(66219).Pose == ReactionPose.Breeze && closing.Sample(66220).Pose == ReactionPose.Shutdown,
            "shutdown yields at the early breeze boundary, not the full clip");
        Check(closing.Sample(66920).Pose == ReactionPose.Still && closing.ShutdownReady, "normal farewell and stop remain bounded");
    }

    public static void UnreadIdleBlink()
    {
        var state = new CharacterReactionState(nextRandom: (min, max) => min == 0 ? min : max - 1,
            idleArtworkAvailable: art => art == CharacterReactionState.UnreadBlinkArtwork);
        state.ObserveStartup(true, true, 0);
        state.SetUnread(true, 1020);
        Check(state.Sample(7020) is { Pose: ReactionPose.Unread, LooksAtUnread: true },
            "unread glance keeps its original six-second onset");
        Check(state.Sample(9019) is { Pose: ReactionPose.Unread, LooksAtUnread: false },
            "quiet draw cannot precede the chosen interval");
        Check(state.Sample(9020) is { Pose: ReactionPose.EyeBlink, Artwork: CharacterReactionState.UnreadBlinkArtwork },
            "unread display uses the same blink on its own artwork");
        Check(state.Sample(9200).Pose == ReactionPose.Unread &&
            state.Sample(14020).LooksAtUnread, "blink preserves the unread cycle and the next glance");
        Check(state.Sample(17200).Artwork == CharacterReactionState.UnreadBlinkArtwork, "blink recurs without leaving unread");

        state.Receive([Row(2, "arrived")], 17205);
        Check(state.Sample(17380).Pose == ReactionPose.Jump, "arrival still uses the normal jump");
        state.SetUnread(false, 17400);
        Check(state.Sample(18030) is { Pose: ReactionPose.Idle, Artwork: "frozen" },
            "read clears the unread posture and any old blink");

        var edge = new CharacterReactionState(nextRandom: (min, _) => min == 0 ? 0 : 5950);
        edge.ObserveStartup(true, true, 0);
        edge.SetUnread(true, 1020);
        Check(edge.Sample(6970).Pose == ReactionPose.Unread && edge.Sample(7020).LooksAtUnread,
            "blink cannot begin too close to the unread glance");
        Check(edge.Sample(8020).Artwork == CharacterReactionState.UnreadBlinkArtwork,
            "due blink waits for the next front-facing frame without moving the glance");

        var custom = new CharacterReactionState(customArtwork: true,
            nextRandom: (_, _) => throw new InvalidOperationException("Custom packs do not use standard idle draws."));
        custom.ObserveStartup(true, true, 0);
        custom.SetUnread(true, 1020);
        Check(custom.Sample(1120).Artwork == "unread" && custom.Sample(20000).Artwork == "unread",
            "custom unread artwork is not blended with standard eyes");
    }

    private static ChatMessage Row(long sequence, string id, string? inReplyTo = null) =>
        new(sequence, id, "assistant", "body", inReplyTo, DateTimeOffset.UnixEpoch);

    private static void Check(bool condition, string scenario)
    {
        if (!condition) throw new InvalidOperationException(scenario);
    }
}
