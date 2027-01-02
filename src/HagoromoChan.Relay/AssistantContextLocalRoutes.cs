using HagoromoChan.Contracts;

namespace HagoromoChan.Relay;

// Manual and candidate automatic reservations share one rate/busy boundary.
// The automatic caller is not exposed by HTTP or wired to a timer yet.
// Read remains a side-effect-free observation of the mailbox.
internal sealed class AssistantContextLocalService(AssistantContextExchange exchange,
    AssistantContextMcpHandler handler, Func<long> monotonic, Func<bool>? automaticEnabled = null)
{
    private long? lastRequest;
    private int requesting;
    private readonly AssistantContextRefreshPolicy refresh = new(monotonic());
    private (AssistantRefreshReservation Reservation, Guid Operation)? inFlightAutomatic;
    public const long MinimumRequestIntervalMs = 300000;
    public AssistantContextLocalView View() => exchange.LocalView();

    public Task<(string Result, Guid? Session, Guid? Operation)> RequestAsync(CancellationToken stopping)
        => RequestCoreAsync(false, false, stopping);

    // Explicit opt-in is an injected local authority, never inferred from the
    // request input. This internal path has no live UI/HTTP caller in this unit.
    internal Task<(string Result, Guid? Session, Guid? Operation)> RequestAutomaticAsync(bool presentationActive, CancellationToken stopping)
        => RequestCoreAsync(true, presentationActive, stopping);

    private void ObserveAutomatic(AssistantContextLocalView view, long now)
    {
        if (inFlightAutomatic is not { } observed) return;
        AssistantRefreshOutcome? outcome = null;
        if (!view.Enabled || view.SessionId != observed.Reservation.Session)
            outcome = AssistantRefreshOutcome.AuthorizationLost;
        else if (view.Lease is { } lease && lease.OperationId == observed.Operation && lease.ExpiresAtMs > now)
            outcome = AssistantRefreshOutcome.VerifiedSnapshot;
        else if (view.PendingOperationId != observed.Operation || now >= observed.Reservation.DeadlineMs)
            outcome = AssistantRefreshOutcome.Unavailable;
        if (outcome is { } completed)
        {
            refresh.Complete(observed.Reservation, completed, now);
            inFlightAutomatic = null;
        }
    }

    private async Task<(string Result, Guid? Session, Guid? Operation)> RequestCoreAsync(bool automatic, bool presentationActive, CancellationToken stopping)
    {
        if (Interlocked.CompareExchange(ref requesting, 1, 0) != 0) return ("busy", null, null);
        AssistantRefreshReservation? reservation = null;
        try
        {
            var view = View();
            var now = monotonic();
            ObserveAutomatic(view, now);
            if (stopping.IsCancellationRequested || !view.Enabled || view.SessionId is null)
                return ("unavailable", null, null);
            // Shared floor, checked before taking the optional reservation.
            if (now < 0 || lastRequest is long prior && (now < prior || now - prior < MinimumRequestIntervalMs))
                return ("throttled", null, null);
            if (view.PendingOperationId is not null) return ("busy", null, null);
            if (automatic)
            {
                // Default OFF even if the caller supplies presentation state.
                reservation = refresh.TryReserve(new(view.Enabled, automaticEnabled?.Invoke() == true,
                    presentationActive, view.SessionId, view.PendingOperationId is not null, view.Lease?.ExpiresAtMs), now);
                if (reservation is null) return ("not_due",null,null);
            }
            // The manual and automatic request paths both consume this exact
            // shared slot before any side-effecting dispatch.
            lastRequest = now;
            var wake = await handler.RequestAsync(stopping, reservation?.Session);
            if (wake is null)
            {
                if (reservation is { } reserved)
                    refresh.Complete(reserved, AssistantRefreshOutcome.NotDispatched, monotonic());
                return ("busy", null, null);
            }
            if (reservation is { } accepted)
            {
                if (wake.SessionId != accepted.Session)
                    refresh.Complete(accepted, AssistantRefreshOutcome.AuthorizationLost, monotonic());
                else
                {
                    inFlightAutomatic = (accepted, wake.OperationId);
                    // Accept a matching result that arrived before HTTP return;
                    // HTTP acceptance alone can never count as a result.
                    ObserveAutomatic(View(), monotonic());
                }
            }
            return ("accepted", wake.SessionId, wake.OperationId);
        }
        catch
        {
            if (reservation is { } reserved)
                refresh.Complete(reserved, AssistantRefreshOutcome.Unavailable, monotonic());
            throw;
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
