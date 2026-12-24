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
        routes.MapGet("/view", (CloudReadSession session) => session.View());
        routes.MapPost("/history", async (CloudReadHistoryRequest request, CloudReadSession session,
            CancellationToken cancellationToken) =>
        {
            try
            {
                await session.RequestHistoryAsync(request.SessionId, request.ThreadId,
                    request.BeforeMessageId, cancellationToken);
                return Results.NoContent();
            }
            catch (UnauthorizedAccessException) { return Results.StatusCode(StatusCodes.Status403Forbidden); }
        });
    }
}
