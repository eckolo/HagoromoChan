using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace HagoromoChan.Contracts;

public enum AssistantContextCoverage { Unknown, Partial, Complete }
public enum AssistantWorkPhase { Unknown, Idle, Design, Research, Implementation, Verification, Communication, Waiting }
public enum AssistantPhaseEvidence { Unknown, SelfObserved, ProviderVerified }
public enum AssistantRecentOutcome { Unknown, VerifiedSuccess, VerifiedFailure, Waiting }
public enum AssistantExpressionOrigin { Unknown, PersonaEstimate }

// Counts are known observations in the explicitly delimited coverage, not
// estimates of every task. Expression is distinct from facts about work.
public readonly record struct AssistantWorkContext(int? ActiveKnown, int? WaitingOwnerKnown,
    int? WaitingExternalKnown, int? QueuedKnown, int? ScheduledKnown, AssistantWorkPhase Phase,
    AssistantPhaseEvidence PhaseEvidence, AssistantRecentOutcome RecentOutcome);
public readonly record struct AssistantExpressionContext(AssistantExpressionOrigin Origin, int? Valence,
    int? Energy, int? Focus, int? Tension, int? Engagement, int? Curiosity, int? Satisfaction);

public sealed class AssistantContextSnapshot
{
    internal AssistantContextSnapshot(long generation, DateTimeOffset observedAtUtc, int validForSeconds,
        AssistantContextCoverage coverage, AssistantWorkContext work, AssistantExpressionContext expression)
    { Generation=generation; ObservedAtUtc=observedAtUtc; ValidForSeconds=validForSeconds; Coverage=coverage; Work=work; Expression=expression; }
    public long Generation { get; }
    public DateTimeOffset ObservedAtUtc { get; }
    public int ValidForSeconds { get; }
    public AssistantContextCoverage Coverage { get; }
    public AssistantWorkContext Work { get; }
    public AssistantExpressionContext Expression { get; }
}

// Closed, bounded JSON; no raw conversations, strings for instructions,
// task names, credentials, action IDs, arbitrary fields or URLs are accepted.
public static class AssistantContextCodec
{
    public const int SchemaVersion=1, MaxBytes=8192, MaxValidSeconds=300, MaxKnownCount=10000;
    private static readonly UTF8Encoding StrictUtf8=new(false,true);
    private static readonly IReadOnlyDictionary<string,AssistantContextCoverage> Coverages = new Dictionary<string,AssistantContextCoverage>(StringComparer.Ordinal)
        { ["unknown"]=AssistantContextCoverage.Unknown,["partial"]=AssistantContextCoverage.Partial,["complete"]=AssistantContextCoverage.Complete };
    private static readonly IReadOnlyDictionary<string,AssistantWorkPhase> Phases = new Dictionary<string,AssistantWorkPhase>(StringComparer.Ordinal)
        { ["unknown"]=AssistantWorkPhase.Unknown,["idle"]=AssistantWorkPhase.Idle,["design"]=AssistantWorkPhase.Design,["research"]=AssistantWorkPhase.Research,
          ["implementation"]=AssistantWorkPhase.Implementation,["verification"]=AssistantWorkPhase.Verification,["communication"]=AssistantWorkPhase.Communication,["waiting"]=AssistantWorkPhase.Waiting };
    private static readonly IReadOnlyDictionary<string,AssistantPhaseEvidence> Evidence = new Dictionary<string,AssistantPhaseEvidence>(StringComparer.Ordinal)
        { ["unknown"]=AssistantPhaseEvidence.Unknown,["self_observed"]=AssistantPhaseEvidence.SelfObserved,["provider_verified"]=AssistantPhaseEvidence.ProviderVerified };
    private static readonly IReadOnlyDictionary<string,AssistantRecentOutcome> Outcomes = new Dictionary<string,AssistantRecentOutcome>(StringComparer.Ordinal)
        { ["unknown"]=AssistantRecentOutcome.Unknown,["verified_success"]=AssistantRecentOutcome.VerifiedSuccess,["verified_failure"]=AssistantRecentOutcome.VerifiedFailure,["waiting"]=AssistantRecentOutcome.Waiting };
    private static readonly IReadOnlyDictionary<string,AssistantExpressionOrigin> Origins = new Dictionary<string,AssistantExpressionOrigin>(StringComparer.Ordinal)
        { ["unknown"]=AssistantExpressionOrigin.Unknown,["persona_estimate"]=AssistantExpressionOrigin.PersonaEstimate };
    private static bool Object(JsonElement e,string[] keys,out Dictionary<string,JsonElement> fields)
    {
        fields=new(StringComparer.Ordinal);
        if(e.ValueKind!=JsonValueKind.Object)return false;
        foreach(var p in e.EnumerateObject())
            if(!keys.Contains(p.Name,StringComparer.Ordinal)||!fields.TryAdd(p.Name,p.Value))return false;
        return fields.Count==keys.Length;
    }
    private static bool Int(JsonElement e,int min,int max,out int value)
    { value=0;return e.ValueKind==JsonValueKind.Number&&e.TryGetInt32(out value)&&value>=min&&value<=max; }
    private static bool NullableInt(JsonElement e,int max,out int? value)
    { value=null;if(e.ValueKind==JsonValueKind.Null)return true;if(!Int(e,0,max,out var n))return false;value=n;return true; }
    private static bool Choice<T>(JsonElement e,IReadOnlyDictionary<string,T> allowed,out T value) where T:struct,Enum
    { value=default;return e.ValueKind==JsonValueKind.String&&e.GetString() is { } key&&allowed.TryGetValue(key,out value); }
    private static bool UtcTime(JsonElement e,out DateTimeOffset value)
    {
        value=default;
        return e.ValueKind==JsonValueKind.String&&e.GetString() is { } s&&
            DateTimeOffset.TryParseExact(s,["yyyy-MM-dd'T'HH:mm:ss'Z'","yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'"],
                CultureInfo.InvariantCulture,DateTimeStyles.AssumeUniversal|DateTimeStyles.AdjustToUniversal,out value);
    }
    public static bool TryParse(ReadOnlyMemory<byte> json,out AssistantContextSnapshot? snapshot)
    {
        snapshot=null;
        if(json.Length is <2 or >MaxBytes)return false;
        try
        {
            // Validate UTF-8 before accessing textual properties; JsonDocument
            // can defer transcoding until GetString/Name is called.
            _=StrictUtf8.GetCharCount(json.Span);
            using var doc=JsonDocument.Parse(json,new JsonDocumentOptions{MaxDepth=5});
            if(!Object(doc.RootElement,["schema_version","generation","observed_at_utc","valid_for_seconds","coverage","work","expression"],out var f)||
                !Int(f["schema_version"],SchemaVersion,SchemaVersion,out _)||f["generation"].ValueKind!=JsonValueKind.Number||
                !f["generation"].TryGetInt64(out var generation)||generation<1||
                !UtcTime(f["observed_at_utc"],out var observed)||!Int(f["valid_for_seconds"],1,MaxValidSeconds,out var valid)||
                !Choice(f["coverage"],Coverages,out var coverage)||
                !Object(f["work"],["active_known","waiting_owner_known","waiting_external_known","queued_known","scheduled_known","phase","phase_evidence","recent_outcome"],out var w)||
                !NullableInt(w["active_known"],MaxKnownCount,out var active)||!NullableInt(w["waiting_owner_known"],MaxKnownCount,out var owner)||
                !NullableInt(w["waiting_external_known"],MaxKnownCount,out var external)||!NullableInt(w["queued_known"],MaxKnownCount,out var queued)||
                !NullableInt(w["scheduled_known"],MaxKnownCount,out var scheduled)||!Choice(w["phase"],Phases,out var phase)||
                !Choice(w["phase_evidence"],Evidence,out var evidence)||!Choice(w["recent_outcome"],Outcomes,out var outcome)||
                !Object(f["expression"],["origin","valence","energy","focus","tension","engagement","curiosity","satisfaction"],out var x)||
                !Choice(x["origin"],Origins,out var origin)||!NullableInt(x["valence"],100,out var valence)||
                !NullableInt(x["energy"],100,out var energy)||!NullableInt(x["focus"],100,out var focus)||!NullableInt(x["tension"],100,out var tension)||
                !NullableInt(x["engagement"],100,out var engagement)||!NullableInt(x["curiosity"],100,out var curiosity)||
                !NullableInt(x["satisfaction"],100,out var satisfaction))return false;
            int?[] counts=[active,owner,external,queued,scheduled], axes=[valence,energy,focus,tension,engagement,curiosity,satisfaction];
            if((phase==AssistantWorkPhase.Unknown)!=(evidence==AssistantPhaseEvidence.Unknown)||
                coverage==AssistantContextCoverage.Unknown&&(counts.Any(n=>n.HasValue)||phase!=AssistantWorkPhase.Unknown||outcome!=AssistantRecentOutcome.Unknown)||
                coverage==AssistantContextCoverage.Complete&&counts.Any(n=>!n.HasValue)||
                origin==AssistantExpressionOrigin.Unknown&&axes.Any(n=>n.HasValue))return false;
            // Exclude a value that would overflow the lifetime bound later.
            _=observed.AddSeconds(valid);
            snapshot=new(generation,observed,valid,coverage,new(active,owner,external,queued,scheduled,phase,evidence,outcome),
                new(origin,valence,energy,focus,tension,engagement,curiosity,satisfaction));
            return true;
        }
        catch(JsonException){return false;}
        catch(DecoderFallbackException){return false;}
        catch(InvalidOperationException){return false;} // invalid escaped Unicode during deferred decoding
        catch(ArgumentOutOfRangeException){return false;}
    }
}

// Immutable lease, process-local only. Authenticated session and request IDs
// must be established by the future transport; this class cannot authorize it.
public sealed class AssistantContextLease
{
    internal AssistantContextLease(AssistantContextSnapshot snapshot,long expiresAtMs)
    { Snapshot=snapshot; ExpiresAtMs=expiresAtMs; }
    public AssistantContextSnapshot Snapshot { get; }
    public long ExpiresAtMs { get; }
}
public enum AssistantContextReceipt { Accepted, Duplicate, Unmatched, Stale, Invalid, Conflict }

// All access is serialized by the caller. Monotonic ms and matching UTC
// samples are injected for deterministic tests. No persistence or network I/O.
public sealed class AssistantContextCache
{
    public const int ReplyWindowMs=300000, MaxRequestMs=ReplyWindowMs, MaxClockDriftMs=5000;
    private Guid _session, _lastRequest, _lastAccepted;
    private long? _lastMs;
    private DateTimeOffset _lastUtc;
    private long _lastGeneration;
    private byte[]? _acceptedDigest;
    private sealed record Pending(Guid Id,long DeadlineMs);
    private Pending? _pending;
    private AssistantContextLease? _current;
    public bool StartSession(Guid session)
    {
        if(session==Guid.Empty||session==_session)return false;
        Stop();_session=session;return true;
    }
    public void Stop()
    {
        _session=_lastRequest=_lastAccepted=Guid.Empty;_lastGeneration=0;_lastMs=null;
        _acceptedDigest=null;_pending=null;_current=null;
    }
    private bool Sample(long nowMs,DateTimeOffset nowUtc)
    {
        if(nowMs<0||nowMs>long.MaxValue-MaxRequestMs-AssistantContextCodec.MaxValidSeconds*1000L||nowUtc.Offset!=TimeSpan.Zero||
            _lastMs is long prev&&(nowMs<prev||nowUtc<_lastUtc||Math.Abs((nowUtc-_lastUtc).TotalMilliseconds-(nowMs-prev))>MaxClockDriftMs))
        {
            _pending=null;_current=null;_lastMs=null;return false;
        }
        _lastMs=nowMs;_lastUtc=nowUtc;
        if(_pending is { } pending&&nowMs>=pending.DeadlineMs)_pending=null;
        if(_current is { } current&&(nowMs>=current.ExpiresAtMs||nowUtc>=current.Snapshot.ObservedAtUtc.AddSeconds(current.Snapshot.ValidForSeconds)))_current=null;
        return true;
    }
    public bool TryBegin(Guid session,Guid request,long nowMs,DateTimeOffset nowUtc,int timeoutMs=ReplyWindowMs)
    {
        if(session==Guid.Empty||session!=_session||request==Guid.Empty||request==_lastRequest||request==_lastAccepted||
            timeoutMs is <1 or >MaxRequestMs||!Sample(nowMs,nowUtc)||_pending is not null)return false;
        _lastRequest=request;_pending=new(request,nowMs+timeoutMs);return true;
    }
    public AssistantContextReceipt Accept(Guid session,Guid request,ReadOnlyMemory<byte> json,long nowMs,DateTimeOffset nowUtc)
    {
        if(session==Guid.Empty||session!=_session||request==Guid.Empty)return AssistantContextReceipt.Unmatched;
        // An unmatched old result never clears or refreshes a newer lease.
        if(request!=_lastAccepted&&_pending?.Id!=request)return AssistantContextReceipt.Unmatched;
        if(!Sample(nowMs,nowUtc))return AssistantContextReceipt.Stale;
        if(request==_lastAccepted)
        {
            if(json.Length<=AssistantContextCodec.MaxBytes&&_acceptedDigest is not null&&
                CryptographicOperations.FixedTimeEquals(SHA256.HashData(json.Span),_acceptedDigest))return AssistantContextReceipt.Duplicate;
            _current=null;return AssistantContextReceipt.Conflict;
        }
        if(_pending is not { } pending||pending.Id!=request)return AssistantContextReceipt.Stale;
        _pending=null;
        if(!AssistantContextCodec.TryParse(json,out var snapshot)||snapshot is null)
        { _current=null;return AssistantContextReceipt.Invalid; }
        if(snapshot.Generation<=_lastGeneration||snapshot.ObservedAtUtc>nowUtc)
        { _current=null;return AssistantContextReceipt.Stale; }
        var utcRemaining=(snapshot.ObservedAtUtc.AddSeconds(snapshot.ValidForSeconds)-nowUtc).TotalMilliseconds;
        if(utcRemaining<=0){_current=null;return AssistantContextReceipt.Stale;}
        // Observation age and the authenticated operation window are independent.
        // Use only the remaining lifetime from the original observation; a
        // delayed, genuinely newer observation is not aged by the request.
        var expires=nowMs+(long)Math.Floor(utcRemaining);
        if(expires<=nowMs){_current=null;return AssistantContextReceipt.Stale;}
        _lastGeneration=snapshot.Generation;_lastAccepted=request;_acceptedDigest=SHA256.HashData(json.Span);
        _current=new(snapshot,expires);return AssistantContextReceipt.Accepted;
    }
    // A matching negative result or timeout invalidates the previous lease
    // without resetting the generation floor or accepting an unmatched result.
    public bool Cancel(Guid session,Guid request,long nowMs,DateTimeOffset nowUtc)
    {
        if(session==Guid.Empty||session!=_session||_pending?.Id!=request)return false;
        var valid=Sample(nowMs,nowUtc);_pending=null;_current=null;return valid;
    }
    public void InvalidateCurrent()=>_current=null;
    public AssistantContextLease? Current(long nowMs,DateTimeOffset nowUtc)=>
        _session!=Guid.Empty&&Sample(nowMs,nowUtc)?_current:null;
}
