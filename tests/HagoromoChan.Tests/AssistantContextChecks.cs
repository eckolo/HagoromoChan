using System.Text;
using HagoromoChan.Contracts;
using HagoromoChan.Desktop;

internal static class AssistantContextChecks
{
    private static readonly DateTimeOffset Epoch = new(2027,1,2,0,0,0,TimeSpan.Zero);
    private const string Sample = """
        {"schema_version":1,"generation":17,"observed_at_utc":"2027-01-02T00:00:00Z","valid_for_seconds":180,"coverage":"partial",
        "work":{"active_known":1,"waiting_owner_known":0,"waiting_external_known":2,"queued_known":null,"scheduled_known":null,"phase":"design","phase_evidence":"self_observed","recent_outcome":"unknown"},
        "expression":{"origin":"persona_estimate","valence":60,"energy":45,"focus":80,"tension":25,"engagement":50,"curiosity":65,"satisfaction":null}}
        """;
    private static byte[] Bytes(string s)=>Encoding.UTF8.GetBytes(s);
    private static void Check(bool condition,string text){if(!condition)throw new InvalidOperationException(text);}
    private static string Change(string original,string before,string after)
    { Check(original.Split(before,StringSplitOptions.None).Length==2,"fixture token unique");return original.Replace(before,after,StringComparison.Ordinal); }
    private static string UnknownExpression(string s)=>s[..s.IndexOf("\"expression\"",StringComparison.Ordinal)]+"\"expression\":{\"origin\":\"unknown\",\"valence\":null,\"energy\":null,\"focus\":null,\"tension\":null,\"engagement\":null,\"curiosity\":null,\"satisfaction\":null}}";
    private static DateTimeOffset At(long ms)=>Epoch.AddMilliseconds(ms);

    public static void Contract()
    {
        Check(AssistantContextCodec.TryParse(Bytes(Sample),out var value)&&value is not null,"fixed V1 fixture valid");
        Check(value!.Generation==17&&value.ObservedAtUtc==Epoch&&value.ValidForSeconds==180&&value.Coverage==AssistantContextCoverage.Partial&&
            value.Work.ActiveKnown==1&&value.Work.WaitingExternalKnown==2&&value.Work.QueuedKnown is null&&value.Work.ScheduledKnown is null&&
            value.Work.Phase==AssistantWorkPhase.Design&&value.Work.PhaseEvidence==AssistantPhaseEvidence.SelfObserved&&
            value.Expression.Origin==AssistantExpressionOrigin.PersonaEstimate&&value.Expression.Focus==80&&value.Expression.Satisfaction is null,
            "known workload, unknown and persona estimate distinct");
        var invalid = new[]
        {
            ("unknown schema",Change(Sample,"\"schema_version\":1","\"schema_version\":2")),
            ("duplicate key",Change(Sample,"\"generation\":17","\"generation\":17,\"generation\":18")),
            ("extra command",Change(Sample,"\"generation\":17","\"generation\":17,\"command\":\"move\"")),
            ("negative generation",Change(Sample,"\"generation\":17","\"generation\":-1")),
            ("overlong lifetime",Change(Sample,"\"valid_for_seconds\":180","\"valid_for_seconds\":301")),
            ("zero lifetime",Change(Sample,"\"valid_for_seconds\":180","\"valid_for_seconds\":0")),
            ("offset not UTC form",Change(Sample,"2027-01-02T00:00:00Z","2027-01-02T09:00:00+09:00")),
            ("count string",Change(Sample,"\"active_known\":1","\"active_known\":\"1\"")),
            ("count limit",Change(Sample,"\"active_known\":1","\"active_known\":10001")),
            ("negative count",Change(Sample,"\"active_known\":1","\"active_known\":-1")),
            ("complete but missing facts",Change(Sample,"\"coverage\":\"partial\"","\"coverage\":\"complete\"")),
            ("unknown but claiming facts",Change(Sample,"\"coverage\":\"partial\"","\"coverage\":\"unknown\"")),
            ("phase without evidence",Change(Sample,"\"phase_evidence\":\"self_observed\"","\"phase_evidence\":\"unknown\"")),
            ("unregistered phase",Change(Sample,"\"phase\":\"design\"","\"phase\":\"private_task_name\"")),
            ("unpaired Unicode escape",Change(Sample,"\"phase\":\"design\"","\"phase\":\"\\uD800\"")),
            ("emotion origin falsely objective",Change(Sample,"\"origin\":\"persona_estimate\"","\"origin\":\"provider_verified\"")),
            ("unknown expression with value",Change(Sample,"\"origin\":\"persona_estimate\"","\"origin\":\"unknown\"")),
            ("axis above bound",Change(Sample,"\"focus\":80","\"focus\":101")),
            ("axis fraction",Change(Sample,"\"focus\":80","\"focus\":80.1")),
            ("raw data inside work",Change(Sample,"\"active_known\":1","\"active_known\":1,\"title\":\"private\"")),
            ("missing axis",Change(Sample,",\"satisfaction\":null","")),
            ("oversize",Sample+new string(' ',AssistantContextCodec.MaxBytes))
        };
        foreach(var (name,json) in invalid)Check(!AssistantContextCodec.TryParse(Bytes(json),out var rejected)&&rejected is null,name);
        var invalidUtf8=Bytes(Sample);var originAt=Array.IndexOf(invalidUtf8,(byte)'p');invalidUtf8[originAt]=0xFF;
        Check(!AssistantContextCodec.TryParse(invalidUtf8,out var malformed)&&malformed is null,"malformed UTF-8 cannot become a value");
        Check(AssistantContextCodec.TryParse(Bytes(UnknownExpression(Sample)),out var unknown)&&unknown!.Expression.Focus is null,
            "unknown is not an invented neutral fact");
        var complete=Change(Change(Change(Sample,"\"coverage\":\"partial\"","\"coverage\":\"complete\""),"\"queued_known\":null","\"queued_known\":0"),"\"scheduled_known\":null","\"scheduled_known\":3");
        Check(AssistantContextCodec.TryParse(Bytes(complete),out var full)&&full!.Work.ScheduledKnown==3,"complete scope must enumerate all count fields");
    }

    private static (AssistantContextCache Cache,AssistantContextLease Lease,Guid Session,Guid Request) Fresh(string json=Sample,long received=1000)
    {
        var cache=new AssistantContextCache();var session=Guid.NewGuid();var request=Guid.NewGuid();
        Check(cache.StartSession(session)&&cache.TryBegin(session,request,0,Epoch),"session and one pending request");
        Check(cache.Accept(session,request,Bytes(json),received,At(received))==AssistantContextReceipt.Accepted,"fresh result accepted");
        var lease=cache.Current(received,At(received));Check(lease is not null,"accepted lease visible");return(cache,lease!,session,request);
    }
    public static void FreshnessAndCorrelation()
    {
        var (a,lease,session,request)=Fresh();
        Check(lease.ExpiresAtMs==180000,"response arrival does not restart TTL");
        Check(!a.StartSession(session),"same session cannot reset generation");
        Check(a.Accept(Guid.NewGuid(),request,Bytes(Sample),2000,At(2000))==AssistantContextReceipt.Unmatched&&ReferenceEquals(a.Current(2000,At(2000)),lease),"wrong session cannot change cache");
        Check(a.Accept(session,request,Bytes(Sample),3000,At(3000))==AssistantContextReceipt.Duplicate&&a.Current(3000,At(3000))!.ExpiresAtMs==180000,"exact duplicate never extends lease");
        Check(ReferenceEquals(a.Current(179999,At(179999)),lease)&&a.Current(180000,At(180000)) is null,"strict epoch TTL edge");
        Check(a.Accept(session,request,Bytes(Sample),181000,At(181000))==AssistantContextReceipt.Duplicate&&a.Current(181000,At(181000)) is null,"duplicate cannot restore expired context");

        var (b,old,s,r)=Fresh();var next=Guid.NewGuid();
        Check(b.TryBegin(s,next,2000,At(2000))&&!b.TryBegin(s,Guid.NewGuid(),2001,At(2001)),"one in-flight query only");
        var newer=Change(Change(Sample,"\"generation\":17","\"generation\":18"),"2027-01-02T00:00:00Z","2027-01-02T00:00:02Z");
        Check(b.Accept(s,next,Bytes(newer),2500,At(2500))==AssistantContextReceipt.Accepted,"new generation accepted");
        var newLease=b.Current(2500,At(2500));Check(newLease!=old&&newLease!.ExpiresAtMs==182000,"new lease replaces old");
        Check(b.Accept(s,r,Bytes(Sample),2600,At(2600))==AssistantContextReceipt.Unmatched&&ReferenceEquals(newLease,b.Current(2600,At(2600))),"old request never wins");
        var third=Guid.NewGuid();Check(b.TryBegin(s,third,2700,At(2700)),"next query");
        Check(b.Accept(s,third,Bytes(Sample),2800,At(2800))==AssistantContextReceipt.Stale&&b.Current(2800,At(2800)) is null,"older generation is fail-closed");
        var newSession=Guid.NewGuid();Check(b.StartSession(newSession)&&b.Current(0,Epoch) is null,"new session clears old lease and generation");
        Check(b.Accept(s,third,Bytes(newer),1,At(1))==AssistantContextReceipt.Unmatched,"previous session reply ignored");

        var (conf,_,cs,cr)=Fresh();
        Check(conf.Accept(cs,cr,Bytes(Change(Sample,"\"focus\":80","\"focus\":81")),2000,At(2000))==AssistantContextReceipt.Conflict&&conf.Current(2000,At(2000)) is null,"same ID different bytes fails closed");
        var (invalid,_,isession,_)=Fresh();var invalidId=Guid.NewGuid();Check(invalid.TryBegin(isession,invalidId,2000,At(2000)),"start new request");
        Check(invalid.Accept(isession,invalidId,Bytes("{}"),2001,At(2001))==AssistantContextReceipt.Invalid&&invalid.Current(2001,At(2001)) is null,"bad fresh result never leaves prior profile active");
        var (clock,_,_,_)=Fresh();Check(clock.Current(1001,At(20000)) is null,"wall clock discontinuity clears lease");
        var (back,_,_,_)=Fresh();Check(back.Current(999,At(999)) is null,"monotonic rollback clears lease");
        var (world,_,_,_)=Fresh();Check(world.Current(179000,At(180000)) is null,"wall validity also checked within clock tolerance");
        var (stopped,_,ss,sr)=Fresh();stopped.Stop();Check(stopped.Current(1100,At(1100)) is null&&stopped.Accept(ss,sr,Bytes(Sample),1200,At(1200))==AssistantContextReceipt.Unmatched,"OFF/session stop prevents resurrection");

        var late=new AssistantContextCache();var ls=Guid.NewGuid();var lr=Guid.NewGuid();late.StartSession(ls);
        Check(late.TryBegin(ls,lr,0,Epoch,1000)&&late.Accept(ls,lr,Bytes(Sample),1000,At(1000))==AssistantContextReceipt.Stale&&late.Current(1000,At(1000)) is null,"reply deadline exact boundary");
        var future=new AssistantContextCache();var fs=Guid.NewGuid();var fr=Guid.NewGuid();future.StartSession(fs);future.TryBegin(fs,fr,0,Epoch);
        var futureJson=Change(Sample,"2027-01-02T00:00:00Z","2027-01-02T00:00:10Z");
        Check(future.Accept(fs,fr,Bytes(futureJson),1000,At(1000))==AssistantContextReceipt.Stale,"future observation rejected");
        var older=Change(Sample,"2027-01-02T00:00:00Z","2027-01-01T23:59:58Z");var (_,aged,_,_)=Fresh(older);
        Check(aged.ExpiresAtMs==178000,"older observation shortens lease by actual age");
        var cap=Change(Sample,"2027-01-02T00:00:00Z","2027-01-02T00:00:01Z");var (_,capped,_,_)=Fresh(cap,2000);
        Check(capped.ExpiresAtMs==180000,"observation during query does not extend request-clock TTL");
    }

    public static void IntervalPolicy()
    {
        var focused=Change(Change(Change(Change(Change(Sample,"\"focus\":80","\"focus\":90"),"\"energy\":45","\"energy\":20"),
            "\"tension\":25","\"tension\":70"),"\"curiosity\":65","\"curiosity\":20"),"\"engagement\":50","\"engagement\":30");
        var relaxed=Change(Change(Change(Change(Change(Sample,"\"focus\":80","\"focus\":15"),"\"energy\":45","\"energy\":90"),
            "\"tension\":25","\"tension\":10"),"\"curiosity\":65","\"curiosity\":90"),"\"engagement\":50","\"engagement\":80");
        var (_,f,_,_)=Fresh(focused);var (_,r,_,_)=Fresh(relaxed);var (_,unknown,_,_)=Fresh(UnknownExpression(Sample));
        var pf=AssistantIntervalProfile.Create(f,AssistantIntervalSource.PersonaExpression,1000)!;
        var pr=AssistantIntervalProfile.Create(r,AssistantIntervalSource.PersonaExpression,1000)!;
        var neutral=AssistantIntervalProfile.Create(unknown,AssistantIntervalSource.PersonaExpression,1000)!;
        var candidates=MotionIdleCatalog.Expanded.ToArray();
        var baseline=ContextualRelativeWeights.Build(candidates,ContextualLocalSelectionMode.HistoryRelativeExpanded,[]);
        var a=pf.Apply(f,1000,candidates,baseline);var b=pr.Apply(r,1000,candidates,baseline);
        long Family(ContextualWeightPlan p,ContextualMotionFamily family)=>candidates.Select((c,i)=>c.Family==family?(long)p.MotionSlots[i]:0L).Sum();
        Check(Family(a,ContextualMotionFamily.Blink)*b.TotalSlots>Family(b,ContextualMotionFamily.Blink)*a.TotalSlots&&
            Family(b,ContextualMotionFamily.Tilt)*a.TotalSlots>Family(a,ContextualMotionFamily.Tilt)*b.TotalSlots,
            "same local context/history: focused favors blink more than relaxed-curious; relaxed-curious favors tilt more");
        Check(neutral.Apply(unknown,1000,candidates,baseline)==baseline,"unavailable expression produces baseline bit-for-bit");
        ContextualRecentAction[] history=[new(MotionTriggerId.IdleTiltLeft,ContextualActionAge.WithinTenSeconds),new(MotionTriggerId.IdleBlink,ContextualActionAge.WithinThirtySeconds)];
        var historyBaseline=ContextualRelativeWeights.Build(candidates,ContextualLocalSelectionMode.HistoryRelativeExpanded,history);
        var focusedHistory=pf.Apply(f,11000,candidates,historyBaseline);var relaxedHistory=pr.Apply(r,11000,candidates,historyBaseline);
        Check(!historyBaseline.MotionSlots.SequenceEqual(baseline.MotionSlots),"actual recent history remains an independent input");
        Check(Family(focusedHistory,ContextualMotionFamily.Blink)*relaxedHistory.TotalSlots>Family(relaxedHistory,ContextualMotionFamily.Blink)*focusedHistory.TotalSlots&&
            Family(relaxedHistory,ContextualMotionFamily.Tilt)*focusedHistory.TotalSlots>Family(focusedHistory,ContextualMotionFamily.Tilt)*relaxedHistory.TotalSlots,
            "same non-empty recent history still distinguishes background profiles");
        Check(focusedHistory.MotionSlots.SequenceEqual(pf.Apply(f,21000,candidates,historyBaseline).MotionSlots),
            "reuse the same interval profile at later selection without another query");
        Console.WriteLine($"Contextual interval comparison (synthetic slots): no history baseline={string.Join(',',baseline.MotionSlots)} still={baseline.StillSlots}; focused={string.Join(',',a.MotionSlots)} still={a.StillSlots}; relaxed={string.Join(',',b.MotionSlots)} still={b.StillSlots}; same history baseline={string.Join(',',historyBaseline.MotionSlots)} focused={string.Join(',',focusedHistory.MotionSlots)} relaxed={string.Join(',',relaxedHistory.MotionSlots)}");
        var bf=AssistantIntervalProfile.Create(f,AssistantIntervalSource.ObservedWork,1000)!;
        var br=AssistantIntervalProfile.Create(r,AssistantIntervalSource.ObservedWork,1000)!;
        Check(bf.Apply(f,1000,candidates,baseline).MotionSlots.SequenceEqual(br.Apply(r,1000,candidates,baseline).MotionSlots),"facts-only control ignores emotion axes");
        var idle=Change(Change(focused,"\"active_known\":1","\"active_known\":0"),"\"phase\":\"design\"","\"phase\":\"idle\"");
        var (_,idleLease,_,_)=Fresh(idle);var idleWork=AssistantIntervalProfile.Create(idleLease,AssistantIntervalSource.ObservedWork,1000)!;
        var idleExpr=AssistantIntervalProfile.Create(idleLease,AssistantIntervalSource.PersonaExpression,1000)!;
        Check(idleWork.Apply(idleLease,1000,candidates,baseline)==baseline&&idleExpr.Apply(idleLease,1000,candidates,baseline).MotionSlots.SequenceEqual(a.MotionSlots),"work and expression controls independently distinguish facts and expression");
        Check(pf.Apply(r,1000,candidates,baseline)==baseline&&pf.Apply(null,1000,candidates,baseline)==baseline,"replaced or unavailable lease cannot choose");
        Check(pf.ExpiresAtMs==61000&&pf.Apply(f,61000,candidates,baseline)==baseline,"interval expires independently of query lease");
        Check(AssistantIntervalProfile.Create(f,AssistantIntervalSource.PersonaExpression,179999,120000)!.ExpiresAtMs==180000,"interval cannot outlive snapshot");
        Check(AssistantIntervalProfile.Create(f,AssistantIntervalSource.PersonaExpression,180000) is null&&AssistantIntervalProfile.Create(f,AssistantIntervalSource.PersonaExpression,1000,120001) is null,"invalid duration or stale snapshot cannot create profile");
        // Independent full mask sweep: no invented candidates, no suppression
        // of an eligible motion, and exactly the same still probability.
        int masks=0;
        foreach(var mode in new[]{ContextualLocalSelectionMode.Legacy,ContextualLocalSelectionMode.HistoryRelativeExpanded})
        {
            var roster=MotionIdleCatalog.ForMode(mode).ToArray();
            for(int mask=0;mask<(1<<roster.Length);mask++)
            {
                var eligible=roster.Where((_,ix)=>(mask&(1<<ix))!=0).ToArray();var plan=ContextualRelativeWeights.Build(eligible,mode,[]);
                foreach(var (profile,current) in new[]{(pf,f),(pr,r)})
                {
                    var changed=profile.Apply(current,1000,eligible,plan);
                    Check(changed.MotionSlots.Count==eligible.Length&&changed.MotionSlots.All(w=>w>0)&&changed.StillSlots>0,
                        "all and only existing eligible motions stay possible");
                    Check((long)plan.StillSlots*changed.TotalSlots==(long)changed.StillSlots*plan.TotalSlots,"still probability exactly conserved");
                    if(eligible.Length<2)Check(changed==plan,"zero or single candidate cannot be ranked");
                    masks++;
                }
            }
        }
        Check(masks==320,"independent 32+128 masks, both profiles");
    }
}
