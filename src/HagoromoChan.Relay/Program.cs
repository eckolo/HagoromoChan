using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HagoromoChan.Contracts;
using HagoromoChan.Relay;

var settings = new RelaySettings();
if (args.Contains("--mcp-stdio", StringComparer.Ordinal))
{
    // The tunnel runtime key is not needed by the stdio adapter.
    Environment.SetEnvironmentVariable("CONTROL_PLANE_API_KEY", null);
    Environment.SetEnvironmentVariable("OPENAI_API_KEY", null);
    await StdioProxy.RunAsync(settings);
    return;
}
if (args.Length != 0)
{
    Console.Error.WriteLine("Usage: HagoromoChan.Relay [--mcp-stdio]");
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
var tokenBytes = Encoding.ASCII.GetBytes(settings.GetOrCreateToken());
var builder = WebApplication.CreateBuilder(Array.Empty<string>());
builder.WebHost.ConfigureKestrel(server =>
{
    server.Listen(IPAddress.Loopback, RelaySettings.Port);
    server.Limits.MaxRequestBodySize = 256 * 1024;
});
builder.Logging.ClearProviders();
builder.Logging.AddSimpleConsole(options => options.SingleLine = true);
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
using var store = new ChatStore(settings.DatabasePath, RelaySettings.ChannelId);
builder.Services.AddSingleton(store);
builder.Services.AddSingleton<WebhookClient>();
builder.Services.AddSingleton<McpHandler>();
builder.Services.AddHostedService<EventDispatcher>();
var app = builder.Build();

app.Use(async (context, next) =>
{
    if (context.Connection.RemoteIpAddress is null ||
        !IPAddress.IsLoopback(context.Connection.RemoteIpAddress) ||
        context.Request.Headers.ContainsKey("Origin"))
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }

    if (context.Request.Path != "/health")
    {
        var authorization = context.Request.Headers.Authorization.ToString();
        var supplied = authorization.StartsWith("Bearer ", StringComparison.Ordinal)
            ? Encoding.ASCII.GetBytes(authorization[7..]) : Array.Empty<byte>();
        if (!CryptographicOperations.FixedTimeEquals(supplied, tokenBytes))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsJsonAsync(new ApiError("ローカル接続キーが一致しません。"));
            return;
        }
    }

    context.Response.Headers.CacheControl = "no-store";
    try
    {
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

var managedSession = Environment.GetEnvironmentVariable(RuntimeControl.SessionVariable);
app.MapGet("/health", () => Results.Json(new { service = "HagoromoChan", status = "ok", managedSession }));
app.MapGet("/api/status", (ChatStore store) => store.GetStatus());
app.MapGet("/api/messages", (long? after, int? limit, ChatStore store) =>
    store.ReadMessages(after ?? 0, limit ?? 100));
app.MapGet("/api/thread-changes", (long? after, int? limit, ChatStore store) =>
    store.ReadThreadChanges(after ?? 0, limit ?? 100));
app.MapPost(ConversationMessageRoutes.Legacy, (SendMessageRequest request, ChatStore store) =>
    request.Thread is null
        ? Results.Ok(store.AddUserMessage(request))
        : Results.BadRequest(new ApiError("スレッド宛ての送信には専用の送信先を使ってください。")));
app.MapPost(ConversationMessageRoutes.Threaded, (SendMessageRequest request, ChatStore store) =>
{
    if (request.Thread is null)
        return Results.BadRequest(new ApiError("スレッドの宛先を指定してください。"));
    try
    {
        return Results.Ok(store.AddUserMessage(request));
    }
    catch (KeyNotFoundException)
    {
        // Reserve 404 for a relay that does not implement this route.
        return Results.BadRequest(new ApiError("指定したスレッドが見つかりません。"));
    }
});
app.MapPost("/api/retry", (ChatStore store) =>
{
    store.RetryFailedDeliveries();
    return store.GetStatus();
});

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
await app.RunAsync();
