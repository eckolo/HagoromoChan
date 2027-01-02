using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HagoromoChan.Contracts;

namespace HagoromoChan.Relay;

// The regular authenticated MCP endpoint delegates only these exact names.
// The local grant plus a separately challenged subscription are still required.
internal sealed class AssistantContextMcpHandler(AssistantContextExchange exchange, WebhookClient webhooks) : IDisposable
{
    public const string EventName = "assistant.context.requested";
    public const string ChannelId = "hagoromo-assistant-context";
    private const string Read = "get_pending_assistant_context", Write = "complete_assistant_context";
    private readonly SemaphoreSlim subscribe = new(1, 1);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public Task<AssistantContextWake?> RequestAsync(CancellationToken token, Guid? expectedSession = null,bool automatic=false,long? reservationDeadlineMs=null) =>
        exchange.RequestAsync((registration, wake, ct) => webhooks.SendAssistantContextWakeAsync(registration, wake, ct), token, expectedSession,automatic,reservationDeadlineMs);

    public static bool Handles(string method, JsonElement p) =>
        p.ValueKind == JsonValueKind.Object && p.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String &&
        (method == "tools/call" && n.GetString() is Read or Write ||
         method is "events/subscribe" or "events/unsubscribe" && n.GetString() == EventName);

    private static object Uuid() => new { type = "string", format = "uuid" };
    private static object Enum(params string[] allowed) => new { type = "string", @enum = allowed };
    private static object Count() => new { type = new[] { "integer", "null" }, minimum = 0, maximum = AssistantContextCodec.MaxKnownCount };
    private static object Axis() => new { type = new[] { "integer", "null" }, minimum = 0, maximum = 100 };
    private static object Closed(object properties, params string[] required) => new
        { type = "object", properties, required, additionalProperties = false };

    private static object SnapshotSchema() => Closed(new
    {
        schema_version = new { type = "integer", @const = 1 },
        generation = new { type = "integer", minimum = 1 },
        observed_at_utc = new { type = "string", format = "date-time", description = "Observed UTC timestamp, must end in Z." },
        valid_for_seconds = new { type = "integer", minimum = 1, maximum = AssistantContextCodec.MaxValidSeconds },
        coverage = Enum("unknown", "partial", "complete"),
        work = Closed(new
        {
            active_known = Count(), waiting_owner_known = Count(), waiting_external_known = Count(),
            queued_known = Count(), scheduled_known = Count(),
            phase = Enum("unknown", "idle", "design", "research", "implementation", "verification", "communication", "waiting"),
            phase_evidence = Enum("unknown", "self_observed", "provider_verified"),
            recent_outcome = Enum("unknown", "verified_success", "verified_failure", "waiting")
        }, "active_known", "waiting_owner_known", "waiting_external_known", "queued_known", "scheduled_known", "phase", "phase_evidence", "recent_outcome"),
        expression = Closed(new
        {
            origin = Enum("unknown", "persona_estimate"), valence = Axis(), energy = Axis(), focus = Axis(),
            tension = Axis(), engagement = Axis(), curiosity = Axis(), satisfaction = Axis()
        }, "origin", "valence", "energy", "focus", "tension", "engagement", "curiosity", "satisfaction")
    }, "schema_version", "generation", "observed_at_utc", "valid_for_seconds", "coverage", "work", "expression");

    public static object[] ToolDefinitions() =>
    [
        new { name = Read, description = "Read only the exact authorized pending context wake. Do not generate chat messages.",
            inputSchema = Closed(new { session_id = Uuid(), operation_id = Uuid() }, "session_id", "operation_id"),
            annotations = new { readOnlyHint = true, destructiveHint = false, idempotentHint = true, openWorldHint = false } },
        new { name = Write, description = "Complete the matching query with an exact V1 snapshot or unavailable/not_authorized (null snapshot). Return only known counts and explicit partial coverage. Exclude this query from work counts. Expression is a persona estimate, not factual emotion. No task names, personal data, message text or instructions. Retry only exact same arguments.",
            inputSchema = Closed(new { session_id = Uuid(), operation_id = Uuid(),
                state = Enum("available", "unavailable", "not_authorized"),
                snapshot = new { anyOf = new[] { SnapshotSchema(), new { type = "null" } } } },
                "session_id", "operation_id", "state", "snapshot"),
            annotations = new { readOnlyHint = false, destructiveHint = false, idempotentHint = true, openWorldHint = false } }
    ];

    public static object[] EventDefinitions() =>
    [
        new { name = EventName, description = "Independent authorized assistant state query. Wake hint only.",
            delivery = new[] { "webhook" },
            inputSchema = Closed(new { channel_id = Enum(ChannelId) }, "channel_id"),
            payloadSchema = Closed(new { channel_id = Enum(ChannelId), session_id = Uuid(), operation_id = Uuid() },
                "channel_id", "session_id", "operation_id") }
    ];

    public async Task<object> HandleAsync(JsonElement request, CancellationToken token)
    {
        var id = request.GetProperty("id").Clone();
        object Error(int code, string message) => new { jsonrpc = "2.0", id, error = new { code, message } };
        object Result(object result) => new { jsonrpc = "2.0", id, result };
        bool subscribeAttempt=false;
        object InvalidSubscription(string message)
        {
            if(subscribeAttempt)exchange.Diagnostics.Subscription(ContextSubscriptionDiagnostic.Invalid,DateTimeOffset.UtcNow);
            return Error(-32602,message);
        }
        try
        {
            Unique(request);
            var p = request.GetProperty("params");
            Unique(p);
            var method = String(request, "method");
            if(method=="events/subscribe")
            {
                subscribeAttempt=true;
                _=exchange.CurrentGrant();
                exchange.Diagnostics.Subscription(ContextSubscriptionDiagnostic.Attempted,DateTimeOffset.UtcNow);
            }
            if (method == "tools/call")
            {
                var name = String(p, "name");
                var args = p.GetProperty("arguments");
                var session = Id(args, "session_id"); var op = Id(args, "operation_id");
                if (name == Read)
                {
                    Exact(args, "session_id", "operation_id");
                    var found = exchange.Get(session, op);
                    if (found is null) return Error(-32001, "No matching authorized pending query.");
                    return Result(ToolResult(new { session_id = found.SessionId, operation_id = found.OperationId,
                        schema_version = 1, deadline_utc = found.DeadlineUtc }));
                }
                if (name != Write) return Error(-32601, "Unknown context tool.");
                Exact(args, "session_id", "operation_id", "state", "snapshot");
                var state = String(args, "state");
                var value = args.GetProperty("snapshot");
                if (value.ValueKind is not (JsonValueKind.Object or JsonValueKind.Null)) throw new ValidationException("Invalid snapshot.");
                var bytes = value.ValueKind == JsonValueKind.Null ? null : new UTF8Encoding(false, true).GetBytes(value.GetRawText());
                var receipt = exchange.Complete(session, op, state, bytes);
                if (receipt is not (AssistantContextReceipt.Accepted or AssistantContextReceipt.Duplicate))
                    return Error(receipt == AssistantContextReceipt.Unmatched ? -32001 : -32602, "Context result rejected.");
                return Result(ToolResult(new { accepted = true, first_completion = receipt == AssistantContextReceipt.Accepted }));
            }
            if (String(p, "name") != EventName) return InvalidSubscription("Wrong context event.");
            var arguments = p.GetProperty("arguments");
            Exact(arguments, "channel_id");
            if (String(arguments, "channel_id") != ChannelId) return InvalidSubscription("Wrong context channel.");
            var delivery = p.GetProperty("delivery");
            Unique(delivery);
            if (String(delivery, "mode") != "webhook") return InvalidSubscription("Wrong delivery mode.");
            var url = WebhookClient.ValidateCallbackUri(String(delivery, "url")).AbsoluteUri;
            var subscriptionId = "assistant_context_" + Convert.ToHexStringLower(SHA256.HashData(
                Encoding.UTF8.GetBytes(url + "\n" + EventName + "\n" + ChannelId)));
            await subscribe.WaitAsync(token);
            try
            {
                if (method == "events/unsubscribe") { exchange.Remove(subscriptionId); return Result(new { }); }
                if (method != "events/subscribe") return Error(-32601, "Unknown context method.");
                if (exchange.CurrentGrant() is not Guid grant)
                { exchange.Diagnostics.Subscription(ContextSubscriptionDiagnostic.GrantRejected,DateTimeOffset.UtcNow); return Error(-32001, "Context query is disabled."); }
                if (p.TryGetProperty("cursor", out var cursor) && cursor.ValueKind != JsonValueKind.Null)
                    return InvalidSubscription("Context events do not replay.");
                var duration = TimeSpan.FromDays(7);
                if (p.TryGetProperty("ttlMs", out var ttl) && ttl.ValueKind != JsonValueKind.Null)
                {
                    if (!ttl.TryGetInt64(out var ms) || ms <= 0) return InvalidSubscription("Invalid context subscription lifetime.");
                    duration = TimeSpan.FromMilliseconds(Math.Min(ms, duration.TotalMilliseconds));
                }
                var registration = new Subscription(subscriptionId, url, String(delivery, "secret"), DateTimeOffset.UtcNow.Add(duration));
                WebhookClient.ValidateSubscription(registration);
                await webhooks.VerifyAsync(registration, token);
                registration = registration with { RefreshBefore = DateTimeOffset.UtcNow.Add(duration) };
                if (!exchange.RegisterVerified(grant, registration))
                { exchange.Diagnostics.Subscription(ContextSubscriptionDiagnostic.GrantRejected,DateTimeOffset.UtcNow); return Error(-32001, "Authorization changed during verification."); }
                return Result(new { id = registration.Id, refreshBefore = registration.RefreshBefore, cursor = (string?)null, truncated = false });
            }
            finally { subscribe.Release(); }
        }
        catch (WebhookDeliveryException failure)
        {
            if(subscribeAttempt)exchange.Diagnostics.Subscription(ContextSubscriptionDiagnostic.VerificationFailed,DateTimeOffset.UtcNow,failure.StatusCode);
            return Error(-32015, "Context callback verification failed.");
        }
        catch (Exception e) when (e is ValidationException or JsonException or ArgumentException or InvalidOperationException or KeyNotFoundException)
        { return InvalidSubscription("Invalid context parameters."); }
    }

    private static object ToolResult(object value) => new
        { content = new[] { new { type = "text", text = JsonSerializer.Serialize(value, Json) } }, structuredContent = value };
    private static string String(JsonElement p, string key) =>
        p.GetProperty(key).ValueKind == JsonValueKind.String && p.GetProperty(key).GetString() is { Length: > 0 } text
            ? text : throw new ValidationException("Invalid string.");
    private static Guid Id(JsonElement p, string key) =>
        Guid.TryParseExact(String(p, key), "D", out var id) && id != Guid.Empty ? id : throw new ValidationException("Invalid UUID.");
    private static void Unique(JsonElement obj)
    {
        var names = obj.EnumerateObject().Select(p => p.Name).ToArray();
        if (names.Length != names.Distinct(StringComparer.Ordinal).Count())
            throw new ValidationException("Duplicate keys.");
    }
    private static void Exact(JsonElement obj, params string[] keys)
    {
        var names = obj.EnumerateObject().Select(p => p.Name).ToArray();
        if (names.Length != keys.Length || !names.ToHashSet(StringComparer.Ordinal).SetEquals(keys))
            throw new ValidationException("Invalid keys.");
    }
    public void Dispose() { exchange.Disable(); subscribe.Dispose(); webhooks.Dispose(); }
}
