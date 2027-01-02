using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HagoromoChan.Contracts;
using HagoromoChan.Relay;

RelaySettings settings;
try { settings = new RelaySettings(); }
catch (Exception error) when (error is ArgumentException or InvalidDataException)
{
    Console.Error.WriteLine(error.Message);
    Environment.ExitCode = 2;
    return;
}
if (args is ["--mcp-stdio"] or ["--cloud-reader-stdio"])
{
    // The tunnel runtime key is not needed by the stdio adapter.
    Environment.SetEnvironmentVariable("CONTROL_PLANE_API_KEY", null);
    Environment.SetEnvironmentVariable("OPENAI_API_KEY", null);
    await StdioProxy.RunAsync(settings, args[0] == "--cloud-reader-stdio");
    return;
}
var managedSession = Environment.GetEnvironmentVariable(RuntimeControl.SessionVariable);
bool prepareAttachments;
bool? enableCloudConversations = null;
bool enableAssistantContext = false;
bool enableAssistantAutomatic = false;
var localRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HagoromoChan");
var profileName = string.IsNullOrEmpty(managedSession) ? null : Environment.GetEnvironmentVariable(RuntimeControl.ProfileNameVariable);
var legacyRoot = Environment.GetEnvironmentVariable("HAGOROMO_DATA_DIR");
if (!string.IsNullOrEmpty(managedSession) &&
    RuntimeControl.TryParseManagedRelayArguments(args, out prepareAttachments, out enableCloudConversations, out enableAssistantContext, out enableAssistantAutomatic))
{
    // Settings are resolved by the launcher, and a second independent local
    // profile check is required before enabling assistant state access.
}
else if (args.Length == 0 && string.IsNullOrEmpty(managedSession))
{
    try
    {
        var profile = RuntimeProfile.Resolve(localRoot, null, legacyRoot);
        prepareAttachments = profile.AttachmentsEnabled;
        enableCloudConversations = profile.CloudConversationsEnabled;
        enableAssistantContext = profile.AssistantContextEnabled;
        enableAssistantAutomatic = profile.AssistantContextAutomaticEnabled;
    }
    catch (Exception error) when (error is ArgumentException or InvalidDataException)
    {
        Console.Error.WriteLine(error.Message);
        Environment.ExitCode = 2;
        return;
    }
}
else
{
    Console.Error.WriteLine("Usage: HagoromoChan.Relay [--mcp-stdio | --cloud-reader-stdio]");
    Environment.ExitCode = 2;
    return;
}

settings.EnsureDirectory();
FileStream processLock;
try
{
    processLock = new FileStream(Path.Combine(settings.DataDirectory, "relay.lock"),
        FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
}
catch (IOException)
{
    Console.Error.WriteLine("中継は同じデータフォルダーですでに起動しています。");
    Environment.ExitCode = 1;
    return;
}

using var relayLock = processLock;
var localToken = settings.GetOrCreateToken();
var tokenBytes = Encoding.ASCII.GetBytes(localToken);
CloudReaderGrant? readerGrant = null;
try { readerGrant = CloudReaderGrant.ForRuntime(settings, localToken, enableCloudConversations); }
catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
{
    // Fail closed only for the optional reader connection, not the
    // existing Dot or normal SSP. Never print credential / scope data.
    Console.Error.WriteLine("クラウド会話読取の設定が無効です。読取は無効のまま通常接続を起動します。");
}
var contextActivation = new AssistantContextActivation(enableAssistantContext,
    () => AssistantContextActivation.MatchesProfile(localRoot, profileName, legacyRoot, settings.DataDirectory) &&
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(settings.ReadToken()), tokenBytes));
var contextAutomaticActivation = new AssistantContextActivation(enableAssistantContext && enableAssistantAutomatic,
    () => contextActivation.Current().HasValue &&
        AssistantContextActivation.MatchesProfile(localRoot, profileName, legacyRoot, settings.DataDirectory, requireAutomatic:true));
var contextEnabled = contextActivation.Current().HasValue;
var builder = WebApplication.CreateBuilder(Array.Empty<string>());
builder.WebHost.ConfigureKestrel(server =>
{
    server.Listen(IPAddress.Loopback, RelaySettings.Port);
    server.Limits.MaxRequestBodySize = ConversationTextLimits.LegacyHttpRequestBytes;
});
builder.Logging.ClearProviders();
builder.Logging.AddSimpleConsole(options => options.SingleLine = true);
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
using var store = new ChatStore(settings.DatabasePath, RelaySettings.ChannelId, bodyRetrievalEnabled: true,
    attachmentDeliveryEnabled: prepareAttachments);
builder.Services.AddSingleton(store);
builder.Services.AddSingleton<CloudReadSession>();
if (readerGrant is { } grant)
{
    builder.Services.AddSingleton(service => new CloudReaderGateway(
        service.GetRequiredService<CloudReadSession>(), grant, grantStillCurrent: () => grant.IsStillConfigured(settings, localToken), registrationStore: store));
    builder.Services.AddSingleton(service => new CloudReaderMcpHandler(
        service.GetRequiredService<CloudReaderGateway>()));
    builder.Services.AddHostedService<CloudReaderWakeDispatcher>();
}
if (contextEnabled)
{
    builder.Services.AddSingleton(_ => new AssistantContextWitnessJournal(settings.DataDirectory,
        AssistantContextWitnessWriter.Relay));
    builder.Services.AddSingleton(service => new AssistantContextExchange(contextActivation.Current,
        () => (Environment.TickCount64, DateTimeOffset.UtcNow),
        service.GetRequiredService<AssistantContextWitnessJournal>().Record));
    builder.Services.AddSingleton(service => new AssistantContextMcpHandler(
        service.GetRequiredService<AssistantContextExchange>(), new WebhookClient()));
    builder.Services.AddSingleton(service => new AssistantContextLocalService(
        service.GetRequiredService<AssistantContextExchange>(), service.GetRequiredService<AssistantContextMcpHandler>(),
        () => Environment.TickCount64, () => contextAutomaticActivation.Current().HasValue));
}
if (prepareAttachments)
    builder.Services.AddSingleton<AttachmentPreparation>();
builder.Services.AddSingleton<WebhookClient>();
builder.Services.AddSingleton(service => new McpHandler(store, service.GetRequiredService<WebhookClient>(),
    service.GetRequiredService<ILogger<McpHandler>>(), prepareAttachments ? service.GetRequiredService<AttachmentPreparation>() : null,
    readerGrant?.SharedConnection == true ? service.GetRequiredService<CloudReaderMcpHandler>() : null,
    () => readerGrant?.SharedConnection == true && readerGrant.IsStillConfigured(settings, localToken),
    contextEnabled ? service.GetRequiredService<AssistantContextMcpHandler>() : null));
builder.Services.AddHostedService<EventDispatcher>();
builder.Services.AddHostedService<WorkWakeDispatcher>();
var app = builder.Build();

app.Use(async (context, next) =>
{
    if (RelayAccessPolicy.Failure(context, tokenBytes,
        authorization => readerGrant is { SharedConnection: false } &&
            readerGrant.Matches(authorization) && readerGrant.IsStillConfigured(settings, localToken)) is int failure)
    {
        context.Response.StatusCode = failure;
        if (failure == StatusCodes.Status401Unauthorized)
            await context.Response.WriteAsJsonAsync(new ApiError("ローカル接続キーが一致しません。"));
        return;
    }

    context.Response.Headers.CacheControl = "no-store";
    try
    {
        MessageSubmission.ApplyBodyLimit(context, store);
        if (prepareAttachments)
            AttachmentPreparationRoutes.ApplyBodyLimit(context, store);
        await next(context);
    }
    catch (ValidationException exception)
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        await context.Response.WriteAsJsonAsync(new ApiError(exception.Message));
    }
    catch (ConflictException exception)
    {
        context.Response.StatusCode = StatusCodes.Status409Conflict;
        await context.Response.WriteAsJsonAsync(new ApiError(exception.Message));
    }
    catch (KeyNotFoundException)
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        await context.Response.WriteAsJsonAsync(new ApiError("指定した発言が見つかりません。"));
    }
});

app.MapGet("/health", () => Results.Json(new { service = "HagoromoChan", status = "ok", managedSession }));
app.MapGet("/api/status", (ChatStore store) => store.GetStatus());
app.MapGet("/api/messages", (long? after, int? limit, ChatStore store) =>
    store.ReadMessages(after ?? 0, limit ?? 100));
app.MapGet("/api/thread-changes", (long? after, int? limit, ChatStore store) =>
    store.ReadThreadChanges(after ?? 0, limit ?? 100));
MessageSubmission.MapRoutes(app);
if (prepareAttachments)
{
    AttachmentPreparationRoutes.MapRoutes(app);
    app.MapGet("/api/messages/{messageId}/attachments/{attachmentId:guid}", (string messageId, Guid attachmentId) =>
    {
        var item = store.OpenMessageAttachment(messageId, attachmentId);
        return Results.Stream(item.Original, "application/octet-stream");
    });
}
app.MapPost("/api/retry", (ChatStore store) =>
{
    store.RetryFailedDeliveries();
    return store.GetStatus();
});

app.MapCloudImportRoutes();
app.MapCloudReadRoutes();
if (contextEnabled) app.MapAssistantContextRoutes();

if (readerGrant is { SharedConnection: false })
{
    app.MapPost(CloudReaderGrant.McpPath, async (HttpRequest request, CloudReaderMcpHandler handler,
        CancellationToken cancellationToken) =>
    {
        if (!request.HasJsonContentType()) return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
        try
        {
            using var document = await JsonDocument.ParseAsync(request.Body,
                new JsonDocumentOptions { MaxDepth = 32 }, cancellationToken);
            var response = await handler.HandleAsync(document.RootElement, cancellationToken);
            return response is null ? Results.StatusCode(StatusCodes.Status202Accepted) : Results.Json(response);
        }
        catch (JsonException)
        {
            return Results.Json(new { jsonrpc = "2.0", id = (object?)null,
                error = new { code = -32700, message = "Parse error" } });
        }
    });
}

app.MapPost("/mcp", async (HttpRequest request, McpHandler handler, CancellationToken cancellationToken) =>
{
    if (!request.HasJsonContentType())
    {
        return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
    }

    try
    {
        using var document = await JsonDocument.ParseAsync(request.Body,
            new JsonDocumentOptions { MaxDepth = 32 }, cancellationToken);
        var response = await handler.HandleAsync(document.RootElement, cancellationToken);
        return response is null
            ? Results.StatusCode(StatusCodes.Status202Accepted)
            : Results.Json(response);
    }
    catch (JsonException)
    {
        return Results.Json(new
        {
            jsonrpc = "2.0",
            id = (object?)null,
            error = new { code = -32700, message = "Parse error" }
        });
    }
});

// Standalone Linux/Windows debug runs retain their existing console shutdown.
using var managedStop = OperatingSystem.IsWindows()
    ? RuntimeControl.WatchStop(app.Lifetime.StopApplication) : null;
try { await app.RunAsync(); }
finally { contextActivation.Revoke(); }
