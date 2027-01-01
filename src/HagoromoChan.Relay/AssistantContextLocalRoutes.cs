using HagoromoChan.Contracts;

namespace HagoromoChan.Relay;

// No automatic queries. The local caller can explicitly request once per
// five-minute window. Read is a side-effect-free observation of the mailbox.
internal sealed class AssistantContextLocalService(AssistantContextExchange exchange,
    AssistantContextMcpHandler handler, Func<long> monotonic)
{
    private long? lastRequest;
    private int requesting;
    public const long MinimumRequestIntervalMs = 300000;
    public AssistantContextLocalView View() => exchange.LocalView();

    public async Task<(string Result, Guid? Session, Guid? Operation)> RequestAsync(CancellationToken stopping)
    {
        if (Interlocked.CompareExchange(ref requesting, 1, 0) != 0) return ("busy", null, null);
        try
        {
            var view = View();
            if (!view.Enabled || view.SessionId is null) return ("unavailable", null, null);
            var now = monotonic();
            if (now < 0 || lastRequest is long prior && (now < prior || now - prior < MinimumRequestIntervalMs))
                return ("throttled", null, null);
            if (view.PendingOperationId is not null) return ("busy", null, null);
            // Reserve before any potentially side-effecting dispatch. If the
            // registration changes concurrently or I/O is uncertain, do not
            // reopen this window and accidentally send a second wake.
            lastRequest = now;
            var wake = await handler.RequestAsync(stopping);
            if (wake is null) return ("busy", null, null);
            return ("accepted", wake.SessionId, wake.OperationId);
        }
        finally { Volatile.Write(ref requesting, 0); }
    }
}

internal static class AssistantContextLocalRoutes
{
    public static void MapAssistantContextRoutes(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup(AssistantContextHttp.Prefix);
        group.MapGet("/view", (AssistantContextLocalService service) => Results.Json(service.View()));
        group.MapPost("/request", async (HttpRequest request, AssistantContextLocalService service, IHostApplicationLifetime lifetime) =>
        {
            // No arbitrary parameters, body, callback, or remote authorization
            // can be supplied through this locally authenticated endpoint.
            if (request.HttpContext.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpRequestBodyDetectionFeature>()?.CanHaveBody == true ||
                request.ContentLength is > 0 || request.Headers.ContainsKey("Transfer-Encoding") || request.QueryString.HasValue)
                return Results.BadRequest();
            var (result, session, operation) = await service.RequestAsync(lifetime.ApplicationStopping);
            return result switch
            {
                "accepted" => Results.Json(new { sessionId = session, operationId = operation }, statusCode: StatusCodes.Status202Accepted),
                "throttled" => Results.StatusCode(StatusCodes.Status429TooManyRequests),
                "busy" => Results.StatusCode(StatusCodes.Status409Conflict),
                _ => Results.StatusCode(StatusCodes.Status403Forbidden)
            };
        });
    }
}
