using HagoromoChan.Contracts;

namespace HagoromoChan.Relay;

// The host's existing loopback/bearer/Origin middleware protects the local
// view. No endpoint accepts an account scope, invokes an arbitrary operation,
// grants reader authority or lets the Dot MCP session submit provider data.
public static class CloudReadRoutes
{
    public static void MapCloudReadRoutes(this IEndpointRouteBuilder endpoints)
    {
        var routes = endpoints.MapGroup(CloudReadHttp.Prefix);
        routes.MapGet("/activity", (CloudReadSession session) => Results.Json(session.Activity.Snapshot()));
        routes.MapGet("/view", (CloudReadSession session, Guid? sessionId, long? revision) =>
        {
            var view = session.ViewIfChanged(sessionId, revision);
            return view is null ? Results.NoContent() : Results.Json(view);
        });
        routes.MapPost("/view", (CloudReadViewRequest request, CloudReadSession session) =>
        {
            try
            {
                if (request.BookmarkMessageIds is null) return Results.BadRequest();
                var view = session.ViewIfChanged(request.SessionId, request.Revision, request.BookmarkMessageIds);
                return view is null ? Results.NoContent() : Results.Json(view);
            }
            catch (ValidationException) { return Results.BadRequest(); }
        });
        routes.MapPost("/read", (CloudReadMarkRequest request, CloudReadSession session) =>
        {
            try { session.MarkRead(request.SessionId, request.MessageIds, request.Bookmark); return Results.NoContent(); }
            catch (UnauthorizedAccessException) { return Results.StatusCode(StatusCodes.Status403Forbidden); }
        });
        routes.MapPost("/history", async (CloudReadHistoryRequest request, CloudReadSession session,
            IHostApplicationLifetime lifetime, ILogger<CloudReadSession> logger) =>
        {
            try
            {
                // The coordinator validates scope and claims Loading before
                // the first asynchronous provider call. Do not couple that
                // long-lived operation to the HTTP client's ten-second
                // timeout or request disconnect.
                var work = session.RequestHistoryAsync(request.SessionId, request.ThreadId,
                    request.BeforeMessageId, lifetime.ApplicationStopping, userInitiated: request.UserInitiated);
                if (work.IsCompleted)
                {
                    await work;
                    return Results.NoContent();
                }
                _ = ObserveHistoryAsync(work, logger, lifetime.ApplicationStopping);
                return Results.Accepted();
            }
            catch (UnauthorizedAccessException) { return Results.StatusCode(StatusCodes.Status403Forbidden); }
            catch (KeyNotFoundException) { return Results.NotFound(); }
            catch (ValidationException) { return Results.BadRequest(); }
        });
    }

    private static async Task ObserveHistoryAsync(Task work, ILogger logger, CancellationToken stopping)
    {
        try { await work; }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
        catch (Exception error)
        {
            // No private bodies, cursor strings, or credentials in logs.
            logger.LogWarning("Cloud history operation ended unexpectedly: {ErrorType}", error.GetType().Name);
        }
    }
}
