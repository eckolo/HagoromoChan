using System.ComponentModel;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
namespace PartnerBridge;

internal static class ReceiverHost
{
    internal static readonly object GrantKey=new();
    const int BodyMax=8192;
    static readonly Dictionary<string,string[]> Dot=new(StringComparer.Ordinal){
        ["partner_request_create"]=["request_id","partner","kind","query","expires_at"],
        ["partner_request_status"]=["request_id"],["partner_result_get"]=["request_id"]};
    static readonly Dictionary<string,string[]> Bot=new(StringComparer.Ordinal){
        ["partner_request_get"]=["request_id"],["partner_result_submit"]=["request_id","result_id","result"]};
    static readonly HashSet<string> Versions=new(StringComparer.Ordinal){"2025-03-26","2025-06-18","2025-11-25","2026-07-28"};
    static bool Exact(JsonElement obj,params string[] keys)=>obj.ValueKind==JsonValueKind.Object&&
        obj.EnumerateObject().Select(p=>p.Name).Order(StringComparer.Ordinal).SequenceEqual(keys.Order(StringComparer.Ordinal));
    static bool Allowed(JsonElement obj,params string[] keys)=>obj.ValueKind==JsonValueKind.Object&&
        obj.EnumerateObject().All(p=>keys.Contains(p.Name,StringComparer.Ordinal));
    static void Need(bool yes,string code,int status=400){if(!yes)throw new Denied(code,status);}
    static string? StringValue(JsonElement obj,string key)=>obj.ValueKind==JsonValueKind.Object&&obj.TryGetProperty(key,out var v)&&v.ValueKind==JsonValueKind.String?v.GetString():null;
    static void ValidateTree(JsonElement node,int depth,ref int count){
        Need(++count<=512&&depth<=12,"invalid_json");
        if(node.ValueKind==JsonValueKind.Object){
            var names=new HashSet<string>(StringComparer.Ordinal);
            foreach(var p in node.EnumerateObject()){
                Need(names.Add(p.Name),"duplicate_json_key");ValidateTree(p.Value,depth+1,ref count);
            }
        }else if(node.ValueKind==JsonValueKind.Array){
            foreach(var item in node.EnumerateArray())ValidateTree(item,depth+1,ref count);
        }else if(node.ValueKind==JsonValueKind.Number){
            Need(node.TryGetInt64(out long n)&&n>=-9007199254740991&&n<=9007199254740991,"invalid_json");
        }
    }
    // Transport parsing/version negotiation and response encoding belong to MCP SDK.
    // This layer admits only the finite synthetic role contract before SDK dispatch.
    static string ValidateEnvelope(JsonElement req,string role,IHeaderDictionary headers){
        int count=0;ValidateTree(req,0,ref count);
        Need(Allowed(req,"jsonrpc","id","method","params")&&StringValue(req,"jsonrpc")=="2.0","invalid_request");
        string? m=StringValue(req,"method");Need(m is not null,"invalid_request");
        bool hasId=req.TryGetProperty("id",out var id);
        if(hasId)Need(id.ValueKind==JsonValueKind.Number ||
            (id.ValueKind==JsonValueKind.String&&id.GetString()!.Length is >0 and <=128),"invalid_id");
        Need(hasId||m=="notifications/initialized","notification_denied");
        Need(!hasId||m!="notifications/initialized","invalid_notification");
        JsonElement args=req.TryGetProperty("params",out var pm)?pm:JsonSerializer.SerializeToElement(new{});
        Need(args.ValueKind==JsonValueKind.Object,"invalid_params");
        string? version=headers["MCP-Protocol-Version"].SingleOrDefault();
        Need(version is null||Versions.Contains(version),"unsupported_protocol");
        if(args.TryGetProperty("_meta",out var meta)) {
            Need(meta.ValueKind==JsonValueKind.Object,"invalid_meta");
            string? v=StringValue(meta,"io.modelcontextprotocol/protocolVersion");
            Need(v is null||Versions.Contains(v),"unsupported_protocol");
        }
        switch(m){
            case "initialize":
                Need(Allowed(args,"protocolVersion","capabilities","clientInfo","_meta"),"invalid_params");
                Need(StringValue(args,"protocolVersion") is string pv&&pv!="2026-07-28"&&Versions.Contains(pv),"unsupported_protocol");
                break;
            case "server/discover":case "ping":case "tools/list":case "notifications/initialized":
                Need(Allowed(args,"_meta"),"invalid_params");break;
            case "logging/setLevel":
                // SDK legacy initialize advertises its logging control automatically.
                // No application or SDK log providers are configured; no user data can be returned.
                Need(version is "2025-03-26" or "2025-06-18" or "2025-11-25","unsupported_method",405);
                Need(Allowed(args,"level","_meta")&&StringValue(args,"level") is "debug" or "info" or "notice" or "warning" or "error" or "critical" or "alert" or "emergency","invalid_params");
                break;
            case "tools/call":
                Need(Allowed(args,"name","arguments","_meta"),"invalid_params");
                string? tool=StringValue(args,"name");Need(tool is not null,"invalid_tool");
                var registry=role=="dot"?Dot:Bot;
                Need(registry.TryGetValue(tool!,out var keys),"forbidden_tool",403);
                Need(args.TryGetProperty("arguments",out var a)&&Exact(a,keys!),"invalid_arguments");
                Need(a.EnumerateObject().All(p=>p.Name=="result"?p.Value.ValueKind==JsonValueKind.Object:p.Value.ValueKind==JsonValueKind.String),"invalid_arguments");
                if(a.TryGetProperty("result",out var r))Need(Exact(r,"kind","input_digest","response")&&r.EnumerateObject().All(p=>p.Value.ValueKind==JsonValueKind.String),"invalid_arguments");
                break;
            default:throw new Denied("unsupported_method",405);
        }
        return m!;
    }

    internal static WebApplication Build(PartnerLedger ledger,Grant expected,int port){
        if(port is <=0 or >65535)throw new InvalidDataException("invalid port");
        AppContext.SetSwitch("ModelContextProtocol.AspNetCore.EnableLegacySse",false);
        var b=WebApplication.CreateSlimBuilder(new WebApplicationOptions{Args=[],ContentRootPath=AppContext.BaseDirectory,ApplicationName=typeof(ReceiverHost).Assembly.GetName().Name});
        b.Configuration.Sources.Clear();
        b.Configuration.AddInMemoryCollection();
        b.WebHost.UseSetting(WebHostDefaults.PreventHostingStartupKey,"true");
        b.WebHost.ConfigureKestrel(k=>{
            k.AddServerHeader=false;k.Listen(IPAddress.Loopback,port,o=>o.Protocols=HttpProtocols.Http1);
            k.Limits.MaxRequestBodySize=BodyMax;k.Limits.MaxConcurrentConnections=16;
            k.Limits.MaxRequestHeaderCount=32;k.Limits.RequestHeadersTimeout=TimeSpan.FromSeconds(5);k.Limits.KeepAliveTimeout=TimeSpan.FromSeconds(10);
        });
        b.Logging.ClearProviders();
        b.Services.AddSingleton(ledger);b.Services.AddHttpContextAccessor();
        var mcp=b.Services.AddMcpServer(o=>{o.ServerInfo=new Implementation{Name="partner-bridge-synthetic",Version="0.1.0"};o.Capabilities=new ServerCapabilities{Tools=new ToolsCapability()};})
            .WithHttpTransport(o=>{o.SessionMode=HttpServerSessionMode.Stateless;});
        if(expected.Role=="dot")mcp.WithTools<DotTools>();else if(expected.Role=="bot")mcp.WithTools<BotTools>();else throw new InvalidDataException("invalid role");
        var app=b.Build();
        var limiter=new FixedWindowRateLimiter(new FixedWindowRateLimiterOptions{PermitLimit=240,QueueLimit=0,Window=TimeSpan.FromMinutes(1),AutoReplenishment=true});
        app.Lifetime.ApplicationStopped.Register(limiter.Dispose);
        app.Use(async(c,next)=>{
            c.Response.Headers.CacheControl="no-store";c.Response.Headers["X-Content-Type-Options"]="nosniff";
            try{
                Need(c.Features.Get<IHttpRequestFeature>()?.RawTarget=="/mcp","not_found",404);
                Need(c.Connection.RemoteIpAddress is not null&&IPAddress.IsLoopback(c.Connection.RemoteIpAddress),"forbidden",403);
                Need(c.Request.Host.Value=="127.0.0.1:"+port,"forbidden_host",403);
                Need(!c.Request.Headers.ContainsKey("Origin"),"forbidden_origin",403);
                Need(c.Request.Method=="POST","method_not_allowed",405);
                using var lease=limiter.AttemptAcquire();Need(lease.IsAcquired,"rate_limited",429);
                foreach(var key in new[]{"Authorization","Accept","Content-Type","MCP-Protocol-Version","Mcp-Method","Mcp-Name"})
                    Need(c.Request.Headers[key].Count<=1,"duplicate_header");
                Need(!c.Request.Headers.ContainsKey("Mcp-Session-Id")&&!c.Request.Headers.ContainsKey("Last-Event-ID"),"session_unsupported");
                Need(!c.Request.Headers.ContainsKey("Content-Encoding"),"content_encoding_unsupported",415);
                string auth=c.Request.Headers.Authorization.ToString();
                Need(auth.StartsWith("Bearer ",StringComparison.Ordinal),"unauthorized",401);
                c.Items[GrantKey]=ledger.Authenticate(auth[7..],expected);
                Need(c.Request.HasJsonContentType(),"bad_content",415);
                Need(c.Request.ContentLength is null or <=BodyMax,"too_large",413);
                using var buffer=new MemoryStream();
                var bytes=new byte[2048];
                while(true){int n=await c.Request.Body.ReadAsync(bytes,c.RequestAborted);if(n==0)break;
                    Need(buffer.Length+n<=BodyMax,"too_large",413);buffer.Write(bytes,0,n);}
                buffer.Position=0;
                using(var doc=await JsonDocument.ParseAsync(buffer,new JsonDocumentOptions{MaxDepth=12},c.RequestAborted)){
                    string method=ValidateEnvelope(doc.RootElement,expected.Role,c.Request.Headers);
                    buffer.Position=0;
                    var original=c.Request.Body;c.Request.Body=buffer;
                    try{await next(c);}finally{c.Request.Body=original;}
                    // Only allowlisted method/version/media and status, no request/response body, ID, URL or headers.
                    var ver=c.Request.Headers["MCP-Protocol-Version"].ToString();
                    if(!Versions.Contains(ver))ver="legacy-or-unspecified";
                    var media=c.Response.ContentType?.Split(';')[0] switch{"application/json"=>"json","text/event-stream"=>"sse",_=>"other"};
                    Console.WriteLine($"probe role={expected.Role} method={method} version={ver} http={c.Response.StatusCode} media={media}");
                }
            }catch(Denied e){if(!c.Response.HasStarted){c.Response.StatusCode=e.Status;if(e.Status==401)c.Response.Headers.WWWAuthenticate="Bearer";await c.Response.WriteAsJsonAsync(new{error=e.Code});}}
            catch(JsonException){if(!c.Response.HasStarted){c.Response.StatusCode=400;await c.Response.WriteAsJsonAsync(new{error="invalid_json"});}}
            catch(Microsoft.AspNetCore.Http.BadHttpRequestException e){if(!c.Response.HasStarted){c.Response.StatusCode=e.StatusCode;await c.Response.WriteAsJsonAsync(new{error="bad_request"});}}
            catch(OperationCanceledException){}
            catch(Exception){if(!c.Response.HasStarted){c.Response.StatusCode=500;await c.Response.WriteAsJsonAsync(new{error="internal_error"});}}
        });
        app.MapMcp("/mcp");
        // Stop the actual listener on revoke/rotate/expiry. Transactions independently recheck.
        app.Lifetime.ApplicationStarted.Register(()=>_ = Task.Run(async()=>{
            while(!app.Lifetime.ApplicationStopping.IsCancellationRequested){
                try{await Task.Delay(500,app.Lifetime.ApplicationStopping);if(!ledger.ProcessValid(expected)){app.Lifetime.StopApplication();return;}}
                catch(OperationCanceledException){return;}
                catch{app.Lifetime.StopApplication();return;}
            }
        }));
        return app;
    }

    internal static CallToolResult Execute(IHttpContextAccessor context,Func<Grant,object> work){
        object data;bool error=false;
        try{
            if(context.HttpContext?.Items[GrantKey] is not Grant grant)throw new Denied("unauthorized",401);
            data=work(grant);
        }catch(Denied e){data=new{error=e.Code};error=true;}
        catch{data=new{error="internal_error"};error=true;}
        var json=JsonSerializer.SerializeToElement(data);
        return new CallToolResult{Content=[new TextContentBlock{Text=json.GetRawText()}],StructuredContent=json,IsError=error};
    }
}

[McpServerToolType]
internal sealed class DotTools{
    [McpServerTool(Name="partner_request_create",ReadOnly=false,Destructive=false,Idempotent=true,OpenWorld=false),Description("Register a single synthetic ping.")]
    public static CallToolResult Create(PartnerLedger ledger,IHttpContextAccessor context,string request_id,[Description("Exactly fumibato-probe.")] string partner,[Description("Exactly bridge_probe.")] string kind,[Description("PING: followed by a 32-character uppercase hex token.")] string query,[Description("UTC seconds, yyyy-MM-ddTHH:mm:ssZ, next 30 minutes.")] string expires_at)
        =>ReceiverHost.Execute(context,g=>ledger.Create(g,request_id,partner,kind,query,expires_at));
    [McpServerTool(Name="partner_request_status",ReadOnly=true,Destructive=false,Idempotent=true,OpenWorld=false),Description("Observe an exact synthetic request.")]
    public static CallToolResult Status(PartnerLedger ledger,IHttpContextAccessor context,string request_id)=>ReceiverHost.Execute(context,g=>ledger.RequestStatus(g,request_id));
    [McpServerTool(Name="partner_result_get",ReadOnly=true,Destructive=false,Idempotent=true,OpenWorld=false),Description("Read an exact stored synthetic pong.")]
    public static CallToolResult Result(PartnerLedger ledger,IHttpContextAccessor context,string request_id)=>ReceiverHost.Execute(context,g=>ledger.Result(g,request_id));
}
internal sealed record SyntheticResult(
    [property:JsonPropertyName("kind"),Description("Exactly bridge_probe.")] string Kind,
    [property:JsonPropertyName("input_digest"),Description("Exact SHA-256 from partner_request_get.")] string InputDigest,
    [property:JsonPropertyName("response"),Description("PONG: followed by the original 32-character uppercase hex token.")] string Response);
[McpServerToolType]
internal sealed class BotTools{
    [McpServerTool(Name="partner_request_get",ReadOnly=true,Destructive=false,Idempotent=true,OpenWorld=false),Description("Read a known live synthetic ping.")]
    public static CallToolResult Get(PartnerLedger ledger,IHttpContextAccessor context,string request_id)=>ReceiverHost.Execute(context,g=>ledger.Get(g,request_id));
    [McpServerTool(Name="partner_result_submit",ReadOnly=false,Destructive=false,Idempotent=true,OpenWorld=false),Description("Write one correlated synthetic result. It can require user approval.")]
    public static CallToolResult Submit(PartnerLedger ledger,IHttpContextAccessor context,string request_id,string result_id,SyntheticResult result)=>ReceiverHost.Execute(context,g=>ledger.Submit(g,request_id,result_id,JsonSerializer.SerializeToElement(result)));
}

