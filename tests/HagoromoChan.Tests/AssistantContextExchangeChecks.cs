using System.Text.Json;
using System.Text;
using System.Security.Cryptography;
using HagoromoChan.Relay;

internal static class AssistantContextExchangeChecks
{
    private static void Check(bool value, string why)
    { if (!value) throw new InvalidOperationException(why); }
    private sealed class Fixture : WebhookClient
    {
        public int Verifications;
        public bool Reject, Unknown, Expired;
        public Action? DuringVerify;
        public List<(Subscription Registration, AssistantContextWake Wake)> Wakes = [];
        public override Task VerifyAsync(Subscription registration, CancellationToken ct)
        {
            Verifications++; DuringVerify?.Invoke();
            return Reject ? Task.FromException(new WebhookDeliveryException("fixture", false)) : Task.CompletedTask;
        }
        internal override Task SendAssistantContextWakeAsync(Subscription registration, AssistantContextWake wake, CancellationToken ct)
        {
            Wakes.Add((registration, wake));
            return Expired ? Task.FromException(new WebhookDeliveryException("callback_expired", false, 410)) :
                Unknown ? Task.FromException(new WebhookDeliveryException("unknown", true)) : Task.CompletedTask;
        }
    }

    public static void ReservationDeadline() => ReservationDeadlineAsync().GetAwaiter().GetResult();
    private static async Task ReservationDeadlineAsync()
    {
        var epoch=DateTimeOffset.UtcNow; long ms=0;
        var grant=Guid.NewGuid();
        var exchange=new AssistantContextExchange(()=>grant,()=> (ms,epoch.AddMilliseconds(ms)));
        var fixture=new Fixture();
        using var handler=new AssistantContextMcpHandler(exchange,fixture);
        var registration=new Subscription("assistant_context_timing","https://example.com/timing",
            "whsec_"+Convert.ToBase64String(new byte[32]),epoch.AddDays(1));
        Check(exchange.RegisterVerified(grant,registration),"timing fixture registration");
        var session=exchange.LocalView().SessionId!.Value;
        ms=120000;
        var wake=await handler.RequestAsync(CancellationToken.None,session,0);
        Check(wake is not null && fixture.Wakes.Count==1 &&
            exchange.Get(session,wake.OperationId)?.DeadlineUtc==epoch.AddMilliseconds(300000),
            "delayed dispatch uses original reservation deadline");
        ms=299999;
        Check(exchange.Get(session,wake!.OperationId) is not null,"pending until exact operation edge");
        ms=300000;
        Check(exchange.Get(session,wake.OperationId) is null,"no dispatch-time renewal");
        Check(await handler.RequestAsync(CancellationToken.None,session,0) is null && fixture.Wakes.Count==1,
              "expired reservation cannot create wake");
        var shortRegistration=registration with {RefreshBefore=epoch.AddMilliseconds(305000)};
        Check(exchange.RegisterVerified(grant,shortRegistration),"short independent authorization registration");
        var shortSession=exchange.LocalView().SessionId!.Value;
        ms=301000;
        var limited=await handler.RequestAsync(CancellationToken.None,shortSession,ms);
        Check(limited is not null && exchange.Get(shortSession,limited.OperationId)?.DeadlineUtc==shortRegistration.RefreshBefore,
              "authorization deadline shortens operation");
        ms=305000;
        Check(exchange.Get(shortSession,limited!.OperationId) is null, "authorization remains fail closed");
    }

    public static void Protocol() => ProtocolAsync().GetAwaiter().GetResult();
    private static async Task ProtocolAsync()
    {
        var epoch = DateTimeOffset.UtcNow;
        long ms = 0;
        DateTimeOffset Utc() => epoch.AddMilliseconds(ms);
        Guid? grant = null;
        var exchange = new AssistantContextExchange(() => grant, () => (ms, Utc()));
        var fixture = new Fixture();
        using var context = new AssistantContextMcpHandler(exchange, fixture);
        using var ordinary = new Fixture();
        using var store = new ChatStore(":memory:");
        var secret = "whsec_" + Convert.ToBase64String(new byte[32]);
        const string url = "https://example.com/context-fixture";
        store.SaveSubscription(new("ordinary", url, secret, epoch.AddDays(1)));
        store.SaveWorkWakeSubscription(new("work", url, secret, epoch.AddDays(1)), epoch);
        var dotBefore = store.GetSubscription();
        var workBefore = store.GetWorkWakeRegistration();
        var message = store.AddUserMessage(new(Guid.NewGuid().ToString("D"), "normal fixture", null));
        var before = JsonSerializer.Serialize(store.GetContext(message.Id));
        var messagesBefore = JsonSerializer.Serialize(store.ReadMessages());
        var statusBefore = store.GetStatus();
        var first = new McpHandler(store, ordinary);
        var handler = new McpHandler(store, ordinary, null, null, assistantContext: context);
        async Task<JsonElement> Call(string method, object args, McpHandler? target = null)
        {
            using var request = JsonDocument.Parse(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1,
                method, @params = args }));
            return JsonSerializer.SerializeToElement(await (target ?? handler).HandleAsync(request.RootElement, CancellationToken.None));
        }
        static bool Ok(JsonElement e) => e.TryGetProperty("result", out _);
        static JsonElement Value(JsonElement e) => e.GetProperty("result").GetProperty("structuredContent");
        static JsonElement[] Definitions(JsonElement e, string key) =>
            e.GetProperty("result").GetProperty(key).EnumerateArray().ToArray();
        object Subscribe(string channel = AssistantContextMcpHandler.ChannelId) => new
            { name = AssistantContextMcpHandler.EventName, arguments = new { channel_id = channel },
              delivery = new { mode = "webhook", url, secret } };
        object Read(AssistantContextWake w) => new { name = "get_pending_assistant_context",
            arguments = new { session_id = w.SessionId, operation_id = w.OperationId } };
        object Write(AssistantContextWake w, object? snap, string state = "available") => new
            { name = "complete_assistant_context", arguments = new { session_id = w.SessionId, operation_id = w.OperationId, state, snapshot = snap } };
        object Snapshot(int generation, int focus = 75) => new
        {
            schema_version = 1, generation, observed_at_utc = Utc().ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'"),
            valid_for_seconds = 180, coverage = "partial",
            work = new { active_known = 1, waiting_owner_known = 0, waiting_external_known = 2,
                queued_known = (int?)null, scheduled_known = (int?)null, phase = "verification",
                phase_evidence = "self_observed", recent_outcome = "unknown" },
            expression = new { origin = "persona_estimate", valence = 60, energy = 45, focus, tension = 25,
                engagement = 50, curiosity = 65, satisfaction = (int?)null }
        };
        var toolsBefore = Definitions(await Call("tools/list", new { }, first), "tools");
        var eventsBefore = Definitions(await Call("events/list", new { }, first), "events");
        var toolsAfter = Definitions(await Call("tools/list", new { }), "tools");
        var eventsAfter = Definitions(await Call("events/list", new { }), "events");
        Check(toolsAfter.Length == toolsBefore.Length + 2 && eventsAfter.Length == eventsBefore.Length + 1 &&
            toolsBefore.Select(x=>x.GetRawText()).SequenceEqual(toolsAfter.Take(toolsBefore.Length).Select(x=>x.GetRawText())) &&
            eventsBefore.Select(x=>x.GetRawText()).SequenceEqual(eventsAfter.Take(eventsBefore.Length).Select(x=>x.GetRawText())), "normal tool/event definitions exactly unchanged");
        Check(toolsAfter[^2].GetProperty("name").GetString() == "get_pending_assistant_context" &&
              toolsAfter[^2].GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean() &&
              toolsAfter[^1].GetProperty("name").GetString() == "complete_assistant_context" &&
              !toolsAfter[^1].GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean() &&
              eventsAfter[^1].GetProperty("name").GetString() == "assistant.context.requested", "exact read/write/event definitions");
        Check(!Ok(await Call("events/subscribe", Subscribe(), first)) &&
              !Ok(await Call("events/subscribe", Subscribe())) && fixture.Verifications == 0 &&
              await context.RequestAsync(CancellationToken.None) is null, "no injection or no grant cannot verify or wake");
        grant = Guid.NewGuid();
        Check(!Ok(await Call("events/subscribe", Subscribe(store.ChannelId))) && fixture.Verifications == 0, "channel isolated");
        fixture.Reject = true;
        Check(!Ok(await Call("events/subscribe", Subscribe())) && fixture.Verifications == 1 &&
              await context.RequestAsync(CancellationToken.None) is null, "failed challenge cannot activate");
        fixture.Reject = false; fixture.DuringVerify = () => grant = Guid.NewGuid();
        Check(!Ok(await Call("events/subscribe", Subscribe())) &&
              await context.RequestAsync(CancellationToken.None) is null, "grant changed during challenge prevents activation");
        fixture.DuringVerify = null;
        Check(Ok(await Call("events/subscribe", Subscribe())), "independent verified registration");
        var wake = await context.RequestAsync(CancellationToken.None) ?? throw new InvalidOperationException("wake absent");
        Check(fixture.Wakes.Count == 1 &&
            fixture.Wakes[0].Registration.Id.StartsWith("assistant_context_") &&
            await context.RequestAsync(CancellationToken.None) is null, "one pending, one dispatch");
        using var body = JsonDocument.Parse(WebhookClient.AssistantContextWakeBody(wake, Utc()));
        var data = body.RootElement.GetProperty("data");
        Check(body.RootElement.GetProperty("name").GetString() == AssistantContextMcpHandler.EventName &&
            data.EnumerateObject().Select(x=>x.Name).Order().SequenceEqual(new[]{"channel_id","operation_id","session_id"}) &&
            data.GetProperty("channel_id").GetString() == AssistantContextMcpHandler.ChannelId &&
            data.GetProperty("operation_id").GetGuid() == wake.OperationId &&
            data.GetProperty("session_id").GetGuid() == wake.SessionId, "actual wake body is IDs only");
        var raw = WebhookClient.AssistantContextWakeBody(wake, Utc());
        var eventId = body.RootElement.GetProperty("eventId").GetString()!;
        var stamp = Utc().ToUnixTimeSeconds();
        var prefix = Encoding.UTF8.GetBytes(eventId + "." + stamp + ".");
        var expectedMac = "v1," + Convert.ToBase64String(HMACSHA256.HashData(new byte[32], prefix.Concat(raw).ToArray()));
        Check(WebhookClient.CreateSignature(secret, eventId, stamp, raw) == expectedMac &&
            WebhookClient.CreateSignature(secret,eventId,stamp,raw.Concat(new byte[]{0}).ToArray()) != expectedMac,
            "existing real signature construction authenticates the new exact wake body");
        Check(!Ok(await Call("tools/call", Read(wake with { SessionId = Guid.NewGuid() }))) &&
              !Ok(await Call("tools/call", Read(wake with { OperationId = Guid.NewGuid() }))) &&
              Value(await Call("tools/call", Read(wake))).GetProperty("operation_id").GetGuid() == wake.OperationId,
              "exact authorized pending read");
        ms = 1000;
        var snap = Snapshot(1);
        Check(!Ok(await Call("tools/call", Write(wake with { OperationId = Guid.NewGuid() }, snap))) &&
            Value(await Call("tools/call",Write(wake,snap))).GetProperty("first_completion").GetBoolean() &&
            exchange.Current()?.Snapshot.Work.ActiveKnown == 1, "response only to matching operation");
        ms = 2000;
        Check(!Value(await Call("tools/call",Write(wake,snap))).GetProperty("first_completion").GetBoolean() &&
              exchange.Current()?.ExpiresAtMs == 181000, "duplicate does not refresh lease");
        var second = (await context.RequestAsync(CancellationToken.None))!;
        Check(!Ok(await Call("tools/call",Write(wake,Snapshot(2)))) && exchange.Current() is not null, "old reply cannot clear newer pending");
        Check(Ok(await Call("tools/call",Write(second,null,"unavailable"))) && exchange.Current() is null, "unavailable invalidates but leaves generation floor");
        var third = (await context.RequestAsync(CancellationToken.None))!;
        Check(!Ok(await Call("tools/call",Write(third,Snapshot(1)))) && exchange.Current() is null, "generation floor retained");
        fixture.Unknown = true;
        var fourth = (await context.RequestAsync(CancellationToken.None))!;
        Check(await context.RequestAsync(CancellationToken.None) is null && fixture.Wakes.Count == 4 &&
            Ok(await Call("tools/call",Read(fourth))), "unknown delivery remains observable, not repeated");
        ms += HagoromoChan.Contracts.AssistantContextCache.ReplyWindowMs;
        Check(!Ok(await Call("tools/call",Write(fourth,Snapshot(3)))) &&
            !Ok(await Call("tools/call",Read(fourth))) && exchange.Current() is null, "deadline rejects late result");
        fixture.Unknown = false;
        var fifth = (await context.RequestAsync(CancellationToken.None))!;
        grant = null;
        Check(!Ok(await Call("tools/call",Write(fifth,Snapshot(3)))) &&
            await context.RequestAsync(CancellationToken.None) is null && exchange.Current() is null, "revocation fail closed");
        grant = Guid.NewGuid();
        Check(Ok(await Call("events/subscribe",Subscribe())), "fresh grant reverified");
        var sixth = (await context.RequestAsync(CancellationToken.None))!;
        Check(sixth.SessionId != fifth.SessionId && !Ok(await Call("tools/call",Read(fifth))) &&
              Ok(await Call("tools/call",Write(sixth,null,"not_authorized"))) &&
              await context.RequestAsync(CancellationToken.None) is null, "new session and explicit denial stop");
        Check(!Ok(await Call("events/subscribe",Subscribe())), "denial requires a new local activation epoch, not remote re-subscribe");
        grant = Guid.NewGuid();
        Check(Ok(await Call("events/subscribe",Subscribe())), "new authorization epoch after denial");
        var seventh = (await context.RequestAsync(CancellationToken.None))!;
        var sevenSnapshot = Snapshot(1);
        Check(Ok(await Call("tools/call",Write(seventh,sevenSnapshot))) && exchange.Current() is not null,
              "valid snapshot in new epoch");
        Check(!Ok(await Call("tools/call",Write(seventh,Snapshot(1,76)))) && exchange.Current() is null,
              "conflicting duplicate fails closed");
        var eighth = (await context.RequestAsync(CancellationToken.None))!;
        Check(Ok(await Call("tools/call",Write(eighth,Snapshot(2)))) && exchange.Current() is not null,
              "fresh generation after conflict");
        var ninth = (await context.RequestAsync(CancellationToken.None))!;
        ms += HagoromoChan.Contracts.AssistantContextCache.ReplyWindowMs;
        Check(exchange.Current() is null && !Ok(await Call("tools/call",Read(ninth))), "timeout clears previously valid context");
        var tenth = (await context.RequestAsync(CancellationToken.None))!;
        var unsub = new { name = AssistantContextMcpHandler.EventName,
            arguments = new { channel_id = AssistantContextMcpHandler.ChannelId }, delivery = new { mode = "webhook", url } };
        Check(Ok(await Call("events/unsubscribe",unsub)) &&
            !Ok(await Call("tools/call",Read(tenth))) && await context.RequestAsync(CancellationToken.None) is null,
            "unsubscription invalidates outstanding wake without touching other subscriptions");
        Check(Ok(await Call("events/subscribe",Subscribe())), "new verified registration after unsubscribe");
        fixture.Expired = true;
        var eleventh = (await context.RequestAsync(CancellationToken.None))!;
        Check(!Ok(await Call("tools/call",Read(eleventh))) && await context.RequestAsync(CancellationToken.None) is null,
            "confirmed expired callback closes session rather than dispatching again");
        Check(store.GetSubscription()==dotBefore && store.GetWorkWakeRegistration()==workBefore &&
            JsonSerializer.Serialize(store.GetContext(message.Id))==before &&
            JsonSerializer.Serialize(store.ReadMessages()) == messagesBefore && store.GetStatus() == statusBefore && ordinary.Wakes.Count==0,
            "ordinary conversations and subscription state unaffected");
    }
}
