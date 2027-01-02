using HagoromoChan.Relay;

internal static class AssistantContextRefreshChecks
{
    private static void Check(bool ok,string message) { if (!ok) throw new InvalidOperationException(message); }
    private static AssistantRefreshObservation Active(Guid id) => new(true,true,true,id,false,null);

    public static void Scheduling()
    {
        const long step=AssistantContextRefreshPolicy.MinimumIntervalMs;
        const long startup=AssistantContextRefreshPolicy.StartupQuietMs;
        const long window=AssistantContextRefreshPolicy.ReplyWindowMs;
        const long failed=AssistantContextRefreshPolicy.FailureBackoffMs;
        var session=Guid.NewGuid();var normal=Active(session);
        var policy=new AssistantContextRefreshPolicy(0);
        Check(policy.TryReserve(normal,0) is null&&policy.TryReserve(normal,startup-1) is null,"startup wait covers a previous process");
        var invalid = new[]{normal with { ContextEnabled=false },normal with { AutomaticEnabled=false },
            normal with { PresentationActive=false },normal with { VerifiedSession=null },
            normal with { VerifiedSession=Guid.Empty },normal with { PendingOperation=true },
            normal with { LeaseExpiresAtMs=startup+31000 },normal with { LeaseExpiresAtMs=-1 }};
        foreach(var v in invalid)Check(policy.TryReserve(v,startup) is null,"unavailable, inactive or fresh input cannot reserve");
        var first=policy.TryReserve(normal,startup);
        Check(window==120000&&window<step&&first is { Number:1 }&&first.Value.DeadlineMs==startup+120000,
            "one authenticated coarse reservation, fixed 120s budget below rate floor");
        Check(policy.TryReserve(normal,startup) is null,"duplicate tick cannot reserve");
        var other=first!.Value with { Number=99 };
        Check(!policy.Complete(other,AssistantRefreshOutcome.VerifiedSnapshot,startup+1000),"wrong reservation not accepted");
        Check(policy.Complete(first.Value,AssistantRefreshOutcome.VerifiedSnapshot,startup+46000),"delayed exact verified completion");
        Check(!policy.Complete(first.Value,AssistantRefreshOutcome.VerifiedSnapshot,startup+46000),"completion cannot renew");
        Check(policy.TryReserve(normal,startup+step-1) is null,"minimum interval rounded conservatively above five minutes");
        var second=policy.TryReserve(normal,startup+step);
        Check(second is { Number:2 },"next window independent of motion count");
        Check(policy.TryReserve(normal with { ContextEnabled=false },startup+step+1) is null,"disable does not reset");
        Check(policy.TryReserve(normal,startup+step+window) is null,"timeout consumes window and enters backoff");
        Check(!policy.Complete(second!.Value,AssistantRefreshOutcome.VerifiedSnapshot,startup+step+window),"late completion cannot restore scheduling state");
        Check(policy.TryReserve(normal,startup+step+failed-1) is null,"backoff from original attempt");
        var third=policy.TryReserve(normal,startup+step+failed);
        Check(third is { Number:3 },"next independent operation after backoff");
        Check(policy.Complete(third!.Value,AssistantRefreshOutcome.AuthorizationLost,third.Value.RequestedAtMs+1),"authorization error observed");
        var later=third.Value.RequestedAtMs+step;
        Check(policy.TryReserve(normal,later) is null,"same session denied");
        var newSession=Guid.NewGuid();
        var fourth=policy.TryReserve(Active(newSession),later);
        Check(fourth is { Number:4 }&&fourth.Value.Session==newSession,"new verified session does not erase prior pacing");
        Check(policy.Complete(fourth!.Value,AssistantRefreshOutcome.NotDispatched,later+1),"definite no send still consumes conservative backoff");
        Check(policy.TryReserve(Active(newSession),later+step) is null,"no busy-loop retry");
        var fifth=policy.TryReserve(Active(newSession),later+failed);
        Check(fifth is not null,"future new reservation");
        policy.Stop();
        Check(!policy.Complete(fifth!.Value,AssistantRefreshOutcome.VerifiedSnapshot,later+failed)&&
            policy.TryReserve(Active(newSession),later+2*failed) is null,"closing terminal");

        var rollback=new AssistantContextRefreshPolicy(0);
        Check(rollback.TryReserve(normal,100) is null&&rollback.TryReserve(normal,99) is null&&
            rollback.TryReserve(normal,startup) is null,"monotonic rollback latches safe stop");
        var overflow=new AssistantContextRefreshPolicy(long.MaxValue-10);
        Check(overflow.TryReserve(normal,long.MaxValue-9) is null,"arithmetic overflow rejected");
        var restarted=new AssistantContextRefreshPolicy(1000000);
        Check(restarted.TryReserve(normal,1000001) is null&&
            restarted.TryReserve(normal,1000000+startup-1) is null,"new process cannot burst");

        var denials=new AssistantContextRefreshPolicy(0);
        var a=denials.TryReserve(normal,startup)!.Value;
        Check(denials.Complete(a,AssistantRefreshOutcome.AuthorizationLost,startup+1),"first denied session");
        var b=denials.TryReserve(Active(newSession),startup+step)!.Value;
        Check(denials.Complete(b,AssistantRefreshOutcome.AuthorizationLost,startup+step+1),"second denied session");
        Check(denials.TryReserve(normal,startup+2*step) is null,"old denied session cannot be resurrected");
        var due=new AssistantContextRefreshPolicy(0);
        Check(due.TryReserve(normal with { LeaseExpiresAtMs=startup+AssistantContextRefreshPolicy.RefreshLeadMs+1 },startup) is null,
            "more than lead remains: no pull");
        Check(due.TryReserve(normal with { LeaseExpiresAtMs=startup+AssistantContextRefreshPolicy.RefreshLeadMs },startup) is not null,
            "due boundary still obeys central rate");
    }

    public static void LongRun()
    {
        var session=Guid.NewGuid();var policy=new AssistantContextRefreshPolicy(0);
        var attempts=new List<long>();long? expires=null;
        var unavailable=0;
        const long total=24*60*60*1000;
        for(long now=0;now<total;now+=1000)
        {
            // A coarse visible/active interval, not a motion selection.
            bool demand=now<8*3600000||now>=16*3600000;
            var view=Active(session) with { PresentationActive=demand,LeaseExpiresAtMs=expires };
            var reservation=policy.TryReserve(view,now);
            if(reservation is not { } r)continue;
            Check(demand,"hidden window cannot trigger");
            if(attempts.Count>0)Check(now-attempts[^1]>=AssistantContextRefreshPolicy.MinimumIntervalMs,"spacing");
            attempts.Add(now);
            if(attempts.Count%7==0)
            {
                Check(policy.Complete(r,AssistantRefreshOutcome.Unavailable,now),"explicit failed result");
                unavailable++;
                expires=null;
            }
            else
            {
                Check(policy.Complete(r,AssistantRefreshOutcome.VerifiedSnapshot,now),"verified result");
                expires=now+300000;
            }
        }
        foreach(var start in attempts)
            Check(attempts.Count(x=>x>=start&&x<start+3600000)<=12,"observed twelve per hour guard");
        Check(attempts.Count>0&&unavailable>0&&attempts.All(x=>x<8*3600000||x>=16*3600000),"long-run hidden and failure controls");
        Console.WriteLine($"Assistant context coarse refresh synthetic 24h: active=16h attempts={attempts.Count} unavailable={unavailable}; <=12 in each rolling hour.");
        var race=new AssistantContextRefreshPolicy(0);
        var observed=new AssistantRefreshReservation?[32];
        Parallel.For(0,observed.Length,i=>observed[i]=race.TryReserve(Active(session),AssistantContextRefreshPolicy.StartupQuietMs));
        Check(observed.Count(x=>x.HasValue)==1,"concurrent callers reserve one slot");
    }
}
