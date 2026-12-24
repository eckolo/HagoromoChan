using HagoromoChan.Contracts;

namespace HagoromoChan.Relay;

public sealed record CloudReaderRegistration(string Id, DateTimeOffset RefreshBefore);
public sealed record CloudReaderWake(Guid SessionId, Guid OperationId);

// An independently verified callback owns this connection. Only the
// dedicated authenticated MCP endpoint may call registration/poll/complete.
public sealed class CloudReaderGateway(CloudReadSession coordinator, CloudReaderGrant grant,
    TimeProvider? clock = null, Func<bool>? grantStillCurrent = null) : IDisposable
{
    private readonly object gate = new();
    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private Active? active;
    private bool disposed;
    private sealed class Active(Subscription subscription, CloudReaderMailbox mailbox, Guid session)
    {
        public Subscription Subscription { get; set; } = subscription;
        public Guid Session { get; } = session;
        public CloudReaderMailbox Mailbox { get; } = mailbox;
        public Task? Enumeration { get; set; }
        public DateTimeOffset NextScan { get; set; }
        public Dictionary<Guid, (int Attempts, DateTimeOffset After)> Delivered { get; } = [];
    }

    // Called only after WebhookClient verified the callback with a signed
    // challenge. Replacing a still-active callback is not allowed.
    public CloudReaderRegistration RegisterVerified(Subscription subscription)
    {
        lock (gate)
        {
            if (disposed) throw new ObjectDisposedException(nameof(CloudReaderGateway));
            var now = time.GetUtcNow();
            Expire(now);
            if (grantStillCurrent?.Invoke() == false) throw new UnauthorizedAccessException("Reader grant was revoked.");
            if (subscription.RefreshBefore <= now)
                throw new ValidationException("Reader subscription expired.");
            if (active is { } current)
            {
                if (current.Subscription.Id != subscription.Id ||
                    current.Subscription.CallbackUrl != subscription.CallbackUrl)
                    throw new ConflictException("An independent reader is already registered.");
                current.Subscription = subscription;
                return new(subscription.Id, subscription.RefreshBefore);
            }
            var mailbox = new CloudReaderMailbox("chatgpt", grant.AccountScope, time);
            var session = coordinator.AttachAuthorizedReader(mailbox);
            var next = new Active(subscription, mailbox, session);
            active = next;
            StartScan(next);
            return new(subscription.Id, subscription.RefreshBefore);
        }
    }

    public void Remove(string registrationId)
    {
        lock (gate)
        {
            if (active?.Subscription.Id == registrationId) Close();
        }
    }

    public CloudReaderOperation? Pending(Guid session, Guid operation)
    {
        lock (gate)
        {
            var s = Require(session);
            return s.Mailbox.PendingOperations().SingleOrDefault(p => p.RequestId == operation);
        }
    }

    public bool Complete(Guid session, CloudReaderOutcome outcome)
    {
        lock (gate)
        {
            var s = Require(session);
            var applied = s.Mailbox.Complete(outcome);
            if (applied && outcome.State == "not_authorized") Close();
            return applied;
        }
    }

    public (Subscription Subscription, CloudReaderWake Wake)? NextWake()
    {
        lock (gate)
        {
            var now = time.GetUtcNow();
            Expire(now);
            if (active is not { } s) return null;
            if (s.Enumeration is { IsCompleted: true } completed)
            {
                // Do not leave an unobserved task exception or spin after a
                // failed provider call. Only the coordinator reports coverage.
                _ = completed.Exception;
                s.Enumeration = null;
                // Failed initial coverage retries with backoff. Once active,
                // only a bounded recent update-window operation is scheduled.
                var status = coordinator.View();
                s.NextScan = now.AddMinutes(status.CatalogComplete && status.RecentScanState != "failed" ? 5 : 10);
            }
            if (s.Enumeration is null && now >= s.NextScan) StartScan(s);
            var pending = s.Mailbox.PendingOperations();
            var live = pending.Select(p => p.RequestId).ToHashSet();
            foreach (var id in s.Delivered.Keys.Where(id => !live.Contains(id)).ToArray()) s.Delivered.Remove(id);
            var request = pending.FirstOrDefault(p =>
                !s.Delivered.TryGetValue(p.RequestId, out var receipt) || receipt.After <= now);
            if (request is null) return null;
            // Claim before external delivery. Only the same operation/event
            // ID may be retried. A completed/expired session is never retargeted.
            var attempts = s.Delivered.GetValueOrDefault(request.RequestId).Attempts + 1;
            s.Delivered[request.RequestId] = (attempts, DateTimeOffset.MaxValue);
            return (s.Subscription, new(s.Session, request.RequestId));
        }
    }

    public void WakeFailed(CloudReaderWake wake, bool retryable)
    {
        lock (gate)
        {
            if (active is not { } s || s.Session != wake.SessionId ||
                !s.Delivered.TryGetValue(wake.OperationId, out var receipt)) return;
            if (retryable && receipt.Attempts < 3)
                s.Delivered[wake.OperationId] = (receipt.Attempts, time.GetUtcNow().AddSeconds(1 << receipt.Attempts));
        }
    }

    private void StartScan(Active s)
    {
        s.NextScan = DateTimeOffset.MaxValue;
        s.Enumeration = ScanAsync(s.Session, coordinator.View().CatalogComplete);
    }

    private async Task ScanAsync(Guid session, bool recent)
    {
        if (recent) await coordinator.RefreshRecentAsync(session, CancellationToken.None);
        else await coordinator.EnumerateAsync(session, CancellationToken.None);
        await coordinator.RefreshPendingHistoryAsync(session, CancellationToken.None);
    }

    private Active Require(Guid session)
    {
        Expire(time.GetUtcNow());
        return active is { } s && s.Session == session ? s :
            throw new UnauthorizedAccessException("Reader session is not active.");
    }

    private void Expire(DateTimeOffset now)
    {
        if (active is { } s && (s.Subscription.RefreshBefore <= now || grantStillCurrent?.Invoke() == false)) Close();
    }

    private void Close()
    {
        if (active is not { } old) return;
        active = null;
        coordinator.Detach(old.Session);
        old.Mailbox.Dispose();
    }

    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            Close();
        }
    }
}
