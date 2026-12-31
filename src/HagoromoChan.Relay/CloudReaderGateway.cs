using HagoromoChan.Contracts;

namespace HagoromoChan.Relay;

public sealed record CloudReaderRegistration(string Id, DateTimeOffset RefreshBefore);
public sealed record CloudReaderWake(Guid SessionId, Guid OperationId);

// An independently verified callback owns this connection. Only the
// authenticated reader routes may call registration/poll/complete.
public sealed class CloudReaderGateway(CloudReadSession coordinator, CloudReaderGrant grant,
    TimeProvider? clock = null, Func<bool>? grantStillCurrent = null, ChatStore? registrationStore = null) : IDisposable
{
    private readonly object gate = new();
    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private Active? active;
    private bool disposed;
    private bool restoreChecked;
    private sealed class Active(Subscription subscription, CloudReaderMailbox mailbox, Guid session)
    {
        public Subscription Subscription { get; set; } = subscription;
        public Guid Session { get; } = session;
        public CloudReaderMailbox Mailbox { get; } = mailbox;
        public Task? Enumeration { get; set; }
        public DateTimeOffset NextScan { get; set; }
        public int ConsecutiveScanFailures { get; set; }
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
                Save(subscription, now, preserveCatalog: true);
                current.Subscription = subscription;
                coordinator.Activity.Authorize(current.Session, grant.AccountScope, subscription.RefreshBefore, grantStillCurrent);
                return new(subscription.Id, subscription.RefreshBefore);
            }
            Save(subscription, now);
            restoreChecked = true;
            Activate(subscription);
            return new(subscription.Id, subscription.RefreshBefore);
        }
    }

    public void Remove(string registrationId)
    {
        lock (gate)
        {
            registrationStore?.RemoveCloudReaderRegistration(registrationId, grant.SharedConnection, grant.RegistrationBinding);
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
            if (applied && outcome.State == "not_authorized") Revoke(s);
            return applied;
        }
    }

    public CloudReaderChunkReceipt StageResult(Guid session, Guid operation,
        int total, string sha256, int offset, byte[] bytes)
    {
        lock (gate)
            return Require(session).Mailbox.StageResult(operation, total, sha256, offset, bytes);
    }

    public (Subscription Subscription, CloudReaderWake Wake)? NextWake()
    {
        lock (gate)
        {
            var now = time.GetUtcNow();
            Expire(now);
            Restore(now);
            if (active is not { } s) return null;
            if (s.Enumeration is { IsCompleted: true } completed)
            {
                // Do not leave an unobserved task exception or spin after a
                // failed provider call. Only the coordinator reports coverage.
                _ = completed.Exception;
                s.Enumeration = null;
                // Continue a successful bounded enumeration without treating
                // it as a failure. Use a bounded increasing backoff after
                // actual failures; a one-off expiry need not hide the list
                // for another ten minutes. Normal recent checks stay at 5m.
                var status = coordinator.View();
                var failed = status.CatalogReadFailed || completed.IsFaulted || completed.IsCanceled;
                s.ConsecutiveScanFailures = failed
                    ? Math.Min(5, s.ConsecutiveScanFailures + 1) : 0;
                s.NextScan = now + ScanDelay(status with { CatalogReadFailed = failed }, s.ConsecutiveScanFailures);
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

    public static TimeSpan ScanDelay(CloudReadView status, int consecutiveFailures)
    {
        if (status.CatalogReadFailed || status.RecentScanState == "failed")
            return TimeSpan.FromMinutes(Math.Min(10, 1 << Math.Clamp(consecutiveFailures - 1, 0, 4)));
        if (status.RecentScanState == "full_rescan_requested" || !status.CatalogComplete)
            return TimeSpan.Zero;
        return TimeSpan.FromMinutes(5);
    }

    public void WakeFailed(CloudReaderWake wake, bool retryable, bool callbackExpired = false)
    {
        lock (gate)
        {
            if (active is not { } s || s.Session != wake.SessionId ||
                !s.Delivered.TryGetValue(wake.OperationId, out var receipt)) return;
            if (callbackExpired) { Revoke(s); return; }
            if (retryable && receipt.Attempts < 3)
                s.Delivered[wake.OperationId] = (receipt.Attempts, time.GetUtcNow().AddSeconds(1 << receipt.Attempts));
        }
    }

    private void Save(Subscription subscription, DateTimeOffset now, bool preserveCatalog = false) =>
        registrationStore?.SaveCloudReaderRegistration(new(grant.RegistrationBinding, grant.SharedConnection, subscription), now, preserveCatalog);

    private void Activate(Subscription subscription, bool restoreCatalog = false)
    {
        var mailbox = new CloudReaderMailbox("chatgpt", grant.AccountScope, time);
        var cacheKey = registrationStore is null ? null :
            new CloudCatalogRegistration(grant.RegistrationBinding, grant.SharedConnection, subscription.Id);
        var session = coordinator.AttachAuthorizedReader(mailbox, cacheKey, restoreCatalog);
        var next = new Active(subscription, mailbox, session);
        active = next;
        coordinator.Activity.Authorize(session, grant.AccountScope, subscription.RefreshBefore, grantStillCurrent);
        StartScan(next);
    }

    private void Restore(DateTimeOffset now)
    {
        if (restoreChecked) return;
        restoreChecked = true;
        if (active is not null || grantStillCurrent?.Invoke() == false ||
            registrationStore?.GetCloudReaderRegistration() is not { } saved ||
            saved.Binding != grant.RegistrationBinding || saved.Shared != grant.SharedConnection ||
            saved.Subscription.RefreshBefore <= now) return;
        // This exact callback/secret was verified before durable registration.
        // Restart does not extend its TTL or carry authorization across grants.
        // Start a new reader session and prove scope/coverage again from catalog.
        try { WebhookClient.ValidateSubscription(saved.Subscription); }
        catch (WebhookDeliveryException) { return; }
        catch (ValidationException) { return; }
        Activate(saved.Subscription, restoreCatalog: true);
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
        if (active is { } s && (s.Subscription.RefreshBefore <= now || grantStillCurrent?.Invoke() == false)) Revoke(s);
    }

    private void Revoke(Active s)
    {
        // Keep ordinary shutdown distinct from expiry, explicit removal or
        // provider authorization denial. No revoked session may auto-restore.
        try { registrationStore?.RemoveCloudReaderRegistration(s.Subscription.Id, grant.SharedConnection, grant.RegistrationBinding); }
        finally { Close(); }
    }

    private void Close()
    {
        if (active is not { } old) return;
        active = null;
        coordinator.Activity.Revoke(old.Session);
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
