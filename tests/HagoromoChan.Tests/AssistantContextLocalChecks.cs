using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using HagoromoChan.Contracts;
using HagoromoChan.Desktop;
using HagoromoChan.Relay;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

internal static class AssistantContextLocalChecks
{
    private static void Check(bool ok, string reason) { if (!ok) throw new InvalidOperationException(reason); }
    private sealed class Fixture : WebhookClient
    {
        public int Verifies, Sends;
        public int? VerificationFailureStatus, DispatchFailureStatus;
        public AssistantContextWake? Wake;
        public override Task VerifyAsync(Subscription registration, CancellationToken token)
        { Verifies++; if(VerificationFailureStatus is int status)throw new WebhookDeliveryException("fixture",false,status); return Task.CompletedTask; }
        internal override Task SendAssistantContextWakeAsync(Subscription registration, AssistantContextWake wake, CancellationToken token)
        { Sends++; Wake=wake; if(DispatchFailureStatus is int status)throw new WebhookDeliveryException("fixture",true,status); return Task.CompletedTask; }
    }

    public static void ActivationAndObservation()
    {
        var directory = Path.Combine(Path.GetTempPath(),"assistant-context-settings-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(directory,"settings"));
        var file = Path.Combine(directory,"settings","appsettings.json");
        try
        {
            File.WriteAllText(file, """{"AssistantContextEnabled":true}""");
            bool Configured()=>AssistantContextActivation.MatchesProfile(directory,null,null,directory);
            var off = new AssistantContextActivation(false,Configured);
            Check(off.Current() is null, "startup off cannot be remotely enabled");
            var on = new AssistantContextActivation(true,Configured);
            var epoch = on.Current(); Check(epoch is not null && on.Current()==epoch, "stable local epoch");
            File.WriteAllText(file,"""{"AssistantContextEnabled":false}""");
            Check(on.Current() is null,"observed opt-out revokes");
            File.WriteAllText(file,"""{"AssistantContextEnabled":true}""");
            Check(on.Current() is null && new AssistantContextActivation(true,Configured).Current()!=epoch,
                "same process does not silently reactivate; restart gets fresh epoch");
            var malformed = new AssistantContextActivation(true,Configured);
            File.WriteAllText(file,"""{"AssistantContextEnabled":"true"}""");
            Check(malformed.Current() is null,"malformed profile fails closed");
            File.WriteAllText(file,"""{"AssistantContextEnabled":true,"DataDirectory":"../other"}""");
            Check(new AssistantContextActivation(true,Configured).Current() is null,"changed data root invalidates");
            File.WriteAllText(file,"""{"AssistantContextEnabled":true,"AssistantContextAutomaticEnabled":false}""");
            var manualProfile=RuntimeProfile.Resolve(directory,null,null);
            Check(manualProfile.AssistantContextEnabled&&!manualProfile.AssistantContextAutomaticEnabled &&
                RuntimeControl.ManagedRelayArguments(manualProfile).Length==6,"old enabled profile remains manual only");
            var automaticOff=new AssistantContextActivation(false,()=>AssistantContextActivation.MatchesProfile(directory,null,null,directory,requireAutomatic:true));
            File.WriteAllText(file,"""{"AssistantContextEnabled":true,"AssistantContextAutomaticEnabled":true}""");
            var autoProfile=RuntimeProfile.Resolve(directory,null,null);
            var launch=RuntimeControl.ManagedRelayArguments(autoProfile);
            Check(autoProfile.AssistantContextAutomaticEnabled&&launch.Length==8&&
                RuntimeControl.TryParseManagedRelayArguments(launch,out _,out _,out bool ctx,out bool auto)&&ctx&&auto,
                "explicit auto profile and typed managed launcher args");
            Check(automaticOff.Current() is null,"previous startup OFF cannot remotely or dynamically enable");
            Check(RuntimeControl.TryParseManagedRelayArguments(RuntimeControl.ManagedRelayArguments(manualProfile),out _,out _,out ctx,out auto)&&ctx&&!auto,
                "legacy context-on args never imply automatic");
            var wrong=launch.ToArray();wrong[5]="off";
            Check(!RuntimeControl.TryParseManagedRelayArguments(wrong,out _,out _,out _,out _),"automatic-on without context-on rejected");
            var automaticOn=new AssistantContextActivation(true,()=>AssistantContextActivation.MatchesProfile(directory,null,null,directory,requireAutomatic:true));
            Check(automaticOn.Current() is not null,"explicit startup auto granted");
            var overlay=Path.Combine(directory,"settings","appsettings.sample.json");
            File.WriteAllText(overlay,"""{"AssistantContextAutomaticEnabled":false}""");
            Check(!RuntimeProfile.Resolve(directory,"sample",null).AssistantContextAutomaticEnabled&&RuntimeProfile.Resolve(directory,"sample",null).AssistantContextEnabled,
                "profile override auto OFF preserves manual context");
            File.WriteAllText(file,"""{"AssistantContextEnabled":true,"AssistantContextAutomaticEnabled":false}""");
            Check(automaticOn.Current() is null,"observed auto opt-out revokes only auto");
            File.WriteAllText(file,"""{"AssistantContextEnabled":true,"AssistantContextAutomaticEnabled":true}""");
            Check(automaticOn.Current() is null,"auto cannot reactivate after observed opt-out");
            File.WriteAllText(file,"""{"AssistantContextEnabled":false,"AssistantContextAutomaticEnabled":true}""");
            Check(!RuntimeProfile.Resolve(directory,null,null).AssistantContextAutomaticEnabled,"auto requires context");
            File.WriteAllText(file,"""{"AssistantContextEnabled":true,"AssistantContextAutomaticEnabled":"true"}""");
            Check(new AssistantContextActivation(true,()=>AssistantContextActivation.MatchesProfile(directory,null,null,directory,requireAutomatic:true)).Current() is null,
                "invalid auto setting fails closed");
        }
        finally { Directory.Delete(directory,true); }

        DateTimeOffset start = new(2027,1,1,0,0,0,TimeSpan.Zero);
        var session=Guid.NewGuid(); var operation=Guid.NewGuid();
        byte[] snapshot = Snapshot(start,1);
        AssistantContextLocalView View(long at, byte[] bytes, long expires=180000, Guid? s=null, Guid? op=null) =>
            new(true,s??session,null,at,start.AddMilliseconds(at),new(op??operation,expires,bytes));
        var reader=new AssistantContextLocalObservation();
        bool Observe(AssistantContextLocalView view,long sent,long received) => reader.Observe(view,sent,start.AddMilliseconds(sent),received,start.AddMilliseconds(received));
        Check(Observe(View(1000,snapshot),999,1001),"same-host observation accepted");
        var lease=reader.Current(1001,start.AddMilliseconds(1001));
        Check(lease?.Snapshot.Generation==1 && lease.ExpiresAtMs==180000,"exact validated snapshot and original expiry");
        Check(Observe(View(2000,snapshot),1999,2001)&&ReferenceEquals(lease,reader.Current(2001,start.AddMilliseconds(2001))),"identical view does not replace or renew lease");
        Check(!Observe(View(3000,snapshot,180001),2999,3001)&&reader.Current(3001,start.AddMilliseconds(3001)) is null,"extended deadline conflict clears");
        Check(!Observe(View(4000,snapshot),3999,4001),"cleared generation not revived");
        var newer=Snapshot(start.AddMilliseconds(5000),2); var op2=Guid.NewGuid();
        Check(Observe(View(5000,newer,185000,op:op2),4999,5001),"new generation gives fresh lease");
        Check(reader.Current(185000,start.AddMilliseconds(185000)) is null,"no access at expiry");
        var other=Guid.NewGuid(); var latest=Snapshot(start.AddMilliseconds(186000),1);
        Check(Observe(View(186000,latest,366000,other,Guid.NewGuid()),185999,186001),"later process session resets generation boundary");
        Check(!Observe(View(5000,newer,185000,op:op2),186002,186003),"old HTTP view cannot resurrect old session");
        var invalid=new AssistantContextLocalObservation();
        Check(!invalid.Observe(View(1000,snapshot),0,start,4000,start.AddMilliseconds(4000)),"slow HTTP reply rejected");
        var disabled=new AssistantContextLocalObservation();
        Check(!disabled.Observe(View(1000,snapshot) with { Enabled=false },999,start.AddMilliseconds(999),1001,start.AddMilliseconds(1001))&&
            disabled.Current(1001,start.AddMilliseconds(1001)) is null,"disabled view never yields lease");
    }

    public static void HeldBackgroundContinuity()
    {
        DateTimeOffset start = new(2027,1,1,0,0,0,TimeSpan.Zero);
        var session = Guid.NewGuid();
        var operation = Guid.NewGuid();
        var reader = new AssistantContextLocalObservation();
        AssistantContextLocalView View(long at, byte[]? bytes, long expires=180000, Guid? scope=null, Guid? op=null) =>
            new(true,scope??session,null,at,start.AddMilliseconds(at),
                bytes is null ? null : new(op??operation,expires,bytes));
        bool Observe(AssistantContextLocalView? v, long at) =>
            reader.Observe(v,at-1,start.AddMilliseconds(at-1),at+1,start.AddMilliseconds(at+1));
        var old = Snapshot(start,1);
        Check(reader.HeldBackground is null,"no artistic background until actual validated receipt");
        Check(Observe(View(1000,old),1000),"valid first generation");
        var held = reader.HeldBackground!;
        Check(held.Snapshot.ObservedAtUtc==start,"original timestamp is preserved");
        Check(Observe(View(2000,old),2000)&&ReferenceEquals(held,reader.HeldBackground),"unchanged valid GET no artistic replacement");
        Check(reader.Current(180000,start.AddMilliseconds(180000)) is null,"transport expires independently");
        Check(!Observe(View(190000,null),190000)&&ReferenceEquals(held,reader.HeldBackground),"missing lease retains last background");
        Check(!Observe(null,200000)&&ReferenceEquals(held,reader.HeldBackground),"transport failure retains last background");
        Check(!Observe(View(210000,null) with {SessionId=null},210000)&&ReferenceEquals(held,reader.HeldBackground),"temporary absent subscription retains background");
        Check(!Observe(View(220000,old),220000)&&ReferenceEquals(held,reader.HeldBackground),"stale old generation cannot restore transport or replace background");
        Check(!Observe(View(230000,new byte[]{1,2},410000),230000)&&ReferenceEquals(held,reader.HeldBackground),"invalid payload cannot overwrite");
        Check(reader.Current(230002,start.AddMilliseconds(230002)) is null,"held evidence never restores authorization");
        var candidates=MotionIdleCatalog.Expanded.ToArray();
        var baseline=ContextualRelativeWeights.Build(candidates,ContextualLocalSelectionMode.HistoryRelativeExpanded,[]);
        var one=AssistantIntervalProfile.CreateHeld(held,AssistantIntervalSource.PersonaExpression,300000)!;
        var two=AssistantIntervalProfile.CreateHeld(held,AssistantIntervalSource.PersonaExpression,360000)!;
        var weights=one.ApplyHeld(held,300000,candidates,baseline);
        Check(weights.MotionSlots.SequenceEqual(two.ApplyHeld(held,360000,candidates,baseline).MotionSlots)&&
              !weights.MotionSlots.SequenceEqual(baseline.MotionSlots),"same old input continues on subsequent local intervals");
        Check(one.ApplyHeld(held,360000,candidates,baseline)==baseline,"local interval still expires");
        Check((long)weights.StillSlots*baseline.TotalSlots==(long)baseline.StillSlots*weights.TotalSlots,
            "still probability remains exact");
        var state=CharacterReactionState.CreateDesktopRuntime(false,_=>true,(min,max)=>min==0?Math.Min(6500,max-1):min);
        state.ObserveHeldAssistantBackground(held,360000);
        state.ObserveStartup(true,true,360000);state.Sample(360000);state.Sample(361020);
        Check(state.Sample(366020).Pose==ReactionPose.EyeBlink,"actual selector uses old held background even far beyond lease");
        var heldWork=AssistantIntervalProfile.CreateHeld(held,AssistantIntervalSource.ObservedWork,360000)!;
        Check(held.Snapshot.Work.ActiveKnown==1&&held.Snapshot.ObservedAtUtc==start&&
            !heldWork.ApplyHeld(held,360000,candidates,baseline).MotionSlots.SequenceEqual(baseline.MotionSlots),
            "ordinary failed refresh preserves old observed fact and timestamp, not a new fact");
        var op2=Guid.NewGuid();
        byte[] unknown=JsonSerializer.SerializeToUtf8Bytes(new
        {
            schema_version=1, generation=2, observed_at_utc=start.AddMilliseconds(370000).ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'"),
            valid_for_seconds=180, coverage="partial",
            work=new { active_known=(int?)null, waiting_owner_known=(int?)null, waiting_external_known=(int?)null,
                queued_known=(int?)null, scheduled_known=(int?)null, phase="unknown",phase_evidence="unknown",recent_outcome="unknown" },
            expression=new { origin="unknown",valence=(int?)null,energy=(int?)null,focus=(int?)null,tension=(int?)null,
                engagement=(int?)null,curiosity=(int?)null,satisfaction=(int?)null }
        });
        Check(Observe(View(370000,unknown,550000,op:op2),370000),"valid newer partial snapshot with unknown fields");
        var replacement=reader.HeldBackground!;
        Check(!ReferenceEquals(held,replacement)&&replacement.Snapshot.Generation==2&&replacement.Snapshot.ObservedAtUtc==start.AddMilliseconds(370000),"new accepted snapshot replaces hold without synthesizing time");
        Check(replacement.Snapshot.Work.ActiveKnown is null&&replacement.Snapshot.Work.WaitingExternalKnown is null&&
            replacement.Snapshot.Work.Phase==AssistantWorkPhase.Unknown&&replacement.Snapshot.Expression.Origin==AssistantExpressionOrigin.Unknown,
            "valid new unknowns replace old facts and expressive estimates whole, never merge fields");
        var replacedWork=AssistantIntervalProfile.CreateHeld(replacement,AssistantIntervalSource.ObservedWork,370001)!;
        var replacedExpression=AssistantIntervalProfile.CreateHeld(replacement,AssistantIntervalSource.PersonaExpression,370001)!;
        Check(replacedWork.ApplyHeld(replacement,370001,candidates,baseline)==baseline&&
            replacedExpression.ApplyHeld(replacement,370001,candidates,baseline)==baseline,"successful unknown snapshot restores neutral weights");
        Check(one.ApplyHeld(replacement,300001,candidates,baseline)==baseline,"previous identity cannot select after replacement");
        Check(!Observe(View(380000,null,scope:Guid.NewGuid()),380000)&&reader.HeldBackground is null,"verified session change clears old scope");
        var scope2=Guid.NewGuid();
        Check(Observe(View(390000,Snapshot(start.AddMilliseconds(390000),1),570000,scope2,Guid.NewGuid()),390000),"new scope receives independently");
        Check(!Observe(View(400000,null,scope:scope2) with {Enabled=false},400000)&&reader.HeldBackground is null,"explicit opt-out clears background");
        Check(reader.Current(400002,start.AddMilliseconds(400002)) is null,"explicit opt-out clears fresh lease too");
    }

    private static byte[] Snapshot(DateTimeOffset utc, int generation) =>
        JsonSerializer.SerializeToUtf8Bytes(new
        {
            schema_version=1, generation, observed_at_utc=utc.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'"),
            valid_for_seconds=180, coverage="partial",
            work=new { active_known=1, waiting_owner_known=0, waiting_external_known=2, queued_known=(int?)null, scheduled_known=(int?)null,
                phase="verification",phase_evidence="self_observed",recent_outcome="unknown" },
            expression=new { origin="persona_estimate",valence=60,energy=20,focus=90,tension=70,engagement=30,curiosity=20,satisfaction=(int?)null }
        });

    public static void CoarsePresentationRefresh()
    {
        DateTimeOffset start=new(2027,1,1,0,0,0,TimeSpan.Zero);
        var session=Guid.NewGuid();
        var reader=new AssistantContextLocalObservation();
        var pacing=new AssistantContextPresentationRefresh(0);
        AssistantContextLocalView View(long at,Guid? pending=null,AssistantContextLocalLease? lease=null) =>
            new(true,session,pending,at,start.AddMilliseconds(at),lease);
        bool Observe(AssistantContextLocalView? view,long at)=>reader.Observe(view,at-1,start.AddMilliseconds(at-1),at+1,start.AddMilliseconds(at+1));
        Check(!Observe(View(1000),1000)&&reader.RefreshHint?.SessionId==session&&reader.HeldBackground is null,
            "verified local session without lease allows only local hint");
        Check(pacing.TryReserve(reader.RefreshHint,true,true,1001) is null,"first local quiet interval");
        Check(!Observe(View(60000,Guid.NewGuid()),60000)&&pacing.TryReserve(reader.RefreshHint,true,true,60001) is null,
            "pending operation not due even at coarse boundary");
        Check(!Observe(View(60002),60002)&&pacing.TryReserve(reader.RefreshHint,false,true,60003) is null&&
            pacing.TryReserve(reader.RefreshHint,true,false,60003) is null,"opt-in and actual presentation both required");
        Check(pacing.TryReserve(reader.RefreshHint,true,true,60003)==session,"one local POST slot");
        Check(pacing.TryReserve(reader.RefreshHint,true,true,60004) is null,"no same-motion or same-tick repeat");
        Check(!Observe(null,70000)&&reader.RefreshHint is null,"unavailable envelope cannot authorize a new hint");
        var good=Snapshot(start.AddMilliseconds(100000),1);var op=Guid.NewGuid();
        Check(Observe(View(100000,lease:new(op,280000,good)),100000)&& reader.RefreshHint?.LeaseExpiresAtMs==280000,
            "actual fresh lease reflected, not held art");
        Check(pacing.TryReserve(reader.RefreshHint,true,true,120003) is null,"fresh actual lease suppresses local automatic call");
        Check(!Observe(View(130000,lease:new(Guid.NewGuid(),310000,new byte[]{1,2})),130000)&&reader.RefreshHint is null,
            "invalid replacement does not produce refresh hint");
        Check(!Observe(View(300000),300000)&&reader.HeldBackground is not null&&reader.RefreshHint?.LeaseExpiresAtMs is null,
            "expired/absent lease does not use historical held background for transport");
        Check(pacing.TryReserve(reader.RefreshHint,true,true,300001)==session,"next coarse opportunity with no true lease");
        Check(!Observe(View(300002) with { Enabled=false },300002)&&reader.RefreshHint is null&&reader.HeldBackground is null,
            "validated OFF removes local hint AND held background");
        Check(pacing.TryReserve(new(session,false,null),true,true,300000) is null&&
            pacing.TryReserve(new(session,false,null),true,true,500000) is null,"backwards monotonic clock stops local pacing");
    }

    public static void OneAutomaticReservationTrial() => OneAutomaticReservationTrialAsync().GetAwaiter().GetResult();
    private static async Task OneAutomaticReservationTrialAsync()
    {
        var epoch=DateTimeOffset.UtcNow;long clock=0;
        var grant=Guid.NewGuid();
        var exchange=new AssistantContextExchange(()=>grant,()=> (clock,epoch.AddMilliseconds(clock)));
        var fixture=new Fixture();
        using var context=new AssistantContextMcpHandler(exchange,fixture);
        var service=new AssistantContextLocalService(exchange,context,()=>clock,()=>true,oneAutomaticReservationOnly:true);
        var registration=new Subscription("assistant_context_trial","https://example.com/trial",
            "whsec_"+Convert.ToBase64String(new byte[32]),epoch.AddDays(1));
        Check(exchange.RegisterVerified(grant,registration),"verified fixture scope");
        clock=310000;
        var first=await service.RequestAutomaticAsync(true,CancellationToken.None);
        Check(first.Result=="accepted"&&fixture.Sends==1,"first automatic reservation consumes trial once");
        clock=311000;
        Check(exchange.Complete(first.Session!.Value,first.Operation!.Value,"unavailable",null)==AssistantContextReceipt.Accepted,"unavailable does not reopen trial");
        clock=1000000;
        Check((await service.RequestAutomaticAsync(true,CancellationToken.None)).Result=="not_due"&&fixture.Sends==1,"expired backoff cannot repeat trial");
        Check(exchange.RegisterVerified(grant,registration),"new session still same local trial process");
        Check((await service.RequestAutomaticAsync(true,CancellationToken.None)).Result=="not_due"&&fixture.Sends==1,"scope renewal cannot repeat trial");
        Check((await service.RequestAsync(CancellationToken.None)).Result=="accepted"&&fixture.Sends==2,"manual legacy request route unaffected by trial-only auto cap");
    }

    public static void AutomaticDiagnosticTrial()=>AutomaticDiagnosticTrialAsync().GetAwaiter().GetResult();
    private static async Task AutomaticDiagnosticTrialAsync()
    {
        var token=new string('a',64);var key=Encoding.ASCII.GetBytes(token);
        var epoch=DateTimeOffset.UtcNow;long clock=0;
        Guid? grant=Guid.NewGuid();
        var exchange=new AssistantContextExchange(()=>grant,()=> (clock,epoch.AddMilliseconds(clock)));
        var fixture=new Fixture();
        using var handler=new AssistantContextMcpHandler(exchange,fixture);
        var service=new AssistantContextLocalService(exchange,handler,()=>clock,()=>true,
            oneAutomaticReservationOnly:true,trialSessionQuietMs:120000);
        var builder=WebApplication.CreateBuilder(Array.Empty<string>());
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server=>server.Listen(IPAddress.Loopback,0));
        builder.Services.AddSingleton(service);
        await using var app=builder.Build();
        app.Use(async(http,next)=>
        {
            if(RelayAccessPolicy.Failure(http,key,auth=>auth=="Bearer reader") is int error)
            {http.Response.StatusCode=error;return;}
            http.Response.Headers.CacheControl="no-store";await next();
        });
        app.MapAssistantContextRoutes();
        app.MapPost("/mcp",async(HttpRequest request)=>
        {
            using var doc=await JsonDocument.ParseAsync(request.Body);
            return Results.Json(await handler.HandleAsync(doc.RootElement,CancellationToken.None));
        });
        await app.StartAsync();
        try
        {
            var address=app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var client=new HttpClient(new SocketsHttpHandler{AllowAutoRedirect=false,UseProxy=false}){BaseAddress=new Uri(address)};
            var prefix=AssistantContextHttp.Prefix;
            async Task<HttpResponseMessage> Call(HttpMethod method,string path,string? auth="valid",bool origin=false,object? body=null)
            {
                using var request=new HttpRequestMessage(method,path);
                if(body is not null)request.Content=JsonContent.Create(body);
                if(auth is not null)request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",auth=="valid"?token:auth);
                if(origin)request.Headers.Add("Origin","https://example.invalid");
                return await client.SendAsync(request);
            }
            async Task<JsonElement> Rpc(string method,object args)
            {
                using var response=await Call(HttpMethod.Post,"/mcp",body:new{jsonrpc="2.0",id=1,method,@params=args});
                return await response.Content.ReadFromJsonAsync<JsonElement>();
            }
            async Task<JsonElement> Diagnostic()
            {
                using var response=await Call(HttpMethod.Get,prefix+"/diagnostics");
                Check(response.StatusCode==HttpStatusCode.OK&&response.Headers.CacheControl?.NoStore==true,"local no-store diagnostic");
                return await response.Content.ReadFromJsonAsync<JsonElement>();
            }
            string outcome(JsonElement d,string name)=>d.GetProperty("history").GetProperty(name).GetProperty("outcome").GetString()!;
            var args=new{name=AssistantContextMcpHandler.EventName,arguments=new{channel_id=AssistantContextMcpHandler.ChannelId},
                delivery=new{mode="webhook",url="https://example.com/diagnostic-secret-callback",secret="whsec_"+Convert.ToBase64String(new byte[32])}};
            using(var anon=await Call(HttpMethod.Get,prefix+"/diagnostics",null))Check(anon.StatusCode==HttpStatusCode.Unauthorized,"diagnostic anonymous denied");
            using(var reader=await Call(HttpMethod.Get,prefix+"/diagnostics","reader"))Check(reader.StatusCode==HttpStatusCode.Unauthorized,"diagnostic Reader denied");
            using(var origin=await Call(HttpMethod.Get,prefix+"/diagnostics",origin:true))Check(origin.StatusCode==HttpStatusCode.Forbidden,"diagnostic Origin denied");
            var before=await Diagnostic();
            Check(before.GetProperty("enabled").GetBoolean()&&!before.GetProperty("sessionPresent").GetBoolean()&&fixture.Sends==0,"preflight reports missing session without wake");
            var invalid=await Rpc("events/subscribe",new{name=AssistantContextMcpHandler.EventName,arguments=new {channel_id="wrong"},
                delivery=new{mode="webhook",url="https://example.com/invalid",secret="whsec_"+Convert.ToBase64String(new byte[32])}});
            Check(invalid.TryGetProperty("error",out _)&&outcome(await Diagnostic(),"subscription")=="Invalid"&&fixture.Verifies==0,"invalid subscription is distinct and never verifies");
            fixture.VerificationFailureStatus=403;
            var failed=await Rpc("events/subscribe",args);
            Check(failed.TryGetProperty("error",out _),"fixture callback verification failure");
            var diag=await Diagnostic();
            Check(outcome(diag,"subscription")=="VerificationFailed"&&diag.GetProperty("history").GetProperty("subscription").GetProperty("httpStatus").GetInt32()==403&&!diag.GetProperty("sessionPresent").GetBoolean(),"diagnostic exact subscribe failure");
            fixture.VerificationFailureStatus=null;clock=300000;
            Check((await Rpc("events/subscribe",args)).TryGetProperty("result",out _),"fixture challenged subscription");
            diag=await Diagnostic();
            Check(outcome(diag,"subscription")=="Verified"&&diag.GetProperty("sessionPresent").GetBoolean()&&diag.GetProperty("sessionAgeMs").GetInt64()==0,"verified active scope before auto");
            Guid session=service.View().SessionId!.Value;
            string path=prefix+"/request/automatic/"+session.ToString("D");
            clock=310000;
            using(var quiet=await Call(HttpMethod.Post,path))Check(quiet.StatusCode==HttpStatusCode.Forbidden&&fixture.Sends==0,"late subscription has diagnostic quiet interval");
            diag=await Diagnostic();
            Check(outcome(diag,"automatic")=="SessionQuiet"&&!diag.GetProperty("trialCapConsumed").GetBoolean(),"quiet did not consume cap");
            clock=419999;
            using(var early=await Call(HttpMethod.Post,path))Check(early.StatusCode==HttpStatusCode.Forbidden&&fixture.Sends==0,"one ms before active-scope quiet edge");
            clock=420000;
            fixture.DispatchFailureStatus=503;
            using(var first=await Call(HttpMethod.Post,path))Check(first.StatusCode==HttpStatusCode.Accepted&&fixture.Sends==1,"local accepted does not imply callback success");
            diag=await Diagnostic();
            Check(diag.GetProperty("trialCapConsumed").GetBoolean()&&outcome(diag,"dispatch")=="CallbackFailed"&&
                diag.GetProperty("history").GetProperty("dispatch").GetProperty("httpStatus").GetInt32()==503&&
                diag.GetProperty("history").GetProperty("dispatch").GetProperty("origin").GetString()=="automatic","confirmed failure separate from local acceptance");
            for(int i=0;i<5;i++)await Diagnostic();
            Check(fixture.Sends==1,"diagnostic GET has no dispatch side effect");
            // An HTTP callback return/failure does not shorten the response
            // window. Simulate the observed cloud scheduling delay on this route.
            clock=466000;
            var pending=fixture.Wake!;
            object readArgs(Guid op)=>new {name="get_pending_assistant_context",arguments=new{session_id=pending.SessionId,operation_id=op}};
            var wrongRead=await Rpc("tools/call",readArgs(Guid.NewGuid()));
            diag=await Diagnostic();
            Check(wrongRead.TryGetProperty("error",out var wrongError)&&wrongError.GetProperty("code").GetInt32()==-32001&&
                outcome(diag,"read")=="Mismatched"&&diag.GetProperty("pendingRemainingMs").GetInt64()==74000,
                "wrong exact ID cannot consume delayed pending; local diagnostic redacted");
            var lateRead=await Rpc("tools/call",readArgs(pending.OperationId));
            diag=await Diagnostic();
            Check(lateRead.TryGetProperty("result",out var lateResult)&&
                lateResult.GetProperty("structuredContent").GetProperty("deadline_utc").GetDateTimeOffset()==epoch.AddMilliseconds(540000)&&
                outcome(diag,"read")=="Matched"&&diag.GetProperty("pendingPresent").GetBoolean()&&
                fixture.Sends==1,"46s delayed exact read remains valid, no dispatch repeat");
            clock=539999;
            Check((await Diagnostic()).GetProperty("pendingRemainingMs").GetInt64()==1,"bounded pending has only one ms left");
            clock=540000;
            diag=await Diagnostic();
            Check(outcome(diag,"completion")=="PendingExpired"&&diag.GetProperty("pendingRemainingMs").ValueKind==JsonValueKind.Null,
                "actual finite expiry observable");
            var expiredRead=await Rpc("tools/call",readArgs(pending.OperationId));
            diag=await Diagnostic();
            Check(expiredRead.TryGetProperty("error",out var expiredError)&&
                expiredError.GetRawText()==wrongError.GetRawText()&&outcome(diag,"read")=="Expired",
                "exact expired diagnostic distinguished without changing remote error");
            Check((await Rpc("events/unsubscribe",args)).TryGetProperty("result",out _),"unsubscribe removes scope");
            diag=await Diagnostic();
            Check(outcome(diag,"removal")=="Unsubscribed"&&!diag.GetProperty("sessionPresent").GetBoolean()&&outcome(diag,"dispatch")=="CallbackFailed",
                "same grant retains exact history after unsubscribe");
            Check(!diag.GetRawText().Contains("diagnostic-secret-callback")&&!diag.GetRawText().Contains("whsec_")&&
                !diag.GetRawText().Contains(session.ToString("D"))&&!diag.GetRawText().Contains(fixture.Wake!.OperationId.ToString("D")),"diagnostic redacts callback and private IDs");
            clock=900000;
            Check((await Rpc("events/subscribe",args)).TryGetProperty("result",out _),"independent fresh challenged session");
            clock=1020000;var newSession=service.View().SessionId!.Value;
            using(var retry=await Call(HttpMethod.Post,prefix+"/request/automatic/"+newSession.ToString("D")))Check(retry.StatusCode==HttpStatusCode.Forbidden&&fixture.Sends==1,"new session cannot re-open cap");
            Check(outcome(await Diagnostic(),"automatic")=="TrialConsumed","cap refusal is distinct");
            grant=null;
            diag=await Diagnostic();
            Check(!diag.GetProperty("enabled").GetBoolean()&&diag.GetProperty("history").ValueKind==JsonValueKind.Null,"revocation hides previous scope history");
            grant=Guid.NewGuid();
            diag=await Diagnostic();
            Check(diag.GetProperty("enabled").GetBoolean()&&diag.GetProperty("history").GetProperty("dispatchAttempts").GetInt32()==0,"new local scope cannot inherit old private diagnostic history");
        }
        finally{await app.StopAsync();}
    }

    public static void AutomaticReservationSharedGate() => AutomaticReservationSharedGateAsync().GetAwaiter().GetResult();
    private static async Task AutomaticReservationSharedGateAsync()
    {
        var epoch = DateTimeOffset.UtcNow;
        long clock=0;
        DateTimeOffset Utc()=>epoch.AddMilliseconds(clock);
        var grant=Guid.NewGuid();
        var exchange=new AssistantContextExchange(()=>grant,()=> (clock,Utc()));
        var fixture=new Fixture();
        using var context=new AssistantContextMcpHandler(exchange,fixture);
        bool opted=false;
        Action? beforeReserve=null;
        bool AutomaticEnabled(){beforeReserve?.Invoke();return opted;}
        var service=new AssistantContextLocalService(exchange,context,()=>clock,AutomaticEnabled);
        var registration=new Subscription("assistant_context_test","https://example.com/fixture",
            "whsec_"+Convert.ToBase64String(new byte[32]),epoch.AddDays(1));
        Check(exchange.RegisterVerified(grant,registration),"independent fixture subscription");
        var session=service.View().SessionId!.Value;
        Task<(string Result,Guid? Session,Guid? Operation)> Auto(bool active=true)=>service.RequestAutomaticAsync(active,CancellationToken.None);
        Task<(string Result,Guid? Session,Guid? Operation)> Manual()=>service.RequestAsync(CancellationToken.None);
        clock=1000;
        Check((await Auto()).Result=="not_due" && fixture.Sends==0,"default-off path cannot dispatch");
        opted=true;
        Check((await Auto()).Result=="not_due","startup quiet");
        clock=309999;
        Check((await Auto()).Result=="not_due","quiet boundary");
        var manual=await Manual();
        Check(manual.Result=="accepted"&&manual.Session==session&&fixture.Sends==1,"existing manual request still works");
        clock=310000;
        Check(exchange.Complete(session,manual.Operation!.Value,"unavailable",null)==AssistantContextReceipt.Accepted,"manual result complete");
        Check((await Auto()).Result=="throttled"&&fixture.Sends==1,"manual request consumed same rate slot");
        clock=609999;
        Check((await Auto(false)).Result=="not_due"&&fixture.Sends==1,"hidden presentation never dispatches");
        var automatic=await Auto();
        Check(automatic.Result=="accepted"&&automatic.Operation is not null&&fixture.Sends==2,"one real automatic request in fixture");
        Check((await Manual()).Result=="throttled"&&fixture.Sends==2,"automatic consumes same manual rate floor");
        for(int i=0;i<20;i++) Check(service.View().PendingOperationId==automatic.Operation,"GET cannot create wakes");
        clock=610999;
        Check(exchange.Complete(session,automatic.Operation!.Value,"available",Snapshot(Utc(),1))==AssistantContextReceipt.Accepted,
            "exact automatic available completion");
        Check((await Auto()).Result=="throttled"&&fixture.Sends==2,"actual completion settles only correct operation");
        clock=919998;
        Check((await Auto()).Result=="not_due"&&fixture.Sends==2,"310s auto interval stays above manual floor");
        clock=919999;
        var failed=await Auto();
        Check(failed.Result=="accepted"&&fixture.Sends==3,"next independent reservation");
        clock=920000;
        Check(exchange.Complete(session,failed.Operation!.Value,"unavailable",null)==AssistantContextReceipt.Accepted,"explicit unavailable result");
        Check((await Auto()).Result=="throttled","settles explicit failure without new request");
        clock=1229999;
        Check((await Auto()).Result=="not_due"&&fixture.Sends==3,"failure backoff not ordinary interval");
        clock=1539999;
        beforeReserve=()=>{beforeReserve=null;Check(exchange.RegisterVerified(grant,registration),"new verified session during reservation");};
        Check((await Auto()).Result=="busy"&&fixture.Sends==3&&service.View().SessionId!=session,
            "verified session change between observation and dispatch cannot send to replacement");
        clock=1849999;
        Check((await Auto()).Result=="not_due"&&fixture.Sends==3,"abandoned reservation remains paced");
        clock=2159999;
        var later=await Auto();
        Check(later.Result=="accepted"&&fixture.Sends==4,"fresh independently verified session may reserve after backoff");
        clock=2160000;
        grant=Guid.NewGuid();
        Check((await Auto()).Result=="unavailable"&&fixture.Sends==4,"revoked grant cannot dispatch");
        var disabledService=new AssistantContextLocalService(exchange,context,()=>clock);
        Check(exchange.RegisterVerified(grant,registration),"separate fixture grant");
        clock+=AssistantContextRefreshPolicy.StartupQuietMs;
        Check((await disabledService.RequestAutomaticAsync(true,CancellationToken.None)).Result=="not_due"&&fixture.Sends==4,
            "production constructor has no auto authority even if presentation is claimed");
    }

    public static void HttpRoundTrip()=>HttpRoundTripAsync().GetAwaiter().GetResult();
    private static async Task HttpRoundTripAsync()
    {
        var token=new string('a',64); var key=Encoding.ASCII.GetBytes(token);
        var epoch=DateTimeOffset.UtcNow; long clock=0;
        DateTimeOffset Utc()=>epoch.AddMilliseconds(clock);
        bool enabled=true;
        var activation=new AssistantContextActivation(true,()=>enabled);
        var exchange=new AssistantContextExchange(activation.Current,()=> (clock,Utc()));
        var fixture=new Fixture();
        using var context=new AssistantContextMcpHandler(exchange,fixture);
        bool automaticEnabled=false;
        var local=new AssistantContextLocalService(exchange,context,()=>clock,()=>automaticEnabled);
        using var store=new ChatStore(":memory:");
        using var normal=new Fixture();
        var handler=new McpHandler(store,normal,null,null,assistantContext:context);
        var ordinaryStatus=store.GetStatus();
        var builder=WebApplication.CreateBuilder(Array.Empty<string>());
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server=>server.Listen(IPAddress.Loopback,0));
        builder.Services.AddSingleton(local);
        await using var app=builder.Build();
        app.Use(async (http,next)=>
        {
            if (RelayAccessPolicy.Failure(http,key,auth=>auth=="Bearer reader") is int error) { http.Response.StatusCode=error; return; }
            http.Response.Headers.CacheControl="no-store";
            await next();
        });
        app.MapAssistantContextRoutes();
        app.MapPost("/mcp", async (HttpRequest request)=>
        {
            using var doc=await JsonDocument.ParseAsync(request.Body);
            return Results.Json(await handler.HandleAsync(doc.RootElement,CancellationToken.None));
        });
        await app.StartAsync();
        try
        {
            var address=app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var client=new HttpClient(new SocketsHttpHandler { AllowAutoRedirect=false,UseProxy=false }) { BaseAddress=new Uri(address) };
            var prefix=AssistantContextHttp.Prefix;
            async Task<HttpResponseMessage> Call(HttpMethod method,string path,string? auth= "valid",bool origin=false,HttpContent? body=null)
            {
                using var request=new HttpRequestMessage(method,path) { Content=body };
                if (auth is not null) request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",auth=="valid"?token:auth);
                if (origin) request.Headers.Add("Origin","https://example.invalid");
                return await client.SendAsync(request);
            }
            async Task<JsonElement> Rpc(string method,object args)
            {
                using var response=await Call(HttpMethod.Post,"/mcp",body:JsonContent.Create(new { jsonrpc="2.0",id=1,method,@params=args }));
                return await response.Content.ReadFromJsonAsync<JsonElement>();
            }
            async Task<AssistantContextLocalView> View()
            {
                using var response=await Call(HttpMethod.Get,prefix+"/view");
                Check(response.StatusCode==HttpStatusCode.OK && response.Headers.CacheControl?.NoStore==true,"authenticated no-store view");
                return (await response.Content.ReadFromJsonAsync<AssistantContextLocalView>())!;
            }
            using(var notTrial=await Call(HttpMethod.Get,prefix+"/diagnostics"))
                Check(notTrial.StatusCode==HttpStatusCode.NotFound,"non-trial local service cannot expose diagnostics");
            using(var unauth=await Call(HttpMethod.Get,prefix+"/view",null))
                Check(unauth.StatusCode==HttpStatusCode.Unauthorized,"local bearer required");
            using(var wrong=await Call(HttpMethod.Post,prefix+"/request","reader"))
                Check(wrong.StatusCode==HttpStatusCode.Unauthorized,"independent Reader credential not local context grant");
            using(var origin=await Call(HttpMethod.Get,prefix+"/view",origin:true))
                Check(origin.StatusCode==HttpStatusCode.Forbidden,"browser Origin denied");
            using(var before=await Call(HttpMethod.Post,prefix+"/request"))
                Check(before.StatusCode==HttpStatusCode.Forbidden && fixture.Sends==0,"no wake before verified subscription");
            Check((await View()).Lease is null,"view cannot dispatch");
            var subscribe=await Rpc("events/subscribe",new { name=AssistantContextMcpHandler.EventName,arguments=new { channel_id=AssistantContextMcpHandler.ChannelId },
                delivery=new {mode="webhook",url="https://example.com/assistant-test",secret="whsec_"+Convert.ToBase64String(new byte[32])} });
            Check(subscribe.TryGetProperty("result",out _) && fixture.Verifies==1,"independently verified subscription via real MCP route");
            using(var extra=await Call(HttpMethod.Post,prefix+"/request?callback=https://example.invalid"))
                Check(extra.StatusCode==HttpStatusCode.BadRequest,"query cannot supply callback");
            using(var body=await Call(HttpMethod.Post,prefix+"/request",body:JsonContent.Create(new { action="wake" })))
                Check(body.StatusCode==HttpStatusCode.BadRequest && fixture.Sends==0,"arbitrary body rejected");
            using(var request=await Call(HttpMethod.Post,prefix+"/request"))
                Check(request.StatusCode==HttpStatusCode.Accepted && fixture.Sends==1,"one locally authenticated HTTP query");
            Check(fixture.Wake is not null && (await View()).PendingOperationId==fixture.Wake.OperationId,"view reports real pending ID without wake");
            Check(exchange.Diagnostics.Snapshot()?.Dispatch is {Outcome:"CallbackReturned",Origin:"manual",HttpStatus:null},"actual callback return is manual and does not fabricate exact HTTP status");
            var wake=fixture.Wake!;
            using(var repeated=await Call(HttpMethod.Post,prefix+"/request"))
                Check(repeated.StatusCode==HttpStatusCode.TooManyRequests && fixture.Sends==1,"five-minute window prevents replay");
            clock=1000;
            using var snap=JsonDocument.Parse(Snapshot(Utc(),1));
            var answer=await Rpc("tools/call",new { name="complete_assistant_context",arguments=new {
                session_id=wake.SessionId,operation_id=wake.OperationId,state="available",snapshot=snap.RootElement } });
            Check(answer.TryGetProperty("result",out _),"result on exact MCP route accepted");
            var view=await View();
            Check(view.SessionId==wake.SessionId&&view.Lease?.OperationId==wake.OperationId && view.Lease.ExpiresAtMs==180000 &&
                  view.Lease.SnapshotJson.SequenceEqual(Encoding.UTF8.GetBytes(snap.RootElement.GetRawText())),"exact accepted payload and deadline on local HTTP");
            var desktopObservation=new AssistantContextLocalObservation();
            Check(desktopObservation.Observe(view,999,epoch.AddMilliseconds(999),1001,epoch.AddMilliseconds(1001)), "actual local HTTP view is valid Desktop evidence");
            var selected=CharacterReactionState.CreateDesktopRuntime(false,_=>true,(min,max)=>min==0?Math.Min(6500,max-1):min);
            selected.ObserveHeldAssistantBackground(desktopObservation.HeldBackground,1001);
            selected.ObserveStartup(true,true,1001); selected.Sample(1001); selected.Sample(2021);
            Check(selected.Sample(7021).Pose==ReactionPose.EyeBlink, "actual HTTP snapshot changes same actual Desktop normal draw");
            clock=2000;
            var same=await View();
            Check(same.Lease?.ExpiresAtMs==view.Lease!.ExpiresAtMs && same.Lease.SnapshotJson.SequenceEqual(view.Lease.SnapshotJson)
                && fixture.Sends==1 && store.GetStatus()==ordinaryStatus,"poll no renewal, no extra wake, no conversation effects");
            clock=310000;
            string autoPath=prefix+"/request/automatic/"+wake.SessionId.ToString("D");
            using(var offAuto=await Call(HttpMethod.Post,autoPath))
                Check(offAuto.StatusCode==HttpStatusCode.Forbidden && fixture.Sends==1,"local automatic route default OFF after quiet interval");
            automaticEnabled=true;
            using(var noAuth=await Call(HttpMethod.Post,autoPath,null))
                Check(noAuth.StatusCode==HttpStatusCode.Unauthorized&&fixture.Sends==1,"automatic route needs normal local bearer");
            using(var readerAuth=await Call(HttpMethod.Post,autoPath,"reader"))
                Check(readerAuth.StatusCode==HttpStatusCode.Unauthorized&&fixture.Sends==1,"Reader credential cannot trigger automatic query");
            using(var wrongScope=await Call(HttpMethod.Post,prefix+"/request/automatic/"+Guid.NewGuid().ToString("D")))
                Check(wrongScope.StatusCode==HttpStatusCode.Forbidden&&fixture.Sends==1,"exact observed session required");
            using(var arbitrary=await Call(HttpMethod.Post,autoPath+"?callback=https://example.invalid"))
                Check(arbitrary.StatusCode==HttpStatusCode.BadRequest&&fixture.Sends==1,"automatic route rejects callback/query");
            using(var arbitraryBody=await Call(HttpMethod.Post,autoPath,body:JsonContent.Create(new { arbitrary=true })))
                Check(arbitraryBody.StatusCode==HttpStatusCode.BadRequest&&fixture.Sends==1,"automatic route rejects body");
            using(var allowed=await Call(HttpMethod.Post,autoPath))
                Check(allowed.StatusCode==HttpStatusCode.Accepted&&fixture.Sends==2,"actual local automatic endpoint exact once");
            using(var manualAgain=await Call(HttpMethod.Post,prefix+"/request"))
                Check(manualAgain.StatusCode==HttpStatusCode.TooManyRequests&&fixture.Sends==2,"manual and automatic routes share rate");
            Check((await View()).PendingOperationId==fixture.Wake!.OperationId&&fixture.Sends==2,"GET does not wake or complete");
            var automaticWake=fixture.Wake!;
            clock=356000;
            var delayed=await Rpc("tools/call",new{name="get_pending_assistant_context",arguments=new{
                session_id=automaticWake.SessionId,operation_id=automaticWake.OperationId}});
            Check(delayed.TryGetProperty("result",out var delayedResult)&&
                delayedResult.GetProperty("structuredContent").GetProperty("deadline_utc").GetDateTimeOffset()==epoch.AddMilliseconds(430000),
                "delayed cloud read succeeds on real automatic endpoint");
            using var delayedSnapshot=JsonDocument.Parse(Snapshot(Utc(),2));
            var delayedAnswer=await Rpc("tools/call",new{name="complete_assistant_context",arguments=new{
                session_id=automaticWake.SessionId,operation_id=automaticWake.OperationId,state="available",snapshot=delayedSnapshot.RootElement}});
            var delayedView=await View();
            Check(delayedAnswer.TryGetProperty("result",out _)&&delayedView.Lease?.OperationId==automaticWake.OperationId&&
                delayedView.Lease.ExpiresAtMs==490000&&fixture.Sends==2,"delayed automatic completion leaves original request-clock freshness");
            enabled=false;
            Check((await View()) is {Enabled:false,SessionId:null,Lease:null},"active profile revocation invalidates view");
            enabled=true;
            Check((await View()) is {Enabled:false,SessionId:null,Lease:null},"latched until restart");
            using(var stopped=await Call(HttpMethod.Post,prefix+"/request"))
                Check(stopped.StatusCode==HttpStatusCode.Forbidden,"revoked request refused");
        }
        finally { await app.StopAsync(); }
    }
}
