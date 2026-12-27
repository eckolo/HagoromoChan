using HagoromoChan.Desktop;

internal static class ScrollGestureLeaseChecks
{
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    public static void BoundedOwnership()
    {
        var lease = new ScrollGestureLease();
        Require(!lease.TryContinue(10, true, out _, out _), "No SSP origin cannot claim input.");
        var first = lease.Begin(ScrollGestureTarget.History, 1000);
        Require(lease.TryContinue(1249, true, out var route, out var generation) &&
            route == ScrollGestureTarget.History && generation == first,
            "A continuation retains the originating route; there is no current-hover input.");
        Require(lease.TryContinue(1498, true, out route, out generation) && route == ScrollGestureTarget.History && generation == first,
            "A real continuation renews the rolling timeout without changing the owner.");
        Require(!lease.TryContinue(1748, true, out _, out _) && !lease.Active && !lease.IsCurrent(first),
            "At the exact quiet boundary input is no longer captured.");
        var second = lease.Begin(ScrollGestureTarget.DraftAttachments, 2000);
        Require(second != first && !lease.IsCurrent(first) && lease.IsCurrent(second),
            "A new legitimate surface starts a separate dispatch generation.");
        Require(!lease.TryContinue(2050, false, out _, out _) && !lease.IsCurrent(second),
            "A blocked surface or different foreground must fail open.");
        var third = lease.Begin(ScrollGestureTarget.Mascot, 2200);
        lease.Cancel();
        Require(!lease.IsCurrent(third) && !lease.TryContinue(2201, true, out _, out _),
            "An explicit click/retreat cancels queued dispatch and subsequent ownership.");
        var fourth = lease.Begin(ScrollGestureTarget.Navigation, 2300);
        Require(!lease.Expire(2549) && lease.IsCurrent(fourth) && lease.Expire(2550) && !lease.IsCurrent(fourth),
            "A timer cannot extend ownership; it expires even with no new messages.");
        lease.Begin(ScrollGestureTarget.Composer, 3000);
        Require(!lease.TryContinue(2999, true, out _, out _), "A clock discontinuity fails open.");
    }
}
