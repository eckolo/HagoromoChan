using HagoromoChan.Contracts;

namespace HagoromoChan.Relay;

public sealed record CloudSenderRegistration(string Id, DateTimeOffset RefreshBefore,string GrantBinding,string AccountScope);
public sealed record CloudSendWake(Guid SessionId, Guid OperationId, Guid RequestId);
public sealed record CloudSendWorkerIntent(Guid RequestId, CloudSendTarget Target, string Text, string Origin);
public sealed record CloudSendWorkerOperation(Guid SessionId, Guid OperationId, string Phase,
    string GrantBinding, CloudSendWorkerIntent Intent, CloudSendBoundary? Boundary);
public sealed record CloudSendClaimReceipt(bool Claimed, Guid SessionId, Guid OperationId, Guid RequestId, CloudSendTarget Target, string GrantBinding,
    CloudSendWorkerIntent Intent);

// A verified send subscription and current observed M05 destination are both
// necessary. The local UI may register intent but never claim/send; worker
// operations come from the separately verified send subscription.
public sealed class CloudSendGateway(ChatStore store, CloudReadSession reader, CloudSendGrant grant,
    Func<bool> grantStillCurrent, TimeProvider? clock = null)
{
    private readonly object gate = new();
    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private Active? active;
    private readonly Dictionary<Guid,DateTimeOffset> observeAfter = [];
    private static readonly TimeSpan OperationLifetime = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan WakeDelay = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan ObserveDelay = TimeSpan.FromSeconds(30);
    private sealed class Active(Subscription subscription)
    {
        public Subscription Subscription { get; set; } = subscription;
        public Guid Session { get; } = Guid.NewGuid();
        public Dictionary<Guid,Lease> Leases { get; } = [];
    }
    private sealed class Lease(Guid request, Guid readerSession, string phase, DateTimeOffset now, DateTimeOffset? sourceRevision)
    {
        public Guid Id { get; } = Guid.NewGuid();
        public Guid RequestId { get; } = request;
        public Guid ReaderSessionId { get; } = readerSession;
        public string Phase { get; } = phase;
        public DateTimeOffset? ObservedRevision { get; } = sourceRevision;
        public DateTimeOffset Expires { get; } = now.Add(OperationLifetime);
        public DateTimeOffset NextWake { get; set; } = now;
    }

    public CloudSenderRegistration RegisterVerified(Subscription subscription)
    {
        lock(gate)
        {
            var now=time.GetUtcNow();
            if(!grantStillCurrent() || subscription.RefreshBefore<=now)
                throw new UnauthorizedAccessException("Cloud send registration is not authorized.");
            WebhookClient.ValidateSubscription(subscription);
            var previous=Current();
            if(previous is not null)
            {
                if(previous.Subscription.Id!=subscription.Id || previous.Subscription.CallbackUrl!=subscription.CallbackUrl)
                    throw new ConflictException("Cloud send registration is already owned.");
                previous.Subscription=subscription;
            }
            else active=new Active(subscription);
            store.SaveCloudSenderRegistration(grant.RegistrationBinding,subscription);
            return new(subscription.Id,subscription.RefreshBefore,grant.RegistrationBinding,grant.AccountScope);
        }
    }

    public bool RemoveRegistration(string id)
    {
        lock(gate)
        {
            if(Current()?.Subscription.Id!=id) return false;
            store.RemoveCloudSenderRegistration(grant.RegistrationBinding);
            active=null;
            return true;
        }
    }

    public bool Available(Guid readerSession,string threadId)
    {
        lock(gate)
        {
            if(Current() is null) return false;
            return reader.TryResolveCloudSendTarget(readerSession,threadId) is { } target &&
                target.Identity.AccountScope==grant.AccountScope;
        }
    }

    public CloudSendRecord Submit(CloudSendSubmitRequest request)
    {
        lock(gate)
        {
            if(Current() is null) throw new UnauthorizedAccessException("Cloud send registration is not active.");
            return reader.UseObservedCloudSendTarget(request.ReaderSessionId,request.ThreadId,target=>
            {
                if(target.Identity.AccountScope!=grant.AccountScope || Current() is null)
                    throw new UnauthorizedAccessException("Cloud send account mismatch.");
                return store.PrepareCloudSend(new(request.RequestId,target,request.Text,CloudSendOrigin.UserSsp),
                    grant.RegistrationBinding);
            });
        }
    }

    // Metadata-only evidence for a separately owner-authorized PC direct send.
    // This never creates a Preparing/Queued operation and cannot invoke it.
    public CloudSendRecord RecordDotOrigin(Guid request,string conversationId,string kind,string text,
        CloudSendBoundary boundary,CloudSendDelivery delivery,string? acceptedConversationId)
    {
        lock(gate)
        {
            if(Current() is null)throw new UnauthorizedAccessException("Cloud sender registration is not active.");
            return reader.UseObservedCloudDotOriginTarget(grant.AccountScope,conversationId,kind,target=>
            {
                if(Current() is null)throw new UnauthorizedAccessException();
                return store.RecordDotOrigin(new(request,target,text,CloudSendOrigin.DotSent),grant.RegistrationBinding,
                    boundary,delivery,acceptedConversationId);
            });
        }
    }

    public CloudSendRecord[] Status(Guid readerSession,string threadId)
    {
        lock(gate)
        {
            // Visibility still requires the exact currently observed account.
            return reader.UseObservedCloudSendTarget(readerSession,threadId,target=>
            {
                if(!grantStillCurrent() || target.Identity.AccountScope!=grant.AccountScope)
                    throw new UnauthorizedAccessException("Cloud send account mismatch.");
                return store.ListCloudSendRecords(grant.RegistrationBinding,grant.AccountScope,threadId)
                    .Where(r=>r.Intent.Target==target).ToArray();
            });
        }
    }

    // A local receipt is durable even if provider invocation is uncertain. Once
    // its candidate is present in the durable history, omit the local body on
    // future status reads (also when that real message is outside the current page).
    internal CloudSendStatus PresentationStatus(CloudSendRecord row)
    {
        string? text=row.Intent.Origin==CloudSendOrigin.UserSsp &&
            !store.HasCloudLocalInputReplacement(row)?row.Intent.Text:null;
        return new(row.Intent.RequestId,row.Intent.Target.ThreadId,row.Intent.Origin,row.Delivery,
            row.Correlation,row.CandidateUserId,row.CandidateAnswerId,row.CreatedAt,row.StartedAt,text,row.StopReason);
    }

    public CloudSendQueueSummary Summary(Guid readerSession)
    {
        lock(gate)
        {
            if(!grantStillCurrent())throw new UnauthorizedAccessException("Cloud sender grant is not current.");
            return reader.UseObservedCloudSendTargets(readerSession,grant.AccountScope,targets=>
            {
                var rows=store.ListCloudSendRecords(grant.RegistrationBinding,grant.AccountScope)
                    .Where(row=>targets.Contains(row.Intent.Target)).ToArray();
                // Rejected entries are historical; only the latest result of
                // each conversation can contribute an unresolved failure.
                var latest=rows.GroupBy(row=>row.Intent.Target).Select(group=>group
                    .OrderByDescending(row=>row.CreatedAt).ThenByDescending(row=>row.Intent.RequestId).First());
                return new CloudSendQueueSummary(Current() is not null,
                    rows.Count(r=>r.Delivery is CloudSendDelivery.Preparing or CloudSendDelivery.Queued),
                    rows.Count(r=>r.Delivery==CloudSendDelivery.Accepted &&
                        r.Correlation is CloudSendCorrelation.Unknown or CloudSendCorrelation.Candidate),
                    rows.Count(r=>r.Delivery==CloudSendDelivery.Started),
                    rows.Count(r=>r.Delivery==CloudSendDelivery.Unknown),
                    rows.Count(r=>r.Delivery==CloudSendDelivery.Accepted && r.Correlation==CloudSendCorrelation.Ambiguous),
                    latest.Count(r=>r.Delivery is CloudSendDelivery.Rejected or CloudSendDelivery.NotSent));
            });
        }
    }

    private Active? Current()
    {
        if(!grantStillCurrent())
        {
            store.RemoveCloudSenderRegistration(grant.RegistrationBinding);
            active=null;
            return null;
        }
        if(active is not null && active.Subscription.RefreshBefore<=time.GetUtcNow())
        {
            store.RemoveCloudSenderRegistration(grant.RegistrationBinding);
            active=null;
        }
        if(active is null && store.ReadCloudSenderRegistration(grant.RegistrationBinding) is { } saved)
        {
            if(saved.RefreshBefore<=time.GetUtcNow()) store.RemoveCloudSenderRegistration(grant.RegistrationBinding);
            else
            {
                try { WebhookClient.ValidateSubscription(saved); active=new Active(saved); }
                catch(WebhookDeliveryException) { store.RemoveCloudSenderRegistration(grant.RegistrationBinding); }
            }
        }
        return active;
    }
    private static CloudSendWorkerIntent WorkerIntent(CloudSendIntent intent) => new(intent.RequestId,
        intent.Target,intent.Text,intent.Origin==CloudSendOrigin.UserSsp?"userSsp":"dotSent");

    // Only current authoritative reader mappings are eligible for a lease. No
    // restored provisional metadata is a send target. A restarted gateway has
    // no old leases and Started is never eligible for another send claim.
    public (Subscription Subscription,CloudSendWake Wake)? NextWake()
    {
        lock(gate)
        {
            var a=Current();
            if(a is null) return null;
            var now=time.GetUtcNow();
            var observed=reader.CurrentObservedSessionId();
            if(observed is not { } readerSession) return null;
            var records=store.ListCloudSendRecords(grant.RegistrationBinding,grant.AccountScope);
            foreach(var pair in a.Leases.Where(p=>p.Value.Expires<=now ||
                p.Value.ReaderSessionId!=readerSession).ToArray()) a.Leases.Remove(pair.Key);
            foreach(var row in records)
            {
                var target=row.Intent.Target;
                if(reader.TryResolveCloudSendTarget(readerSession,target.ThreadId)!=target ||
                    a.Leases.ContainsKey(row.Intent.RequestId)) continue;
                // A dispatched lease that did not finish is an unknown result,
                // never a new send. Reader lookup remains possible.
                var delivery=row.Delivery;
                if(delivery==CloudSendDelivery.Started)
                    delivery=store.FinishCloudSend(row.Intent.RequestId,target,grant.RegistrationBinding,
                        CloudSendDelivery.Unknown).Delivery;
                var revision=reader.ObservedCloudSendRevision(readerSession,target.ThreadId);
                var phase=delivery switch
                {
                    CloudSendDelivery.Preparing when row.Intent.Origin==CloudSendOrigin.UserSsp=>"prepare",
                    CloudSendDelivery.Queued when row.Intent.Origin==CloudSendOrigin.UserSsp=>"send",
                    CloudSendDelivery.Started or CloudSendDelivery.Unknown or CloudSendDelivery.Accepted
                        when row.Correlation is not (CloudSendCorrelation.Ambiguous or CloudSendCorrelation.AnswerCandidate)=>"observe",
                    CloudSendDelivery.Accepted when row.Correlation==CloudSendCorrelation.AnswerCandidate &&
                        row.ObservedSourceRevision is { } previousRevision && revision is { } currentRevision &&
                        currentRevision>previousRevision &&
                        !records.Any(other=>other.Intent.Target.ThreadId==target.ThreadId &&
                            other.Intent.RequestId!=row.Intent.RequestId && other.CreatedAt>=row.CreatedAt)=>"observe",
                    _=>null
                };
                if(phase is null || (phase=="observe" && observeAfter.GetValueOrDefault(row.Intent.RequestId)>now))
                    continue;
                // Keep operation and wake capacity bounded.
                if(a.Leases.Count>=32) break;
                a.Leases.Add(row.Intent.RequestId,new Lease(row.Intent.RequestId,readerSession,phase,now,revision));
            }
            var next=a.Leases.Values.Where(l=>l.NextWake<=now).OrderBy(l=>l.NextWake).FirstOrDefault();
            if(next is null) return null;
            next.NextWake=now.Add(WakeDelay);
            return (a.Subscription,new(a.Session,next.Id,next.RequestId));
        }
    }

    private (Active Active,Lease Lease,CloudSendRecord Record) Require(Guid session,Guid operation,Guid request)
    {
        var a=Current();
        if(a is null || a.Session!=session || !a.Leases.TryGetValue(request,out var lease) ||
            lease.Id!=operation || lease.Expires<=time.GetUtcNow())
            throw new UnauthorizedAccessException("Cloud send lease does not exist.");
        var row=store.GetCloudSendForGrant(request,grant.RegistrationBinding,grant.AccountScope)
            ?? throw new KeyNotFoundException();
        if(reader.TryResolveCloudSendTarget(lease.ReaderSessionId,row.Intent.Target.ThreadId)!=row.Intent.Target)
            throw new UnauthorizedAccessException("Cloud send destination changed.");
        return(a,lease,row);
    }

    public CloudSendWorkerOperation Pending(Guid session,Guid operation,Guid request)
    {
        lock(gate)
        {
            var (_,lease,row)=Require(session,operation,request);
            return new(session,operation,lease.Phase,grant.RegistrationBinding,WorkerIntent(row.Intent),row.Boundary);
        }
    }
    private void CheckWorker(CloudSendRecord row,CloudSendTarget target,string binding)
    {
        if(binding!=grant.RegistrationBinding || target!=row.Intent.Target)
            throw new UnauthorizedAccessException("Cloud send worker binding mismatch.");
    }

    public void CompleteBoundary(Guid session,Guid operation,Guid request,CloudSendTarget target,string binding,
        CloudSendBoundary? boundary)
    {
        lock(gate)
        {
            var (a,lease,row)=Require(session,operation,request);
            CheckWorker(row,target,binding);
            if(lease.Phase!="prepare") throw new ValidationException("Cloud send phase mismatch.");
            if(boundary is null)
            {
                // Keep the unresolved intent without retrying a busy or
                // incomplete provider in a tight loop.
                lease.NextWake=time.GetUtcNow().Add(ObserveDelay);
                return;
            }
            store.BindCloudSendBoundary(request,target,binding,boundary);
            a.Leases.Remove(request);
        }
    }

    public CloudSendClaimReceipt Claim(Guid session,Guid operation,Guid request,CloudSendTarget target,string binding)
    {
        lock(gate)
        {
            var (_,lease,row)=Require(session,operation,request);
            CheckWorker(row,target,binding);
            if(lease.Phase!="send") throw new ValidationException("Cloud send phase mismatch.");
            var first=reader.UseObservedCloudSendTarget(lease.ReaderSessionId,target.ThreadId,current=>
            {
                if(current!=target || Current() is null) throw new UnauthorizedAccessException();
                return store.TryClaimCloudSend(request,target,binding);
            });
            return new(first,session,operation,request,target,binding,WorkerIntent(row.Intent));
        }
    }
    public CloudSendRecord StopUnclaimed(Guid session,Guid operation,Guid request,CloudSendTarget target,string binding,
        CloudSendWorkerIntent expected,CloudSendStopReason reason)
    {
        lock(gate)
        {
            var (a,lease,row)=Require(session,operation,request);
            CheckWorker(row,target,binding);
            var delivery=lease.Phase switch
            {
                "prepare"=>CloudSendDelivery.Preparing,
                "send"=>CloudSendDelivery.Queued,
                _=>throw new ValidationException("Cloud send cannot stop this phase.")
            };
            if(expected!=WorkerIntent(row.Intent))throw new UnauthorizedAccessException("Cloud send intent changed.");
            var result=reader.UseObservedCloudSendTarget(lease.ReaderSessionId,target.ThreadId,current=>
            {
                if(current!=target || Current() is null)throw new UnauthorizedAccessException();
                return store.StopUnclaimedCloudSend(row.Intent,binding,delivery,reason);
            });
            // Terminal before invocation. An expired/repeated wake cannot
            // acquire this request; no new send/observe lease is generated.
            a.Leases.Remove(request);
            return result;
        }
    }

    public CloudSendRecord Finish(Guid session,Guid operation,Guid request,CloudSendTarget target,string binding,
        CloudSendDelivery delivery,string? acceptedConversationId)
    {
        lock(gate)
        {
            var (a,lease,row)=Require(session,operation,request);
            CheckWorker(row,target,binding);
            if(lease.Phase!="send") throw new ValidationException("Cloud send phase mismatch.");
            var result=store.FinishCloudSend(request,target,binding,delivery,acceptedConversationId);
            a.Leases.Remove(request);
            return result;
        }
    }

    public CloudSendRecord CompleteObservation(Guid session,Guid operation,Guid request,CloudSendTarget target,
        string binding,CloudSendObservation evidence)
    {
        lock(gate)
        {
            var (a,lease,row)=Require(session,operation,request);
            CheckWorker(row,target,binding);
            if(lease.Phase!="observe") throw new ValidationException("Cloud send phase mismatch.");
            var result=store.ObserveCloudSend(request,target,binding,evidence,lease.ObservedRevision);
            a.Leases.Remove(request);
            observeAfter[request]=time.GetUtcNow().Add(ObserveDelay);
            return result;
        }
    }
}
