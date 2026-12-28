using HagoromoChan.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace HagoromoChan.Relay;

// Local authenticated Desktop-only routes. No provider account or conversation
// identifiers supplied by the caller are accepted as authority.
public static class CloudSendRoutes
{
    private static CloudSendStatus Status(CloudSendRecord row)=>new(row.Intent.RequestId,row.Intent.Target.ThreadId,
        row.Intent.Origin,row.Delivery,row.Correlation,row.CandidateUserId,row.CandidateAnswerId,row.CreatedAt,row.StartedAt);
    public static void MapCloudSendRoutes(this IEndpointRouteBuilder endpoints)
    {
        var routes=endpoints.MapGroup(CloudSendHttp.Prefix);
        routes.MapGet("/",(Guid readerSessionId,string threadId,HttpContext context)=>
        {
            var sender=context.RequestServices.GetService<CloudSendGateway>();
            if(sender is null)return Results.Json(new CloudSendThreadView(false,[]));
            try
            {
                return Results.Json(new CloudSendThreadView(sender.Available(readerSessionId,threadId),
                    sender.Status(readerSessionId,threadId).Select(Status).ToArray()));
            }
            catch(UnauthorizedAccessException){return Results.Json(new CloudSendThreadView(false,[]));}
        });
        routes.MapGet("/summary",(Guid readerSessionId,HttpContext context)=>
        {
            var sender=context.RequestServices.GetService<CloudSendGateway>();
            if(sender is null)return Results.Json(CloudSendQueueSummary.Empty);
            try{return Results.Json(sender.Summary(readerSessionId));}
            catch(UnauthorizedAccessException){return Results.Json(CloudSendQueueSummary.Empty);}
        });
        routes.MapPost("/",(CloudSendSubmitRequest request,HttpContext context)=>
        {
            var sender=context.RequestServices.GetService<CloudSendGateway>();
            if(sender is null)return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            try{return Results.Json(Status(sender.Submit(request)));}
            catch(UnauthorizedAccessException){return Results.StatusCode(StatusCodes.Status403Forbidden);}
        });
    }
}
