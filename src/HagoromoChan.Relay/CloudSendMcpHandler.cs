using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using HagoromoChan.Contracts;

namespace HagoromoChan.Relay;

// Shared transport, distinct verified event subscription and operation leases.
public sealed class CloudSendMcpHandler(CloudSendGateway gateway, WebhookClient? client = null) : IDisposable
{
    public const string EventName="cloud.send.requested";
    public const string ChannelId="hagoromo-cloud-sender";
    private readonly WebhookClient webhooks=client??new();
    private readonly SemaphoreSlim subscribe=new(1,1);
    private static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web)
        { UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow };
    private static readonly string[] ToolNames=[
        "get_pending_cloud_send","complete_cloud_send_boundary","claim_cloud_send",
        "finish_cloud_send","complete_cloud_send_observation","record_cloud_dot_origin","stop_unclaimed_cloud_send"];

    internal static bool Handles(string method,JsonElement p)
    {
        if(p.ValueKind!=JsonValueKind.Object || !p.TryGetProperty("name",out var name) ||
            name.ValueKind!=JsonValueKind.String) return false;
        return method switch
        {
            "tools/call"=>ToolNames.Contains(name.GetString(),StringComparer.Ordinal),
            "events/subscribe" or "events/unsubscribe"=>name.GetString()==EventName,
            _=>false
        };
    }

    private static object Uuid()=>new {type="string",format="uuid"};
    internal static object[] ToolDefinitions()
    {
        object Define(string name,string description,Dictionary<string,object>? extra=null,bool read=false)
        {
            Dictionary<string,object> properties=new() {["session_id"]=Uuid(),["operation_id"]=Uuid(),["request_id"]=Uuid()};
            if(extra is not null)
            {
                properties["target"]=new {type="object",description="Exact target returned by get_pending_cloud_send: threadId, identity(provider/accountScope/conversationId), kind."};
                properties["grant_binding"]=new {type="string"};
                foreach(var pair in extra) properties[pair.Key]=pair.Value;
            }
            return new {name,description,inputSchema=new {type="object",properties,required=properties.Keys.ToArray(),additionalProperties=false},
                annotations=new {readOnlyHint=read,destructiveHint=false,idempotentHint=true,openWorldHint=false}};
        }
        return [
            Define(ToolNames[0],"Read only the exact authenticated pending cloud send operation. Wake is not permission.",read:true),
            Define(ToolNames[1],"Return exact provider pre-send boundary or null if unavailable; no provider send.",
                new(){["boundary"]=new {type=new[]{"object","null"},description="latestTurnId, knownTurnIds, knownUserIds, verifiedEmpty."}}),
            Define(ToolNames[2],"Consume the durable provider-send claim once. Invoke the official provider send only if claimed=true and exact echoed intent matches. No retries of provider send.",new()),
            Define(ToolNames[3],"Report exact provider send operation result. No receipt turn identity is fabricated. Report unknown for timeout or uncertainty; never re-send.",
                new(){["delivery"]=new {type="string",@enum=new[]{"accepted","unknown","rejected"}},
                    ["accepted_conversation_id"]=new {type=new[]{"string","null"}}}),
            Define(ToolNames[4],"Return complete exact post-boundary native turn evidence, or incomplete range. Does not assert authoritative receipt association.",
                new(){["evidence"]=new {type="object",description="target, completeRange, reachedBoundaryTurnId, reachedVerifiedEmpty, newTurns[] with turnId/userId/userText/userTextComplete/completed/completeAgentIds/allItemsKnown."}}),
            Define(ToolNames[6],"Stop an exact local UserSsp request before its durable claim. Never use after claim, timeout or unknown provider result. A terminal not-sent status is recorded with the pre-invocation reason; no provider send.",
                new(){["intent"]=new {type="object",description="Exact pending intent (requestId, target, text, origin), unmodified."},
                    ["reason"]=new {type="string",@enum=new[]{"provider_busy","provider_unavailable","boundary_changed"}}}),
            new {
                name="record_cloud_dot_origin",description="Record metadata only for a separately owner-authorized direct PC send already attempted, using its exact pre-send boundary and observed receipt. This never invokes or queues a provider send. The result allows provisional origin matching only.",
                inputSchema=new {type="object",properties=new {request_id=Uuid(),conversation_id=Uuid(),
                    kind=new {type="string",@enum=new[]{"chat","work"}},text=new {type="string",maxLength=65536},
                    boundary=new {type="object",description="Exact pre-send latestTurnId, knownTurnIds, knownUserIds, verifiedEmpty."},
                    delivery=new {type="string",@enum=new[]{"accepted","unknown"}},
                    accepted_conversation_id=new {type=new[]{"string","null"}}},
                    required=new[]{"request_id","conversation_id","kind","text","boundary","delivery","accepted_conversation_id"},additionalProperties=false},
                annotations=new {readOnlyHint=false,destructiveHint=false,idempotentHint=true,openWorldHint=false}
            }
        ];
    }

    internal static object[] EventDefinitions()=>[new {
        name=EventName,description="An independently verified cloud send phase is pending. Only the protected pending operation identifies the exact local request.",
        delivery=new[]{"webhook"},
        inputSchema=new {type="object",properties=new {channel_id=new {type="string",@enum=new[]{ChannelId}}},
            required=new[]{"channel_id"},additionalProperties=false},
        payloadSchema=new {type="object",properties=new {channel_id=new {type="string",@enum=new[]{ChannelId}},
            session_id=Uuid(),operation_id=Uuid(),request_id=Uuid()},
            required=new[]{"channel_id","session_id","operation_id","request_id"},additionalProperties=false}
    }];

    public Task SendWakeAsync(Subscription subscription,CloudSendWake wake,CancellationToken token)=>
        webhooks.SendCloudSendWakeAsync(subscription,wake,token);

    public async Task<object?> HandleAsync(JsonElement request,CancellationToken token)
    {
        if(request.ValueKind!=JsonValueKind.Object || !request.TryGetProperty("id",out var id)) return null;
        var key=id.Clone();
        try
        {
            if(String(request,"jsonrpc")!="2.0") return Error(key,-32600,"Invalid protocol.");
            var p=Object(request,"params");
            object result=String(request,"method") switch
            {
                "tools/call"=>Call(p),
                "events/subscribe"=>await Subscribe(p,token),
                "events/unsubscribe"=>await Unsubscribe(p,token),
                _=>throw new ValidationException("Invalid send method.")
            };
            return new {jsonrpc="2.0",id=key,result};
        }
        catch(UnauthorizedAccessException){return Error(key,-32001,"Cloud send operation not authorized.");}
        catch(ConflictException){return Error(key,-32000,"Cloud send operation conflicts.");}
        catch(WebhookDeliveryException){return Error(key,-32015,"Cloud send callback verification failed.");}
        catch(Exception e) when(e is KeyNotFoundException or ValidationException or JsonException or ArgumentException or FormatException or InvalidOperationException)
        {return Error(key,-32602,"Invalid cloud send operation.");}
    }

    private object Call(JsonElement p)
    {
        var name=String(p,"name");
        var args=Object(p,"arguments");
        if(name=="record_cloud_dot_origin")
        {
            Exact(args,"request_id","conversation_id","kind","text","boundary","delivery","accepted_conversation_id");
            var receipt=String(args,"delivery") switch
            {
                "accepted"=>CloudSendDelivery.Accepted,"unknown"=>CloudSendDelivery.Unknown,
                _=>throw new ValidationException("Invalid origin receipt.")
            };
            var recorded=gateway.RecordDotOrigin(ParseId(args,"request_id"),String(args,"conversation_id"),
                String(args,"kind"),String(args,"text"),Deserialize<CloudSendBoundary>(args,"boundary"),receipt,
                args.GetProperty("accepted_conversation_id").ValueKind==JsonValueKind.Null?null:String(args,"accepted_conversation_id"));
            return Result(new {recorded=true,request_id=recorded.Intent.RequestId,thread_id=recorded.Intent.Target.ThreadId});
        }
        Guid session=ParseId(args,"session_id"),operation=ParseId(args,"operation_id"),request=ParseId(args,"request_id");
        if(name==ToolNames[0])
        {
            Exact(args,"session_id","operation_id","request_id");
            return Result(new {operation=gateway.Pending(session,operation,request)});
        }
        var target=Deserialize<CloudSendTarget>(args,"target");
        var binding=String(args,"grant_binding");
        switch(name)
        {
            case "complete_cloud_send_boundary":
                Exact(args,"session_id","operation_id","request_id","target","grant_binding","boundary");
                var boundary=args.GetProperty("boundary").ValueKind==JsonValueKind.Null?null:
                    Deserialize<CloudSendBoundary>(args,"boundary");
                gateway.CompleteBoundary(session,operation,request,target,binding,boundary);
                return Result(new {accepted=true});
            case "claim_cloud_send":
                Exact(args,"session_id","operation_id","request_id","target","grant_binding");
                return Result(gateway.Claim(session,operation,request,target,binding));
            case "stop_unclaimed_cloud_send":
                Exact(args,"session_id","operation_id","request_id","target","grant_binding","intent","reason");
                var reason=String(args,"reason") switch
                {
                    "provider_busy"=>CloudSendStopReason.ProviderBusy,
                    "provider_unavailable"=>CloudSendStopReason.ProviderUnavailable,
                    "boundary_changed"=>CloudSendStopReason.BoundaryChanged,
                    _=>throw new ValidationException("Invalid preclaim stop reason.")
                };
                gateway.StopUnclaimed(session,operation,request,target,binding,
                    Deserialize<CloudSendWorkerIntent>(args,"intent"),reason);
                return Result(new {accepted=true});
            case "finish_cloud_send":
                Exact(args,"session_id","operation_id","request_id","target","grant_binding","delivery","accepted_conversation_id");
                var delivery=String(args,"delivery") switch
                {
                    "accepted"=>CloudSendDelivery.Accepted,"unknown"=>CloudSendDelivery.Unknown,
                    "rejected"=>CloudSendDelivery.Rejected,_=>throw new ValidationException("Invalid delivery.")
                };
                // Only a formal non-acceptance receipt is ever treated as rejected;
                // the current PC adapter never supplies that weaker error shape.
                if(delivery==CloudSendDelivery.Rejected) throw new ValidationException("Unverified negative receipt.");
                gateway.Finish(session,operation,request,target,binding,delivery,
                    args.GetProperty("accepted_conversation_id").ValueKind==JsonValueKind.Null?null:String(args,"accepted_conversation_id"));
                return Result(new {accepted=true});
            case "complete_cloud_send_observation":
                Exact(args,"session_id","operation_id","request_id","target","grant_binding","evidence");
                gateway.CompleteObservation(session,operation,request,target,binding,
                    Deserialize<CloudSendObservation>(args,"evidence"));
                return Result(new {accepted=true});
            default: throw new ValidationException("Unknown cloud send tool.");
        }
    }

    private async Task<object> Subscribe(JsonElement p,CancellationToken token)
    {
        var callback=Callback(p,true);
        if(p.TryGetProperty("cursor",out var cursor) && cursor.ValueKind!=JsonValueKind.Null)
            throw new ValidationException("Cloud send events do not replay from a cursor.");
        var duration=TimeSpan.FromDays(7);
        if(p.TryGetProperty("ttlMs",out var ttl) && ttl.ValueKind!=JsonValueKind.Null)
        {
            if(!ttl.TryGetInt64(out var ms)||ms<=0) throw new ValidationException("Invalid lifetime.");
            duration=TimeSpan.FromMilliseconds(Math.Min(ms,duration.TotalMilliseconds));
        }
        var registration=new Subscription(SubscriptionId(callback.Url),callback.Url,callback.Secret!,DateTimeOffset.UtcNow.Add(duration));
        await subscribe.WaitAsync(token);
        try
        {
            WebhookClient.ValidateSubscription(registration);
            await webhooks.VerifyAsync(registration,token);
            var registered=gateway.RegisterVerified(registration with {RefreshBefore=DateTimeOffset.UtcNow.Add(duration)});
            return new {id=registered.Id,refreshBefore=registered.RefreshBefore,cursor=(string?)null,truncated=false};
        }
        finally{subscribe.Release();}
    }
    private async Task<object> Unsubscribe(JsonElement p,CancellationToken token)
    {
        var callback=Callback(p,false);
        await subscribe.WaitAsync(token);
        try{gateway.RemoveRegistration(SubscriptionId(callback.Url));return new {};}
        finally{subscribe.Release();}
    }
    private static (string Url,string? Secret) Callback(JsonElement p,bool secret)
    {
        if(String(p,"name")!=EventName) throw new ValidationException("Wrong event.");
        var args=Object(p,"arguments");Exact(args,"channel_id");
        if(String(args,"channel_id")!=ChannelId) throw new ValidationException("Wrong channel.");
        var delivery=Object(p,"delivery");
        if(String(delivery,"mode")!="webhook") throw new ValidationException("Wrong delivery.");
        return(WebhookClient.ValidateCallbackUri(String(delivery,"url")).AbsoluteUri,secret?String(delivery,"secret"):null);
    }
    private static string SubscriptionId(string url)=>"cloud_sender_"+Convert.ToHexStringLower(
        SHA256.HashData(Encoding.UTF8.GetBytes(url+"\n"+EventName+"\n"+ChannelId)));
    private static string String(JsonElement obj,string key)=>
        obj.ValueKind==JsonValueKind.Object && obj.TryGetProperty(key,out var value) &&
        value.ValueKind==JsonValueKind.String && value.GetString() is {Length:>0} s?s:throw new ValidationException("Invalid string.");
    private static JsonElement Object(JsonElement obj,string key)=>
        obj.ValueKind==JsonValueKind.Object && obj.TryGetProperty(key,out var value) &&
        value.ValueKind==JsonValueKind.Object?value:throw new ValidationException("Invalid object.");
    private static Guid ParseId(JsonElement obj,string key)=>Guid.TryParseExact(String(obj,key),"D",out var id) && id!=Guid.Empty?
        id:throw new ValidationException("Invalid operation ID.");
    private static T Deserialize<T>(JsonElement obj,string key) where T:class =>
        Object(obj,key).Deserialize<T>(Json)??throw new ValidationException("Invalid data.");
    private static void Exact(JsonElement obj,params string[] keys)
    {
        var names=obj.EnumerateObject().Select(x=>x.Name).ToArray();
        if(names.Length!=keys.Length || !names.ToHashSet(StringComparer.Ordinal).SetEquals(keys))
            throw new ValidationException("Unexpected parameter.");
    }
    private static object Result(object payload)=>new {
        content=new[]{new {type="text",text=JsonSerializer.Serialize(payload,Json)}},structuredContent=payload};
    private static object Error(JsonElement id,int code,string message)=>new {jsonrpc="2.0",id,error=new {code,message}};
    public void Dispose(){subscribe.Dispose();webhooks.Dispose();}
}
