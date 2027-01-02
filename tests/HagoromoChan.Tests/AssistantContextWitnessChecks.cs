using System.Text;
using System.Text.Json;
using HagoromoChan.Contracts;
using HagoromoChan.Desktop;
using HagoromoChan.Relay;

internal static class AssistantContextWitnessChecks
{
    private static void Check(bool ok,string why) { if(!ok)throw new InvalidOperationException(why); }
    private static readonly DateTimeOffset Epoch=new(2027,1,2,0,0,0,TimeSpan.Zero);
    private static byte[] Snapshot(DateTimeOffset at,long generation=1)=>JsonSerializer.SerializeToUtf8Bytes(new
    {
        schema_version=1,generation,observed_at_utc=at.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'"),
        valid_for_seconds=180,coverage="partial",
        work=new {active_known=1,waiting_owner_known=0,waiting_external_known=2,queued_known=(int?)null,
            scheduled_known=(int?)null,phase="verification",phase_evidence="self_observed",recent_outcome="unknown"},
        expression=new {origin="persona_estimate",valence=60,energy=45,focus=90,tension=25,
            engagement=50,curiosity=65,satisfaction=(int?)null}
    });

    public static void ExactPipeline()=>ExactPipelineAsync().GetAwaiter().GetResult();
    private static async Task ExactPipelineAsync()
    {
        string dir=Path.Combine(Path.GetTempPath(),"assistant-witness-"+Guid.NewGuid().ToString("N"));
        string other=dir+"-other";
        Directory.CreateDirectory(dir);Directory.CreateDirectory(other);
        try
        {
            long ms=0;DateTimeOffset Utc()=>Epoch.AddMilliseconds(ms);
            var grant=Guid.NewGuid();
            var relay=new AssistantContextWitnessJournal(dir,AssistantContextWitnessWriter.Relay,Utc);
            var desktop=new AssistantContextWitnessJournal(dir,AssistantContextWitnessWriter.Desktop,Utc);
            var exchange=new AssistantContextExchange(()=>grant,()=> (ms,Utc()),relay.Record);
            var registration=new Subscription("fixture","https://example.com/fixture","whsec_fixture",Epoch.AddDays(1));
            Check(exchange.RegisterVerified(grant,registration),"verified receipt fixture");
            var wake=await exchange.RequestAsync((_,_,_)=>Task.CompletedTask,CancellationToken.None);
            Check(wake is not null,"pending fixture");
            ms=1000;var snap=Snapshot(Utc());
            Check(exchange.Complete(Guid.NewGuid(),wake!.OperationId,"available",snap)==AssistantContextReceipt.Unmatched,"wrong session no receipt");
            Check(exchange.Complete(wake.SessionId,wake.OperationId,"available",snap)==AssistantContextReceipt.Accepted,"real relay acceptance");
            ms=1001;
            Check(exchange.Complete(wake.SessionId,wake.OperationId,"available",snap)==AssistantContextReceipt.Duplicate,"duplicate cannot emit receipt");
            var view=exchange.LocalView();
            var local=new AssistantContextLocalObservation(desktop.Record);
            Check(!local.Observe(view with {Lease=new(Guid.NewGuid(),view.Lease!.ExpiresAtMs,[1,2])},ms,Utc(),ms,Utc()),
                "inexact desktop view emits no observation");
            ms=1002;view=exchange.LocalView();
            Check(local.Observe(view,ms,Utc(),ms,Utc()),"desktop accepted exact view");
            local.RecordSelection(null,Utc());
            var held=local.HeldBackground;
            var runtime=CharacterReactionState.CreateDesktopRuntime(false,_=>true,(min,max)=>min==0?Math.Min(6500,max-1):min);
            runtime.ObserveHeldAssistantBackground(held,ms);
            Check(runtime.LastConsumedAssistantBackground is null,"passing background does not prove selection");
            runtime.ObserveStartup(true,true,ms);runtime.Sample(ms);runtime.Sample(ms+1020);
            ms+=6020;runtime.Sample(ms);
            Check(ReferenceEquals(runtime.LastConsumedAssistantBackground,held)&&held is not null,"actual runtime eligible draw consumed same held reference");
            local.RecordSelection(runtime.LastConsumedAssistantBackground,Utc());
            ms+=1;local.RecordSelection(runtime.LastConsumedAssistantBackground,Utc());
            // Relay and Desktop are independent sinks and survive normal disposal.
            await relay.DisposeAsync();await desktop.DisposeAsync();
            var a=AssistantContextWitnessJournal.Read(dir,AssistantContextWitnessWriter.Relay,Utc());
            var d=AssistantContextWitnessJournal.Read(dir,AssistantContextWitnessWriter.Desktop,Utc());
            Check(a.Count==1&&a[0].Stage==AssistantContextWitnessStage.RelayAccepted&&
                d.Count==2&&d[0].Stage==AssistantContextWitnessStage.DesktopObserved&&d[1].Stage==AssistantContextWitnessStage.SelectionConsumed,
                "distinct stages, only one record per stage");
            Check(a[0].Key==d[0].Key&&d[0].Key==d[1].Key&&a[0].Key.OperationId==wake.OperationId&&
                a[0].AtUtc<d[0].AtUtc&&d[0].AtUtc<d[1].AtUtc,"exact identity and causal stage order");
            ms=181001;
            Check(exchange.Current() is null&&local.Current(ms,Utc()) is null,"live leases expire");
            Check(AssistantContextWitnessJournal.Read(dir,AssistantContextWitnessWriter.Relay,Utc()).Count==1&&
                AssistantContextWitnessJournal.Read(dir,AssistantContextWitnessWriter.Desktop,Utc()).Count==2,"diagnostic survives lease");
            await using(var restarted=new AssistantContextWitnessJournal(dir,AssistantContextWitnessWriter.Desktop,Utc))
            {
                restarted.Record(d[1] with {AtUtc=Utc()}); // cannot renew the original record
                restarted.Record(d[1] with {Stage=AssistantContextWitnessStage.RelayAccepted}); // wrong writer
            }
            var resumed=AssistantContextWitnessJournal.Read(dir,AssistantContextWitnessWriter.Desktop,Utc());
            Check(resumed.Count==2&&resumed[1]==d[1],"normal restart cannot renew evidence");
            Check(AssistantContextWitnessJournal.Read(other,AssistantContextWitnessWriter.Desktop,Utc()).Count==0,"profile isolation");
            Check(new AssistantContextLocalObservation().HeldBackground is null,"diagnostic does not restore live background");
            var raw=File.ReadAllText(Path.Combine(dir,AssistantContextWitnessJournal.FileName(AssistantContextWitnessWriter.Desktop)));
            Check(!raw.Contains("work",StringComparison.OrdinalIgnoreCase)&&!raw.Contains("expression",StringComparison.OrdinalIgnoreCase)&&
                !raw.Contains("whsec",StringComparison.OrdinalIgnoreCase)&&!raw.Contains("focus",StringComparison.OrdinalIgnoreCase),"no snapshot values or secret in records");
            Check(AssistantContextWitnessJournal.Read(dir,AssistantContextWitnessWriter.Desktop,Epoch.AddDays(2)).Count==0,"historical retention bound");
        }
        finally { Directory.Delete(dir,true);Directory.Delete(other,true); }
    }

    public static void RetentionAndFailure()=>RetentionAndFailureAsync().GetAwaiter().GetResult();
    private static async Task RetentionAndFailureAsync()
    {
        string dir=Path.Combine(Path.GetTempPath(),"assistant-witness-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(dir);
        try
        {
            var writer=AssistantContextWitnessWriter.Relay;
            var file=Path.Combine(dir,AssistantContextWitnessJournal.FileName(writer));
            var key=new AssistantContextWitnessKey(Guid.NewGuid(),Guid.NewGuid(),1);
            using(var json=JsonDocument.Parse("{\"schemaVersion\":1,\"writer\":\"Relay\",\"records\":[],\"secret\":\"fixture\"}"))
                File.WriteAllText(file,json.RootElement.GetRawText());
            Check(AssistantContextWitnessJournal.Read(dir,writer,Epoch).Count==0,"unknown fields invalid historical evidence");
            await using(var repaired=new AssistantContextWitnessJournal(dir,writer,()=>Epoch))
                repaired.Record(new(key,AssistantContextWitnessStage.RelayAccepted,Epoch));
            Check(AssistantContextWitnessJournal.Read(dir,writer,Epoch).Count==1,"new verified observation repairs history without adoption");
            var keys=Enumerable.Range(0,AssistantContextWitnessJournal.MaxOperations).Select(_=>new AssistantContextWitnessKey(Guid.NewGuid(),Guid.NewGuid(),1)).ToArray();
            var records=keys.Select((k,i)=>new {sessionId=k.SessionId,operationId=k.OperationId,generation=k.Generation,
                stage="RelayAccepted",atUtc=Epoch.AddSeconds(i)});
            File.WriteAllBytes(file,JsonSerializer.SerializeToUtf8Bytes(new {schemaVersion=1,writer="Relay",records}));
            var now=Epoch.AddHours(1);
            Check(AssistantContextWitnessJournal.Read(dir,writer,now).Count==AssistantContextWitnessJournal.MaxOperations,"full normal daily capacity");
            await using(var full=new AssistantContextWitnessJournal(dir,writer,()=>now))
                full.Record(new(key,AssistantContextWitnessStage.RelayAccepted,now));
            var bounded=AssistantContextWitnessJournal.Read(dir,writer,now);
            Check(bounded.Count==AssistantContextWitnessJournal.MaxOperations&&bounded.Any(x=>x.Key==key)&&!bounded.Any(x=>x.Key==keys[0]),"whole oldest operation evicted");
            var failed=new AssistantContextLocalObservation(_=>throw new IOException("fixture diagnostic unavailable"));
            var session=Guid.NewGuid();var op=Guid.NewGuid();
            var v=new AssistantContextLocalView(true,session,null,0,Epoch,new(op,180000,Snapshot(Epoch)));
            Check(failed.Observe(v,0,Epoch,0,Epoch)&&failed.HeldBackground is not null,"diagnostic failure cannot reject good local context");
            failed.RecordSelection(failed.HeldBackground,Epoch);
            Check(failed.Current(1,Epoch.AddMilliseconds(1)) is not null,"selection diagnostic failure does not clear lease");
        }
        finally { Directory.Delete(dir,true); }
    }
}
