using HagoromoChan.Contracts;
using Microsoft.AspNetCore.Http.Features;

namespace HagoromoChan.Relay;

public static class MessageSubmission
{
    // Applies after the existing loopback and token checks, only to local uploads.
    public static void ApplyBodyLimit(HttpContext context, ChatStore store)
    {
        if (HttpMethods.IsPost(context.Request.Method) &&
            (context.Request.Path == ConversationMessageRoutes.Legacy ||
             context.Request.Path == ConversationMessageRoutes.Threaded) &&
            store.CanAcceptExtendedBodies() &&
            context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = ConversationTextLimits.ExtendedHttpRequestBytes;
    }

    public static void MapRoutes(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost(ConversationMessageRoutes.Legacy, (SendMessageRequest request, ChatStore store) =>
            request.Thread is null
                ? Results.Ok(store.AddUserMessage(request))
                : Results.BadRequest(new ApiError("スレッド宛ての送信には専用の送信先を使ってください。")));
        endpoints.MapPost(ConversationMessageRoutes.Threaded, (SendMessageRequest request, ChatStore store) =>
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
    }
}
