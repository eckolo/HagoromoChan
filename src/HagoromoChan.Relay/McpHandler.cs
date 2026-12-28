using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HagoromoChan.Contracts;
using Microsoft.Extensions.Logging;

namespace HagoromoChan.Relay;

public sealed class McpHandler
{
    public WorkRetrieval WorkPull { get; }
    private readonly ChatStore store;
    private readonly WebhookClient webhooks;
    private readonly ILogger<McpHandler>? logger;
    private readonly AttachmentPreparation? attachmentPreparation;
    private readonly CloudReaderMcpHandler? cloudReader;
    private readonly Func<bool>? cloudReaderEnabled;
    private readonly CloudSendMcpHandler? cloudSender;
    private readonly Func<bool>? cloudSenderEnabled;
    private bool SharedCloudReaderEnabled => cloudReader is not null && cloudReaderEnabled?.Invoke() == true;

    public McpHandler(ChatStore store, WebhookClient webhooks, ILogger<McpHandler>? logger = null)
        : this(store, webhooks, logger, null) { }

    internal McpHandler(ChatStore store, WebhookClient webhooks, ILogger<McpHandler>? logger,
        AttachmentPreparation? attachmentPreparation, CloudReaderMcpHandler? cloudReader = null,
        Func<bool>? cloudReaderEnabled = null, CloudSendMcpHandler? cloudSender = null,
        Func<bool>? cloudSenderEnabled = null)
    {
        this.store = store;
        WorkPull = new(store);
        this.webhooks = webhooks;
        this.logger = logger;
        this.attachmentPreparation = attachmentPreparation;
        this.cloudReader = cloudReader;
        this.cloudReaderEnabled = cloudReaderEnabled;
        this.cloudSender = cloudSender;
        this.cloudSenderEnabled = cloudSenderEnabled;
    }

    public const string EventName = "message.created";
    public const string SupportedChannel = "hagoromo-mini";
    public const string WorkWakeEvent = "work.retrieval.requested";
    public const string WorkWakeChannel = "hagoromo-work-retrieval";
    internal WorkWakeRegistration? WorkWakeSubscription => store.GetWorkWakeRegistration();
    private const string LatestProtocol = "2025-11-25";
    private static readonly TimeSpan SubscriptionLifetime = TimeSpan.FromDays(7);
    private readonly SemaphoreSlim subscriptionGate = new(1, 1);
    private long subscriptionAttempt;

    public async Task<object?> HandleAsync(JsonElement request, CancellationToken cancellationToken)
    {
        if (request.ValueKind != JsonValueKind.Object)
            return Error(null, -32600, "A JSON-RPC request object is required.");

        // JSON-RPC notifications have no response, including malformed notifications.
        if (!request.TryGetProperty("id", out var id))
            return null;
        if (id.ValueKind is not (JsonValueKind.String or JsonValueKind.Number or JsonValueKind.Null))
            return Error(null, -32600, "Invalid JSON-RPC request identifier.");
        if (!request.TryGetProperty("jsonrpc", out var version) ||
            version.ValueKind != JsonValueKind.String || version.GetString() != "2.0" ||
            !request.TryGetProperty("method", out var method) || method.ValueKind != JsonValueKind.String)
        {
            return Error(id.Clone(), -32600, "Invalid JSON-RPC request.");
        }

        long? attempt = method.GetString() == "events/subscribe"
            ? Interlocked.Increment(ref subscriptionAttempt) : null;
        LogSubscription(attempt, "received");
        try
        {
            var parameters = request.TryGetProperty("params", out var supplied) ? supplied : default;
            if (parameters.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Object))
                throw InvalidParams("Parameters must be an object.");

            // Dispatch only the exact names in the explicit shared opt-in.
            // Normal/Work events and their storage are never delegated.
            if (CloudSendMcpHandler.Handles(method.GetString()!, parameters))
            {
                if (cloudSender is null || cloudSenderEnabled?.Invoke() != true)
                    return Error(id.Clone(), -32001, "Cloud send is not enabled for this connection.");
                return await cloudSender.HandleAsync(request, cancellationToken);
            }
            if (CloudReaderMcpHandler.Handles(method.GetString()!, parameters))
            {
                if (!SharedCloudReaderEnabled)
                {
                    if (method.GetString() == "events/unsubscribe")
                    {
                        try { CloudReaderMcpHandler.RemoveDisabledSharedRegistration(parameters, store); }
                        catch (WebhookDeliveryException) { throw InvalidParams("Invalid reader callback."); }
                        return new { jsonrpc = "2.0", id = id.Clone(), result = new { } };
                    }
                    return Error(id.Clone(), -32001, "Cloud reader is not enabled for this connection.");
                }
                return await cloudReader!.HandleAsync(request, cancellationToken);
            }
            object result = method.GetString() switch
            {
                "initialize" => Initialize(parameters),
                "ping" => new { },
                "tools/list" => ListTools(parameters),
                "tools/call" => CallTool(parameters),
                "events/list" => ListEvents(parameters),
                "events/subscribe" => await SubscribeAsync(parameters, attempt, cancellationToken),
                "events/unsubscribe" => await UnsubscribeAsync(parameters, cancellationToken),
                _ => throw new RpcException(-32601, "Method not found.")
            };
            return new { jsonrpc = "2.0", id = id.Clone(), result };
        }
        catch (RpcException exception)
        {
            LogSubscription(attempt, "rpc-error", exception.Code);
            return Error(id.Clone(), exception.Code, exception.Message, exception.Reason);
        }
        catch (ValidationException)
        {
            LogSubscription(attempt, "validation-error", -32602);
            return Error(id.Clone(), -32602, "The supplied parameters are invalid.");
        }
        catch (ConflictException)
        {
            LogSubscription(attempt, "pending-conflict", -32000);
            return Error(id.Clone(), -32000, "The subscription conflicts with pending requests.");
        }
        catch (KeyNotFoundException)
        {
            LogSubscription(attempt, "not-found", -32602);
            return Error(id.Clone(), -32602, "The requested record was not found.");
        }
        catch (Exception) when (attempt.HasValue)
        {
            LogSubscription(attempt, cancellationToken.IsCancellationRequested ? "cancelled" : "failed");
            throw;
        }
    }

    // Do not put request IDs, callback URLs, tokens, message text or exception details in this log.
    private void LogSubscription(long? attempt, string phase, int? rpcCode = null)
    {
        if (attempt is long number)
            logger?.LogInformation("MCP events/subscribe {Phase} attempt={Attempt} utc={Utc:O} rpcCode={RpcCode}",
                phase, number, DateTimeOffset.UtcNow, rpcCode);
    }

    private object Initialize(JsonElement parameters)
    {
        var requested = RequiredString(parameters, "protocolVersion");
        var protocol = requested is "2025-03-26" or "2025-06-18" or LatestProtocol
            ? requested : LatestProtocol;
        return new
        {
            protocolVersion = protocol,
            capabilities = new { tools = new { }, events = new { } },
            serverInfo = new { name = "hagoromo-chan", version = "0.1.0" },
            instructions = "This plugin receives requests from the owner's HagoromoChan desktop app. " +
                "Use get_context to read a request and its preceding app conversation. " +
                "Use reply with the matching request_id to deliver the final answer to the app. " +
                "For a standalone message with no desktop request, use send_message only within the owner's authorized task and plugin permissions. " +
                "Never use it instead of reply for a request, and retry with the same message_id and exact text. " +
                "For an explicitly selected answer from a registered cloud Chat or Work, use import_cloud_answer. " +
                "Do not import automatically or treat an imported answer as a Dot reply." +
                " Cloud reader operations require local authorization and a verified reader subscription; only process the exact cloud.read.requested event using the dedicated reader tools. Never use reply/send_message for reader results." +
                " Cloud send operations require a separate verified sender registration and an exact pending owner input. A wake is not permission. Invoke the official selected provider send only once after the exact durable claim succeeds; report uncertainty and never re-send."
        };
    }

    private object ListTools(JsonElement parameters)
    {
        ValidateCursor(parameters);
        var tools = new List<object>
        {
                new
                {
                    name = "get_context",
                    description = "Read a desktop request and up to twelve messages ending at that request. " +
                        "Use this to recover full text when event context is abbreviated and to resolve follow-up questions.",
                    inputSchema = new
                    {
                        type = "object",
                        properties = new { request_id = new { type = "string", description = "The request_id from message.created." } },
                        required = new[] { "request_id" },
                        additionalProperties = false
                    },
                    annotations = new { readOnlyHint = true, destructiveHint = false, idempotentHint = true, openWorldHint = false }
                },
                new
                {
                    name = "reply",
                    description = "Deliver the final answer to the owner's desktop request. " +
                        "Use the same request_id. Repeating the same answer is safe. A different second final answer is rejected.",
                    inputSchema = DescribeSendSchema(true),
                    annotations = new { readOnlyHint = false, destructiveHint = false, idempotentHint = true, openWorldHint = false }
                },
                new
                {
                    name = "send_message",
                    description = "Append a standalone message to the owner's HagoromoChan desktop conversation, " +
                        "not a reply to a desktop request. Use for an authorized proactive update or explicit request to notify the desktop. " +
                        "Generate one nonzero UUID in standard hyphenated form for each intended message and reuse the same ID and exact text on retry. " +
                        "Success means stored by the relay, not read by the owner. Do not duplicate a final reply with this tool.",
                    inputSchema = DescribeSendSchema(false),
                    annotations = new { readOnlyHint = false, destructiveHint = false, idempotentHint = true, openWorldHint = false }
                },
                new
                {
                    name = "move_message_to_thread",
                    description = "Move exactly one stored message to an existing thread only on the owner's explicit request. " +
                        "User messages can be moved before or after their final reply. Supply exact IDs; ask if either ID is ambiguous. " +
                        "This changes only thread membership; it does not send, copy, delete, mark read, or complete a request. " +
                        "Reuse the same nonzero operation UUID and arguments after an uncertain result.",
                    inputSchema = new
                    {
                        type = "object",
                        properties = new
                        {
                            channel_id = new { type = "string", @enum = new[] { store.ChannelId } },
                            operation_id = new { type = "string", format = "uuid" },
                            message_id = new { type = "string", minLength = 1, maxLength = 80 },
                            thread_id = new { type = "string", format = "uuid" }
                        },
                        required = new[] { "channel_id", "operation_id", "message_id", "thread_id" },
                        additionalProperties = false
                    },
                    annotations = new { readOnlyHint = false, destructiveHint = true, idempotentHint = true, openWorldHint = false }
                }
        };
        if (store.BodyRetrievalEnabled) tools.Add(DescribeBodyTool());
        if (store.AttachmentDeliveryEnabled) tools.Add(DescribeAttachmentTool());
        if (CanStageIncoming) tools.Add(DescribeAttachmentWriteTool());
        tools.Add(new
        {
            name = "import_cloud_answer",
            description = "Store one answer explicitly selected by the owner in its originating cloud Chat or Work. " +
                "Use the source_id issued by this app when the same conversation was registered. " +
                "Use a new UUID for each intentional forwarding, and reuse its ID, source and exact text on retry. " +
                "Do not use as spontaneous forwarding or as a Dot reply. This does not read or send to ChatGPT.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    source_id = new { type = "string", description = "Registration ID supplied by the owner for the originating conversation." },
                    import_id = new { type = "string", description = "Unique UUID in D format for this forwarding." },
                    text = new { type = "string", minLength = 1, maxLength = 32768, description = "The selected answer, verbatim." }
                },
                required = new[] { "source_id", "import_id", "text" },
                additionalProperties = false
            },
            annotations = new { readOnlyHint = false, destructiveHint = false, idempotentHint = true, openWorldHint = false }
        });
        tools.Add(new
        {
            name = "get_pending_work_retrieval",
            description = "Read an explicit SSP Work request. Triggered workers must pass the exact wake operation_id. Only authorized Work readers may call.",
            inputSchema = new
            {
                type = "object",
                properties = new { operation_id = new { type = "string" } },
                additionalProperties = false
            },
            annotations = new { readOnlyHint = true, destructiveHint = false, idempotentHint = true, openWorldHint = false }
        });
        tools.Add(new
        {
            name = "complete_work_retrieval",
            description = "Resolve an explicit Windows SSP request. For available, supply the requested completed assistant answer's original ID and exact complete body (the selected ID, when supplied) from the authorized matching Work transcript. Do not summarize, infer, copy a user prompt, or post to that Work.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    operation_id = new { type = "string" }, source_id = new { type = "string" },
                    conversation_id = new { type = "string" },
                    state = new { type = "string", @enum = new[] { "available", "unavailable", "not_authorized", "not_found" } },
                    message_id = new { type = "string" }, text = new { type = "string", maxLength = 32768 }
                },
                required = new[] { "operation_id", "source_id", "conversation_id", "state" }, additionalProperties = false
            },
            annotations = new { readOnlyHint = false, destructiveHint = false, idempotentHint = true, openWorldHint = false }
        });
        tools.Add(new
        {
            name = "complete_work_discovery",
            description = "Return up to 25 authorized cloud Work choices for an explicit SSP discovery request. Include only verified case-sensitive opaque Work conversation IDs and independently verified titles, never ordinary Chat; return an empty list when no authorized Work is available.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    operation_id = new { type = "string" },
                    choices = new
                    {
                        type = "array", maxItems = 25,
                        items = new
                        {
                            type = "object",
                            properties = new { conversation_id = new { type = "string" }, title = new { type = "string", maxLength = 200 } },
                            required = new[] { "conversation_id", "title" }, additionalProperties = false
                        }
                    }
                },
                required = new[] { "operation_id", "choices" }, additionalProperties = false
            },
            annotations = new { readOnlyHint = false, destructiveHint = false, idempotentHint = true, openWorldHint = false }
        });
        tools.Add(new
        {
            name = "complete_work_answer_choices",
            description = "Return up to 25 verified completed assistant answers for the exact requested Work conversation. Labels are display-only; preserve the original case-sensitive message IDs. Do not provide incomplete or ambiguous items.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    operation_id = new { type = "string" }, source_id = new { type = "string" },
                    conversation_id = new { type = "string" },
                    choices = new
                    {
                        type = "array", maxItems = 25,
                        items = new
                        {
                            type = "object",
                            properties = new { message_id = new { type = "string" }, label = new { type = "string", maxLength = 200 } },
                            required = new[] { "message_id", "label" }, additionalProperties = false
                        }
                    }
                },
                required = new[] { "operation_id", "source_id", "conversation_id", "choices" }, additionalProperties = false
            },
            annotations = new { readOnlyHint = false, destructiveHint = false, idempotentHint = true, openWorldHint = false }
        });
        tools.AddRange(CloudReaderMcpHandler.ToolDefinitions());
        tools.AddRange(CloudSendMcpHandler.ToolDefinitions());
        return new { tools };
    }

    private bool CanStageIncoming => store.AttachmentDeliveryEnabled && attachmentPreparation is not null;

    private object DescribeSendSchema(bool reply)
    {
        var properties = new Dictionary<string, object>
        {
            ["text"] = new { type = "string", minLength = CanStageIncoming ? 0 : 1,
                maxLength = ConversationTextLimits.LegacyCodeUnitLimit, description = "Plain text or HAGOROMO-MESSAGE v1; both reply and send_message support thread_id and thread_title." }
        };
        if (reply)
            properties["request_id"] = new { type = "string", format = "uuid" };
        else
        {
            properties["channel_id"] = new { type = "string", @enum = new[] { store.ChannelId } };
            properties["message_id"] = new { type = "string", format = "uuid" };
        }
        var required = properties.Keys.ToArray();
        if (CanStageIncoming)
            properties["attachment_ids"] = new { type = "array", maxItems = 5, minItems = 1, uniqueItems = true,
                items = new { type = "string", format = "uuid" } };
        return new { type = "object", properties, required, additionalProperties = false };
    }

    private static object DescribeAttachmentWriteTool() => new
    {
        name = "stage_attachment_chunk",
        description = "Stage bytes for one owner-authorized desktop attachment. " +
            "Use the exact request ID for reply or the standalone message ID, and upload unpadded base64url pages in order. " +
            "No message is sent until reply or send_message references the completed attachment ID.",
        inputSchema = new
        {
            type = "object",
            properties = new
            {
                destination_type = new { type = "string", @enum = new[] { "reply", "send_message" } },
                destination_id = new { type = "string", format = "uuid" },
                attachment_id = new { type = "string", format = "uuid" },
                file_name = new { type = "string", maxLength = 255 },
                total_bytes = new { type = "integer", minimum = 0, maximum = PreparedAttachment.MaximumBytes },
                offset = new { type = "integer", minimum = 0 },
                sha256 = new { type = "string", minLength = 64, maxLength = 64 },
                data_base64url = new { type = "string", maxLength = ChatStore.AttachmentPageBytes / 3 * 4 }
            },
            required = new[] { "destination_type", "destination_id", "attachment_id", "file_name",
                "total_bytes", "offset", "sha256", "data_base64url" },
            additionalProperties = false
        },
        annotations = new { readOnlyHint = false, destructiveHint = false, idempotentHint = true, openWorldHint = false }
    };

    private object StageAttachmentChunk(JsonElement arguments)
    {
        ValidateProperties(arguments, ["destination_type", "destination_id", "attachment_id", "file_name",
            "total_bytes", "offset", "sha256", "data_base64url"]);
        var kind = RequiredString(arguments, "destination_type");
        var destination = RequiredGuid(arguments, "destination_id");
        var attachment = RequiredGuid(arguments, "attachment_id");
        var target = kind switch
        {
            "reply" => "reply_" + destination.ToString("D"),
            "send_message" => "proactive_" + destination.ToString("D"),
            _ => throw InvalidParams("Unknown attachment destination.")
        };
        var data = RequiredText(arguments, "data_base64url");
        if (data.Length > ChatStore.AttachmentPageBytes / 3 * 4 || data.Length % 4 == 1 ||
            data.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')))
            throw InvalidParams("A bounded, unpadded base64url page is required.");
        var encoded = data.Replace('-', '+').Replace('_', '/');
        var bytes = Convert.FromBase64String(encoded.PadRight((encoded.Length + 3) / 4 * 4, '='));
        try
        {
            if (kind == "reply")
                _ = store.GetRequest(destination.ToString("D"));
            var page = attachmentPreparation!.StageIncomingPage(target, attachment,
                RequiredString(arguments, "file_name"), RequiredInt(arguments, "total_bytes"),
                RequiredString(arguments, "sha256"), RequiredInt(arguments, "offset"), bytes);
            return ToolResult(new { attachment_id = attachment, next_offset = page.NextOffset, complete = page.Complete });
        }
        catch (KeyNotFoundException) { return ToolError("request_not_found"); }
        catch (ValidationException) { return ToolError("invalid_attachment_page_or_capacity"); }
        catch (ConflictException) { return ToolError("attachment_content_conflict"); }
    }

    private ChatMessage SaveWithOptionalAttachments(string target, Guid[] ids, Func<PreparedAttachment[]?, ChatMessage> save) =>
        ids.Length == 0 ? save(null) : attachmentPreparation!.CommitIncoming(target, ids, files => save(files));

    private static string RequiredText(JsonElement arguments, string name)
    {
        if (!arguments.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String)
            throw InvalidParams(name + " must be a string.");
        return value.GetString()!;
    }

    private static Guid RequiredGuid(JsonElement arguments, string name)
    {
        if (!Guid.TryParseExact(RequiredString(arguments, name), "D", out var id) || id == Guid.Empty)
            throw InvalidParams(name + " must be a nonzero UUID.");
        return id;
    }

    private static int RequiredInt(JsonElement arguments, string name)
    {
        if (!arguments.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Number ||
            !value.TryGetInt32(out var number))
            throw InvalidParams(name + " must be an integer.");
        return number;
    }

    private Guid[] OptionalAttachmentIds(JsonElement arguments)
    {
        if (!arguments.TryGetProperty("attachment_ids", out var ids))
            return [];
        if (!CanStageIncoming || ids.ValueKind != JsonValueKind.Array || ids.GetArrayLength() is < 1 or > 5)
            throw InvalidParams("Attachments are unavailable or the attachment ID list is invalid.");
        var result = new List<Guid>();
        foreach (var value in ids.EnumerateArray())
        {
            if (value.ValueKind != JsonValueKind.String || !Guid.TryParseExact(value.GetString(), "D", out var id) ||
                id == Guid.Empty || result.Contains(id))
                throw InvalidParams("Invalid or repeated attachment ID.");
            result.Add(id);
        }
        return result.ToArray();
    }

    private static object DescribeBodyTool() => new
    {
        name = "get_message_chunk",
        description = "Read the next bounded page of an original message from this desktop request's context. " +
            "Use offset 0 initially and follow next_offset unchanged until it is null.",
        inputSchema = new
        {
            type = "object",
            properties = new
            {
                request_id = new { type = "string", format = "uuid" },
                message_id = new { type = "string" },
                offset = new { type = "integer", minimum = 0 }
            },
            required = new[] { "request_id", "message_id", "offset" },
            additionalProperties = false
        },
        annotations = new { readOnlyHint = true, destructiveHint = false, idempotentHint = true, openWorldHint = false }
    };

    private object ReadMessageChunk(JsonElement arguments)
    {
        ValidateProperties(arguments, ["request_id", "message_id", "offset"]);
        var requestId = RequiredString(arguments, "request_id");
        var messageId = RequiredString(arguments, "message_id");
        if (!arguments.TryGetProperty("offset", out var value) || value.ValueKind != JsonValueKind.Number ||
            !value.TryGetInt32(out var offset))
            throw InvalidParams("A non-negative offset is required.");
        try
        {
            var request = store.GetRequest(requestId);
            var message = store.GetContext(requestId, 12, withinThread: true)
                .SingleOrDefault(x => x.Id == messageId && x.Thread?.ThreadId == request.Thread?.ThreadId);
            if (message is null)
                return ToolError("message_not_in_request_context");
            return MessageBodyPages.EncodeContent(MessageBodyPages.Read(request.Id, message.Text, offset, 8192, message.Id));
        }
        catch (KeyNotFoundException)
        {
            return ToolError("request_not_found");
        }
        catch (ValidationException error)
        {
            return ToolError(error.Message);
        }
    }

    private static object DescribeAttachmentTool() => new
    {
        name = "get_attachment_chunk",
        description = "Read one bounded page of a committed file attached to this exact desktop request. " +
            "Start at byte offset 0 and follow next_offset; returned data uses unpadded base64url.",
        inputSchema = new
        {
            type = "object",
            properties = new
            {
                request_id = new { type = "string", format = "uuid" },
                attachment_id = new { type = "string", format = "uuid" },
                offset = new { type = "integer", minimum = 0 }
            },
            required = new[] { "request_id", "attachment_id", "offset" },
            additionalProperties = false
        },
        annotations = new { readOnlyHint = true, destructiveHint = false, idempotentHint = true, openWorldHint = false }
    };

    private object ReadAttachmentChunk(JsonElement arguments)
    {
        ValidateProperties(arguments, ["request_id", "attachment_id", "offset"]);
        var requestId = RequiredString(arguments, "request_id");
        if (!Guid.TryParseExact(RequiredString(arguments, "attachment_id"), "D", out var id) ||
            !arguments.TryGetProperty("offset", out var position) || position.ValueKind != JsonValueKind.Number ||
            !position.TryGetInt32(out var offset))
            throw InvalidParams("A valid attachment ID and byte offset are required.");
        try
        {
            var (file, bytes, next) = store.ReadAttachmentPage(requestId, id, offset);
            return ToolResult(new
            {
                request_id = requestId,
                attachment_id = file.Id,
                file_name = file.Name,
                total_bytes = file.Length,
                sha256 = file.Sha256,
                offset,
                next_offset = next,
                data_base64url = Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_')
            });
        }
        catch (KeyNotFoundException) { return ToolError("attachment_not_in_request_context"); }
        catch (ValidationException) { return ToolError("attachment_read_not_available"); }
        catch (IOException) { return ToolError("attachment_original_unavailable"); }
    }

    private object CallTool(JsonElement parameters)
    {
        var name = RequiredString(parameters, "name");
        if (name is "get_pending_work_retrieval" or "complete_work_retrieval" or "complete_work_discovery" or "complete_work_answer_choices")
            return HandleWorkTool(name, RequiredObject(parameters, "arguments"));
        if (name == "import_cloud_answer")
            return ImportCloudAnswer(RequiredObject(parameters, "arguments"));
        if (CanStageIncoming && name == "stage_attachment_chunk")
            return StageAttachmentChunk(RequiredObject(parameters, "arguments"));
        if (store.AttachmentDeliveryEnabled && name == "get_attachment_chunk")
            return ReadAttachmentChunk(RequiredObject(parameters, "arguments"));
        if (store.BodyRetrievalEnabled && name == "get_message_chunk")
            return ReadMessageChunk(RequiredObject(parameters, "arguments"));
        if (name is not ("get_context" or "reply" or "send_message" or "move_message_to_thread"))
            throw InvalidParams("Unknown tool.");
        var arguments = RequiredObject(parameters, "arguments");
        if (name is "reply" or "send_message")
            return ReceiveAssistantMessage(arguments, completesRequest: name == "reply");
        if (name == "move_message_to_thread")
            return MoveMessageToThread(arguments);
        ValidateProperties(arguments, ["request_id"]);
        var requestId = RequiredString(arguments, "request_id");
        try
        {
            return BuildContextResult(requestId, store.GetContext(requestId, 12, withinThread: true));
        }
        catch (KeyNotFoundException)
        {
            return ToolError("request_not_found");
        }
        catch (ValidationException)
        {
            return ToolError("invalid_request_or_reply");
        }
    }

    private object ReceiveAssistantMessage(JsonElement arguments, bool completesRequest)
    {
        ValidateProperties(arguments, completesRequest ? ["request_id", "text", "attachment_ids"]
            : ["channel_id", "message_id", "text", "attachment_ids"]);
        var ids = OptionalAttachmentIds(arguments);
        if (!completesRequest && RequiredString(arguments, "channel_id") != store.ChannelId)
            throw InvalidParams("Unknown channel.");
        var idKey = completesRequest ? "request_id" : "message_id";
        var id = RequiredString(arguments, idKey);
        var text = ids.Length == 0 ? RequiredString(arguments, "text") : RequiredText(arguments, "text");
        try
        {
            var incoming = IncomingConversationText.Parse(text);
            var target = ids.Length == 0 ? "" :
                (completesRequest ? "reply_" : "proactive_") + RequiredGuid(arguments, idKey).ToString("D");
            var message = SaveWithOptionalAttachments(target, ids,
                files => store.AddReceivedAssistantMessage(id, completesRequest, incoming, ids, files));
            if (completesRequest)
                return ToolResult(new { request_id = id, reply_id = message.Id, sequence = message.Sequence,
                    thread = message.Thread is { } member ? DescribeMembership(member, message.ThreadTitle) : null });

            var result = new Dictionary<string, object>
            {
                ["channel_id"] = store.ChannelId,
                ["message_id"] = Guid.Parse(id).ToString("D"),
                ["stored_message_id"] = message.Id,
                ["sequence"] = message.Sequence,
                ["stored"] = true
            };
            if (message.Thread is { } membership)
                result["thread"] = DescribeMembership(membership, message.ThreadTitle);
            return ToolResult(result);
        }
        catch (KeyNotFoundException) when (completesRequest)
        {
            return ToolError("request_not_found");
        }
        catch (ValidationException error)
        {
            return ToolError(completesRequest ? "invalid_request_or_reply" : "invalid_message_id_or_text", error.Reason);
        }
        catch (ConflictException)
        {
            return ToolError(completesRequest ? "a_different_final_reply_already_exists"
                : "a_different_message_already_exists", "message_conflict");
        }
    }

    private object HandleWorkTool(string name, JsonElement arguments)
    {
        if (name == "get_pending_work_retrieval")
        {
            ValidateProperties(arguments, ["operation_id"]);
            var exact = arguments.TryGetProperty("operation_id", out _) ? RequiredString(arguments, "operation_id") : null;
            var item = WorkPull.Next(exact);
            return WorkToolResult(new { pending = item is null ? null : new
            {
                operation_id = item.OperationId, action = item.Action, source_id = item.SourceId, conversation_id = item.ConversationId, message_id = item.MessageId
            } });
        }

        if (name == "complete_work_answer_choices")
        {
            ValidateProperties(arguments, ["operation_id", "source_id", "conversation_id", "choices"]);
            if (!arguments.TryGetProperty("choices", out var supplied) || supplied.ValueKind != JsonValueKind.Array ||
                supplied.GetArrayLength() > 25)
                throw InvalidParams("Expected bounded Work answer choices.");
            var choices = supplied.EnumerateArray().Select(entry =>
            {
                if (entry.ValueKind != JsonValueKind.Object)
                    throw InvalidParams("Each Work choice must be an object.");
                ValidateProperties(entry, ["message_id", "label"]);
                return new WorkAnswerCandidate(RequiredString(entry, "message_id"), RequiredString(entry, "label"));
            }).ToArray();
            try
            {
                var receipt = WorkPull.CompleteAnswerChoices(RequiredString(arguments, "operation_id"),
                    RequiredString(arguments, "source_id"), RequiredString(arguments, "conversation_id"), choices);
                return WorkToolResult(new { count = receipt.AnswerChoices!.Length });
            }
            catch (ValidationException) { return ToolError("invalid_work_answer_choices"); }
            catch (ConflictException) { return ToolError("different_work_answer_choices_already_exists"); }
            catch (KeyNotFoundException) { return ToolError("work_answer_choices_request_not_found"); }
        }

        if (name == "complete_work_discovery")
        {
            ValidateProperties(arguments, ["operation_id", "choices"]);
            if (!arguments.TryGetProperty("choices", out var supplied) || supplied.ValueKind != JsonValueKind.Array ||
                supplied.GetArrayLength() > 25)
                throw InvalidParams("Expected bounded Work choices.");
            var choices = supplied.EnumerateArray().Select(entry =>
            {
                if (entry.ValueKind != JsonValueKind.Object)
                    throw InvalidParams("Each Work choice must be an object.");
                ValidateProperties(entry, ["conversation_id", "title"]);
                return new WorkSourceCandidate(RequiredString(entry, "conversation_id"), RequiredString(entry, "title"));
            }).ToArray();
            try
            {
                var receipt = WorkPull.CompleteDiscovery(RequiredString(arguments, "operation_id"), choices);
                return WorkToolResult(new { count = receipt.Choices!.Length });
            }
            catch (ValidationException) { return ToolError("invalid_work_discovery_result"); }
            catch (ConflictException) { return ToolError("different_work_discovery_result_already_exists"); }
            catch (KeyNotFoundException) { return ToolError("work_discovery_request_not_found"); }
        }

        ValidateProperties(arguments, ["operation_id", "source_id", "conversation_id", "state", "message_id", "text"]);
        string? Optional(string key) => arguments.TryGetProperty(key, out _) ? RequiredString(arguments, key) : null;
        try
        {
            var receipt = WorkPull.Complete(new(RequiredString(arguments, "operation_id"),
                RequiredString(arguments, "source_id"), RequiredString(arguments, "conversation_id"),
                RequiredString(arguments, "state"), Optional("message_id"), Optional("text")));
            return WorkToolResult(new { state = receipt.State, stored = receipt.Answer is not null });
        }
        catch (ValidationException) { return ToolError("invalid_work_retrieval_result"); }
        catch (ConflictException) { return ToolError("different_work_retrieval_result_already_exists"); }
        catch (KeyNotFoundException) { return ToolError("work_retrieval_request_not_found"); }
    }

    private static object WorkToolResult(object data) => new
    {
        content = new[] { new { type = "text", text = JsonSerializer.Serialize(data) } },
        structuredContent = data,
        isError = false
    };

    private object ImportCloudAnswer(JsonElement arguments)
    {
        ValidateProperties(arguments, ["source_id", "import_id", "text"]);
        try
        {
            var answer = store.ImportCloudAnswer(RequiredString(arguments, "source_id"),
                RequiredString(arguments, "import_id"), RequiredString(arguments, "text"));
            return ToolResult(new { source_id = answer.SourceId, import_id = answer.ImportId, stored = true });
        }
        catch (ValidationException) { return ToolError("invalid_cloud_answer"); }
        catch (ConflictException) { return ToolError("different_import_already_exists"); }
        catch (KeyNotFoundException) { return ToolError("source_not_registered"); }
    }

    private object MoveMessageToThread(JsonElement arguments)
    {
        ValidateProperties(arguments, ["channel_id", "operation_id", "message_id", "thread_id"]);
        if (RequiredString(arguments, "channel_id") != store.ChannelId)
            throw InvalidParams("Unknown channel.");
        var operation = RequiredString(arguments, "operation_id");
        var message = RequiredString(arguments, "message_id");
        var thread = RequiredString(arguments, "thread_id");
        try
        {
            var moved = store.MoveMessageToThread(operation, message, thread);
            return ToolResult(new { channel_id = store.ChannelId, message_id = moved.MessageId,
                thread_id = moved.Thread.ThreadId, position = moved.Thread.Position,
                change_sequence = moved.ChangeSequence });
        }
        catch (KeyNotFoundException)
        {
            return ToolError("message_not_found");
        }
        catch (ValidationException ex)
        {
            return ToolError(ex.Message);
        }
        catch (ConflictException)
        {
            return ToolError("the_operation_id_has_different_arguments");
        }
    }

    private object ListEvents(JsonElement parameters)
    {
        ValidateCursor(parameters);
        var events = new List<object>
            {
                new
                {
                    name = EventName,
                    description = "A message submitted by the owner in the HagoromoChan desktop app.",
                    delivery = new[] { "webhook" },
                    inputSchema = new
                    {
                        type = "object",
                        properties = new
                        {
                            channel_id = new { type = "string", @enum = new[] { store.ChannelId }, description = "The owner's desktop conversation channel." },
                            body_retrieval_version = new { type = "integer", @const = ConversationTextLimits.BodyRetrievalVersion,
                                description = "Optional, enable only after testing message body retrieval in the consumer." },
                            attachment_receive_version = new { type = "integer", @const = ChatStore.AttachmentProtocolVersion,
                                description = "Optional, enable only after verifying attachment retrieval in the consumer." }
                        },
                        required = new[] { "channel_id" },
                        additionalProperties = false
                    },
                    payloadSchema = new
                    {
                        type = "object",
                        properties = new
                        {
                            request_id = new { type = "string" },
                            channel_id = new { type = "string", @enum = new[] { store.ChannelId } },
                            text = new { type = "string" },
                            in_reply_to = new { type = new[] { "string", "null" } },
                            body_retrieval_version = new { type = "integer", @const = 1 },
                            body_total_code_units = new { type = "integer", minimum = 1 },
                            attachment_version = new { type = "integer", @const = ChatStore.AttachmentProtocolVersion },
                            attachment_ids = new { type = "array", maxItems = 5, items = new { type = "string", format = "uuid" } },
                            context = new
                            {
                                type = "array",
                                description = "Recent desktop context. Use get_context for full preceding messages.",
                                items = new
                                {
                                    type = "object",
                                    properties = new
                                    {
                                        message_id = new { type = "string" },
                                        role = new { type = "string", @enum = new[] { "user", "assistant" } },
                                        text = new { type = "string" },
                                        in_reply_to = new { type = new[] { "string", "null" } },
                                        created_at = new { type = "string", format = "date-time" },
                                        text_truncated = new { type = "boolean" }
                                    },
                                    required = new[] { "message_id", "role", "text", "in_reply_to", "created_at", "text_truncated" },
                                    additionalProperties = false
                                }
                            }
                        },
                        required = new[] { "request_id", "channel_id", "text", "in_reply_to", "context" },
                        additionalProperties = false
                    }
                },
                new
                {
                    name = WorkWakeEvent,
                    description = "An explicit SSP Work retrieval operation is pending. The payload is a wake hint only.",
                    delivery = new[] { "webhook" },
                    inputSchema = new
                    {
                        type = "object",
                        properties = new { channel_id = new { type = "string", @enum = new[] { WorkWakeChannel } } },
                        required = new[] { "channel_id" }, additionalProperties = false
                    },
                    payloadSchema = new
                    {
                        type = "object",
                        properties = new
                        {
                            channel_id = new { type = "string", @enum = new[] { WorkWakeChannel } },
                            operation_id = new { type = "string" }
                        },
                        required = new[] { "channel_id", "operation_id" }, additionalProperties = false
                    }
                }
            };
        events.AddRange(CloudReaderMcpHandler.EventDefinitions());
        events.AddRange(CloudSendMcpHandler.EventDefinitions());
        return new { events = events.ToArray() };
    }

    private async Task<object> SubscribeAsync(JsonElement parameters, long? attempt, CancellationToken cancellationToken)
    {
        var callback = ValidateEventParameters(parameters, requireSecret: true);
        ValidateCursor(parameters);
        var lifetime = SubscriptionLifetime;
        if (parameters.TryGetProperty("ttlMs", out var ttl) && ttl.ValueKind != JsonValueKind.Null)
        {
            if (ttl.ValueKind != JsonValueKind.Number || !ttl.TryGetInt64(out var milliseconds) || milliseconds <= 0)
                throw InvalidParams("ttlMs must be a positive integer or null.");
            lifetime = TimeSpan.FromMilliseconds(Math.Min(milliseconds, (long)SubscriptionLifetime.TotalMilliseconds));
        }

        var subscription = new Subscription(SubscriptionId(callback.Url, callback.Event), callback.Url, callback.Secret!, DateTimeOffset.UtcNow.Add(lifetime))
        {
            BodyRetrievalProtocol = callback.BodyRetrievalProtocol,
            AttachmentReceiveProtocol = callback.AttachmentReceiveProtocol
        };
        try
        {
            WebhookClient.ValidateSubscription(subscription);
        }
        catch (WebhookDeliveryException)
        {
            throw InvalidParams("The callback URL or signing secret is invalid.");
        }

        await subscriptionGate.WaitAsync(cancellationToken);
        try
        {
            var isWork = callback.Event == WorkWakeEvent;
            var previous = isWork ? WorkWakeSubscription?.Subscription : store.GetSubscription();
            if (isWork && previous is not null && previous.RefreshBefore > DateTimeOffset.UtcNow && previous.Id != subscription.Id)
                throw new ConflictException("The Work wake subscription has an active owner.");
            try
            {
                LogSubscription(attempt, "verifying-callback");
                await webhooks.VerifyAsync(subscription, cancellationToken);
            }
            catch (WebhookDeliveryException exception)
            {
                throw new RpcException(-32015, "Callback verification failed.", exception.Reason);
            }
            // Start the granted lifetime after verification, which can involve a network request.
            subscription = subscription with { RefreshBefore = DateTimeOffset.UtcNow.Add(lifetime) };
            if (isWork) store.SaveWorkWakeSubscription(subscription, DateTimeOffset.UtcNow);
            else
            {
                store.SaveSubscription(subscription);
                webhooks.RememberSecretRotation(previous, subscription);
            }
            LogSubscription(attempt, "saved");
            return new { id = subscription.Id, refreshBefore = subscription.RefreshBefore, cursor = (string?)null, truncated = false };
        }
        finally
        {
            subscriptionGate.Release();
        }
    }

    private async Task<object> UnsubscribeAsync(JsonElement parameters, CancellationToken cancellationToken)
    {
        var callback = ValidateEventParameters(parameters, requireSecret: false);
        await subscriptionGate.WaitAsync(cancellationToken);
        try
        {
            var id = SubscriptionId(callback.Url, callback.Event);
            if (callback.Event == WorkWakeEvent) store.RemoveWorkWakeSubscription(id);
            else store.Unsubscribe(id);
            return new { };
        }
        finally
        {
            subscriptionGate.Release();
        }
    }

    private (string Event, string Url, string? Secret, int? BodyRetrievalProtocol, int? AttachmentReceiveProtocol) ValidateEventParameters(JsonElement parameters, bool requireSecret)
    {
        var eventName = RequiredString(parameters, "name");
        if (eventName is not (EventName or WorkWakeEvent))
            throw InvalidParams("Unknown event.");
        var arguments = RequiredObject(parameters, "arguments");
        ValidateProperties(arguments, ["channel_id", "body_retrieval_version", "attachment_receive_version"]);
        int? protocol = null;
        if (arguments.TryGetProperty("body_retrieval_version", out var bodyVersion))
        {
            if (eventName == WorkWakeEvent || !store.BodyRetrievalEnabled || bodyVersion.ValueKind != JsonValueKind.Number ||
                !bodyVersion.TryGetInt32(out var version) || version != ConversationTextLimits.BodyRetrievalVersion)
                throw InvalidParams("Unsupported message body retrieval protocol.");
            protocol = version;
        }
        int? attachmentProtocol = null;
        if (arguments.TryGetProperty("attachment_receive_version", out var attachmentVersion))
        {
            if (eventName == WorkWakeEvent || (requireSecret && !store.AttachmentDeliveryEnabled) || attachmentVersion.ValueKind != JsonValueKind.Number ||
                !attachmentVersion.TryGetInt32(out var version) || version != ChatStore.AttachmentProtocolVersion)
                throw InvalidParams("Unsupported attachment receive protocol.");
            attachmentProtocol = version;
        }
        if (RequiredString(arguments, "channel_id") != (eventName == WorkWakeEvent ? WorkWakeChannel : store.ChannelId))
            throw InvalidParams("Unknown channel.");
        var delivery = RequiredObject(parameters, "delivery");
        if (RequiredString(delivery, "mode") != "webhook")
            throw InvalidParams("Only webhook delivery is supported.");
        var url = RequiredString(delivery, "url");
        var secret = requireSecret ? RequiredString(delivery, "secret") : null;
        try
        {
            url = WebhookClient.ValidateCallbackUri(url).AbsoluteUri;
        }
        catch (WebhookDeliveryException)
        {
            throw InvalidParams("The callback URL is invalid.");
        }
        return (eventName, url, secret, protocol, attachmentProtocol);
    }

    private string SubscriptionId(string callbackUrl, string eventName)
    {
        // Each relay has one authenticated owner. Channel and event complete its subscription identity.
        var identity = callbackUrl + "\n" + eventName + "\n" +
            (eventName == WorkWakeEvent ? WorkWakeChannel : store.ChannelId);
        return "sub_" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))).ToLowerInvariant();
    }

    private object BuildContextResult(string requestId, IReadOnlyList<ChatMessage> source)
    {
        // Local trial budget only; validate the hosted receiver independently.
        const int contentBudget = 32 * 1024;
        if (!store.BodyRetrievalEnabled ||
            (!store.CanAcceptExtendedBodies() &&
             !source.Any(x => ConversationTextLimits.ExceedsLegacyLimit(x.Text))))
            return Encode(source.Select(x => DescribeMessage(x)).ToArray());

        var messages = source.Select(x => DescribeMessage(x, omitBody: true)).ToArray();
        if (JsonSerializer.SerializeToUtf8Bytes(Encode(messages)).Length > contentBudget)
            return ToolError("request_context_metadata_budget_exceeded");

        // Keep IDs and thread information first, then prefer the target request
        // and the nearest history when adding complete bodies.
        for (var i = messages.Length - 1; i >= 0; i--)
        {
            if (source[i].Text.Length > contentBudget)
                continue;
            var reference = messages[i];
            messages[i] = DescribeMessage(source[i]);
            if (JsonSerializer.SerializeToUtf8Bytes(Encode(messages)).Length > contentBudget)
                messages[i] = reference;
        }
        return Encode(messages);

        object Encode(object[] messages) => ToolResult(new
        {
            request_id = requestId,
            channel_id = store.ChannelId,
            text_envelope_version = IncomingConversationText.Version,
            assistant_message_title_supported = true,
            messages
        });
    }

    internal static object DescribeMessage(ChatMessage message, bool omitBody = false)
    {
        var detached = omitBody && message.Text.Length != 0;
        var result = new Dictionary<string, object?>
        {
            ["message_id"] = message.Id,
            ["role"] = message.Role,
            ["text"] = detached ? "" : message.Text,
            ["in_reply_to"] = message.InReplyTo,
            ["created_at"] = message.CreatedAt,
            ["text_truncated"] = detached
        };
        if (detached)
        {
            result["body_retrieval_version"] = 1;
            result["body_total_code_units"] = message.Text.Length;
        }
        if (message.Thread is { } membership)
            result["thread"] = DescribeMembership(membership, message.ThreadTitle);
        return result;
    }

    private static object DescribeMembership(ThreadMembership membership, string? title) =>
        new { thread_id = membership.ThreadId, position = membership.Position, title };

    private static object ToolResult(object result) => new
    {
        content = new[] { new { type = "text", text = JsonSerializer.Serialize(result) } },
        isError = false
    };

    private static object ToolError(string error, string? reason = null)
    {
        var content = new[] { new { type = "text", text = error } };
        return reason is null
            ? new { content, isError = true }
            : new { content, isError = true, structuredContent = new { reason } };
    }

    private static object Error(object? id, int code, string message, string? reason = null)
    {
        object error = reason is null ? new { code, message } : new { code, message, data = new { reason } };
        return new { jsonrpc = "2.0", id, error };
    }

    private static JsonElement RequiredObject(JsonElement element, string property)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(property, out var value) ||
            value.ValueKind != JsonValueKind.Object)
        {
            throw InvalidParams($"{property} must be an object.");
        }
        return value;
    }

    private static string RequiredString(JsonElement element, string property)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(property, out var value) ||
            value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()))
        {
            throw InvalidParams($"{property} must be a nonempty string.");
        }
        return value.GetString()!;
    }

    private static void ValidateProperties(JsonElement arguments, string[] accepted)
    {
        if (arguments.EnumerateObject().Any(property => !accepted.Contains(property.Name, StringComparer.Ordinal)))
            throw InvalidParams("An unrecognized argument was supplied.");
    }

    private static void ValidateCursor(JsonElement parameters)
    {
        if (parameters.ValueKind == JsonValueKind.Object && parameters.TryGetProperty("cursor", out var cursor) &&
            cursor.ValueKind != JsonValueKind.Null)
        {
            throw InvalidParams("This endpoint has no additional pages or replay cursor.");
        }
    }

    private static RpcException InvalidParams(string message) => new(-32602, message);

    private sealed class RpcException(int code, string message, string? reason = null) : Exception(message)
    {
        public int Code { get; } = code;
        public string? Reason { get; } = reason;
    }
}
