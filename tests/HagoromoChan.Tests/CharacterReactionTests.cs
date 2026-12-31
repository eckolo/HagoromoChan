using HagoromoChan.Contracts;
using HagoromoChan.Desktop;

internal static class CharacterReactionTests
{
    public static void ContextualSelection()
    {
        // Explicit independent expected kind set. New kinds require review.
        Check(Enum.GetNames<ContextualReactionKind>().SequenceEqual(new[] { "Confusion", "ReaderResearch" }), "context kind coverage");
        // Explicit one-launch diagnostics have no file when disabled, and
        // asynchronously write only a bounded local snapshot when enabled.
        var diagnosticRoot=Path.Combine(Path.GetTempPath(),"reaction-check-"+Guid.NewGuid().ToString("N"));
        var priorSetting=Environment.GetEnvironmentVariable("HAGOROMO_REACTION_DIAGNOSTIC");
        try
        {
            Environment.SetEnvironmentVariable("HAGOROMO_REACTION_DIAGNOSTIC",null);
            using var startupReport=new StringWriter();
            Check(ReactionDiagnostic.Open(diagnosticRoot,startupReport:startupReport.WriteLine) is null &&
                !Directory.Exists(diagnosticRoot) && startupReport.ToString().Contains("enabled=False argument=False environment=False"),
                "diagnostic default off, explicit startup result recorded without diagnostic file");
            // Explicit argv intent must work even if environment inheritance failed.
            using var diagnostic=ReactionDiagnostic.Open(diagnosticRoot,requested:true,startupReport:startupReport.WriteLine)
                ?? throw new InvalidOperationException("opt-in diagnostic did not open");
            diagnostic.Write("wheel","WheelHistory step=History delta=-120");
            diagnostic.Write("commit","WheelHistory body units=1");
            diagnostic.Write("render","pose=Confusion artwork=context-confusion cell=0");
            diagnostic.Dispose();
            Check(diagnostic.Completion.Wait(5000),"asynchronous diagnostic writer finishes");
            var log=File.ReadAllText(Path.Combine(diagnosticRoot,"logs","reaction-context.log"));
            Check(log.Contains("schema=2") && log.Contains("WheelHistory body units=1") &&
                log.Contains("pose=Confusion") && log.Contains("end accepted=3 dropped=0"),
                "diagnostic contains operation/commit/render and completion without real message text");
            Check(startupReport.ToString().Contains("enabled=True argument=True environment=False") &&
                startupReport.ToString().Contains("write-open=ok"),"existing log identifies explicit activation and write-open success");
            var bad=Path.Combine(diagnosticRoot,"blocked");
            Directory.CreateDirectory(Path.Combine(bad,"logs","reaction-context.log"));
            using var failed=ReactionDiagnostic.Open(bad,requested:true,startupReport:startupReport.WriteLine)!;
            Check(failed.Completion.Wait(5000) && startupReport.ToString().Contains("write-open=failed"),
                "diagnostic file open failure is recorded in the existing startup log");
        }
        finally
        {
            Environment.SetEnvironmentVariable("HAGOROMO_REACTION_DIAGNOSTIC",priorSetting);
            if(Directory.Exists(diagnosticRoot))Directory.Delete(diagnosticRoot,true);
        }

        ContextualReactionSelection.Offer? Offer(ContextualReactionSelection selector, long at,
            bool gate = true, bool shared = true, bool available = true) =>
            selector.Propose(at, gate, shared, _ => available);
        ContextualReactionSelection Scroll(int count = 6, int stride = 80, double units = 1)
        {
            var selection = new ContextualReactionSelection();
            for (var i = 0; i < count; i++) selection.ObserveMovement(100 + i * stride, 101 + i * stride, units);
            return selection;
        }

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

        var source = Scroll();
        Check(Offer(source, 500) is null && Offer(source, 501) is not null &&
            Offer(source, 709) is not null && Offer(source, 710) is null && Offer(source, 920) is null,
            "crowded onset begins at confirmation and cannot start past the input-fresh boundary");
        Check(source.RapidMovementActive(501) && source.RapidMovementActive(920) &&
            !source.RapidMovementActive(921) && !Scroll(2).RapidMovementActive(181),
            "visible episode has bounded quiet recovery; two changes alone are not crowded");
        var expiredStart = Offer(source, 501)!.Value;
        Check(!source.TryStart(expiredStart, 710), "missed onset must not start late through an old offer");
        Check(Offer(Scroll(3, 250), 601) is not null, "three distinct meaningful changes within 700ms qualify");
        Check(Offer(Scroll(4, 350), 1151) is not null, "four confirmed changes over the longer 1.2s window qualify");
        Check(Offer(Scroll(3, 350), 801) is null, "three spread-out operations do not satisfy the brief window");
        Check(Offer(Scroll(12, 70, .5), 871) is not null, "fractional body offsets accumulate");
        Check(Offer(Scroll(3, 80, .1), 261) is null, "tiny actual movement is insufficient");
        Check(Offer(Scroll(6, 650), 3351) is null, "separate slow episodes do not accumulate");
        Check(Offer(Scroll(6, 0, 4), 101) is null, "one multistep input is not six separate operations");
        source = new();
        source.ObserveMovement(100,101,1); source.ObserveMovement(300,301,-1); source.ObserveMovement(500,501,1);
        Check(Offer(source,501) is not null, "actual reversals count as separate visual changes, not net travel");
        source = Scroll();
        source.ResetMovement();
        Check(Offer(source, 501) is null, "protected/thread-external reset discards evidence");
        source = new();
        source.ObserveMovement(100, 1600, 6);
        source.ObserveMovement(200, 199, 6);
        source.ObserveMovement(300, 300, double.PositiveInfinity);
        Check(Offer(source, 1850) is null, "late, future and nonfinite samples ignored");
        source = new();
        source.ObserveMovement(100,101,1); source.ObserveMovement(150,151,1); source.ObserveMovement(200,411,1);
        Check(Offer(source, 411) is null && Offer(source, 450) is null,
            "layout confirmation after the onset deadline cannot manufacture fresh input");

        source = new();
        source.ObserveMovement(100,550,1); source.ObserveMovement(300,600,1); source.ObserveMovement(500,650,1);
        Check(Offer(source,650) is not null, "actual presentation density and last physical input freshness are independent");
        source = new();
        source.ObserveMovement(100,600,1); source.ObserveMovement(200,650,1); source.ObserveMovement(300,700,1);
        Check(Offer(source,700) is null, "late view events cannot manufacture a fresh physical operation");

        var wait = new ContextualReactionSelection();
        wait.ObserveAwaiting(2, 100, 200);
        Check(Offer(wait, 2199) is null && Offer(wait, 2200) is not null, "fresh confirmed two-second dwell");
        wait.ObserveAwaiting(2, 2100, 2200);
        Check(Offer(wait, 3099) is not null, "fresh update preserves dwell");
        Check(Offer(wait, 7099) is not null && Offer(wait, 7100) is null, "request-time absolute freshness");
        wait.ObserveAwaiting(2, 7200, 7201);
        Check(Offer(wait, 7201) is null && Offer(wait, 9201) is not null, "gap restarts dwell");
        wait.ObserveAwaiting(null, 9300, 9300);
        wait.ObserveAwaiting(3, 9200, 9301);
        Check(Offer(wait, 9500) is null, "unknown invalidates and stale data cannot resurrect");
        wait.ObserveAwaiting(3, 9400, 14400);
        Check(Offer(wait, 16500) is null, "late response does not create a fresh interval");
        wait.ObserveAwaiting(1, 16600, 16600);
        Check(Offer(wait, 19000) is null, "one reply waiting does not trigger");

        source = Scroll();
        // A suppressed candidate never consumes evidence or cooldown.
        Check(Offer(source, 501, gate: false) is null &&
              Offer(source, 501, shared: false) is not null &&
              Offer(source, 501, available: false) is null &&
              Offer(source, 501) is not null, "priority and missing art are read-only gates; ordinary cooldown cannot mask an explicit crowded operation");
        var stale = Offer(source, 501)!.Value;
        source.ObserveAwaiting(2, 510, 520);
        Check(!source.TryStart(stale, 520), "version change rejects old offer");
        // Make both eligible at the same decision, never play twice.
        source = new();
        source.ObserveAwaiting(2, 0, 0);
        for (var i=0; i<6; i++) source.ObserveMovement(1600+i*70,1601+i*70,1);
        var candidate = Offer(source, 2000)!.Value;
        Check(candidate.Features == (ContextualFeature.RapidVisibleHistory | ContextualFeature.MultipleConfirmedReplies) &&
            source.TryStart(candidate, 2000) && !source.TryStart(candidate, 2000) && Offer(source, 2000) is null,
            "coincident causes produce one selection");
        source.End(candidate.Kind, 2400);

        var split = new ContextualReactionSelection();
        split.ObserveAwaiting(2,0,0);
        for(int i=0;i<6;i++) split.ObserveMovement(1600+i*70,1601+i*70,1);
        var both = Offer(split,2000)!.Value;
        Check(both.ValidUntil == 2160 && !split.TryStart(both,2160) &&
            Offer(split,2160) is { Features: ContextualFeature.MultipleConfirmedReplies },
            "an expired rapid tag cannot ride a longer waiting offer past the onset boundary");
        var allowed = split.Propose(2000,true,true,_=>true,ContextualFeature.RapidVisibleHistory)!.Value;
        Check(allowed.Features == ContextualFeature.RapidVisibleHistory && !split.TryStart(allowed,2160),
            "ordinary wheel grace permits rapid only; stale candidate never starts as waiting");
        source.ObserveAwaiting(1, 2500, 2500);
        source.ObserveAwaiting(2, 29000, 29000);
        source.ObserveAwaiting(2, 31000, 31000);
        source.ObserveAwaiting(2, 32300, 32300);
        Check(Offer(source, 32399) is null && Offer(source, 32400) is not null, "thirty seconds from actual end");
        var rapidCooldown = Scroll();
        var rapidOffer = Offer(rapidCooldown,501)!.Value;
        Check(rapidCooldown.TryStart(rapidOffer,501), "start explicit response");
        rapidCooldown.End(rapidOffer.Kind,1241);
        for(int i=0;i<3;i++) rapidCooldown.ObserveMovement(2000+i*100,2001+i*100,1);
        Check(Offer(rapidCooldown,2201,shared:false) is null, "rapid response has its own finite refractory interval");
        for(int i=0;i<3;i++) rapidCooldown.ObserveMovement(5100+i*100,5101+i*100,1);
        Check(Offer(rapidCooldown,5301,shared:false) is not null, "new crowded episode allowed after its own refractory interval");
        var ended = Offer(source, 32400)!.Value;
        Check(!source.TryStart(ended, 37300), "deferred expired offer cannot replay");

        // Require the actual state to preserve idle, waiting, gaze,
        // arrivals, OFF and custom if the new art is unavailable.
        foreach (var custom in new[] { false, true })
        {
            int confusionProbes = 0;
            var state = new CharacterReactionState(custom, (min, max) => min,
                artwork =>
                {
                    if (artwork == LocalMotionCells.Confusion) ++confusionProbes;
                    return custom || artwork != LocalMotionCells.Confusion;
                });
            state.ObserveStartup(true, true, 0);
            state.Sample(1000);
            state.ObserveAwaitingReplies(2, 1100, 1110);
            for (int i = 0; i < 6; i++)
            {
                state.ObservePanelInput(2500 + i * 70, historyWheel: true);
                state.ObserveHistoryMovement(2500 + i * 70, 2501 + i * 70, 1);
            }
            Check(state.NeedsPriorityHistoryFrame(2851) == !custom && confusionProbes == 0,
                "input priority wake checks evidence but cannot load previously unverified artwork");
            Check(state.Sample(2851).Pose == ReactionPose.Idle &&
                !state.NeedsPriorityHistoryFrame(2852) &&
                state.Sample(3199).Pose == ReactionPose.Idle && state.Sample(3200).Pose == ReactionPose.Idle,
                "missing confusion art retains prior background and suppresses extra wakes, not a guessed waiting state");
            state.ObserveCursor((1, 0));
            Check(state.Sample(3300).Pose == ReactionPose.Look, "gaze has priority");
            state.Receive([Row(1, "new")], 3400);
            Check(state.Sample(3500).Pose == ReactionPose.Jump, "arrival has priority over evidence");
            state.SetEnabled(false, 3600);
            Check(state.Sample(3601).Pose == ReactionPose.Still, "OFF remains authoritative");
        }
    }

    private sealed class InferenceDouble(Func<ContextualInferenceSnapshot, ContextualInferenceDecision> decide) : IContextualInference
    {
        public ValueTask<ContextualInferenceDecision> InferAsync(ContextualInferenceSnapshot snapshot, CancellationToken cancellationToken) => new(decide(snapshot));
    }

    private sealed class ControlledInference : IContextualInference
    {
        public readonly TaskCompletionSource<ContextualInferenceSnapshot> Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<ContextualInferenceDecision> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls;
        public async ValueTask<ContextualInferenceDecision> InferAsync(ContextualInferenceSnapshot snapshot, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            using var registration = cancellationToken.Register(() => Cancelled.TrySetResult());
            Started.TrySetResult(snapshot);
            return await Result.Task.ConfigureAwait(false);
        }
        public ContextualInferenceSnapshot WaitStarted()
        {
            Check(Started.Task.Wait(5000), "inference started signal");
            return Started.Task.Result;
        }
        public void Complete(ContextualReactionKind? choice)
        {
            var s = WaitStarted(); Result.TrySetResult(new(s.RequestId,s.Version,choice));
        }
    }

    public static void ContextualInferenceBudget()
    {
        var candidate = new ContextualReactionSelection.Offer(ContextualReactionKind.Confusion, 7, 1000, 4000, ContextualFeature.MultipleConfirmedReplies);
        var extended = new ControlledInference();
        var gate = new ContextualInferenceBoundary(extended, 1500);
        Check(gate.Select(1000,candidate) is null && extended.WaitStarted().Deadline == 2500, "configuration extends only optional inference budget");
        Check(gate.Select(1300,candidate) is null, "300ms is within configured budget");
        extended.Complete(null);
        Check(SpinWait.SpinUntil(() => gate.HasCompletedInference,5000), "controlled optional completion");
        Check(gate.Select(1400,candidate) is null && gate.Select(2500,candidate) is null, "valid later result accepted and retained");
        var slow = new ControlledInference();
        var capped = new ContextualInferenceBoundary(slow,2000);
        var shortLived = candidate with {ValidUntil = 1400};
        Check(capped.Select(1000,shortLived) is null && slow.WaitStarted().Deadline == 1400, "absolute evidence expires before configured budget");
        Check(capped.Select(1400,shortLived) is null && slow.Cancelled.Task.Wait(5000), "expired evidence cancelled and never reused");
        Check(capped.Select(1401,candidate with {Version=8}) is not null && slow.Calls==1, "uncooperative cancellation does not permit a second call");
        slow.Complete(ContextualReactionKind.Confusion);
        Check(SpinWait.SpinUntil(() => capped.HasCompletedInference,5000), "old call completes");
        var timeout = new ControlledInference();
        var defaultGate = new ContextualInferenceBoundary(timeout);
        Check(defaultGate.Select(1000,candidate) is null && timeout.WaitStarted().Deadline==1100, "default budget remains 100ms");
        Check(defaultGate.Select(1100,candidate)==candidate && timeout.Cancelled.Task.Wait(5000), "timeout cancels and returns current local default");
        timeout.Complete(null);
        var playbackAdapter = new ControlledInference();
        var state = new CharacterReactionState(false,(a,b)=>a,_=>true,playbackAdapter,1500);
        state.ObserveStartup(true,true,0);state.ObserveAwaitingReplies(2,0,100);state.Sample(2100);
        Check(playbackAdapter.WaitStarted().Deadline == 3600, "actual player accepts budget through configuration only");
        Check(state.Sample(2400).Pose != ReactionPose.Confusion, "optional inference still pending beyond old default");
        state.Receive([Row(1,"arrival")],2401);
        Check(state.Sample(2401).Pose == ReactionPose.Jump && playbackAdapter.Cancelled.Task.Wait(5000), "arrival is immediate and cancels extended inference");
        playbackAdapter.Complete(ContextualReactionKind.Confusion);
        // A slow replaceable adapter cannot bring the scroll response
        // back after the actual input-fresh window has closed.
        var rapidAdapter = new ControlledInference();
        var rapid = new CharacterReactionState(false,(a,b)=>a,_=>true,rapidAdapter,1500);
        rapid.ObserveStartup(true,true,0); rapid.Sample(1020);
        rapid.ObserveCursor((0,-1)); rapid.Sample(1500);
        for(int i=0;i<6;i++)
        {
            rapid.ObservePanelInput(1500+i*70,historyWheel:true);
            rapid.ObserveHistoryMovement(1500+i*70,1501+i*70,1);
        }
        Check(rapid.Sample(1851).Pose != ReactionPose.Confusion &&
            rapidAdapter.WaitStarted().Deadline == 2060,
            "optional inference budget cannot prolong a real rapid-history offer");
        Check(rapid.Sample(2060).Pose != ReactionPose.Confusion && rapidAdapter.Cancelled.Task.Wait(5000),
            "rapid offer expiration cancels unfinished optional inference");
        rapidAdapter.Complete(ContextualReactionKind.Confusion);
        Check(SpinWait.SpinUntil(() => rapid.ContextualInferenceCompleted,5000) &&
            rapid.Sample(2300).Pose == ReactionPose.Look,
            "late optional response cannot start confusion after scroll");
        foreach(var invalid in new[]{0,2001})
        {
            bool rejected=false;try { _=new ContextualInferenceBoundary(null,invalid); }catch(ArgumentOutOfRangeException){rejected=true;}
            Check(rejected,"unbounded budget rejected");
        }
    }

    public static void ContextualInferenceContract()
    {
        var candidate = new ContextualReactionSelection.Offer(ContextualReactionKind.Confusion, 3, 1000, 2000,
            ContextualFeature.RapidVisibleHistory);
        Check(new ContextualInferenceBoundary().Select(1000, candidate) == candidate, "default unchanged");
        Check(new ContextualInferenceBoundary().Select(2000, candidate) is null &&
              new ContextualInferenceBoundary().Select(1000, candidate, candidate) is null, "expired and duplicate candidates cannot enter inference");
        ContextualReactionSelection.Offer? Evaluate(Func<ContextualInferenceSnapshot, ContextualInferenceDecision> decide)
        {
            var gate = new ContextualInferenceBoundary(new InferenceDouble(decide));
            Check(gate.Select(1000, candidate) is null, "optional inference is not synchronous");
            // Wait only in the test harness, never on the playback thread.
            Check(SpinWait.SpinUntil(() => gate.HasCompletedInference, 5000), "test inference finished");
            return gate.Select(1050, candidate);
        }
        Check(Evaluate(s => new(s.RequestId, s.Version, null)) is null, "replace inference only to abstain");
        Check(Evaluate(s => new(s.RequestId, s.Version, (ContextualReactionKind)999)) == candidate, "unknown candidate fallback");
        Check(Evaluate(s => new(s.RequestId, s.Version - 1, null)) == candidate, "stale version fallback");
        Check(Evaluate(s => new(s.RequestId - 1, s.Version, null)) == candidate, "old request fallback");
        Check(Evaluate(_ => throw new InvalidOperationException()) == candidate, "fault fallback");
        var controlledSlow = new ControlledInference();
        var slow = new ContextualInferenceBoundary(controlledSlow);
        Check(slow.Select(1000, candidate) is null, "blocked worker does not block caller");
        controlledSlow.WaitStarted();
        Check(slow.Select(1100, candidate) == candidate, "absolute decision deadline fallback");
        var updated = candidate with { Version = 4 };
        Check(slow.Select(1101, updated) == updated && slow.Select(1102) is null, "new evidence and losing safety gate cannot wait for stale work");
        controlledSlow.Complete(null);
        var playback = new CharacterReactionState(false, (a,b) => a, _ => true, new InferenceDouble(s => new(s.RequestId,s.Version,null)));
        playback.ObserveStartup(true,true,0);
        playback.ObserveAwaitingReplies(2,0,100);
        playback.Sample(2100);
        Check(SpinWait.SpinUntil(() => playback.ContextualInferenceCompleted, 5000), "actual playback inference completed");
        Check(playback.Sample(2150).Pose != ReactionPose.Confusion && playback.Sample(2200).Pose != ReactionPose.Confusion, "actual playback uses durable replaceable abstention beyond deadline");
        playback.Receive([Row(1,"arrived")],2201);
        Check(playback.Sample(2201).Pose == ReactionPose.Jump, "arrival never waits on inference");
    }

    public static void ReaderInferenceContract()
    {
        var confusion = new ContextualReactionSelection.Offer(ContextualReactionKind.Confusion, 7, 1000, 5000, ContextualFeature.MultipleConfirmedReplies);
        var research = new ContextualReactionSelection.Offer(ContextualReactionKind.ReaderResearch, 7, 1000, 5000, ContextualFeature.ConfirmedReaderResearch);
        Check(new ContextualInferenceBoundary().Select(1000, confusion, research) == confusion,
            "deterministic default selects first of two eligible same-priority candidates");
        var chooseSecond = new ContextualInferenceBoundary(new InferenceDouble(s => new(s.RequestId,s.Version,ContextualReactionKind.ReaderResearch)));
        Check(chooseSecond.Select(1000, confusion, research) is null, "two-kind alternate inference pending without blocking");
        Check(SpinWait.SpinUntil(() => chooseSecond.HasCompletedInference, 5000), "two-kind inference completion");
        Check(chooseSecond.Select(1050, confusion, research) == research, "alternative can select legal second kind using unchanged contract");
        CharacterReactionState New(IContextualInference alternative, int budgetMs=100)
        {
            var state = new CharacterReactionState(false,(a,b)=>a,_=>true,alternative,budgetMs);
            state.ObserveStartup(true,true,0);state.Sample(1020);
            state.ObserveAwaitingReplies(2,0,100);
            state.ObserveReaderActivity("private-operation",4000,1100);
            return state;
        }
        var seen = new TaskCompletionSource<ContextualInferenceSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var state = New(new InferenceDouble(s => {seen.TrySetResult(s);return new(s.RequestId,s.Version,ContextualReactionKind.Confusion);}));
        Check(state.Sample(2100).Pose != ReactionPose.WorkActivity, "optional reader inference pending");
        Check(seen.Task.Wait(5000), "actual reader supplier called");
        Check(seen.Task.Result.Candidates.Count == 1 && seen.Task.Result.Candidates[0].Kind == ContextualReactionKind.ReaderResearch &&
              seen.Task.Result.Candidates[0].Features == ContextualFeature.ConfirmedReaderResearch,
              "reader's fixed priority excludes confusion despite simultaneous valid evidence, exposes only semantic feature");
        Check(state.Sample(2200).Pose == ReactionPose.WorkActivity, "prohibited lower candidate or deadline falls back to reader");
        state.Receive([Row(1,"arrival")],2210);
        Check(state.Sample(3500).Pose != ReactionPose.WorkActivity, "arrival and safe stowing remain independent of inference");
        var abstain = New(new InferenceDouble(s => new(s.RequestId,s.Version,null)));
        abstain.Sample(2100);
        Check(SpinWait.SpinUntil(() => abstain.ContextualInferenceCompleted,5000), "reader abstention completed signal");
        Check(abstain.Sample(2150).Pose is not (ReactionPose.Confusion or ReactionPose.WorkActivity) &&
              abstain.Sample(2200).Pose is not (ReactionPose.Confusion or ReactionPose.WorkActivity), "reader abstention never falls through to lower confusion");
        var delayed = new ControlledInference();
        var waiting = New(delayed,1500);
        waiting.Sample(2100);Check(delayed.WaitStarted().Deadline==3600,"Reader optional budget uses same configured contract");
        waiting.ObserveReaderActivity(null,0,2110);waiting.Receive([Row(1,"arrival")],2120);
        Check(waiting.Sample(2120).Pose == ReactionPose.Jump && delayed.Cancelled.Task.Wait(5000), "unresolved inference cannot delay arrival after source stops; cancellation notified");
        delayed.Complete(ContextualReactionKind.ReaderResearch);
        var extended = new ControlledInference();
        var lateReader = New(extended,1500);
        lateReader.Sample(2100);extended.WaitStarted();
        Check(lateReader.Sample(2400).Pose != ReactionPose.WorkActivity, "Reader can wait 300ms without blocking operations");
        extended.Complete(ContextualReactionKind.ReaderResearch);
        Check(SpinWait.SpinUntil(() => lateReader.ContextualInferenceCompleted,5000), "later Reader inference completed signal");
        Check(lateReader.Sample(2450).Pose == ReactionPose.WorkActivity, "Reader selection accepted within configured budget");

        // Shared priority must follow the actual observed operation, not
        // a dedicated Reader inference override or delayed wheel response.
        void Move(CharacterReactionState target, long at)
        {
            target.ObservePanelInput(at, historyWheel: true);
            target.ObserveHistoryMovement(at, at+1, 1);
        }
        CharacterReactionState ReadyDuringTravel(bool direct, bool unread)
        {
            var both = new CharacterReactionState(false,(a,b)=>a,_=>true);
            both.ObserveStartup(true,true,0); both.Sample(1020);
            both.ObserveReaderActivity("local-reader",5000,1100);
            both.ObserveCursor((0,-1), direct);
            if (unread) both.SetUnread(true,1400);
            both.Sample(1600);
            for (int i=0;i<6;i++) Move(both,1750+i*70);
            return both;
        }
        var passiveReader = ReadyDuringTravel(direct:false, unread:false);
        Check(passiveReader.NeedsPriorityHistoryFrame(2101) &&
            passiveReader.Sample(2101) is { Pose: ReactionPose.Confusion, ArtworkCell: 0 },
            "actual rapid movement owns the short onset despite newly eligible Reader and passive gaze");
        Check(passiveReader.Sample(2841).Pose == ReactionPose.Look,
              "completed confusion leaves shared cooldown; Reader may not start immediately");

        // Miss the short onset deliberately. The rapid state still blocks
        // Reader through physical quiet plus ordinary wheel grace, without
        // generating an out-of-time confusion. Reader can then regain its
        // established quiet priority across the ordinary gaze safe boundary.
        var missedPassive = ReadyDuringTravel(direct:false, unread:false);
        Check(missedPassive.NeedsPriorityHistoryFrame(2310) &&
            missedPassive.Sample(2310).Pose == ReactionPose.Still &&
            missedPassive.Sample(2520).Pose == ReactionPose.Still,
            "missing rapid onset never creates Reader or confusion during actual movement/ordinary grace");
        Check(missedPassive.Sample(2530).Pose == ReactionPose.WorkActivity,
            "valid Reader regains ordinary quiet priority despite passive cursor, after the gaze boundary");

        var directReader = ReadyDuringTravel(direct:true, unread:false);
        Check(directReader.Sample(2101).Pose == ReactionPose.Confusion,
            "direct cursor blocks Reader, but actual rapid movement causes confusion during operation");
        var missedDirect = ReadyDuringTravel(direct:true, unread:false);
        Check(missedDirect.Sample(2310).Pose == ReactionPose.Still &&
            missedDirect.Sample(2520).Pose == ReactionPose.Still &&
            missedDirect.Sample(2530).Pose == ReactionPose.Look,
            "after missed onset, direct gaze still blocks Reader and no stale scroll response occurs");
        var unreadReader = ReadyDuringTravel(direct:false, unread:true);
        Check(unreadReader.Sample(2101).Pose == ReactionPose.Confusion &&
            unreadReader.Sample(2841).Pose is not (ReactionPose.Confusion or ReactionPose.WorkActivity),
            "existing unread is passive demand, current crowded operation may respond while quiet Reader remains excluded");

        // A reader that already has the prop in hand is a different case:
        // rapid confirmed movement must service the existing safe stowing
        // path through the bounded wake, not superimpose another motion.
        // Compare actual rendered transitions with the authored graph, whose
        // complete links/exposure set has its own independent coverage checks.
        void ReaderStow(bool arrival, bool confusionEnabled = true)
        {
            var reading = new CharacterReactionState(false,(a,b)=>a,_=>true, automaticConfusionEnabled: confusionEnabled);
            reading.ObserveStartup(true,true,0); reading.Sample(1020);
            reading.ObserveReaderActivity("reading-before-wheel",15000,1100);
            long at=2100;
            var frame=reading.Sample(at);
            Check(frame is { Pose: ReactionPose.WorkActivity, ArtworkCell: (int)WorkActivityCells.Cell.ReachStart },
                "reader reaches for its prop before the rapid operation");
            var current=WorkActivityCells.Cell.ReachStart;
            foreach(var step in WorkActivityCells.Path(current,WorkActivityCells.Cell.ReadDown))
            {
                at += WorkActivityCells.Duration(current);
                frame=reading.Sample(at);
                Check(frame.Pose == ReactionPose.WorkActivity && frame.ArtworkCell == (int)step,
                    "reader occupies an actual fully open reading pose");
                current=step;
            }
            Check(current==WorkActivityCells.Cell.ReadDown,"fixture reached the open reader hold");
            reading.ObserveCursor((0,-1), direct:false);
            long firstInput=at+70;
            for(int i=0;i<6;i++) Move(reading,firstInput+i*70);
            long nextInput=firstInput+6*70;
            at=nextInput-69; // sixth actual move has just committed
            Check(reading.NeedsPriorityHistoryFrame(at),
                "confirmed rapid movement wakes the already-active reader for safe stowing even while the selector is occupied");
            var path=WorkActivityCells.Path(WorkActivityCells.Cell.ReadDown,WorkActivityCells.Cell.Idle);
            Check(path.Count>1 && path[^1]==WorkActivityCells.Cell.Idle,"reader needs authored return path, not a prop cut");
            for(int index=0;index<path.Count;index++)
            {
                if(index>0)
                {
                    at+=WorkActivityCells.Duration(path[index-1]);
                    while(nextInput<at)
                    {
                        Move(reading,nextInput);
                        nextInput+=70;
                    }
                    Check(reading.NeedsPriorityHistoryFrame(at),
                        "each confirmed continuation can keep the safe Reader return sampled during input");
                }
                frame=reading.Sample(at);
                if(path[index]!=WorkActivityCells.Cell.Idle)
                {
                    Check(frame.Pose==ReactionPose.WorkActivity && frame.ArtworkCell==(int)path[index],
                        "no confusion or priority pose cuts a visible prop mid-stowing");
                    if(index==0 && arrival)
                    {
                        reading.Receive([Row(2,"new during return")],at+1);
                        Check(reading.Sample(at+1).Pose==ReactionPose.WorkActivity,
                            "arrival is accepted immediately but visual jump waits for the existing neutral boundary");
                    }
                }
                else
                    Check(frame.Pose==(arrival ? ReactionPose.Jump : confusionEnabled ? ReactionPose.Confusion : ReactionPose.Look),
                        "Reader neutral return precedes arrival, or a fresh crowded operation can respond only after safe return");
            }
            var settled=reading.Sample(at+1000);
            Check(settled.Pose==ReactionPose.Look && !reading.NeedsPriorityHistoryFrame(at+1000),
                "after stow and physical quiet neither Reader nor missed confusion is resurrected");
        }
        ReaderStow(arrival:false);
        ReaderStow(arrival:true);
        ReaderStow(arrival:false, confusionEnabled: CharacterReactionState.DesktopAutomaticConfusionEnabled);
        ReaderStow(arrival:true, confusionEnabled: CharacterReactionState.DesktopAutomaticConfusionEnabled);

    }

    public static void AutomaticConfusionHold()
    {
        Check(!CharacterReactionState.DesktopAutomaticConfusionEnabled,
            "joint timing verification has the production automatic M33 gate switched off");
        CharacterReactionState New(bool enabled = CharacterReactionState.DesktopAutomaticConfusionEnabled)
        {
            var state = new CharacterReactionState(false,(a,b)=>a,_=>true, automaticConfusionEnabled: enabled);
            state.ObserveStartup(true,true,0); state.Sample(1020);
            return state;
        }
        void Move(CharacterReactionState state,long at)
        {
            state.ObservePanelInput(at, historyWheel:true);
            state.ObserveHistoryMovement(at,at+1,1);
        }
        var held = New();
        var control = New(enabled:true);
        foreach (var state in new[]{held,control})
        for (int i=0;i<3;i++) Move(state,1500+i*70);
        Check(control.NeedsPriorityHistoryFrame(1641) &&
              control.Sample(1641,deferConfusionPresentation:true).RequiresPresentationCommit,
            "rapid-history fixture is actually eligible under the original behavior");
        Check(!held.NeedsPriorityHistoryFrame(1641) &&
              held.Sample(1641,deferConfusionPresentation:true).Pose != ReactionPose.Confusion &&
              !held.CommitPreparedConfusion(1641),
            "paused rapid history neither schedules a confusion-only wake nor publishes a frame");
        for (long at=1670;at<2400;at+=30)
            Check(held.Sample(at).Pose != ReactionPose.Confusion,
                "paused rapid history does not replay late");

        var replies = New(); var replyControl = New(enabled:true);
        foreach(var state in new[]{replies,replyControl})
            state.ObserveAwaitingReplies(2,1100,1100);
        Check(replyControl.Sample(3100,deferConfusionPresentation:true).RequiresPresentationCommit,
            "multiple replies fixture is actually eligible under original behavior");
        for(long at=3100;at<4200;at+=30)
            Check(replies.Sample(at,deferConfusionPresentation:true).Pose != ReactionPose.Confusion &&
                  !replies.CommitPreparedConfusion(at), "paused multiple reply cause cannot offer or commit");
        Check(replies.PlayingContextFeatures == ContextualFeature.None,
            "no contextual confusion was played or consumed");
        replies.Receive([Row(1,"arrival")],4220);
        Check(replies.Sample(4220).Pose==ReactionPose.Jump,"incoming reply animation still starts");

        var other = New();
        other.ConversationChanged(false,true,1100,mascotClick:true,conversationOffsetX:-20);
        Check(other.Sample(1100) is {Pose:ReactionPose.ConversationOpen, Artwork:LocalMotionCells.PeekLeft, ArtworkCell:0} &&
              other.Sample(1345).ArtworkCell == 2 && other.Sample(1480).ArtworkCell == 1,
            "M124 actual conversation opening remains enabled at its new boundary");
        var preview=CharacterReactionState.PreviewMotions["confusion"];
        Check(preview.Timeline.Cell(0)==0 && preview.Timeline.Cell(560)==5,
            "explicit confusion review preview is retained while actual automatic causes are paused");
    }

    public static void ContextualPlayback()
    {
        CharacterReactionState New() => new(false, (min, max) => min, _ => true);
        void StartUp(CharacterReactionState state)
        {
            state.ObserveStartup(true, true, 0);
            Check(state.Sample(0).Pose == ReactionPose.StartupBow, "startup is the existing finite opener");
        }
        void EndArrival(CharacterReactionState state)
        {
            Check(state.Sample(1020).Pose == ReactionPose.Jump, "new arrival waits only for existing startup boundary");
            Check(state.Sample(1670).Pose == ReactionPose.Idle, "arrival completes, legacy waiting state stays intact");
        }

        // A confirmed reply can arrive between a status response and the
        // next poll. The old count is not known to remain >=2.
        var state = New();
        StartUp(state);
        state.ObserveAwaitingReplies(2, 0, 100);
        state.Receive([Row(1, "reply", "request")], 700);
        EndArrival(state);
        state.ObserveAwaitingReplies(2, 500, 1800); // requested before reply
        state.ObserveAwaitingReplies(2, 700, 1900); // same-tick uncertain ordering
        Check(state.Sample(2100).Pose != ReactionPose.Confusion &&
            state.Sample(2400).Pose != ReactionPose.Confusion,
            "confirmed reply invalidates the old count until a fresh observation");
        state.ObserveAwaitingReplies(2, 2401, 2500);
        Check(state.Sample(4499).Pose != ReactionPose.Confusion &&
            state.Sample(4500) is { Pose: ReactionPose.Confusion, Artwork: LocalMotionCells.Confusion, ArtworkCell: 0 },
            "a newly confirmed count of two restarts dwell and can render the gesture");
        Check(state.Sample(4599).ArtworkCell == 0 && state.Sample(4600).ArtworkCell == 1 &&
            state.Sample(4709).ArtworkCell == 1 && state.Sample(4710).ArtworkCell == 2 &&
            state.Sample(4819).ArtworkCell == 2 && state.Sample(4820).ArtworkCell == 3 &&
            state.Sample(4929).ArtworkCell == 3 && state.Sample(4930).ArtworkCell == 4 &&
            state.Sample(5059).ArtworkCell == 4 && state.Sample(5060).ArtworkCell == 5 &&
            state.Sample(5179).ArtworkCell == 5 && state.Sample(5180).Pose == ReactionPose.Still &&
            state.Sample(5240).Pose == ReactionPose.Idle,
            "registered six gaze/raise/relax cells and exact neutral use actual shared playback");
        Check(state.Sample(5300).Pose == ReactionPose.Idle, "same waiting episode is consumed only once");

        var unrelated = New();
        StartUp(unrelated);
        unrelated.ObserveAwaitingReplies(2, 0, 100);
        unrelated.Receive([Row(1, "proactive")], 700);
        EndArrival(unrelated);
        Check(unrelated.Sample(2100).Pose == ReactionPose.Confusion,
            "unrelated proactive arrival does not invalidate confirmed count");
        unrelated.Receive([Row(2, "urgent")], 2150);
        Check(unrelated.Sample(2779).Pose == ReactionPose.Confusion &&
              unrelated.Sample(2780).Pose == ReactionPose.Jump, "arrival is queued without cutting raised hands; starts at neutral return boundary");

        void Move(CharacterReactionState target,long at)
        {
            target.ObservePanelInput(at, historyWheel: true);
            target.ObserveHistoryMovement(at, at + 1, 1);
        }

        // The same dense episode is offered through real samples. A status
        // update must not independently begin the invisible finite motion.
        var bookkeeping = New();
        StartUp(bookkeeping); bookkeeping.Sample(1020);
        for(int i=0;i<3;i++) Move(bookkeeping,1500+i*70);
        bookkeeping.SetUnread(false,1642); // ordinary same-value status refresh
        Check(bookkeeping.Sample(1850).Pose!=ReactionPose.Confusion,
            "bookkeeping did not start a hidden finite response that appears after the physical window");

        var delayedImage = New();
        StartUp(delayedImage); delayedImage.Sample(1020);
        for(int i=0;i<3;i++) Move(delayedImage,1500+i*70);
        var offeredFrame=delayedImage.Sample(1641,deferConfusionPresentation:true);
        Check(offeredFrame is {Pose:ReactionPose.Confusion, ArtworkCell:0, RequiresPresentationCommit:true} &&
            delayedImage.PlayingContextFeatures==ContextualFeature.None,
            "preparing initial imagery does not consume or begin finite playback");
        Check(!delayedImage.CommitPreparedConfusion(1850) &&
            delayedImage.Sample(1850,allowConfusionStart:false).Pose!=ReactionPose.Confusion,
            "a prepared image crossing the actual deadline is rejected before source publication");
        for(int i=0;i<3;i++) Move(delayedImage,2500+i*70);
        Check(delayedImage.Sample(2641).Pose==ReactionPose.Confusion,
            "unshown candidate consumed no same-motion cooldown or episode");

        var shown = New();
        StartUp(shown); shown.Sample(1020);
        for(int i=0;i<3;i++) Move(shown,1500+i*70);
        Check(shown.Sample(1641,deferConfusionPresentation:true).RequiresPresentationCommit &&
            shown.CommitPreparedConfusion(1660) && shown.PlayingContextFeatures==ContextualFeature.RapidVisibleHistory,
            "valid preparation becomes playing only at actual presentation time");
        Check(shown.Sample(1759) is {Pose:ReactionPose.Confusion,ArtworkCell:0} &&
            shown.Sample(1760) is {Pose:ReactionPose.Confusion,ArtworkCell:1},
            "first cell exposure is measured from the actual presentation commit, not prior state selection");

        var revoked = New();
        StartUp(revoked); revoked.Sample(1020);
        for(int i=0;i<3;i++) Move(revoked,1500+i*70);
        Check(revoked.Sample(1641,deferConfusionPresentation:true).RequiresPresentationCommit,"fresh provisional frame");
        revoked.ObservePanelInput(1642); // real competing operation revokes version
        Check(!revoked.CommitPreparedConfusion(1643),"prepared image may not survive a newer protected input");
        var awaitingCause = New();
        StartUp(awaitingCause); awaitingCause.Sample(1020);
        awaitingCause.ObserveAwaitingReplies(2,1100,1100);
        Check(awaitingCause.Sample(3100,deferConfusionPresentation:true).RequiresPresentationCommit &&
            awaitingCause.CommitPreparedConfusion(3110) &&
            awaitingCause.PlayingContextFeatures==ContextualFeature.MultipleConfirmedReplies,
            "same artwork can be attributed independently to the verified reply-wait cause");

        var wake = new ReactionFrameWake();
        wake.NoteSample(1800);
        Check(!wake.TryQueue(1829,true) && !wake.TryQueue(1830,false) &&
            wake.TryQueue(1830,true) && !wake.TryQueue(1831,true),
            "extra observation requests share a bounded sample cadence and one pending wake");
        wake.NoteSample(1832); // the normal timer won the race
        Check(!wake.TryTake(1833,true) && !wake.TryTake(1863,true),
            "normal sample suppresses duplicate callback; no queued wake is repeated");
        Check(wake.TryQueue(1863,true) && !wake.TryTake(1864,false) &&
            wake.TryQueue(1865,true) && wake.TryTake(1866,true),
            "revalidate current need at the asynchronous boundary, and consume once");
        wake.NoteSample(1866);
        Check(!wake.TryQueue(1895,true), "sampling rate also fences rapid repeated evidence");

        var scroll = New();
        StartUp(scroll);
        scroll.Sample(1020);
        Move(scroll,1710); Move(scroll,1780);
        Check(scroll.Sample(1849).Pose == ReactionPose.Idle && !scroll.NeedsPriorityHistoryFrame(1849),
            "no confusion or priority wake before three distinct meaningful operations");
        Move(scroll,1850);
        Check(scroll.Sample(1850).Pose == ReactionPose.Idle && scroll.NeedsPriorityHistoryFrame(1851) &&
            scroll.Sample(1851) is { Pose: ReactionPose.Confusion, ArtworkCell: 0 },
            "threshold confirmation starts confusion during operation, not after wheel quiet");
        // Ongoing history wheel is the cause, not a conflicting operation.
        Move(scroll,1920);
        Check(scroll.NeedsPriorityHistoryFrame(1951) &&
            scroll.Sample(1951) is { Pose: ReactionPose.Confusion, ArtworkCell: 1 },
            "continued wheel never restarts the entrance or aborts the acting phase");
        // Generic protected input still requests a safe transition.
        scroll.ObservePanelInput(1960);
        Check(scroll.Sample(1970).Pose == ReactionPose.Confusion &&
              scroll.Sample(2530).Pose == ReactionPose.Confusion &&
              scroll.Sample(2531).Pose == ReactionPose.Idle, "different panel operation releases at neutral return");
        for (int i = 0; i < 6; i++) Move(scroll,2600+i*70);
        Check(scroll.Sample(2951).Pose != ReactionPose.Confusion, "interruption starts real cooldown");

        var gaze = New();
        StartUp(gaze);
        gaze.Sample(1020);
        gaze.ObserveCursor((1, 0));
        Check(gaze.Sample(1500).Pose == ReactionPose.Look, "passive cursor is active");
        for (int i=0;i<6;i++) Move(gaze,1500+i*70);
        Check(gaze.Sample(1851) is { Pose: ReactionPose.Confusion, ArtworkCell: 0 },
            "confirmed rapid movement wins ordinary gaze during operation");
        gaze.ObserveCursor((0, 1));
        Move(gaze,1920);
        Check(gaze.Sample(1971).Pose == ReactionPose.Confusion,
            "ordinary cursor demand cannot immediately yield the contextual hold");
        // A long gesture outlasts the finite artwork. Do not repeat the
        // confusion or flicker back to passive gaze while movement continues.
        for(int i=1;i<=8;i++) Move(gaze,1920+i*70);
        Check(gaze.Sample(2530).Pose == ReactionPose.Confusion &&
            gaze.Sample(2531).Pose == ReactionPose.Still, "complete natural return during continuous input");
        for(int i=9;i<=13;i++) Move(gaze,1920+i*70);
        Check(gaze.Sample(2850).Pose == ReactionPose.Still &&
            gaze.Sample(3079).Pose == ReactionPose.Still,
            "one finite response followed by neutral recovery while rapid movement is still active");
        Check(gaze.Sample(3251).Pose == ReactionPose.Look, "quiet restores ordinary gaze, never new confusion");

        var lateRender = New();
        StartUp(lateRender); lateRender.Sample(1020);
        lateRender.ObserveCursor((0,-1)); lateRender.Sample(1500);
        for(int i=0;i<6;i++) Move(lateRender,1500+i*70);
        // Endpoint wheel activity is not confirmed travel and cannot
        // extend a missed onset into a later animation.
        lateRender.ObservePanelInput(1990, historyWheel: true);
        Check(lateRender.NeedsPriorityHistoryFrame(2060) &&
              lateRender.Sample(2060).Pose != ReactionPose.Confusion &&
              lateRender.Sample(2300).Pose == ReactionPose.Look,
            "an onset missed by the shared playback/render boundary is skipped, not started after the operation");

        var gazeInput = New();
        StartUp(gazeInput);
        gazeInput.Sample(1020);
        gazeInput.ObserveCursor((1, 0));
        gazeInput.Sample(1500);
        for (int i = 0; i < 6; i++) Move(gazeInput,1500+i*70);
        gazeInput.ObservePanelInputHeld(true,1851);
        Check(gazeInput.Sample(1890).Pose == ReactionPose.Look, "actual held input blocks the offer");
        gazeInput.ObservePanelInputHeld(false,2000);
        Check(gazeInput.Sample(2300).Pose == ReactionPose.Look, "input release cannot resurrect an old scroll");
        for(int i=0;i<6;i++) Move(gazeInput,2400+i*70);
        Check(gazeInput.Sample(2751).Pose == ReactionPose.Confusion, "fresh real movement may offer after held input ends");
        gazeInput.Receive([Row(3, "urgent")], 2760);
        Check(gazeInput.Sample(3431).Pose == ReactionPose.Jump, "arrival still preempts at neutral return boundary");

        var protectedInput = New();
        StartUp(protectedInput); protectedInput.Sample(1020);
        protectedInput.ObserveCursor((0,-1)); protectedInput.Sample(1500);
        for(int i=0;i<5;i++) Move(protectedInput,1500+i*70);
        protectedInput.ObservePanelInput(1850); // keyboard, other panel, etc.
        protectedInput.ObserveHistoryMovement(1849,1851,6); // delayed old layout
        Check(protectedInput.Sample(1851).Pose == ReactionPose.Look,
            "non-history input discards earlier movement evidence, even delayed confirmations");
        protectedInput.ObserveHistoryMovement(2000,2001,6);
        Check(protectedInput.Sample(2001).Pose != ReactionPose.Confusion &&
            protectedInput.Sample(2300).Pose == ReactionPose.Look,
            "protected input grace is not bypassed by a history confirmation or revived after it expires");

        var slowGaze = New();
        StartUp(slowGaze); slowGaze.Sample(1020); slowGaze.ObserveCursor((0,-1));
        Move(slowGaze,1500); Move(slowGaze,1780);
        Check(slowGaze.Sample(1870).Pose == ReactionPose.Look && slowGaze.Sample(2150).Pose == ReactionPose.Look,
            "ordinary nearby gaze remains when actual traversal is not rapid");

        var unreadScroll = New();
        StartUp(unreadScroll); unreadScroll.Sample(1020); unreadScroll.ObserveCursor((0,-1));
        unreadScroll.SetUnread(true,1500);
        for(int i=0;i<6;i++) Move(unreadScroll,1500+i*70);
        Check(unreadScroll.Sample(1851).Pose == ReactionPose.Confusion &&
            unreadScroll.Sample(2591).Pose != ReactionPose.Confusion,
            "preexisting unread does not prohibit an explicit crowded history response; normal posture returns after it");

        var newUnread = New();
        StartUp(newUnread); newUnread.Sample(1020); newUnread.ObserveCursor((0,-1));
        Move(newUnread,1500); Move(newUnread,1570); Move(newUnread,1640);
        newUnread.SetUnread(true,1642);
        Check(newUnread.Sample(1643).Pose != ReactionPose.Confusion,
            "newly observed unread invalidates prior crowded evidence before selection");
        for(int i=0;i<3;i++) Move(newUnread,2000+i*150);
        Check(newUnread.Sample(2301).Pose == ReactionPose.Confusion,
            "existing unread no longer blocks a new genuine crowded operation after the new-event grace");
        var waitingScroll = New();
        StartUp(waitingScroll); waitingScroll.Sample(1020);
        waitingScroll.SendAccepted("pending", 1100);
        waitingScroll.Sample(1900);
        for(int i=0;i<6;i++) Move(waitingScroll,2200+i*70);
        Check(waitingScroll.WaitingForReply && waitingScroll.Sample(2551).Pose == ReactionPose.Confusion,
            "rapid visible reading wins passive upward thinking but keeps actual reply state");

        var occupied = New();
        StartUp(occupied); occupied.Sample(1020);
        Move(occupied,1500); Move(occupied,1570);
        occupied.Receive([Row(4,"arrival")],1600);
        for(int i=2;i<6;i++) Move(occupied,1500+i*70);
        Check(occupied.Sample(1851).Pose == ReactionPose.Jump &&
              occupied.Sample(2250).Pose != ReactionPose.Confusion,
            "a protected arrival wins and the expired rapid offer cannot run after it");
        var gazeWaiting = New();
        StartUp(gazeWaiting);
        gazeWaiting.Sample(1020);
        gazeWaiting.ObserveCursor((1, 0));
        gazeWaiting.ObserveAwaitingReplies(2, 1100, 1100);
        Check(gazeWaiting.Sample(3100).Pose == ReactionPose.Look,
            "multiple-reply evidence alone retains ordinary cursor precedence");

        var ended = New();
        StartUp(ended);
        ended.Sample(1020);
        ended.ObserveAwaitingReplies(2, 1100, 1100);
        Check(ended.Sample(3100).Pose == ReactionPose.Confusion, "valid fresh waiting episode");
        ended.SetEnabled(false, 3110);
        Check(ended.Sample(3110).Pose == ReactionPose.Still, "OFF cancels contextual display immediately");
        ended.SetEnabled(true, 3120);
        Check(ended.Sample(3120).Pose == ReactionPose.Idle, "OFF/ON cannot revive old contextual action");
    }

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
        // Independent standard wave exposure and old progress-based custom
        // pack expectations. Actual non-mascot conversation opening is used.
        var waveOrder = new[] {0,6,1,2,3,2,4,6,5,7};
        for (int offset=0;offset<30;++offset)
        for (int missed=-1;missed<21;++missed)
        {
            var waveState=new CharacterReactionState();waveState.ConversationChanged(false,true,0,waveOnOpen:true,mascotClick:false);
            var seen=new List<int>();int n=0;
            for(int at=offset;at<600;at+=30,++n)
            {
                if(n==missed)continue;
                var f=waveState.Sample(at);
                Check(f.Pose==ReactionPose.Wave && f.Artwork=="waving" && f.DurationMs==600 && f.SamplingIntervalMs==30,
                    "standard wave uses unchanged logical event/duration and its own cadence");
                if(seen.Count==0||seen[^1]!=f.ArtworkCell)seen.Add(f.ArtworkCell);
            }
            Check(seen.SequenceEqual(waveOrder),$"wave cell coverage at offset {offset}, missed {missed}");
            Check(waveState.Sample(600).Pose!=ReactionPose.Wave,"wave releases at exactly 600ms");
        }
        var customWave=new CharacterReactionState(customArtwork:true);
        customWave.ConversationChanged(false,true,0,waveOnOpen:true,mascotClick:false);
        foreach(int at in new[] {0,100,300,599})
        {
            var f=customWave.Sample(at);
            Check(f.Pose==ReactionPose.Wave && f.Artwork=="waving" && f.ArtworkCell==-1 &&
                f.DurationMs==600 && f.SamplingIntervalMs==50 && Math.Abs(f.ArtworkProgress-at/600d)<.00001,
                "custom wave retains legacy key, normalized progress, duration and cadence");
        }
        Check(customWave.Sample(600).Pose!=ReactionPose.Wave,"custom wave ends at the old boundary");
        var suppressedWave=new CharacterReactionState();suppressedWave.ConversationChanged(false,true,0,waveOnOpen:false,mascotClick:false);
        Check(suppressedWave.Sample(0).Pose!=ReactionPose.Wave,"opening without a wave remains silent");
        var previewWave=CharacterReactionState.PreviewMotions["wave"];
        for(int i=0;i<waveOrder.Length;++i)
            Check(previewWave.Timeline.Cell(previewWave.TimelineTime(i*60))==waveOrder[i],"preview matches independent wave sequence");

        // Independent actual arrival timeline, not inferred from production data.
        var jumpExpected = new (int Start, int End, int Cell)[]
        { (0,60,0), (60,125,1), (125,185,2), (185,245,3), (245,325,4),
          (325,385,5), (385,445,6), (445,510,1), (510,570,0), (570,650,7) };
        var jump = new CharacterReactionState();
        jump.Receive([Row(1, "live"), Row(2, "batch")], 100);
        foreach (var (start, end, cell) in jumpExpected)
        foreach (var at in new[] { start, end - 1 })
        {
            var frame = jump.Sample(100 + at);
            Check(frame is { Pose: ReactionPose.Jump, Artwork: "jumping", DurationMs: 650, SamplingIntervalMs: 30 }
                && frame.ArtworkCell == cell, $"jump at {at} ms must have cell {cell}");
        }
        Check(jump.Sample(749).Pose == ReactionPose.Jump && jump.Sample(750).Pose == ReactionPose.Idle,
            "one coalesced jump ends at original protected boundary");
        Check(CharacterReactionState.PreviewMotions["jump"].DurationMs == 650, "jump preview duration");
        var legacyJump = new CharacterReactionState(customArtwork: true);
        legacyJump.Receive([Row(1,"legacy")], 0);
        Check(legacyJump.Sample(0) is { Artwork: "jumping", ArtworkCell: -1, SamplingIntervalMs: 50 } &&
              legacyJump.Sample(325).ArtworkProgress == .5 &&
              legacyJump.Sample(649).ArtworkCell == -1 && legacyJump.Sample(650).Pose == ReactionPose.Idle,
            "custom jumping clip progress and cadence unchanged");
        for (var offset = 0; offset < 30; offset++)
        for (var omittedTick = -1; omittedTick < 22; omittedTick++)
        {
            var sampled = new CharacterReactionState();
            sampled.Receive([Row(1,"sampling")],0);
            var ticks = Enumerable.Range(0,22).Where(i => i != omittedTick)
                .Select(i => offset + i * 30).Where(t => t < 650).ToArray();
            foreach (var (start,end,cell) in jumpExpected)
                Check(ticks.Any(t => t >= start && t < end && sampled.Sample(t).ArtworkCell == cell),
                    $"jump exposure {start}-{end}, offset {offset}, single missed tick {omittedTick}");
        }
        // Directional continuation expectations are independent of art table,
        // target order and scheduler update implementation.
        var look = new CharacterReactionState();
        look.ObserveCursor((1,0));
        int LookAt(long ms) {
            var f = look.Sample(ms);
            Check(f is { Pose: ReactionPose.Look, Artwork: "look-continuity", SamplingIntervalMs: 30 },
                $"live look at {ms} has standard indexed continuation");
            return f.ArtworkCell;
        }
        Check(LookAt(0)==0 && LookAt(59)==0 && LookAt(60)==4 && LookAt(120)==5 && LookAt(180)==6,
            "right intro contains genuine eye lead, intermediate and apex; 180ms unchanged");
        look.ObserveCursor((-1,0));
        Check(LookAt(200)==6 && LookAt(225)==5 && LookAt(270)==4 && LookAt(315)==0 &&
              LookAt(360)==1 && LookAt(405)==2 && LookAt(450)==3,
            "opposite direction traverses the currently shown posture, never cuts to the opposite apex");
        look.ObserveCursor((1,0));
        Check(LookAt(500)==2,"new demand starts retreat from shown left, not a new neutral or stale apex");
        look.ObserveCursor((0,-1));
        Check(LookAt(520)==2,"rapid input cannot reset pose");
        look.ObserveCursor((0,1));
        Check(LookAt(550)==1 && LookAt(595)==0 && LookAt(640)==10 && LookAt(685)==11 && LookAt(730)==12,
            "latest target wins even when changed twice inside return; no obsolete right/up cell");
        look.ObserveCursor(null);
        Check(LookAt(775)==11 && LookAt(820)==10 && LookAt(865)==0 && look.Sample(866).Pose==ReactionPose.Idle,
            "unqualified cursor returns through latest posture to normal");
        var releaseEarly = new CharacterReactionState();
        releaseEarly.ObserveCursor((1,0));Check(releaseEarly.Sample(0).ArtworkCell==0,"early look");
        releaseEarly.ObserveCursor(null);
        Check(releaseEarly.Sample(60).ArtworkCell==0 && releaseEarly.Sample(180).Pose==ReactionPose.Idle,
            "early release never advances toward withdrawn target");
        Check(LookArtContinuation.Direction(.17,.0)==0 && LookArtContinuation.Direction(.18,0)==2 &&
            LookArtContinuation.Direction(.70,.76,2)==2 && LookArtContinuation.Direction(.70,.76,4)==4 &&
            LookArtContinuation.Direction(.6,.8,2)==4 && LookArtContinuation.Direction(.8,.6,4)==2,
            "same neutral threshold and diagonal hysteresis");
        var lookInterrupt = new CharacterReactionState();
        lookInterrupt.ObserveCursor((-1,0));lookInterrupt.Sample(0);
        lookInterrupt.Receive([Row(1,"protected")],100);
        Check(lookInterrupt.Sample(179).Pose==ReactionPose.Look && lookInterrupt.Sample(180).Pose==ReactionPose.Jump,
            "180ms protection remains, finite event does not wait for return");
        Check(lookInterrupt.Sample(830) is {Pose: ReactionPose.Look, ArtworkCell:0},
            "finite completion restarts from normal");
        lookInterrupt.Sample(1010);lookInterrupt.Receive([Row(2,"established")],1011);
        Check(lookInterrupt.Sample(1011).Pose==ReactionPose.Jump,"established look yields immediately");
        var customLook = new CharacterReactionState(customArtwork:true);
        customLook.ObserveCursor((1,0));
        Check(customLook.Sample(0) is {Artwork:"look", ArtworkCell:-1, SamplingIntervalMs:100, GazeX:0} &&
            customLook.Sample(90).GazeX==.5 && customLook.Sample(180).GazeX==1,
            "custom direction vector introduction and 16-direction path unchanged");
        customLook.ObserveCursor((-1,0));Check(customLook.Sample(181) is {Artwork:"look", ArtworkCell:-1,GazeX:-1},
            "custom direction changes continue their legacy direct path");
        customLook.ObserveCursor(null);Check(customLook.Sample(182).Pose==ReactionPose.Idle,"legacy return unchanged");
        foreach(var (key,apex) in new[]{("look-left",3),("look-right",6),("look-up",9),("look-down",12)})
        {
            var p=CharacterReactionState.PreviewMotions[key];
            Check(p.Artwork=="look-continuity" && p.DurationMs==600,"standard preview authored complete cycle");
            int[] t=[0,60,120,180,420,480,540],e=[0,apex-2,apex-1,apex,apex-1,apex-2,0];
            for(int i=0;i<t.Length;i++) Check(p.Timeline.Cell(p.TimelineTime(t[i]))==e[i],$"preview {key}/{t[i]}");
        }

        // Review uses the same authored downward glance, without sharing the
        // live cursor demand or extending the old finite protection.
        var review = new CharacterReactionState();
        review.SendAccepted("accept",0);
        int ReviewAt(long t)
        {
            var f=review.Sample(t);
            Check(f is {Pose:ReactionPose.Review, Artwork:"look-continuity",DurationMs:800,SamplingIntervalMs:30},
                $"standard review state at {t}");
            return f.ArtworkCell;
        }
        Check(ReviewAt(0)==0 && ReviewAt(59)==0 && ReviewAt(60)==10 && ReviewAt(120)==11 &&
            ReviewAt(180)==12 && ReviewAt(619)==12 && ReviewAt(620)==11 &&
            ReviewAt(665)==10 && ReviewAt(710)==0 && ReviewAt(799)==0,
            "review normal-start entry, held downward face and complete return");
        Check(review.Sample(800).Pose==ReactionPose.Thinking && review.WaitingForReply,"review ends at original 800ms deadline");
        var previewReview=CharacterReactionState.PreviewMotions["review"];
        Check(previewReview.Artwork=="look-continuity" && previewReview.DurationMs==800,"standard review uses same downward asset");
        int[] reviewTimes=[0,60,120,180,620,665,710],reviewCells=[0,10,11,12,11,10,0];
        for(int i=0;i<reviewTimes.Length;i++)
            Check(previewReview.Timeline.Cell(previewReview.TimelineTime(reviewTimes[i]))==reviewCells[i],
                "review exact standard preview");
        for(int offset=0;offset<30;offset++)
        {
            var sampledReview=new CharacterReactionState();sampledReview.SendAccepted("sampled",0);
            var displayed=new List<int>();
            for(int t=offset;t<800;t+=30)
            {
                int cell=sampledReview.Sample(t).ArtworkCell;
                if(displayed.Count==0||displayed[^1]!=cell)displayed.Add(cell);
            }
            Check(displayed.SequenceEqual(new[]{0,10,11,12,11,10,0}),
                $"all standard review cells are observable on nominal 30ms offset={offset}");
        }
        var lookReview = new CharacterReactionState();
        lookReview.ObserveCursor((-1,0));lookReview.Sample(0);lookReview.Sample(60);lookReview.Sample(120);
        Check(lookReview.Sample(180).ArtworkCell==3,"prior left apex");
        lookReview.SendAccepted("from-look",200);
        // The finite accepts immediately while retaining the previously
        // displayed head. Its new target is down, not the cursor's stale left.
        foreach(var (t,cell) in new[]{(200,3),(225,2),(270,1),(315,0),(360,10),(405,11),(450,12)})
            Check(lookReview.Sample(t) is {Pose:ReactionPose.Review,Artwork:"look-continuity"} f && f.ArtworkCell==cell,
                $"review takes displayed look through latest downward direction at {t}");
        lookReview.ObserveCursor((1,0)); // later cursor demand does not override review
        Check(lookReview.Sample(819).ArtworkCell==12 && lookReview.Sample(820).ArtworkCell==11 &&
            lookReview.Sample(865).ArtworkCell==10 && lookReview.Sample(910).ArtworkCell==0 &&
            lookReview.Sample(999).ArtworkCell==0,"review remains down and returns despite later cursor input");
        Check(lookReview.Sample(1000) is {Pose:ReactionPose.Look,ArtworkCell:0} &&
            lookReview.Sample(1060).ArtworkCell==4,"new cursor enters after, without extending review");
        var repeatReview=new CharacterReactionState();
        repeatReview.SendAccepted("first",0);repeatReview.Sample(0);repeatReview.Sample(180);
        repeatReview.SendAccepted("second",300);
        Check(repeatReview.Sample(620).ArtworkCell==11 && repeatReview.Sample(665).ArtworkCell==10 &&
              repeatReview.Sample(710).ArtworkCell==0 && repeatReview.Sample(799).Pose==ReactionPose.Review,
              "queued acceptance cannot interrupt first review");
        Check(repeatReview.Sample(800) is {Pose:ReactionPose.Review,ElapsedMs:0,ArtworkCell:0} &&
              repeatReview.Sample(860).ArtworkCell==10 && repeatReview.Sample(1599).Pose==ReactionPose.Review &&
              repeatReview.Sample(1600).Pose==ReactionPose.Thinking,"re-entry has fresh 800ms finite review");
        var heldReview=new CharacterReactionState();
        heldReview.SendAccepted("hold-review",0);heldReview.Sample(0);
        Check(heldReview.Sample(180).ArtworkCell==12,"review apex before hold");
        heldReview.Suspend(true,200);
        Check(heldReview.Sample(450).ArtworkCell==12,"hold retains actual review cell");
        heldReview.Suspend(false,600);
        Check(heldReview.Sample(1019).ArtworkCell==12 && heldReview.Sample(1020).ArtworkCell==11 &&
              heldReview.Sample(1065).ArtworkCell==10 && heldReview.Sample(1110).ArtworkCell==0 &&
              heldReview.Sample(1200).Pose==ReactionPose.Thinking,"review hold pauses rather than skipping return");
        var reviewArrival=new CharacterReactionState();reviewArrival.SendAccepted("request",0);
        reviewArrival.Sample(0);reviewArrival.Receive([Row(1,"answer","request")],300);
        Check(!reviewArrival.WaitingForReply && reviewArrival.Sample(799).Pose==ReactionPose.Review &&
              reviewArrival.Sample(800).Pose==ReactionPose.Jump,"acceptance bookkeeping immediate; queued arrival follows old boundary");
        var reviewExit=new CharacterReactionState();reviewExit.SendAccepted("exit",0);
        reviewExit.Sample(0);reviewExit.BeginShutdown(100,animate:true);
        Check(reviewExit.Sample(799).Pose==ReactionPose.Review &&
              reviewExit.Sample(800).Pose==ReactionPose.Shutdown,"review keeps original normal shutdown boundary");
        reviewExit.Sample(1500);Check(reviewExit.ShutdownReady,"shutdown completes without review re-entry");
        var reviewOff=new CharacterReactionState();reviewOff.SendAccepted("off",0);reviewOff.Sample(180);
        reviewOff.SetEnabled(false,200);Check(reviewOff.Sample(200).Pose==ReactionPose.Still,"motion off remains immediate");
        reviewOff.SetEnabled(true,210);Check(reviewOff.Sample(210).Pose==ReactionPose.Thinking,"no deferred review replay");
        var customReview=new CharacterReactionState(customArtwork:true);customReview.SendAccepted("old-review",0);
        Check(customReview.Sample(0) is {Artwork:"review",ArtworkCell:-1,SamplingIntervalMs:50} &&
              customReview.Sample(400).ArtworkProgress==.5 && customReview.Sample(799).ArtworkCell==-1 &&
              customReview.Sample(800).Pose==ReactionPose.Thinking,"custom review retains old clip timeline");
        // The failed-send entry and finite protected 800ms remain; standard
        // cells are authored, with actual approach/contact/release.
        var expectedFailure=new (int Start,int End,int Cell)[]
        { (0,60,0),(60,120,1),(120,180,2),(180,250,3),(250,320,4),
          (320,550,5),(550,615,6),(615,680,7),(680,740,8),(740,800,9) };
        var failed=new CharacterReactionState();failed.Fail(100);
        foreach(var (start,end,cell) in expectedFailure)
        foreach(int at in new[]{start,end-1})
        {
            var f=failed.Sample(100+at);
            Check(f is {Pose:ReactionPose.Failed,Artwork:"failed",DurationMs:800,SamplingIntervalMs:30}
                && f.ArtworkCell==cell,$"failed at {at}ms uses independent cell {cell}");
        }
        Check(failed.Sample(900).Pose==ReactionPose.Idle,"failed original finite deadline");
        var failedPreview=CharacterReactionState.PreviewMotions["failed"];
        Check(failedPreview.DurationMs==800&&failedPreview.Artwork=="failed","failed preview duration and art");
        foreach(var (start,end,cell) in expectedFailure)
            Check(failedPreview.Timeline.Cell(failedPreview.TimelineTime(start))==cell&&failedPreview.Timeline.Cell(failedPreview.TimelineTime(end-1))==cell,
                "actual failed preview phase");
        var customFailed=new CharacterReactionState(customArtwork:true);customFailed.Fail(0);
        Check(customFailed.Sample(0) is {Artwork:"failed",ArtworkCell:-1,SamplingIntervalMs:50} &&
            customFailed.Sample(400).ArtworkProgress==.5 && customFailed.Sample(799).ArtworkCell==-1 &&
            customFailed.Sample(800).Pose==ReactionPose.Idle,"legacy failed progress and timing unchanged");
        for(int offset=0;offset<30;offset++)
        for(int omitted=-1;omitted<27;omitted++)
        {
            var sampled=new CharacterReactionState();sampled.Fail(0);
            var ticks=Enumerable.Range(0,27).Where(i=>i!=omitted)
                .Select(i=>offset+i*30).Where(t=>t<800).ToArray();
            foreach(var (start,end,cell) in expectedFailure)
                Check(ticks.Any(t=>t>=start&&t<end&&sampled.Sample(t).ArtworkCell==cell),
                    $"failed exposure {start}-{end}, offset {offset} one nominal skipped tick {omitted}");
        }
        var failedArrival=new CharacterReactionState();failedArrival.Fail(0);
        failedArrival.Receive([Row(1,"arrival")],200);
        Check(failedArrival.Sample(799).Pose==ReactionPose.Failed&&failedArrival.Sample(800).Pose==ReactionPose.Jump,
            "incoming finite remains queued until existing failure boundary");
        var heldFailure=new CharacterReactionState();heldFailure.Fail(0);
        Check(heldFailure.Sample(320).ArtworkCell==5,"failure contact before input hold");
        heldFailure.Suspend(true,350);Check(heldFailure.Sample(600).ArtworkCell==5,"held actual concerned contact");
        heldFailure.Suspend(false,750);Check(heldFailure.Sample(949).ArtworkCell==5&&heldFailure.Sample(950).ArtworkCell==6&&
            heldFailure.Sample(1200).Pose==ReactionPose.Idle,"hold preserves contact and return before finite deadline");
        var disabledFailure=new CharacterReactionState();disabledFailure.Fail(0);disabledFailure.Sample(320);
        disabledFailure.SetEnabled(false,330);Check(disabledFailure.Sample(330).Pose==ReactionPose.Still,"motion off immediate");
        disabledFailure.SetEnabled(true,340);Check(disabledFailure.Sample(340).Pose==ReactionPose.Idle,"failure not replayed after off");
        var exitingFailure=new CharacterReactionState();exitingFailure.Fail(0);exitingFailure.Sample(60);
        exitingFailure.BeginShutdown(100,true);
        Check(exitingFailure.Sample(799).Pose==ReactionPose.Failed&&exitingFailure.Sample(800).Pose==ReactionPose.Shutdown,
            "shutdown still waits for original failure boundary");
        exitingFailure.Sample(1500);Check(exitingFailure.ShutdownReady,"normal shutdown deadline retained");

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
        Check(customBow.Sample(199).ArtworkCell == 0 && customBow.Sample(200).ArtworkCell == 1 &&
              customBow.Sample(799).ArtworkCell == 1 && customBow.Sample(800).ArtworkCell == 2 &&
              customBow.Sample(1019).ArtworkCell == 2 && customBow.Sample(1020).Pose == ReactionPose.Idle,
              "custom pack retains its three-cell bow timeline");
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
            Check(opened.Sample(300) is { Pose: ReactionPose.ConversationOpen, DurationMs: 1480, ArtworkCell: 2 } frame
                  && frame.Artwork == key, "the visible conversation gets a peek in its direction");
        }
        var customOpen = new CharacterReactionState(customArtwork: true);
        customOpen.ConversationChanged(false,true,0,mascotClick:true);
        Check(customOpen.Sample(0).DurationMs == 1135 &&
              customOpen.Sample(115).ArtworkCell == 1 && customOpen.Sample(515).ArtworkCell == 2 &&
              customOpen.Sample(635).Artwork == "frozen",
            "legacy/custom pack opening continues to use its authored three-cell sequence");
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
        Check(window.Sample(200) is { Pose: ReactionPose.ConversationOpen, Artwork: LocalMotionCells.PeekRight, ArtworkCell: 3 },
            "explicit mascot open uses the existing upper-body peek");
        Check(window.Sample(450).ArtworkCell == 1, "the chest greeting has already started");
        window.Suspend(true, 460);
        var held = window.Sample(480);
        window.Suspend(false, 500);
        window.ConversationChanged(true, false, 500, mascotClick: true);
        Check(held.Pose == ReactionPose.ConversationOpen && window.Sample(1029).Pose == ReactionPose.ConversationOpen,
            "closing does not cut off the already-started protected chest greeting");
        Check(window.Sample(1030).Pose == ReactionPose.ConversationClose, "close follows the completed open");
        Check(window.Sample(1245) is { Pose: ReactionPose.ConversationClose, Artwork: LocalMotionCells.Startup, ArtworkCell: 3 },
            "close uses a shared bow instead of a shutdown farewell");
        window.BeginShutdown(1695, true);
        Check(window.Sample(1695).Pose == ReactionPose.Shutdown, "normal shutdown retains its existing dedicated farewell");

        CheckConversationRest();

        var definitions = new (string Key, int DrawnMs, int RestMs, Action<CharacterReactionState> Start)[]
        {
            (LocalMotionCells.Startup, 1020, 0, x => x.ObserveStartup(true, true, 0)),
            (LocalMotionCells.TiltRight, 740, 0, x => x.ObserveMenu(true, -1, 0)),
            (LocalMotionCells.TiltLeft, 740, 0, x => x.ObserveMenu(true, 1, 0)),
            (LocalMotionCells.PeekLeft, 980, 500, x => x.ConversationChanged(false, true, 0, mascotClick: true, conversationOffsetX: -20)),
            (LocalMotionCells.PeekRight, 980, 500, x => x.ConversationChanged(false, true, 0, mascotClick: true)),
            (LocalMotionCells.Startup, 1020, 500, x => x.ConversationChanged(true, false, 0, mascotClick: true))
        };
        foreach (var (key, drawnMs, restMs, start) in definitions)
        {
            var motion = new CharacterReactionState();
            start(motion);
            Check(motion.Sample(0).DurationMs == drawnMs + restMs, $"complete motion duration: {key}");
            var curiosity = key is LocalMotionCells.PeekLeft or LocalMotionCells.PeekRight;
            var exposures = new int[key == LocalMotionCells.Startup ? 6 : curiosity ? 5 : 3];
            for (var ms = 0; ms < drawnMs; ms++)
            {
                var frame = motion.Sample(ms);
                Check(frame.Artwork == key && frame.ArtworkCell >= 0 && frame.ArtworkCell < exposures.Length, "gesture uses only authored cells");
                exposures[frame.ArtworkCell]++;
            }
            if (key == LocalMotionCells.Startup)
                Check(exposures.SequenceEqual(new[] { 60,65,140,600,85,70 }),
                    "bow has all six authored drawings, one reused adjacent return pose, and separate hold");
            else if (curiosity)
            {
                Check(exposures.SequenceEqual(new[] {130,480,135,115,120}),
                    "curiosity notices window, returns gaze, greets front-facing and settles with distinct exposures");
                var preview = CharacterReactionState.PreviewMotions[key];
                Check(preview.DurationMs == 980 && preview.Timeline.Duration == 1480,
                    "conversation-open preview and actual event share the same drawn sequence");
                int[] cells = [0,3,2,1,4];
                int[] starts = [0,130,245,380,860,980];
                for (var i=0; i<cells.Length; i++)
                {
                    Check(preview.Timeline.Cell(starts[i]) == cells[i] &&
                          preview.Timeline.Cell(starts[i+1]-1) == cells[i],
                        "preview exactly exposes each purposeful intermediate");
                }
            }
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
        foreach (var skippedTick in Enumerable.Range(-1, key == LocalMotionCells.Startup ? 37 : 33))
        {
            var motion = new CharacterReactionState();
            start(motion);
            var frames = new List<int>();
            var interval = key == LocalMotionCells.Startup ? 30 : 50;
            for (var tick = 0; tick <= (key == LocalMotionCells.Startup ? 1050 : 1600); tick += interval)
            {
                if (tick / interval == skippedTick) continue; // one missed nominal render
                var frame = motion.Sample(tick);
                if (frame.Artwork == key && (frames.Count == 0 || frames[^1] != frame.ArtworkCell))
                    frames.Add(frame.ArtworkCell);
            }
            var expected = key == LocalMotionCells.Startup ? new[] { 0,1,2,3,2,4,5 } :
                key is LocalMotionCells.PeekLeft or LocalMotionCells.PeekRight ? new[] { 0,3,2,1,4 } : new[] { 0,1,2 };
            Check(frames.SequenceEqual(expected), $"all drawn phases remain visible in order: {key}");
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
        // The ordinary shared timeline still has its original first yield.
        var preview = CharacterReactionState.PreviewMotions["peek-left"];
        Check(!preview.Timeline.CanYieldAt(380) && !preview.Timeline.CanYieldAt(979) &&
              preview.Timeline.CanYieldAt(980),"no new general M124 handoff boundary");

        foreach(long closedAt in new long[] { 100,300,379 })
        {
            var state = Open();
            state.ConversationChanged(true,false,closedAt,mascotClick:true);
            Check(state.Sample(379) is {Pose:ReactionPose.ConversationOpen,ArtworkCell:2},
                "even an early close finishes the standing gaze return, not a chest gesture");
            Check(state.Sample(380) is {Pose:ReactionPose.ConversationClose,Artwork:LocalMotionCells.Startup,ArtworkCell:0,ElapsedMs:0},
                "explicit early close uses the shared bow at the safe stage boundary");
            Check(state.Sample(980).Pose==ReactionPose.ConversationClose,
                "the omitted chest greeting is never replayed");
        }
        var lateTick=Open();lateTick.ConversationChanged(true,false,300,mascotClick:true);
        Check(lateTick.Sample(460) is {Pose:ReactionPose.ConversationClose,ArtworkCell:0},
            "a late sample can never publish the omitted chest gesture");
        foreach(long closedAt in new long[]{380,500,860})
        {
            var state=Open();
            state.Sample(closedAt);
            state.ConversationChanged(true,false,closedAt,mascotClick:true);
            Check(state.Sample(979) is {Pose:ReactionPose.ConversationOpen,ArtworkCell:4} &&
                  state.Sample(980).Pose==ReactionPose.ConversationClose,
                "once chest greeting begins, preserve its whole protected tail");
        }
        var reopened=Open();reopened.ConversationChanged(true,false,300,mascotClick:true);
        reopened.ConversationChanged(false,true,350,mascotClick:true,conversationOffsetX:20);
        Check(reopened.Sample(380) is {Pose:ReactionPose.ConversationOpen,Artwork:"peek-left",ArtworkCell:1} &&
              reopened.Sample(980) is {Pose:ReactionPose.ConversationOpen,Artwork:"peek-right",ArtworkCell:0} &&
              reopened.Sample(1960).Artwork=="frozen",
            "reopening prunes the queued close, retains existing greeting ordering and plays no stale nod");

        var held=Open();held.Suspend(true,280);
        Check(held.Sample(299).ArtworkCell==2,"pointer hold keeps the return drawing");
        held.Suspend(false,300);
        held.ConversationChanged(true,false,300,mascotClick:true);
        Check(held.Sample(399) is {Pose:ReactionPose.ConversationOpen,ArtworkCell:2} &&
              held.Sample(400).Pose==ReactionPose.ConversationClose,
            "twenty ms pointer hold shifts the early handoff by the same amount");
        var repeatedHold=Open();repeatedHold.ConversationChanged(true,false,300,mascotClick:true);
        repeatedHold.Suspend(true,310);
        Check(repeatedHold.Sample(429).ArtworkCell==2,"held input suppresses the early handoff");
        repeatedHold.Suspend(false,430);
        Check(repeatedHold.Sample(499).ArtworkCell==2 &&
              repeatedHold.Sample(500).Pose==ReactionPose.ConversationClose,
            "early close classification survives a later pause without shortening protected input");
        var holdAfterGreeting=Open();holdAfterGreeting.Sample(390);
        holdAfterGreeting.ConversationChanged(true,false,390,mascotClick:true);
        holdAfterGreeting.Suspend(true,400);holdAfterGreeting.Sample(699);holdAfterGreeting.Suspend(false,700);
        Check(holdAfterGreeting.Sample(1279).Pose==ReactionPose.ConversationOpen &&
              holdAfterGreeting.Sample(1280).Pose==ReactionPose.ConversationClose,
            "a later hold must not misclassify a previously started greeting as unstarted");

        var arrival=Open();arrival.Receive([Row(1,"arrival")],300);
        Check(arrival.Sample(380).ArtworkCell==1 && arrival.Sample(980).Pose==ReactionPose.Jump,
            "arrival alone cannot use the special close handoff");
        var ordered=Open();ordered.Receive([Row(1,"first")],290);
        ordered.ConversationChanged(true,false,300,mascotClick:true);
        Check(ordered.Sample(380).ArtworkCell==1 &&
              ordered.Sample(980).Pose==ReactionPose.Jump &&
              ordered.Sample(1630).Pose==ReactionPose.ConversationClose,
            "an earlier queued event is never reordered or given a new general yield");
        var nonMascot=Open();nonMascot.ConversationChanged(true,false,300,mascotClick:false);
        Check(nonMascot.Sample(380).ArtworkCell==1 && nonMascot.Sample(980).Pose==ReactionPose.Farewell,
            "non-mascot close retains its prior behavior");
        var legacy=Open(custom:true);legacy.ConversationChanged(true,false,300,mascotClick:true);
        Check(legacy.Sample(380).ArtworkCell==1 && legacy.Sample(634).ArtworkCell==2 &&
              legacy.Sample(635).Pose==ReactionPose.ConversationClose,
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
            var drawn = opened ? 980 : 1020;
            Check(At(0).Artwork == key && At(300).ArtworkCell == (opened ? 2 : 3) && At(drawn-1).ArtworkCell == (opened ? 4 : 5),
                $"the click starts the {key} motion while the pointer qualifies for downward gaze");
            foreach (var elapsed in new[] { drawn, drawn+15, drawn+65, drawn+215, drawn+365, drawn+465, drawn+499 })
                Check(At(elapsed) is { Artwork: "frozen", ArtworkCell: -1, GazeX: 0, GazeY: 0 },
                    $"neutral between the last {key} drawing and cursor tracking at {elapsed} ms");
            Check(At(drawn+500) is { Pose: ReactionPose.Look, GazeY: 0 } &&
                  At(drawn+680) is { Pose: ReactionPose.Look, DirectGaze: true, GazeY: 1 },
                $"the still-present downward cursor resumes through the normal gaze intro after {key}");
        }

        var followUp = new CharacterReactionState();
        followUp.ConversationChanged(false, true, 0, mascotClick: true);
        followUp.Receive([Row(1, "incoming")], 600);
        Check(followUp.Sample(979).ArtworkCell == 4 && followUp.Sample(980).Pose == ReactionPose.Jump,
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
        Check(repeatedClick.Sample(1045).Artwork == "frozen", "neutral before a second click");
        repeatedClick.Suspend(true, 1055);
        repeatedClick.Suspend(false, 1065);
        repeatedClick.ConversationChanged(true, false, 1065, mascotClick: true);
        Check(repeatedClick.Sample(1065) is { Pose: ReactionPose.ConversationClose, ArtworkCell: 0 },
            "a second click can close the conversation and start its nod during the neutral rest");

        var interrupted = new CharacterReactionState();
        interrupted.ConversationChanged(false, true, 0, mascotClick: true);
        interrupted.Sample(1045);
        interrupted.Suspend(true, 1055);
        interrupted.Suspend(true, 1065, dragging: true);
        Check(interrupted.Sample(1070).Pose == ReactionPose.Still, "drag takes over during neutral rest");
        interrupted.Suspend(false, 1075);
        Check(interrupted.Sample(1075).Pose == ReactionPose.Idle, "drag release has no stale neutral rest or greeting");

        var disabled = new CharacterReactionState();
        disabled.ConversationChanged(false, true, 0, mascotClick: true);
        disabled.Sample(1045);
        disabled.SetEnabled(false, 1055);
        disabled.SetEnabled(true, 1065);
        Check(disabled.Sample(1065).Pose == ReactionPose.Idle, "enabling motion does not replay a canceled neutral rest");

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
        active.ObservePanelInputHeld(true,66000);
        Check(active.Sample(66020).Pose == ReactionPose.Idle && active.Sample(68000).Pose == ReactionPose.Idle,
            "actual input or IME stops the waiting draw, even with an inactive cursor");
        active.ObservePanelInputHeld(false,68001);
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
