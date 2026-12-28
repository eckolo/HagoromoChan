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
    public static void HistoryBoundaryAndPosition()
    {
        var journey = new HistoryWheelJourney();
        Require(!journey.Observe(new(1000, 1)) && journey.AllowsStage(true), "Fresh real gesture.");
        journey.ConsumeHistory();
        Require(journey.Observe(new(1249, 1)) && !journey.AllowsStage(true), "Continuation at last moment cannot switch stage.");
        Require(journey.Observe(new(1498, 1)) && !journey.AllowsStage(true), "Rolling lease, including delayed callbacks.");
        Require(!journey.Observe(new(1748, 2)) && journey.AllowsStage(true), "New physical generation can switch.");
        journey.ChangeStage();
        Require(!journey.AllowsStage(true) && journey.AllowsStage(false), "History route only one stage; explicit non-history reverse unchanged.");
        Require(journey.Observe(new(1750, 2)) && !journey.AllowsStage(true), "Direction is not a new lease.");
        Require(!journey.Observe(new(1751, 3)) && journey.AllowsStage(true), "Explicit cancellation/new ownership starts a new intent.");
        journey.Reset();
        journey.Observe(new(0, null));
        journey.ConsumeHistory();
        Require(journey.Observe(new(249, null)) && !journey.AllowsStage(true), "Local fallback uses 250ms too.");
        Require(!journey.Observe(new(499, null)) && journey.AllowsStage(true), "Exact quiet boundary.");
        journey.ConsumeHistory();
        Require(!journey.Observe(new(498, null)) && journey.AllowsStage(true), "Clock reversal does not retain old fallback.");
        Require(!HistoryScrollPosition.From(2, 0, 1, 0, 0, 0, 0).Visible, "All short rows visible: no bar.");
        var first = HistoryScrollPosition.From(4, 0, 1, 0, 0, 0, 0);
        var middle = HistoryScrollPosition.From(4, 1, 2, 1, 0, 0, 0);
        var last = HistoryScrollPosition.From(4, 2, 3, 2, 0, 0, 0);
        Require(first.Visible && first.Value == 0 && middle.Value > first.Value && last.Value == 4, "Actual offered range projects loaded order.");
        foreach (var offset in new[] { 0.0, 20.0, 40.0, 80.0 })
        {
            var position = HistoryScrollPosition.From(1, 0, 0, 0, offset, 80, 20);
            var target = HistoryScrollPosition.Target(1, position.Value);
            Require(position.Visible && target.Row == 0 && Math.Abs(target.Fraction - offset / 80) < .001,
                "Sole long body projected to its actual fraction and recovered.");
        }
        Require(HistoryScrollPosition.Target(4, 4) == (3, 1.0) &&
            HistoryScrollPosition.Target(4, 1.25) == (1, .25), "Endpoint and interior map to loaded row.");
        Require(!HistoryScrollPosition.From(3, -1, 1, 0, 0, 0, 0).Visible, "Unlaid out view cannot claim position.");
    }
}
