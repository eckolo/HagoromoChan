using HagoromoChan.Contracts;

namespace HagoromoChan.Relay;

// Manual and candidate automatic reservations share one rate/busy boundary.
// The automatic local route has no Desktop timer caller yet.
// Read remains a side-effect-free observation of the mailbox.
internal sealed class AssistantContextLocalService(AssistantContextExchange exchange,
    AssistantContextMcpHandler handler, Func<long> monotonic, Func<bool>? automaticEnabled = null, bool oneAutomaticReservationOnly = false, long trialSessionQuietMs = 0)
{
    private long? lastRequest;
    private int requesting;
    private bool automaticTrialConsumed;
    private readonly AssistantContextRefreshPolicy refresh = new(monotonic());
    private (AssistantRefreshReservation Reservation, Guid Operation)? inFlightAutomatic;
    public const long MinimumRequestIntervalMs = 300000;
    public AssistantContextLocalView View() => exchange.LocalView();
    public bool DiagnosticEnabled => oneAutomaticReservationOnly;
    // Trial-only, authenticated local observation. No session/operation IDs,
    // snapshot, secret, callback URL, or task information is returned.
    public object DiagnosticView()
    {
        var evidence=exchange.DiagnosticSnapshot();
        var view=evidence.View;
        return new { enabled=view.Enabled, automaticEnabled=view.Enabled && automaticEnabled?.Invoke()==true,
            sessionPresent=view.SessionId.HasValue, pendingPresent=view.PendingOperationId.HasValue, leasePresent=view.Lease is not null,
            trialCapConsumed=view.Enabled && Volatile.Read(ref automaticTrialConsumed),
            sessionAgeMs=evidence.SessionAgeMs, pendingRemainingMs=evidence.PendingRemainingMs,
            sessionQuietMs=trialSessionQuietMs, history=evidence.History };
    }

    public Task<(string Result, Guid? Session, Guid? Operation)> RequestAsync(CancellationToken stopping)
        => RequestCoreAsync(false, false, stopping, null);

    // Explicit opt-in is an injected local authority, never inferred from the
    // request input. The local route provides no further authorization.
    internal Task<(string Result, Guid? Session, Guid? Operation)> RequestAutomaticAsync(bool presentationActive, CancellationToken stopping, Guid? expectedLocalSession = null)
        => RequestCoreAsync(true, presentationActive, stopping, expectedLocalSession);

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

    private async Task<(string Result, Guid? Session, Guid? Operation)> RequestCoreAsync(bool automatic, bool presentationActive, CancellationToken stopping, Guid? expectedLocalSession)
    {
        void Observe(ContextAutomaticDiagnostic outcome,bool attempted=false)
        { if(automatic)exchange.Diagnostics.Automatic(outcome,DateTimeOffset.UtcNow,attempted); }
        (string Result, Guid? Session, Guid? Operation) Return(string result,ContextAutomaticDiagnostic decision)
        { Observe(decision); return (result,null,null); }
        if (Interlocked.CompareExchange(ref requesting, 1, 0) != 0)
        { Observe(ContextAutomaticDiagnostic.Busy,true); return ("busy", null, null); }
        AssistantRefreshReservation? reservation = null;
        try
        {
            var view = View();
            Observe(ContextAutomaticDiagnostic.Attempted,true);
            var now = monotonic();
            ObserveAutomatic(view, now);
            if (stopping.IsCancellationRequested) return Return("unavailable",ContextAutomaticDiagnostic.Cancelled);
            if (!view.Enabled || view.SessionId is null) return Return("unavailable",ContextAutomaticDiagnostic.NoSession);
            if (expectedLocalSession is Guid expected && (expected == Guid.Empty || view.SessionId != expected))
                return Return("unavailable",ContextAutomaticDiagnostic.WrongSession);
            // Shared floor, checked before taking the optional reservation.
            if (now < 0 || lastRequest is long prior && (now < prior || now - prior < MinimumRequestIntervalMs))
                return Return("throttled",ContextAutomaticDiagnostic.Throttled);
            if (view.PendingOperationId is not null) return Return("busy",ContextAutomaticDiagnostic.Pending);
            if (automatic)
            {
                // Verification branch: consume the only automatic reservation
                // before any potentially side-effecting dispatch. A failed
                // wake or a new session cannot reopen the trial in this process.
                if(oneAutomaticReservationOnly && automaticTrialConsumed)return Return("not_due",ContextAutomaticDiagnostic.TrialConsumed);
                // Only the diagnostic trial adds a quiet interval after the
                // exact challenged registration. It buys time to read the
                // active session before one auto reservation can be consumed.
                if(oneAutomaticReservationOnly && trialSessionQuietMs>0 &&
                    (exchange.VerifiedAgeMs(view.SessionId.Value) is not long age || age<trialSessionQuietMs))
                    return Return("not_due",ContextAutomaticDiagnostic.SessionQuiet);
                var opted=automaticEnabled?.Invoke()==true;
                reservation = refresh.TryReserve(new(view.Enabled, opted,
                    presentationActive, view.SessionId, view.PendingOperationId is not null, view.Lease?.ExpiresAtMs), now);
                if (reservation is null)
                    return Return("not_due",!opted?ContextAutomaticDiagnostic.NotOptedIn:!presentationActive?ContextAutomaticDiagnostic.PresentationInactive:ContextAutomaticDiagnostic.NotDue);
                if(oneAutomaticReservationOnly)Volatile.Write(ref automaticTrialConsumed,true);
                Observe(ContextAutomaticDiagnostic.Reserved);
            }
            // The manual and automatic request paths both consume this exact
            // shared slot before any side-effecting dispatch.
            lastRequest = now;
            var wake = await handler.RequestAsync(stopping, reservation?.Session,automatic,reservation?.DeadlineMs);
            if (wake is null)
            {
                if (reservation is { } reserved)
                    refresh.Complete(reserved, AssistantRefreshOutcome.NotDispatched, monotonic());
                return Return("busy",ContextAutomaticDiagnostic.NotDispatched);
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
            Observe(ContextAutomaticDiagnostic.WakeReturned);
            return ("accepted", wake.SessionId, wake.OperationId);
        }
        catch
        {
            Observe(ContextAutomaticDiagnostic.Exception);
            if (reservation is { } reserved)
                refresh.Complete(reserved, AssistantRefreshOutcome.Unavailable, monotonic());
            throw;
        }
        finally { Volatile.Write(ref requesting, 0); }
    }
}

internal static class AssistantContextLocalRoutes
{
    private static bool InvalidRequest(HttpRequest request) =>
        request.HttpContext.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpRequestBodyDetectionFeature>()?.CanHaveBody == true ||
        request.ContentLength is > 0 || request.Headers.ContainsKey("Transfer-Encoding") || request.QueryString.HasValue;

    private static IResult Result((string Result, Guid? Session, Guid? Operation) result) => result.Result switch
    {
        "accepted" => Results.Json(new { sessionId = result.Session, operationId = result.Operation }, statusCode: StatusCodes.Status202Accepted),
        "throttled" => Results.StatusCode(StatusCodes.Status429TooManyRequests),
        "busy" => Results.StatusCode(StatusCodes.Status409Conflict),
        _ => Results.StatusCode(StatusCodes.Status403Forbidden)
    };

    public static void MapAssistantContextRoutes(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup(AssistantContextHttp.Prefix);
        group.MapGet("/view", (AssistantContextLocalService service) => Results.Json(service.View()));
        group.MapGet("/diagnostics", (AssistantContextLocalService service) =>
            service.DiagnosticEnabled ? Results.Json(service.DiagnosticView()) : (IResult)Results.NotFound());
        group.MapPost("/request", async (HttpRequest request, AssistantContextLocalService service, IHostApplicationLifetime lifetime) =>
        {
            // No arbitrary parameters, body, callback, or remote authorization
            // can be supplied through this locally authenticated endpoint.
            if (InvalidRequest(request)) return Results.BadRequest();
            return Result(await service.RequestAsync(lifetime.ApplicationStopping));
        });
        group.MapPost("/request/automatic/{session:guid}", async (Guid session, HttpRequest request,
            AssistantContextLocalService service, IHostApplicationLifetime lifetime) =>
        {
            if (InvalidRequest(request) || session == Guid.Empty) return Results.BadRequest();
            // A normal local bearer caller may present only the exact observed
            // session and a coarse active-presentation hint. The relay itself
            // independently requires the startup + current profile opt-in,
            // verified scope, shared rate and pending boundaries.
            return Result(await service.RequestAutomaticAsync(true, lifetime.ApplicationStopping, session));
        });
    }
}
