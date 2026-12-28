using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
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
            CloudSendRecord? stoppedBeforeRestart=null;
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
                var reader=new CloudReadSession(store);
                var session=reader.AttachAuthorizedReader(new SendReader("fixture-owner","stop-target"));
                reader.EnumerateAsync(session,CancellationToken.None).GetAwaiter().GetResult();
                var thread=reader.View().Catalog.Single(t=>t.Metadata.Identity.ConversationId=="stop-target");
                var grant=new CloudSendGrant("fixture-owner",new string('a',64),new string('b',64),new string('c',64));
                var gateway=new CloudSendGateway(store,reader,grant,()=>true);
                gateway.RegisterVerified(new Subscription("sender-stop-fixture","https://example.com/stop",
                    "whsec_"+Convert.ToBase64String(new byte[32]),DateTimeOffset.UtcNow.AddDays(1)));
                var firstStop=gateway.Submit(new(session,thread.ThreadId,Guid.NewGuid(),"stop before restart"));
                var wake=gateway.NextWake()!.Value.Wake;
                var op=gateway.Pending(wake.SessionId,wake.OperationId,wake.RequestId);
                stoppedBeforeRestart=gateway.StopUnclaimed(wake.SessionId,wake.OperationId,wake.RequestId,
                    op.Intent.Target,op.GrantBinding,op.Intent,CloudSendStopReason.ProviderUnavailable);
                Require(stoppedBeforeRestart.Intent==firstStop.Intent && stoppedBeforeRestart.StartedAt is null,
                    "Preclaim stop is durable and keeps the original intent.");

                var race=gateway.Submit(new(session,thread.ThreadId,Guid.NewGuid(),"race stop and claim"));
                var prepareWake=gateway.NextWake()!.Value.Wake;
                var prepareOp=gateway.Pending(prepareWake.SessionId,prepareWake.OperationId,prepareWake.RequestId);
                gateway.CompleteBoundary(prepareWake.SessionId,prepareWake.OperationId,prepareWake.RequestId,
                    prepareOp.Intent.Target,prepareOp.GrantBinding,Boundary);
                var sendWake=gateway.NextWake()!.Value.Wake;
                var sendOp=gateway.Pending(sendWake.SessionId,sendWake.OperationId,sendWake.RequestId);
                var claimWon=0;var stopWon=0;
                Parallel.Invoke(
                    ()=>{try{if(gateway.Claim(sendWake.SessionId,sendWake.OperationId,sendWake.RequestId,
                        sendOp.Intent.Target,sendOp.GrantBinding).Claimed)Interlocked.Increment(ref claimWon);}
                        catch(UnauthorizedAccessException){}},
                    ()=>{try{gateway.StopUnclaimed(sendWake.SessionId,sendWake.OperationId,sendWake.RequestId,
                        sendOp.Intent.Target,sendOp.GrantBinding,sendOp.Intent,CloudSendStopReason.BoundaryChanged);
                        Interlocked.Increment(ref stopWon);}
                        catch(ConflictException){}});
                var raced=store.GetCloudSend(race.Intent.RequestId,sendOp.Intent.Target,sendOp.GrantBinding);
                Require(claimWon+stopWon==1 &&
                    (claimWon==1 ? raced.Delivery==CloudSendDelivery.Started && raced.StartedAt is not null :
                        raced.Delivery==CloudSendDelivery.NotSent && raced.StartedAt is null),
                    "Concurrent stop and durable claim have exactly one winner.");
            }
            using (var store = new ChatStore(path))
            {
                var stopped=stoppedBeforeRestart??throw new InvalidOperationException("Missing stop fixture");
                Require(store.GetCloudSend(stopped.Intent.RequestId,stopped.Intent.Target,stopped.GrantBinding)==stopped &&
                    !store.TryClaimCloudSend(stopped.Intent.RequestId,stopped.Intent.Target,stopped.GrantBinding),
                    "Restart cannot turn a durable not-sent request into a provider send.");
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
        public DateTimeOffset Revision {get;set;}=DateTimeOffset.UnixEpoch;
        public string Provider => "chatgpt";
        public string AccountScope => scope;
        public Task<CloudConversationCatalogPage> ReadPageAsync(string? cursor,CancellationToken token) =>
            Task.FromResult(new CloudConversationCatalogPage([new(new("chatgpt",scope,id),"work","same title",
                true,null,null,Revision,null,null)],null));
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
        // Hidden catalog rows share the saved scope but are not currently
        // observed; the status window must neither count nor wake them.
        store.PrepareCloudSend(Intent(hidden),prep.GrantBinding);
        var preparingSummary=gateway.Summary(session);
        Require(preparingSummary.Available && preparingSummary.QueuedCount==1 &&
            preparingSummary.AwaitingReplyCount==0,"Only current observed queued request contributes.");
        Throws<UnauthorizedAccessException>(()=>gateway.Summary(Guid.NewGuid()));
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
        var uncertainSummary=restarted.Summary(session);
        Require(uncertainSummary.UnknownCount==1&&uncertainSummary.AwaitingReplyCount==0&&uncertainSummary.QueuedCount==0,
            "Uncertain delivery remains visible in shared status despite an answer candidate; hidden rows excluded.");
        valid=false;
        Require(restarted.NextWake() is null && !restarted.Available(session,target.ThreadId),
            "Revoked send grant ceases operation.");
        Throws<UnauthorizedAccessException>(()=>restarted.Status(session,target.ThreadId));
        Require(store.ReadMessages().Messages.Count==0,"Normal Dot messages unaffected.");
    }

    private sealed class SendClock(DateTimeOffset initial) : TimeProvider
    {
        public DateTimeOffset Now {get;set;}=initial;
        public override DateTimeOffset GetUtcNow()=>Now;
    }

    public static void RevisionTriggersCandidateRecheck()
    {
        using var store=new ChatStore(":memory:");
        var reader=new CloudReadSession(store);
        var provider=new SendReader("scope","work-test");
        var session=reader.AttachAuthorizedReader(provider);
        reader.EnumerateAsync(session,CancellationToken.None).GetAwaiter().GetResult();
        var target=reader.View().Catalog.Single();
        var grant=new CloudSendGrant("scope",new string('a',64),new string('b',64),new string('c',64));
        var clock=new SendClock(DateTimeOffset.UtcNow);
        var gateway=new CloudSendGateway(store,reader,grant,()=>true,clock);
        gateway.RegisterVerified(new Subscription("send-fixture","https://example.com/send",
            "whsec_"+Convert.ToBase64String(new byte[32]),clock.Now.AddDays(1)));
        var request=new CloudSendSubmitRequest(session,target.ThreadId,Guid.NewGuid(),"same direct body");
        gateway.Submit(request);
        var prepare=gateway.NextWake()!.Value.Wake;
        var op=gateway.Pending(prepare.SessionId,prepare.OperationId,prepare.RequestId);
        gateway.CompleteBoundary(prepare.SessionId,prepare.OperationId,prepare.RequestId,
            op.Intent.Target,op.GrantBinding,Boundary);
        var send=gateway.NextWake()!.Value.Wake;
        var sendOp=gateway.Pending(send.SessionId,send.OperationId,send.RequestId);
        Require(gateway.Claim(send.SessionId,send.OperationId,send.RequestId,sendOp.Intent.Target,sendOp.GrantBinding).Claimed,
            "One send claim.");
        gateway.Finish(send.SessionId,send.OperationId,send.RequestId,sendOp.Intent.Target,sendOp.GrantBinding,
            CloudSendDelivery.Accepted,sendOp.Intent.Target.Identity.ConversationId);
        var check=gateway.NextWake()!.Value.Wake;
        var checkOp=gateway.Pending(check.SessionId,check.OperationId,check.RequestId);
        var first=gateway.CompleteObservation(check.SessionId,check.OperationId,check.RequestId,
            checkOp.Intent.Target,checkOp.GrantBinding,Evidence(checkOp.Intent.Target,Turn("new",request.Text),
                Turn("unrelated","other",answers:[]) with {AgentItemCount=1}));
        Require(first.Correlation==CloudSendCorrelation.AnswerCandidate &&
            first.ObservedSourceRevision==provider.Revision,
            "An unrelated omitted answer does not hide the exact new user candidate.");
        clock.Now=clock.Now.AddMinutes(1);
        Require(gateway.NextWake() is null,"No indefinitely repeated read of completed candidate.");
        provider.Revision=provider.Revision.AddMinutes(1);
        reader.RefreshRecentAsync(session,CancellationToken.None).GetAwaiter().GetResult();
        var again=gateway.NextWake()!.Value.Wake;
        var againOp=gateway.Pending(again.SessionId,again.OperationId,again.RequestId);
        Require(againOp.Phase=="observe","A new observed catalog revision schedules readback only.");
        var conflict=gateway.CompleteObservation(again.SessionId,again.OperationId,again.RequestId,
            againOp.Intent.Target,againOp.GrantBinding,Evidence(againOp.Intent.Target,Turn("new",request.Text),
                Turn("later-direct",request.Text)));
        Require(conflict.Correlation==CloudSendCorrelation.Ambiguous && conflict.CandidateUserId is null,
            "Later direct identical input can revoke inferred origin without a new send.");
    }

    private sealed class SenderWebhook : WebhookClient
    {
        public int Verified {get;private set;}
        public override Task VerifyAsync(Subscription registration,CancellationToken token)
        { Verified++;return Task.CompletedTask; }
    }

    public static void DotOriginMetadataOnly()=>DotOriginMetadataOnlyAsync().GetAwaiter().GetResult();
    private static async Task DotOriginMetadataOnlyAsync()
    {
        using var store=new ChatStore(":memory:");
        var reader=new CloudReadSession(store);
        var conversationId=Guid.NewGuid().ToString("D");
        var session=reader.AttachAuthorizedReader(new SendReader("scope",conversationId));
        await reader.EnumerateAsync(session,CancellationToken.None);
        var thread=reader.View().Catalog.Single();
        var grant=new CloudSendGrant("scope",new string('a',64),new string('b',64),new string('c',64));
        var gateway=new CloudSendGateway(store,reader,grant,()=>true);
        using var normalWebhooks=new WebhookClient();
        using var sender=new CloudSendMcpHandler(gateway,new SenderWebhook());
        var normal=new McpHandler(store,normalWebhooks);
        var handler=new McpHandler(store,normalWebhooks,null,null,null,null,sender,()=>true);
        var request=Guid.NewGuid();
        object args()=>new {request_id=request,conversation_id=conversationId,kind="work",text="already attempted text",
            boundary=JsonSerializer.SerializeToElement(Boundary,new JsonSerializerOptions(JsonSerializerDefaults.Web)),
            delivery="accepted",accepted_conversation_id=conversationId};
        async Task<JsonElement> Record(McpHandler mcp)
        {
            var rpc=JsonSerializer.SerializeToElement(new {jsonrpc="2.0",id=1,method="tools/call",
                @params=new {name="record_cloud_dot_origin",arguments=args()}});
            return JsonSerializer.SerializeToElement(await mcp.HandleAsync(rpc,CancellationToken.None));
        }
        Require((await Record(normal)).TryGetProperty("error",out _) &&
            (await Record(handler)).TryGetProperty("error",out _),"A shared reader or unregistered sender cannot record.");
        gateway.RegisterVerified(new Subscription("origin-fixture","https://example.com/send",
            "whsec_"+Convert.ToBase64String(new byte[32]),DateTimeOffset.UtcNow.AddDays(1)));
        Require((await Record(handler)).TryGetProperty("result",out _) &&
            (await Record(handler)).TryGetProperty("result",out _),"Identical tracking-only record can retry without extra action.");
        var status=gateway.Status(session,thread.ThreadId).Single();
        Require(status.Intent.Origin==CloudSendOrigin.DotSent && status.Delivery==CloudSendDelivery.Accepted,
            "The already-attempted direct send is recorded as tracking-only.");
        var wake=gateway.NextWake()!.Value.Wake;
        var op=gateway.Pending(wake.SessionId,wake.OperationId,wake.RequestId);
        Require(op.Phase=="observe" && op.Intent.Origin=="dotSent","Dot origin can wake only observation.");
        Throws<ValidationException>(()=>gateway.Claim(wake.SessionId,wake.OperationId,wake.RequestId,
            op.Intent.Target,op.GrantBinding));
        Require(!store.TryClaimCloudSend(request,op.Intent.Target,op.GrantBinding),
            "Even direct store claim cannot issue another provider send.");
        var read=gateway.CompleteObservation(wake.SessionId,wake.OperationId,wake.RequestId,op.Intent.Target,
            op.GrantBinding,Evidence(op.Intent.Target,Turn("dot-turn","already attempted text")));
        Require(read.Correlation==CloudSendCorrelation.AnswerCandidate && read.Intent.Origin==CloudSendOrigin.DotSent &&
            store.ReadMessages().Messages.Count==0,"Only scoped origin candidate; no ordinary Dot messages or provider invocation.");
    }

    public static void SharedMcpAndLocalRoutes()=>SharedMcpAndLocalRoutesAsync().GetAwaiter().GetResult();
    private static async Task SharedMcpAndLocalRoutesAsync()
    {
        using var store=new ChatStore(":memory:");
        var reader=new CloudReadSession(store);
        var session=reader.AttachAuthorizedReader(new SendReader("owner","external"));
        await reader.EnumerateAsync(session,CancellationToken.None);
        var thread=reader.View().Catalog.Single();
        using var normalWebhooks=new WebhookClient();
        var normal=new McpHandler(store,normalWebhooks);
        var grant=new CloudSendGrant("owner",new string('a',64),new string('b',64),new string('c',64));
        var gateway=new CloudSendGateway(store,reader,grant,()=>true);
        var webhooks=new SenderWebhook();
        using var sender=new CloudSendMcpHandler(gateway,webhooks);
        var combined=new McpHandler(store,normalWebhooks,null,null,null,null,sender,()=>true);
        static async Task<JsonElement> Call(McpHandler handler,string method,object args)
        {
            var request=JsonSerializer.SerializeToElement(new {jsonrpc="2.0",id=1,method,@params=args});
            return JsonSerializer.SerializeToElement(await handler.HandleAsync(request,CancellationToken.None));
        }
        var subscribe=new {name=CloudSendMcpHandler.EventName,arguments=new {channel_id=CloudSendMcpHandler.ChannelId},
            delivery=new {mode="webhook",url="https://example.com/send",secret="whsec_"+Convert.ToBase64String(new byte[32])}};
        Require((await Call(normal,"events/subscribe",subscribe)).TryGetProperty("error",out _),
            "Ordinary MCP alone cannot authorize sender.");
        Require((await Call(combined,"events/subscribe",subscribe)).TryGetProperty("result",out _) &&
            webhooks.Verified==1,"Only separate verified sender subscribes.");
        var builder=WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(gateway);
        await using var app=builder.Build();
        app.MapCloudSendRoutes();
        await app.StartAsync();
        try
        {
            using var http=new HttpClient {BaseAddress=new Uri(app.Urls.Single())};
            var request=new CloudSendSubmitRequest(session,thread.ThreadId,Guid.NewGuid(),"unchanged");
            var initialSummary=await http.GetFromJsonAsync<CloudSendQueueSummary>(
                CloudSendHttp.Prefix+"/summary?readerSessionId="+session);
            Require(initialSummary is {Available:true,QueuedCount:0,AwaitingReplyCount:0},
                "Shared status summary is a scope-local ordinary HTTP read.");
            var initial=await http.GetFromJsonAsync<CloudSendThreadView>(
                CloudSendHttp.Prefix+"/?readerSessionId="+session+"&threadId="+thread.ThreadId);
            Require(initial is {Available:true} && initial.Records.Length==0,"Local exact route available.");
            var json=new JsonSerializerOptions(JsonSerializerDefaults.Web);
             async Task StopBeforeClaim(bool queued)
            {
                var test=request with {RequestId=Guid.NewGuid(),Text=queued?"queued fixture":"preparing fixture"};
                using var submit=await http.PostAsJsonAsync(CloudSendHttp.Prefix+"/",test);
                Require(submit.IsSuccessStatusCode,"New explicit local request can be accepted after a prior not-sent terminal.");
                var lease=gateway.NextWake()!.Value.Wake;
                var pendingStop=gateway.Pending(lease.SessionId,lease.OperationId,lease.RequestId);
                if(queued)
                {
                    gateway.CompleteBoundary(lease.SessionId,lease.OperationId,lease.RequestId,pendingStop.Intent.Target,
                        pendingStop.GrantBinding,Boundary);
                    lease=gateway.NextWake()!.Value.Wake;
                    pendingStop=gateway.Pending(lease.SessionId,lease.OperationId,lease.RequestId);
                }
                var targetStop=JsonSerializer.SerializeToElement(pendingStop.Intent.Target,json);
                object StopArgs(string reason,CloudSendWorkerIntent? intentOverride=null,string? bindingOverride=null,
                    Guid? sessionOverride=null)=>new {session_id=sessionOverride??lease.SessionId,operation_id=lease.OperationId,
                    request_id=lease.RequestId,target=targetStop,grant_binding=bindingOverride??pendingStop.GrantBinding,
                    intent=JsonSerializer.SerializeToElement(intentOverride??pendingStop.Intent,json),reason};
                async Task<JsonElement> Stop(McpHandler handler,object args)=>
                    await Call(handler,"tools/call",new {name="stop_unclaimed_cloud_send",arguments=args});
                var reason=queued?"boundary_changed":"provider_busy";
                Require((await Stop(normal,StopArgs(reason))).TryGetProperty("error",out _) &&
                    (await Stop(combined,StopArgs(reason,bindingOverride:"other"))).TryGetProperty("error",out _) &&
                    (await Stop(combined,StopArgs(reason,sessionOverride:Guid.NewGuid()))).TryGetProperty("error",out _) &&
                    (await Stop(combined,StopArgs(reason,pendingStop.Intent with {Text="modified"}))).TryGetProperty("error",out _),
                    "Preclaim stop cannot be forged by ordinary MCP, changed binding/session or modified intent.");
                if(!queued)
                    Require((await Stop(combined,StopArgs("boundary_changed"))).TryGetProperty("error",out _),
                        "Boundary changed is a send-phase stop only.");
                Require((await Stop(combined,StopArgs(reason))).TryGetProperty("result",out _),
                    "Exact scoped unclaimed local request can be stopped without provider invocation.");
                Require((await Stop(combined,StopArgs(reason))).TryGetProperty("error",out _) &&
                    !store.TryClaimCloudSend(test.RequestId,pendingStop.Intent.Target,pendingStop.GrantBinding) &&
                    gateway.NextWake() is null,"Terminal request never produces a new send or observe lease.");
                var view=await http.GetFromJsonAsync<CloudSendThreadView>(
                    CloudSendHttp.Prefix+"/?readerSessionId="+session+"&threadId="+thread.ThreadId);
                var stopped=view!.Records.Single(row=>row.RequestId==test.RequestId);
                Require(stopped.Delivery==CloudSendDelivery.NotSent && stopped.StartedAt is null &&
                    stopped.Correlation==CloudSendCorrelation.Unknown && stopped.LocalInputText==test.Text &&
                    stopped.StopReason==(queued?CloudSendStopReason.BoundaryChanged:CloudSendStopReason.ProviderBusy),
                    "Stop preserves original text, explicit local reason, no provider start or correlation.");
                var summary=await http.GetFromJsonAsync<CloudSendQueueSummary>(
                    CloudSendHttp.Prefix+"/summary?readerSessionId="+session);
                Require(summary is {QueuedCount:0,AwaitingReplyCount:0,UnknownCount:0,RejectedCount:1},
                    "Not sent is the latest shared failure, neither queue, reply waiting nor unknown.");
            }
            await StopBeforeClaim(false);
            await StopBeforeClaim(true);

            using var submitted=await http.PostAsJsonAsync(CloudSendHttp.Prefix+"/",request);
            Require(submitted.IsSuccessStatusCode,"Local input persisted.");
            var pendingSummary=await http.GetFromJsonAsync<CloudSendQueueSummary>(
                CloudSendHttp.Prefix+"/summary?readerSessionId="+session);
            Require(pendingSummary is {QueuedCount:1,AwaitingReplyCount:0},"Preparing contributes to shared send waiting.");
            var status=await submitted.Content.ReadFromJsonAsync<CloudSendStatus>();
            Require(status is {Delivery:CloudSendDelivery.Preparing} && status.RequestId==request.RequestId &&
                status.LocalInputText==request.Text && status.CreatedAt is not null,
                "Durable local receipt contains exact original text without provider send.");
            var restoredReceipt=await http.GetFromJsonAsync<CloudSendThreadView>(
                CloudSendHttp.Prefix+"/?readerSessionId="+session+"&threadId="+thread.ThreadId);
            var staleReceipt=await http.GetFromJsonAsync<CloudSendThreadView>(
                CloudSendHttp.Prefix+"/?readerSessionId="+Guid.NewGuid()+"&threadId="+thread.ThreadId);
            Require(restoredReceipt?.Records.Single(row=>row.RequestId==request.RequestId)==status && staleReceipt is {Records.Length:0},
                "A fresh scoped read reconstructs the same receipt, stale sessions cannot read it.");
            using var wrong=await http.PostAsJsonAsync(CloudSendHttp.Prefix+"/",request with {ReaderSessionId=Guid.NewGuid()});
            Require(wrong.StatusCode==HttpStatusCode.Forbidden,"A stale account session cannot submit.");
            var wake=gateway.NextWake()!.Value.Wake;
            object Ids(CloudSendWake w)=>new {session_id=w.SessionId,operation_id=w.OperationId,request_id=w.RequestId};
            var pending=await Call(combined,"tools/call",new {name="get_pending_cloud_send",arguments=Ids(wake)});
            Require(pending.TryGetProperty("result",out var result),"Scoped worker can fetch exact pending operation.");
            var operation=result.GetProperty("structuredContent").GetProperty("operation");
            // Inspect the actual text payload too: the official MCP adapter
            // reads Web-camelcase JSON from a text content block.
            var encoded=JsonDocument.Parse(result.GetProperty("content")[0].GetProperty("text").GetString()!);
            using(encoded)
            {
                var wire=encoded.RootElement.GetProperty("operation");
                Require(wire.GetProperty("phase").GetString()=="prepare" &&
                    wire.GetProperty("intent").GetProperty("text").GetString()==request.Text,"Worker wire exact text.");
            }
            var target=operation.GetProperty("Intent").GetProperty("Target");
            // JsonSerializer.SerializeToElement uses default (PascalCase) for
            // structuredContent in this direct test, while real wire is Web.
            var targetWire=JsonSerializer.SerializeToElement(target.Deserialize<CloudSendTarget>()!,
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
            var binding=operation.GetProperty("GrantBinding").GetString();
            var boundary=JsonSerializer.SerializeToElement(Boundary,new JsonSerializerOptions(JsonSerializerDefaults.Web));
            var prep=await Call(combined,"tools/call",new {name="complete_cloud_send_boundary",arguments=new {
                session_id=wake.SessionId,operation_id=wake.OperationId,request_id=wake.RequestId,
                target=targetWire,grant_binding=binding,boundary}});
            Require(prep.TryGetProperty("result",out _),"Separate worker completes boundary.");
            var send=gateway.NextWake()!.Value.Wake;
            object ClaimArgs()=>new {session_id=send.SessionId,operation_id=send.OperationId,request_id=send.RequestId,
                target=targetWire,grant_binding=binding};
            var rejected=await Call(normal,"tools/call",new {name="claim_cloud_send",arguments=ClaimArgs()});
            Require(rejected.TryGetProperty("error",out _),"Ordinary MCP cannot claim.");
            var first=await Call(combined,"tools/call",new {name="claim_cloud_send",arguments=ClaimArgs()});
            var second=await Call(combined,"tools/call",new {name="claim_cloud_send",arguments=ClaimArgs()});
            Require(first.GetProperty("result").GetProperty("structuredContent").GetProperty("Claimed").GetBoolean() &&
                !second.GetProperty("result").GetProperty("structuredContent").GetProperty("Claimed").GetBoolean(),
                "Only first sender claim may trigger official provider.");
            var consumed=gateway.Pending(send.SessionId,send.OperationId,send.RequestId);
            var stopAfterClaim=await Call(combined,"tools/call",new {name="stop_unclaimed_cloud_send",arguments=new {
                session_id=send.SessionId,operation_id=send.OperationId,request_id=send.RequestId,
                target=targetWire,grant_binding=binding,intent=JsonSerializer.SerializeToElement(consumed.Intent,json),
                reason="provider_unavailable"}});
            Require(stopAfterClaim.TryGetProperty("error",out _) &&
                store.GetCloudSend(request.RequestId,consumed.Intent.Target,consumed.GrantBinding).Delivery==CloudSendDelivery.Started,
                "A consumed claim cannot be reported as definitely not sent, even before its receipt.");
            var finished=await Call(combined,"tools/call",new {name="finish_cloud_send",arguments=new {
                session_id=send.SessionId,operation_id=send.OperationId,request_id=send.RequestId,
                target=targetWire,grant_binding=binding,delivery="accepted",accepted_conversation_id="external"}});
            Require(finished.TryGetProperty("result",out _),"Exact target receipt recorded.");
            var after=await http.GetFromJsonAsync<CloudSendThreadView>(
                CloudSendHttp.Prefix+"/?readerSessionId="+session+"&threadId="+thread.ThreadId);
            Require(after is not null && after.Records.Single(row=>row.RequestId==request.RequestId).Delivery==CloudSendDelivery.Accepted &&
                after.Records.Single(row=>row.RequestId==request.RequestId).Correlation==CloudSendCorrelation.Unknown,
                "Receipt acceptance is not a final answer.");
            var awaitSummary=await http.GetFromJsonAsync<CloudSendQueueSummary>(
                CloudSendHttp.Prefix+"/summary?readerSessionId="+session);
            var staleSummary=await http.GetFromJsonAsync<CloudSendQueueSummary>(
                CloudSendHttp.Prefix+"/summary?readerSessionId="+Guid.NewGuid());
            Require(awaitSummary is {QueuedCount:0,AwaitingReplyCount:1} && staleSummary==CloudSendQueueSummary.Empty,
                "Shared waiting count changes only on accepted receipt and stale scope exposes no counts.");
            var created=status!.CreatedAt!.Value;
            var later=created.AddSeconds(1);
            var earlier=created.AddSeconds(-1);
            store.ApplyCloudHistory(thread.Metadata.Identity,
                [new("prior-user","user",request.Text,earlier,earlier,1,true,false)]);
            var stillLocal=await http.GetFromJsonAsync<CloudSendThreadView>(
                CloudSendHttp.Prefix+"/?readerSessionId="+session+"&threadId="+thread.ThreadId);
            Require(stillLocal?.Records.Single(row=>row.RequestId==request.RequestId).LocalInputText==request.Text,
                "An earlier equal user body cannot suppress the local receipt.");
            store.ApplyCloudHistory(thread.Metadata.Identity,
                [new("new-user","user",request.Text,later,later,2,true,false)]);
            var synchronized=await http.GetFromJsonAsync<CloudSendThreadView>(
                CloudSendHttp.Prefix+"/?readerSessionId="+session+"&threadId="+thread.ThreadId);
            Require(synchronized?.Records.Single(row=>row.RequestId==request.RequestId) is {LocalInputText:null,
                Delivery:CloudSendDelivery.Accepted,Correlation:CloudSendCorrelation.Unknown},
                "Durable actual history suppresses only the provisional body, never resolves delivery/correlation.");
            Require(store.GetSubscription() is null && store.ReadMessages().Messages.Count==0,
                "Independent sender neither registers normal subscription nor writes Dot history.");
        }
        finally{await app.StopAsync();}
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
