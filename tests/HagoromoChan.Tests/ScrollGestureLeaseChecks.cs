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
        // Body ownership seals both discrete neighbors and stage changes,
        // while the caller can still move the same body in either direction.
        journey.ConsumeBody();
        Require(!journey.AllowsCardTransition(true) && !journey.AllowsStage(true) &&
            journey.AllowsCardTransition(false) && journey.AllowsStage(false),
            "Body endpoint cannot leak into a neighboring card on the history surface; explicit routes retain their contract.");
        Require(journey.Observe(new(747, null)) && !journey.AllowsCardTransition(true), "249ms continuation retains body boundary.");
        Require(!journey.Observe(new(997, null)) && journey.AllowsCardTransition(true) && journey.AllowsStage(true),
            "A new endpoint-directed gesture can choose the next discrete route.");
        journey.ConsumeHistory();
        Require(journey.AllowsCardTransition(true) && !journey.AllowsStage(true), "Normal multi-card movement still crosses cards, but not stages.");
        Require(!HistoryScrollPosition.From(true, 100, 100, 0).Visible, "Actual text fits: no bar.");
        Require(!HistoryScrollPosition.From(false, 10000, 100, 0).Visible, "Unpresented/contiguous archive entries are not a scroll range.");
        Require(!HistoryScrollPosition.From(true, 100, 0, 0).Visible, "No real viewport: no bar.");
        Require(!HistoryScrollPosition.From(true, double.PositiveInfinity, 100, 0).Visible, "Unknown extent cannot declare a range.");
        foreach (var (offset, expected) in new[] { (-5.0, 0.0), (0.0, 0.0), (20.0, 20.0), (40.0, 40.0), (80.0, 80.0), (100.0, 80.0) })
        {
            var position = HistoryScrollPosition.From(true, 100, 20, offset);
            Require(position.Visible && position.Maximum == 80 && position.Viewport == 20 && position.Value == expected &&
                position.Viewport / (position.Maximum + position.Viewport) == .2,
                "Actual native extent/viewport/offset drives range and thumb ratio, not loaded row ordinal.");
        }
    }
}
