using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
namespace PartnerBridge;

// Local owner, no persistent or exported connector grant, no remote or clipboard I/O.
internal static class LocalSelfTest
{
    const string Version="2026-07-28";
    const string MetaVersion="io.modelcontextprotocol/protocolVersion";
    const string MetaCapabilities="io.modelcontextprotocol/clientCapabilities";
    static readonly TimeSpan Budget=TimeSpan.FromSeconds(45);
    static void Need(bool value,string code){if(!value)throw new Denied(code);}
    static byte[] Fingerprint(PrivateStorage s){s.ValidateDatabase();using var f=File.OpenRead(s.DatabasePath);return SHA256.HashData(f);}
    static IPEndPoint[] Bindings(int port)=>IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Where(x=>x.Port==port).ToArray();
    static void FreePorts(int botPort,int dotPort)=>Need(Bindings(botPort).Length==0&&Bindings(dotPort).Length==0,"probe_port_in_use");
    static string Stamp(long seconds)=>DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'",CultureInfo.InvariantCulture);

    // Optional pause/shorter budget only for separately compiled fault-injection checks.
    // The Windows entry point passes neither. No listener is registered for Dot.
    internal static async Task<object> RunAsync(PrivateStorage real,int botPort,int dotPort,
        Func<CancellationToken,Task>? pauseAfterStart=null,TimeSpan? testBudget=null)
    {
        Need(!real.IsTrial&&botPort!=dotPort&&botPort is >0 and <=65535&&dotPort is >0 and <=65535,"invalid_self_test");
        using var management=real.LockManagement();
        using var botLock=real.LockRole("bot");
        using var dotLock=real.LockRole("dot");
        Need(File.Exists(real.DatabasePath),"run_status_first");
        byte[] before=Fingerprint(real);
        var realLedger=new PartnerLedger(real);
        Need(!realLedger.HasActiveGrant(),"active_grant");
        FreePorts(botPort,dotPort);
        Need(CryptographicOperations.FixedTimeEquals(before,Fingerprint(real)),"production_database_changed");

        PrivateStorage? trial=null;PartnerLedger? ledger=null;WebApplication? host=null;
        bool revoked=false,stopped=false,removed=false,unchanged=false,passed=false;
        int unauthorized=0,discovery=0,tools=0;
        try{
            using var limit=new CancellationTokenSource(testBudget is { } b&&b>TimeSpan.Zero&&b<Budget?b:Budget);
            var ct=limit.Token;
            trial=real.CreateTrial();ledger=new PartnerLedger(trial);
            // Hex bearer remains process memory only, and never enters output or args.
            byte[] random=RandomNumberGenerator.GetBytes(32);
            string token;
            try{token=Convert.ToHexStringLower(random);}finally{CryptographicOperations.ZeroMemory(random);}
            byte[] hash=PartnerLedger.HashMaskedToken(token.AsSpan());
            try{ledger.RotateTrial("bot",hash);}finally{CryptographicOperations.ZeroMemory(hash);}
            // No bearer preimage is exported/needed for local Dot administration.
            ledger.RotateTrial("dot",RandomNumberGenerator.GetBytes(32));
            var dot=ledger.StartGrant("dot");
            var bot=ledger.StartGrant("bot");
            string rid=Guid.NewGuid().ToString("D"),query="PING:"+Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
            string expires=Stamp(DateTimeOffset.UtcNow.ToUnixTimeSeconds()+PartnerLedger.TrialGrantLifetime);
            var pending=JsonSerializer.SerializeToElement(ledger.Create(dot,rid,PartnerLedger.Partner,PartnerLedger.Kind,query,expires));
            Need(pending.GetProperty("state").GetString()=="pending","probe_create_failed");
            host=ReceiverHost.Build(ledger,bot,botPort);
            await host.StartAsync(ct);
            var bound=Bindings(botPort);
            Need(bound.Length==1&&bound[0].Address.Equals(IPAddress.Loopback)&&Bindings(dotPort).Length==0,"probe_binding_mismatch");
            if(pauseAfterStart is not null)await pauseAfterStart(ct);
            using var client=new HttpClient(new SocketsHttpHandler{UseProxy=false,AllowAutoRedirect=false,UseCookies=false,ConnectTimeout=TimeSpan.FromSeconds(2)}){
                BaseAddress=new Uri($"http://127.0.0.1:{botPort}"),Timeout=TimeSpan.FromSeconds(5),MaxResponseContentBufferSize=16384
            };
            var noAuth=await Call(client,"tools/list",new{},null,ct);
            unauthorized=noAuth.status;Need(unauthorized==401,"probe_unauthorized_failed");
            var discover=await Call(client,"server/discover",new{},token,ct);
            discovery=discover.status;Need(discovery==200,"probe_discover_failed");
            var supported=Result(discover).GetProperty("supportedVersions").EnumerateArray().Select(x=>x.GetString()).ToArray();
            Need(supported.Contains(Version,StringComparer.Ordinal),"probe_discover_version");
            var listed=await Call(client,"tools/list",new{},token,ct);
            Need(listed.status==200,"probe_list_failed");
            var entries=Result(listed).GetProperty("tools").EnumerateArray().ToArray();tools=entries.Length;
            var expected=new Dictionary<string,bool>(StringComparer.Ordinal){{"partner_request_get",true},{"partner_result_submit",false}};
            Need(tools==2&&entries.All(t=>expected.TryGetValue(t.GetProperty("name").GetString()!,out bool readOnly)&&
                t.GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean()==readOnly)&&
                entries.Select(x=>x.GetProperty("name").GetString()).Distinct(StringComparer.Ordinal).Count()==2,"probe_tool_scope");
            Need((await Call(client,"tools/call",new{name="partner_request_create",arguments=new{}},token,ct)).status==403,"probe_role_denial");
            var fetched=Structured(await Call(client,"tools/call",new{name="partner_request_get",arguments=new{request_id=rid}},token,ct));
            string input=fetched.GetProperty("input_digest").GetString()!;
            Need(fetched.GetProperty("request_id").GetString()==rid&&fetched.GetProperty("query").GetString()==query&&
                input==pending.GetProperty("input_digest").GetString()&&fetched.GetProperty("expires_at").GetString()==expires,"probe_request_mismatch");
            string resultId=Guid.NewGuid().ToString("D"),pong="PONG:"+query[5..];
            var result=new SortedDictionary<string,string>(StringComparer.Ordinal){{"kind",PartnerLedger.Kind},{"input_digest",input},{"response",pong}};
            string expectedDigest=Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(result))));
            var sent=Structured(await Call(client,"tools/call",new{name="partner_result_submit",arguments=new{request_id=rid,result_id=resultId,result}},token,ct));
            Need(sent.GetProperty("stored").GetBoolean()&&sent.GetProperty("request_id").GetString()==rid&&sent.GetProperty("result_id").GetString()==resultId&&sent.GetProperty("result_digest").GetString()==expectedDigest,"probe_receipt_mismatch");
            var persisted=JsonSerializer.SerializeToElement(ledger.InspectOwnerProbe(rid));
            var saved=persisted.GetProperty("result");var savedBody=saved.GetProperty("body");var outbox=persisted.GetProperty("result_outbox");var eventData=outbox.GetProperty("data");
            Need(saved.GetProperty("result_id").GetString()==resultId&&saved.GetProperty("result_digest").GetString()==expectedDigest&&
                savedBody.EnumerateObject().Count()==3&&result.All(x=>savedBody.GetProperty(x.Key).GetString()==x.Value)&&
                outbox.GetProperty("name").GetString()==PartnerLedger.Event&&eventData.EnumerateObject().Count()==3&&
                eventData.GetProperty("request_id").GetString()==rid&&eventData.GetProperty("result_id").GetString()==resultId&&eventData.GetProperty("channel_id").GetString()==PartnerLedger.Channel,"probe_database_mismatch");
            passed=true;
        }catch(OperationCanceledException){throw new Denied("self_test_timeout");}
        finally{
            // Never overwrite the ordinary receiver DB or its grant. Even a forced process
            // exit closes Kestrel; only an unreachable private trial dir (75 s grants) can remain.
            if(ledger is not null){
                try{ledger.Revoke("bot");}catch{}
                try{ledger.Revoke("dot");}catch{}
                try{revoked=!ledger.HasActiveGrant();}catch{}
            }else revoked=true;
            if(host is not null){
                try{using var stopLimit=new CancellationTokenSource(TimeSpan.FromSeconds(5));await host.StopAsync(stopLimit.Token);}catch{}
                try{await host.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));}catch{}
            }
            try{stopped=Bindings(botPort).Length==0&&Bindings(dotPort).Length==0;}catch{}
            if(trial is not null&&stopped&&revoked){try{trial.RemoveTrial();removed=true;}catch{}}
            else if(trial is null)removed=true;
            try{unchanged=CryptographicOperations.FixedTimeEquals(before,Fingerprint(real))&&!realLedger.HasActiveGrant();}catch{}
            if(!revoked||!stopped||!removed||!unchanged)throw new Denied("self_test_cleanup_or_state_failed");
        }
        Need(passed,"self_test_failed");
        return new{status="passed",bot_port=botPort,dot_port=dotPort,private_storage_verified=true,
            only_bot_listener=true,unauthorized_http=unauthorized,authorized_discovery=discovery,authorized_tools=tools,
            cross_role_denied=true,result_matched=true,outbox_matched=true,trial_grants_revoked=revoked,
            listeners_stopped=stopped,trial_files_removed=removed,production_database_unchanged=unchanged};
    }

    static async Task<(int status,JsonElement body)> Call(HttpClient client,string method,object args,string? token,CancellationToken ct){
        var arguments=JsonSerializer.SerializeToElement(args);
        var parameters=arguments.EnumerateObject().ToDictionary(x=>x.Name,x=>(object?)x.Value,StringComparer.Ordinal);
        parameters["_meta"]=new Dictionary<string,object?>{{MetaVersion,Version},{MetaCapabilities,new{}}};
        using var req=new HttpRequestMessage(HttpMethod.Post,"/mcp");
        req.Headers.Accept.ParseAdd("application/json, text/event-stream");
        req.Headers.Add("MCP-Protocol-Version",Version);req.Headers.Add("Mcp-Method",method);
        if(method=="tools/call")req.Headers.Add("Mcp-Name",arguments.GetProperty("name").GetString()!);
        if(token is not null)req.Headers.Authorization=new AuthenticationHeaderValue("Bearer",token);
        req.Content=new StringContent(JsonSerializer.Serialize(new{jsonrpc="2.0",id=71,method,@params=parameters}),Encoding.UTF8,"application/json");
        using var res=await client.SendAsync(req,ct);
        int status=(int)res.StatusCode;
        string body=await res.Content.ReadAsStringAsync(ct);
        if(res.Content.Headers.ContentType?.MediaType=="text/event-stream"){
            var data=body.Split('\n').Where(line=>line.StartsWith("data: ",StringComparison.Ordinal)).Select(line=>line[6..].TrimEnd('\r')).ToArray();
            Need(data.Length==1,"probe_sse_shape");body=data[0];
        }
        using var json=JsonDocument.Parse(body);
        return(status,json.RootElement.Clone());
    }
    static JsonElement Result((int status,JsonElement body) reply){
        Need(reply.status==200&&reply.body.GetProperty("id").GetInt32()==71,"probe_rpc_status");
        var result=reply.body.GetProperty("result");
        Need(result.GetProperty("resultType").GetString()=="complete","probe_rpc_result");
        return result;
    }
    static JsonElement Structured((int status,JsonElement body) reply){
        var result=Result(reply);
        Need(!result.TryGetProperty("isError",out var error)||!error.GetBoolean(),"probe_tool_error");
        return result.GetProperty("structuredContent");
    }
}
