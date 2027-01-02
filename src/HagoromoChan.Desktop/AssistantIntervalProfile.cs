using HagoromoChan.Contracts;

namespace HagoromoChan.Desktop;

internal enum AssistantIntervalSource { ObservedWork, PersonaExpression }

// Hypotheses for an independent comparison, not a runtime connection.
// A background profile is a bounded relative bias, not a motion request.
internal sealed class AssistantIntervalProfile
{
    internal const int MinDurationMs=30000, MaxDurationMs=120000, Neutral=100, Minimum=75, Maximum=125;
    private readonly int _blink,_glance,_breeze,_tilt;
    private readonly object _identity;
    internal long ExpiresAtMs { get; }
    internal AssistantIntervalSource Source { get; }
    private AssistantIntervalProfile(object identity,long expires,AssistantIntervalSource source,
        int blink,int glance,int breeze,int tilt)
    { _identity=identity;ExpiresAtMs=expires;Source=source;_blink=Bound(blink);_glance=Bound(glance);_breeze=Bound(breeze);_tilt=Bound(tilt); }
    private static int Bound(int value)=>Math.Clamp(value,Minimum,Maximum);
    private static int Center(int? value)=>value.GetValueOrDefault(50)-50;
    private int Multiplier(ContextualMotionFamily family)=>family switch
    {ContextualMotionFamily.Blink=>_blink,ContextualMotionFamily.Glance=>_glance,ContextualMotionFamily.Breeze=>_breeze,ContextualMotionFamily.Tilt=>_tilt,_=>Neutral};

    internal static AssistantIntervalProfile? Create(AssistantContextLease? lease,AssistantIntervalSource source,long nowMs,int durationMs=60000)
    {
        if(lease is null||nowMs<0||nowMs>=lease.ExpiresAtMs||nowMs>long.MaxValue-MaxDurationMs||
            durationMs is <MinDurationMs or >MaxDurationMs||!Enum.IsDefined(source))return null;
        return Build(lease,lease.Snapshot,Math.Min(lease.ExpiresAtMs,nowMs+durationMs),source);
    }

    internal static AssistantIntervalProfile? CreateHeld(AssistantContextHeldBackground? held,AssistantIntervalSource source,long nowMs,int durationMs=60000)
    {
        if(held is null||nowMs<0||nowMs>long.MaxValue-MaxDurationMs||
           durationMs is <MinDurationMs or >MaxDurationMs||!Enum.IsDefined(source))return null;
        // A local art interval is not an extension of the observed lease.
        return Build(held,held.Snapshot,nowMs+durationMs,source);
    }

    private static AssistantIntervalProfile Build(object identity,AssistantContextSnapshot s,long expiry,AssistantIntervalSource source)
    {
        if(source==AssistantIntervalSource.ObservedWork)
        {
            var work=s.Work;
            // A bounded quiet-focus hypothesis from confirmed engagement,
            // not a claim about emotion or about tasks outside this snapshot.
            bool focused=s.Coverage!=AssistantContextCoverage.Unknown&&work.ActiveKnown is >0&&
                work.PhaseEvidence!=AssistantPhaseEvidence.Unknown&&work.Phase is AssistantWorkPhase.Design or AssistantWorkPhase.Research or AssistantWorkPhase.Implementation or AssistantWorkPhase.Verification;
            return focused?new(identity,expiry,source,115,95,100,85):new(identity,expiry,source,100,100,100,100);
        }
        var p=s.Expression;
        if(p.Origin!=AssistantExpressionOrigin.PersonaEstimate)return new(identity,expiry,source,100,100,100,100);
        // Unknown axes contribute zero. These formulas are testable expressive
        // hypotheses. Breeze is incidental, not evidence about real weather.
        var focus=Center(p.Focus);var energy=Center(p.Energy);var tension=Center(p.Tension);var curiosity=Center(p.Curiosity);var engagement=Center(p.Engagement);
        return new(identity,expiry,source,100+(focus+tension-energy)/6,100+(engagement+curiosity-focus)/6,
            100,100+(curiosity+energy+engagement-focus-tension)/10);
    }

    // Existing admission, actual history and cooldown already produced the
    // supplied distribution. Redistribute only its motion mass; never add an
    // asset, override no-motion probability, or use a stale interval lease.
    internal ContextualWeightPlan Apply(AssistantContextLease? current,long nowMs,IReadOnlyList<IdleReactionSelection.Candidate> eligible,ContextualWeightPlan baseline)
        => ApplyReference(current,nowMs,eligible,baseline);

    internal ContextualWeightPlan ApplyHeld(AssistantContextHeldBackground? current,long nowMs,IReadOnlyList<IdleReactionSelection.Candidate> eligible,ContextualWeightPlan baseline)
        => ApplyReference(current,nowMs,eligible,baseline);

    private ContextualWeightPlan ApplyReference(object? current,long nowMs,IReadOnlyList<IdleReactionSelection.Candidate> eligible,ContextualWeightPlan baseline)
    {
        if(!ReferenceEquals(current,_identity)||nowMs<0||nowMs>=ExpiresAtMs||eligible.Count<2||
            eligible.Count>MotionIdleCatalog.Expanded.Count||baseline.MotionSlots.Count!=eligible.Count||
            eligible.Distinct().Count()!=eligible.Count||eligible.Any(c=>!MotionIdleCatalog.Expanded.Contains(c))||
            baseline.StillSlots is <1 or >ContextualRelativeWeights.Scale||baseline.MotionSlots.Any(w=>w is <1 or >32768))return baseline;
        var multipliers=eligible.Select(c=>Multiplier(c.Family)).ToArray();
        if(multipliers.Distinct().Count()==1)return baseline;
        // Preserve motion/still probability exactly, including small legacy
        // integer plans. A high-resolution plan already has sufficient slots.
        int scale=baseline.StillSlots==1?ContextualRelativeWeights.Scale:1;
        var mass=checked(baseline.MotionSlots.Sum()*scale);
        var weights=baseline.MotionSlots.Select((w,i)=>(decimal)w*multipliers[i]).ToArray();
        var sum=weights.Sum();var ideal=weights.Select(w=>w*mass/sum).ToArray();
        var slots=ideal.Select(w=>(int)decimal.Floor(w)).ToArray();var remaining=mass-slots.Sum();
        if(remaining<0||remaining>slots.Length||slots.Any(w=>w<1))return baseline;
        foreach(var i in Enumerable.Range(0,slots.Length).OrderByDescending(i=>ideal[i]-slots[i]).ThenBy(i=>i).Take(remaining))slots[i]++;
        return new(Array.AsReadOnly(slots),checked(baseline.StillSlots*scale));
    }
}
