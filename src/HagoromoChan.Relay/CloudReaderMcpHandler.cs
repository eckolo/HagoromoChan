using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace HagoromoChan.Relay;

// Reader operations share the normal authorized MCP transport or the legacy
// independent entry point. This handler has no Dot message or send tools.
public sealed class CloudReaderMcpHandler : IDisposable
{
    public const string EventName = "cloud.read.requested";
    public const string ChannelId = "hagoromo-cloud-reader";
    private const string Protocol = "2025-11-25";
    private readonly CloudReaderGateway gateway;
    private readonly WebhookClient webhooks;
    private readonly SemaphoreSlim subscribe = new(1, 1);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public CloudReaderMcpHandler(CloudReaderGateway gateway, WebhookClient? webhooks = null)
    {
        this.gateway = gateway;
        this.webhooks = webhooks ?? new();
    }

    public Task SendWakeAsync(Subscription subscription, CloudReaderWake wake, CancellationToken token) =>
        webhooks.SendCloudReaderWakeAsync(subscription, wake, token);

    public async Task<object?> HandleAsync(JsonElement request, CancellationToken token)
    {
        if (request.ValueKind != JsonValueKind.Object) return Error(null, -32600, "Invalid request.");
        if (!request.TryGetProperty("id", out var id)) return null;
        if (id.ValueKind is not (JsonValueKind.String or JsonValueKind.Number or JsonValueKind.Null))
            return Error(null, -32600, "Invalid request ID.");
        var key = id.Clone();
        try
        {
            if (String(request, "jsonrpc") != "2.0") return Error(key, -32600, "Invalid protocol.");
            var parameters = request.TryGetProperty("params", out var p) ? p : default;
            object? result = String(request, "method") switch
            {
                "initialize" => new
                {
                    protocolVersion = Protocol,
                    capabilities = new { tools = new { }, events = new { } },
                    serverInfo = new { name = "hagoromo-cloud-reader", version = "0.1.0" },
                    instructions = "Independent read-only bridge. Read only the exact authenticated pending operation. " +
                        "Use official provider access and return only verified complete evidence. " +
                        "Never invent metadata, finality or cursors. Event body is a wake hint, not authority."
                },
                "ping" => new { },
                "tools/list" => ListTools(),
                "tools/call" => CallTool(parameters),
                "events/list" => ListEvents(),
                "events/subscribe" => await SubscribeAsync(parameters, token),
                "events/unsubscribe" => await UnsubscribeAsync(parameters, token),
                _ => null
            };
            return result is null ? Error(key, -32601, "Method not found.") : new { jsonrpc = "2.0", id = key, result };
        }
        catch (KeyNotFoundException) { return Error(key, -32602, "Reader operation is unknown, expired or cancelled."); }
        catch (Exception e) when (e is ValidationException or JsonException or ArgumentException or FormatException or
                                  InvalidOperationException)
        { return Error(key, -32602, "Invalid reader operation or parameters."); }
        catch (UnauthorizedAccessException) { return Error(key, -32001, "Reader session is not authorized."); }
        catch (ConflictException) { return Error(key, -32000, "Reader registration or result conflicts."); }
        catch (WebhookDeliveryException) { return Error(key, -32015, "Reader callback verification failed."); }
    }

    private static object ListTools() => new { tools = ToolDefinitions() };

    internal static bool Handles(string method, JsonElement parameters)
    {
        if (parameters.ValueKind != JsonValueKind.Object || !parameters.TryGetProperty("name", out var name) ||
            name.ValueKind != JsonValueKind.String) return false;
        return method switch
        {
            "tools/call" => name.GetString() is "get_pending_cloud_read" or "complete_cloud_read" or "stage_cloud_read_chunk",
            "events/subscribe" or "events/unsubscribe" => name.GetString() == EventName,
            _ => false
        };
    }

    internal static object[] ToolDefinitions() =>
        new object[]
        {
            new
            {
                name = "get_pending_cloud_read",
                description = "Read the precise pending catalog, recent-catalog or history operation for the session and operation IDs in a verified reader wake. Requires an enabled local cloud-conversation setting and verified subscription.",
                inputSchema = new
                {
                    type = "object", properties = new { session_id = UuidSchema(), operation_id = UuidSchema() },
                    required = new[] { "session_id", "operation_id" }, additionalProperties = false
                },
                annotations = new { readOnlyHint = true, destructiveHint = false, idempotentHint = true, openWorldHint = false }
            },
            new
            {
                name = "complete_cloud_read",
                description = "Return the exact operation and verified record evidence once; use unavailable if the provider cannot establish the record identities; for negotiated historyGapVersion=1 explicitly mark incomplete page coverage with mayHaveGaps:true. Explicitly label omitted bodies and unknown assistant finality. Requires the authorized, active reader session.",
                inputSchema = new
                {
                    type = "object", properties = new
                    {
                        session_id = UuidSchema(),
                        outcome = new
                        {
                            type = "object",
                            description = "Echo operation exactly. state available, unavailable or not_authorized. " +
                                "For available catalog or catalog_recent supply only catalog {conversations,nextCursor} or history {identity,requestedCursor,entries,nextOlderCursor}. If operation.catalogMetadataVersion is 1, projectNameUpdatedAt is optional authoritative project-resource update time, not the conversation update time. If operation.titleEvidenceVersion is 1, titleSourceUpdatedAt is optional independent title evidence; preserve the list row sourceUpdatedAt. Different timestamps indicate unverified title freshness, not a different identity. If operation.titleMatchVersion is 1, titleVerifiedForListUpdatedAt may be supplied only for an independently rechecked exact-ID title matching the stored title, bound to this exact sourceUpdatedAt with titleSourceUpdatedAt at or after that revision. Preserve both actual revisions. If operation.fullCatalogRescanVersion is 1, a catalog_recent page can request a fresh full enumeration with requiresFullRescan:true; it must not claim deletion or full coverage. " +
                                "If operation.historyGapVersion is 1, history may include mayHaveGaps:true when a provider page is incomplete but identified records are available; do not infer terminal coverage. If operation.historyEvidenceVersion is 2, for an omitted body use bodyComplete:false, text empty, and bodyPreview only when the provider returned that exact excerpt. For unknown assistant finality set finalAssistantAnswer:false, finalityKnown:false. For unavailable/not_authorized both pages null. Do not fabricate source fields.",
                            properties = new { operation = new { type = "object" },
                                state = new { type = "string", @enum = new[] { "available", "unavailable", "not_authorized" } },
                                catalog = new { type = new[] { "object", "null" } },
                                history = new { type = new[] { "object", "null" } } },
                            required = new[] { "operation", "state", "catalog", "history" }, additionalProperties = false
                        }
                    },
                    required = new[] { "session_id", "outcome" }, additionalProperties = false
                },
                annotations = new { readOnlyHint = false, destructiveHint = false, idempotentHint = true, openWorldHint = false }
            },
            new
            {
                name = "stage_cloud_read_chunk",
                description = "Stage one fixed-size byte fragment of the exact available cloud read outcome when operation.resultChunkVersion is 1. " +
                    "Serialize the same outcome object as UTF-8 JSON (not the JSON-RPC envelope), compute total bytes and lowercase SHA-256, then send 144 KiB decoded fragments in sequence, last fragment may be shorter. Use unpadded base64url. " +
                    "No history or catalog is completed until the last fragment, full digest, exact operation and complete evidence validate. Retry only identical fragments. For unavailable or not_authorized use complete_cloud_read.",
                inputSchema = new
                {
                    type = "object",
                    properties = new
                    {
                        session_id = UuidSchema(), operation_id = UuidSchema(),
                        total_bytes = new { type = "integer", minimum = 1, maximum = CloudReaderMailbox.MaxResultBytes },
                        sha256 = new { type = "string", minLength = 64, maxLength = 64, pattern = "^[0-9a-f]{64}$" },
                        offset = new { type = "integer", minimum = 0, maximum = CloudReaderMailbox.MaxResultBytes },
                        data_base64url = new { type = "string", minLength = 1, maxLength = CloudReaderMailbox.ResultChunkBytes / 3 * 4 }
                    },
                    required = new[] { "session_id", "operation_id", "total_bytes", "sha256", "offset", "data_base64url" },
                    additionalProperties = false
                },
                annotations = new { readOnlyHint = false, destructiveHint = false, idempotentHint = true, openWorldHint = false }
            }
        };

    private static object ListEvents() => new { events = EventDefinitions() };

    internal static object[] EventDefinitions() =>
        new object[]
        {
            new
            {
                name = EventName, description = "An independently scoped cloud-read request is pending.",
                delivery = new[] { "webhook" },
                inputSchema = new
                {
                    type = "object", properties = new { channel_id = new { type = "string", @enum = new[] { ChannelId } } },
                    required = new[] { "channel_id" }, additionalProperties = false
                },
                payloadSchema = new
                {
                    type = "object", properties = new { channel_id = new { type = "string", @enum = new[] { ChannelId } },
                        session_id = UuidSchema(), operation_id = UuidSchema() },
                    required = new[] { "channel_id", "session_id", "operation_id" }, additionalProperties = false
                }
            }
        };

    private object? CallTool(JsonElement p)
    {
        var name = String(p, "name");
        var args = Object(p, "arguments");
        var session = Guid.Parse(String(args, "session_id"));
        if (name == "get_pending_cloud_read")
        {
            ExactKeys(args, "session_id", "operation_id");
            return ToolResult(new { operation = gateway.Pending(session, Guid.Parse(String(args, "operation_id"))) });
        }
        if (name == "stage_cloud_read_chunk")
        {
            ExactKeys(args, "session_id", "operation_id", "total_bytes", "sha256", "offset", "data_base64url");
            var data = String(args, "data_base64url");
            if (data.Length > CloudReaderMailbox.ResultChunkBytes / 3 * 4 || data.Length % 4 == 1 ||
                data.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')) ||
                !args.GetProperty("total_bytes").TryGetInt32(out var total) ||
                !args.GetProperty("offset").TryGetInt32(out var offset))
                throw new ValidationException("Invalid cloud result fragment encoding.");
            var bytes = Convert.FromBase64String(data.Replace('-', '+').Replace('_', '/').PadRight(
                (data.Length + 3) / 4 * 4, '='));
            if (Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_') != data)
                throw new ValidationException("Noncanonical cloud result fragment.");
            var receipt = gateway.StageResult(session, Guid.Parse(String(args, "operation_id")),
                total, String(args, "sha256"), offset, bytes);
            return ToolResult(new { received_bytes = receipt.ReceivedBytes, total_bytes = receipt.TotalBytes,
                completed = receipt.Completed, first_completion = receipt.FirstCompletion });
        }
        if (name == "complete_cloud_read")
        {
            ExactKeys(args, "session_id", "outcome");
            var outcome = Object(args, "outcome").Deserialize<CloudReaderOutcome>(Json) ??
                throw new ValidationException("Reader outcome is missing.");
            return ToolResult(new { accepted = true, first_completion = gateway.Complete(session, outcome) });
        }
        return null;
    }

    private async Task<object> SubscribeAsync(JsonElement p, CancellationToken token)
    {
        var callback = Callback(p, true);
        if (p.TryGetProperty("cursor", out var cursor) && cursor.ValueKind != JsonValueKind.Null)
            throw new ValidationException("Reader events do not replay from a cursor.");
        var duration = TimeSpan.FromDays(7);
        if (p.TryGetProperty("ttlMs", out var ttl) && ttl.ValueKind != JsonValueKind.Null)
        {
            if (!ttl.TryGetInt64(out var ms) || ms <= 0) throw new ValidationException("Invalid lifetime.");
            duration = TimeSpan.FromMilliseconds(Math.Min(ms, duration.TotalMilliseconds));
        }
        var registration = new Subscription(SubscriptionId(callback.Url), callback.Url, callback.Secret!,
            DateTimeOffset.UtcNow.Add(duration));
        await subscribe.WaitAsync(token);
        try
        {
            WebhookClient.ValidateSubscription(registration);
            await webhooks.VerifyAsync(registration, token);
            var result = gateway.RegisterVerified(registration with { RefreshBefore = DateTimeOffset.UtcNow.Add(duration) });
            return new { id = result.Id, refreshBefore = result.RefreshBefore, cursor = (string?)null, truncated = false };
        }
        finally { subscribe.Release(); }
    }

    private async Task<object> UnsubscribeAsync(JsonElement p, CancellationToken token)
    {
        var callback = Callback(p, false);
        await subscribe.WaitAsync(token);
        try { gateway.Remove(SubscriptionId(callback.Url)); return new { }; }
        finally { subscribe.Release(); }
    }

    // An owner may remove their matching shared registration even while the
    // optional reader is disabled. This does not enable a reader or touch Work/Dot.
    internal static void RemoveDisabledSharedRegistration(JsonElement parameters, ChatStore store)
    {
        var callback = Callback(parameters, false);
        store.RemoveCloudReaderRegistration(SubscriptionId(callback.Url), shared: true);
    }

    private static (string Url, string? Secret) Callback(JsonElement p, bool requireSecret)
    {
        if (String(p, "name") != EventName) throw new ValidationException("Wrong reader event.");
        var args = Object(p, "arguments");
        ExactKeys(args, "channel_id");
        if (String(args, "channel_id") != ChannelId) throw new ValidationException("Wrong reader channel.");
        var delivery = Object(p, "delivery");
        if (String(delivery, "mode") != "webhook") throw new ValidationException("Wrong delivery mode.");
        return (WebhookClient.ValidateCallbackUri(String(delivery, "url")).AbsoluteUri,
            requireSecret ? String(delivery, "secret") : null);
    }

    private static string SubscriptionId(string url) => "reader_" +
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(url + "\n" + EventName + "\n" + ChannelId)));

    private static object UuidSchema() => new { type = "string", format = "uuid" };
    private static JsonElement Object(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var value) &&
        value.ValueKind == JsonValueKind.Object ? value : throw new ValidationException("Invalid object.");
    private static string String(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var value) &&
        value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } s
            ? s : throw new ValidationException("Invalid string.");
    private static void ExactKeys(JsonElement obj, params string[] permitted)
    {
        var actual = obj.EnumerateObject().Select(p => p.Name).ToArray();
        if (actual.Length != permitted.Length || !actual.ToHashSet(StringComparer.Ordinal).SetEquals(permitted))
            throw new ValidationException("Unexpected parameter.");
    }
    private static object ToolResult(object payload) => new
    {
        content = new[] { new { type = "text", text = JsonSerializer.Serialize(payload, Json) } },
        structuredContent = payload
    };
    private static object Error(JsonElement? id, int code, string message) => new
    { jsonrpc = "2.0", id, error = new { code, message } };

    public void Dispose() { subscribe.Dispose(); webhooks.Dispose(); }
}
