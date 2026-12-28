using HagoromoChan.Contracts;
using HagoromoChan.Relay;

internal static class CloudSendChecks
{
    private static CloudSendTarget MakeTarget(ChatStore store, string id, string scope = "fixture-owner",
        string kind = "work")
    {
        var identity = new CloudConversationIdentity("chatgpt", scope, id);
        var thread = store.UpsertCloudConversation(new(identity, kind, "same title", true, null, null,
            DateTimeOffset.UnixEpoch, null, null));
        return new(thread.ThreadId, identity, kind);
    }

    private static readonly CloudSendBoundary Boundary = new("old-turn", ["old-turn"], ["old-user"], false);
    private static CloudSendIntent Intent(CloudSendTarget target, string text = "試験\nunchanged") =>
        new(Guid.NewGuid(), target, text, CloudSendOrigin.UserSsp);
    private static CloudSendTurnEvidence Turn(string id, string body, bool complete = true,
        bool bodyComplete = true, string[]? answers = null) =>
        new(id, id + "-user", body, bodyComplete, complete, answers ?? [id + "-answer"], true);
    private static CloudSendObservation Evidence(CloudSendTarget target, params CloudSendTurnEvidence[] turns) =>
        new(target, true, "old-turn", false, turns);

    private static void Require(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }
    private static void Throws<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException("Expected " + typeof(T).Name);
    }

    public static void DurableClaimAndScope()
    {
        var path = Path.Combine(Path.GetTempPath(), "cloud-send-" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            CloudSendIntent intent;
            CloudSendTarget target;
            var externalCalls = 0;
            using (var store = new ChatStore(path))
            {
                var dot = store.AddUserMessage(new(Guid.NewGuid().ToString("D"), "Dot original", null));
                target = MakeTarget(store, "provider-conversation");
                var other = MakeTarget(store, "provider-other");
                var otherAccount = MakeTarget(store, "provider-conversation", "other-account");
                intent = Intent(target);
                store.RegisterCloudSend(intent, "grant-A", Boundary);
                Require(store.RegisterCloudSend(intent, "grant-A", Boundary).Delivery == CloudSendDelivery.Queued,
                    "Identical request is idempotent.");
                Throws<ConflictException>(() => store.RegisterCloudSend(intent with { Text = "changed" }, "grant-A", Boundary));
                Throws<ConflictException>(() => store.RegisterCloudSend(intent with { Target = other }, "grant-A", Boundary));
                Throws<UnauthorizedAccessException>(() => store.TryClaimCloudSend(intent.RequestId, otherAccount, "grant-A"));
                Throws<UnauthorizedAccessException>(() => store.TryClaimCloudSend(intent.RequestId, target, "grant-B"));
                Parallel.For(0, 12, _ =>
                {
                    if (store.TryClaimCloudSend(intent.RequestId, target, "grant-A"))
                        Interlocked.Increment(ref externalCalls); // fake provider accepted but response was lost
                });
                Require(externalCalls == 1, "Only one invocation may begin.");
                Require(store.GetCloudSend(intent.RequestId, target, "grant-A").Delivery == CloudSendDelivery.Started,
                    "Unconfirmed invocation is durable.");
                Require(store.ReadMessages().Messages.Single().Id == dot.Id && store.GetStatus().QueuedCount == 1,
                    "External ledger does not create Dot events or history.");
                store.RegisterCloudSend(Intent(other), "grant-A", Boundary);
            }
            using (var store = new ChatStore(path))
            {
                if (store.TryClaimCloudSend(intent.RequestId, target, "grant-A")) externalCalls++;
                Require(externalCalls == 1, "A restart after timeout cannot resend.");
                var result = store.FinishCloudSend(intent.RequestId, target, "grant-A", CloudSendDelivery.Unknown);
                Require(result.Delivery == CloudSendDelivery.Unknown, "Timeout is unknown, never unaccepted.");
                Throws<ConflictException>(() => store.FinishCloudSend(intent.RequestId, target, "grant-A",
                    CloudSendDelivery.Accepted, target.Identity.ConversationId));
                var matched = store.ObserveCloudSend(intent.RequestId, target, "grant-A",
                    Evidence(target, Turn("new-turn", intent.Text)));
                Require(matched.Delivery == CloudSendDelivery.Unknown &&
                    matched.Correlation == CloudSendCorrelation.AnswerCandidate,
                    "Readback is only a candidate and cannot prove acceptance after timeout.");
                Throws<ConflictException>(() => store.RegisterCloudSend(Intent(target), "grant-A", Boundary));
                Require(!store.TryClaimCloudSend(intent.RequestId, target, "grant-A"), "Unknown remains non-replayable.");
            }
        }
        finally
        {
            foreach (var file in new[] { path, path + "-wal", path + "-shm" })
                if (File.Exists(file)) File.Delete(file);
        }
    }

    private sealed class SendReader(string scope, string id) : IAuthorizedCloudReader
    {
        public string Provider => "chatgpt";
        public string AccountScope => scope;
        public Task<CloudConversationCatalogPage> ReadPageAsync(string? cursor,CancellationToken token) =>
            Task.FromResult(new CloudConversationCatalogPage([new(new("chatgpt",scope,id),"work","same title",
                true,null,null,DateTimeOffset.UnixEpoch,null,null)],null));
        public Task<CloudReaderHistoryPage> ReadHistoryAsync(CloudConversationIdentity identity,string? cursor,
            CancellationToken token) => Task.FromResult(new CloudReaderHistoryPage(identity,cursor,[],null));
    }

    public static void AuthorizedGatewayPhases()
    {
        using var store=new ChatStore(":memory:");
        var reader=new CloudReadSession(store);
        var session=reader.AttachAuthorizedReader(new SendReader("fixture-owner","provider-conversation"));
        reader.EnumerateAsync(session,CancellationToken.None).GetAwaiter().GetResult();
        var target=reader.View().Catalog.Single();
        var hidden=MakeTarget(store,"not-observed");
        var grant=new CloudSendGrant("fixture-owner",new string('a',64),new string('b',64),new string('c',64));
        Throws<InvalidDataException>(()=>new CloudSendGrant("fixture-owner",new string('c',64),
            new string('b',64),new string('c',64)));
        var valid=true;
        var gateway=new CloudSendGateway(store,reader,grant,()=>valid);
        var request=new CloudSendSubmitRequest(session,target.ThreadId,Guid.NewGuid(),"exact prompt");
        Require(!gateway.Available(session,target.ThreadId),"Read grant alone cannot send.");
        Throws<UnauthorizedAccessException>(()=>gateway.Submit(request));
        var subscription=new Subscription("sender-fixture","https://example.com/cloud-send",
            "whsec_"+Convert.ToBase64String(new byte[32]),DateTimeOffset.UtcNow.AddDays(1));
        gateway.RegisterVerified(subscription);
        Require(gateway.Available(session,target.ThreadId) && !gateway.Available(session,hidden.ThreadId),
            "Only currently observed destinations under the separate verified sender registration are sendable.");
        Throws<UnauthorizedAccessException>(()=>gateway.Submit(request with {ThreadId=hidden.ThreadId}));
        var registered=gateway.Submit(request);
        Require(registered.Delivery==CloudSendDelivery.Preparing && registered.Boundary is null,
            "Intent is durable before preflight.");
        var prepare=gateway.NextWake()!.Value.Wake;
        var prep=gateway.Pending(prepare.SessionId,prepare.OperationId,prepare.RequestId);
        Require(prep.Phase=="prepare" && prep.Intent.Text==request.Text,"Worker receives exact pending local request.");
        Throws<ValidationException>(()=>gateway.Claim(prepare.SessionId,prepare.OperationId,prepare.RequestId,
            prep.Intent.Target,prep.GrantBinding));
        gateway.CompleteBoundary(prepare.SessionId,prepare.OperationId,prepare.RequestId,prep.Intent.Target,
            prep.GrantBinding,Boundary);
        var send=gateway.NextWake()!.Value.Wake;
        var op=gateway.Pending(send.SessionId,send.OperationId,send.RequestId);
        Require(op.Phase=="send","Only verified boundary can permit the send phase.");
        Throws<UnauthorizedAccessException>(()=>gateway.Claim(send.SessionId,send.OperationId,send.RequestId,
            op.Intent.Target,"another-binding"));
        var claim=gateway.Claim(send.SessionId,send.OperationId,send.RequestId,op.Intent.Target,op.GrantBinding);
        Require(claim.Claimed && claim.Intent.Text==request.Text &&
            !gateway.Claim(send.SessionId,send.OperationId,send.RequestId,op.Intent.Target,op.GrantBinding).Claimed,
            "Only the first authorized claim may invoke provider.");
        // New coordinator after lost provider receipt: no old operation may
        // claim again, only status/observation of the existing durable request.
        var restarted=new CloudSendGateway(store,reader,grant,()=>valid);
        restarted.RegisterVerified(subscription);
        Throws<UnauthorizedAccessException>(()=>restarted.Claim(send.SessionId,send.OperationId,send.RequestId,
            op.Intent.Target,op.GrantBinding));
        var observed=restarted.NextWake()!.Value.Wake;
        var obs=restarted.Pending(observed.SessionId,observed.OperationId,observed.RequestId);
        Require(obs.Phase=="observe","Restart from consumed claim permits only readback.");
        var result=restarted.CompleteObservation(observed.SessionId,observed.OperationId,observed.RequestId,
            obs.Intent.Target,obs.GrantBinding,Evidence(obs.Intent.Target,Turn("new",request.Text)));
        Require(result.Delivery==CloudSendDelivery.Unknown && result.Correlation==CloudSendCorrelation.AnswerCandidate,
            "Response candidate does not revise uncertain delivery.");
        valid=false;
        Require(restarted.NextWake() is null && !restarted.Available(session,target.ThreadId),
            "Revoked send grant ceases operation.");
        Throws<UnauthorizedAccessException>(()=>restarted.Status(session,target.ThreadId));
        Require(store.ReadMessages().Messages.Count==0,"Normal Dot messages unaffected.");
    }

    public static void ScopedCandidateAndAmbiguity()
    {
        using var store = new ChatStore(":memory:");
        var target = MakeTarget(store, "fixture-a");
        var other = MakeTarget(store, "fixture-b");
        var intent = Intent(target);
        store.RegisterCloudSend(intent, "grant-A", Boundary);
        Require(store.TryClaimCloudSend(intent.RequestId, target, "grant-A"), "Claim one.");
        Throws<ValidationException>(() => store.FinishCloudSend(intent.RequestId, target, "grant-A",
            CloudSendDelivery.Accepted, other.Identity.ConversationId));
        var accepted = store.FinishCloudSend(intent.RequestId, target, "grant-A",
            CloudSendDelivery.Accepted, target.Identity.ConversationId);
        Require(accepted.Correlation == CloudSendCorrelation.Unknown, "Receipt is not a turn.");
        CloudSendRecord Observe(CloudSendObservation obs) =>
            store.ObserveCloudSend(intent.RequestId, target, "grant-A", obs);
        Throws<ValidationException>(() => Observe(Evidence(other, Turn("unrelated", intent.Text))));
        Require(Observe(Evidence(target, Turn("direct", "different prompt"))).Correlation == CloudSendCorrelation.Unknown,
            "Direct different input cannot clear waiting.");
        Require(Observe(Evidence(target, Turn("old-turn", intent.Text))).Correlation == CloudSendCorrelation.Unknown,
            "Old turn cannot match.");
        Require(Observe(Evidence(target, Turn("new", intent.Text)) with { CompleteRange = false })
            .Correlation == CloudSendCorrelation.Unknown, "Missing page can't match.");
        Require(Observe(Evidence(target, Turn("new", intent.Text, bodyComplete: false)))
            .Correlation == CloudSendCorrelation.Unknown, "Omitted prompt can't match.");
        var pending = Observe(Evidence(target, Turn("new", intent.Text, complete: false, answers: []),
            Turn("direct", "unrelated direct")));
        Require(pending.Correlation == CloudSendCorrelation.Candidate && pending.CandidateAnswerId is null,
            "A unique prompt does not prove completion.");
        var answer = Observe(Evidence(target, Turn("new", intent.Text), Turn("direct", "unrelated direct")));
        Require(answer.Correlation == CloudSendCorrelation.AnswerCandidate &&
            answer.CandidateAnswerId == "new-answer" && answer.Intent.Origin == CloudSendOrigin.UserSsp,
            "The same complete turn yields only a candidate, not authoritative receipt.");
        var ambiguous = Observe(Evidence(target, Turn("new", intent.Text), Turn("other-new", intent.Text)));
        Require(ambiguous.Correlation == CloudSendCorrelation.Ambiguous &&
            ambiguous.CandidateUserId is null && ambiguous.CandidateAnswerId is null,
            "A coincident direct input revokes origin and answer attribution.");
        Require(Observe(Evidence(target, Turn("new", intent.Text))).Correlation == CloudSendCorrelation.Ambiguous,
            "Ambiguity cannot be cleared by a later narrower window.");
        Throws<ConflictException>(() => store.RegisterCloudSend(Intent(target), "grant-A", Boundary));
        Require(store.ReadMessages().Messages.Count == 0, "No local Dot messages are fabricated.");
    }
}
