namespace HagoromoChan.Desktop;

// Eligibility is always established by the existing event/state, asset,
// timing and priority gates. This plan describes the selected responsibility,
// not a new ability to start a mandatory animation or a model's authority.
internal enum ContextualAdmissionKind
{
    RequiredEvent, ObservedReader, DirectedLook, AwaitingReply,
    NormalIdle, UnreadIdle, Suppressed
}

internal readonly record struct ContextualAdmissionPlan(ContextualAdmissionKind Kind, ReactionPose Background)
{
    public bool AllowsOptional => Kind is ContextualAdmissionKind.NormalIdle or ContextualAdmissionKind.UnreadIdle;

    public static ContextualAdmissionPlan Resolve(ReactionPose demand, bool required, bool confirmedReaderEligible, bool optionalAllowed)
    {
        if (required) return new(ContextualAdmissionKind.RequiredEvent, demand);
        if (confirmedReaderEligible) return new(ContextualAdmissionKind.ObservedReader, demand);
        return new(demand switch
        {
            ReactionPose.Look => ContextualAdmissionKind.DirectedLook,
            ReactionPose.Thinking => ContextualAdmissionKind.AwaitingReply,
            ReactionPose.Idle when optionalAllowed => ContextualAdmissionKind.NormalIdle,
            ReactionPose.Unread when optionalAllowed => ContextualAdmissionKind.UnreadIdle,
            _ => ContextualAdmissionKind.Suppressed
        }, demand);
    }
}

internal enum ContextualMotionFamily { Blink, Glance, Breeze, Tilt }
internal enum ContextualLocalSelectionMode { Legacy, HistoryRelative, HistoryRelativeModerated, ExpandedLegacy, HistoryRelativeExpanded }

internal readonly record struct ContextualWeightPlan(IReadOnlyList<int> MotionSlots, int StillSlots)
{
    public int TotalSlots => StillSlots + MotionSlots.Sum();
}

// A local, deterministic distribution over the already admitted ordinary
// candidates. Family evidence can alter relative motion weights only. The
// original still probability and total motion probability are conserved for
// every eligible mask. No global time/position/event state is mutated.
internal static class ContextualRelativeWeights
{
    internal const int Scale = 4096;

    internal static ContextualWeightPlan Build(IReadOnlyList<IdleReactionSelection.Candidate> eligible,
        ContextualLocalSelectionMode mode, IReadOnlyList<ContextualRecentAction> history)
    {
        var roster = MotionIdleCatalog.ForMode(mode);
        if (eligible.Count > roster.Count ||
            eligible.Distinct().Count() != eligible.Count ||
            eligible.Any(c => !roster.Contains(c)))
            return new(Array.AsReadOnly(new int[eligible.Count]), MotionIdleCatalog.StillWeight);
        var baseline = eligible.Select(c => c.Weight).ToArray();
        var extra = MotionIdleCatalog.IsExpanded(mode) && eligible.Any(c => !MotionIdleCatalog.Normal.Contains(c));
        // Reuse the ordinary eligible motion mass when adding an optional
        // tilt. An all-new-only asset set is eligible on its own; this avoids
        // suppressing an available extra when original assets are missing.
        var originalMass = eligible.Where(c => MotionIdleCatalog.Normal.Contains(c)).Sum(c => c.Weight);
        var targetMass = extra && originalMass > 0 ? originalMass : baseline.Sum();
        ContextualWeightPlan Legacy() => new(Array.AsReadOnly(baseline), MotionIdleCatalog.StillWeight);
        bool ranked = mode is ContextualLocalSelectionMode.HistoryRelative or ContextualLocalSelectionMode.HistoryRelativeModerated
            or ContextualLocalSelectionMode.HistoryRelativeExpanded;
        var validHistory = ranked && eligible.Count >= 2 && ContextualActionHistory.ValidSnapshot(history);
        var repetition = validHistory ? eligible.Select(c => history.Where(h => MotionIdleCatalog.FamilyOf(h.Trigger) == c.Family)
            .Sum(h => h.Age switch
            {
                ContextualActionAge.WithinTenSeconds => 3,
                ContextualActionAge.WithinThirtySeconds => 2,
                _ => 1
            })).ToArray() : new int[eligible.Count];
        var distinguishes = validHistory && repetition.Distinct().Count() > 1;
        if (!extra && !distinguishes) return Legacy();

        var adjusted = eligible.Select((c,i) => distinguishes ? (2m * c.Weight) / (2 + repetition[i]) : c.Weight).ToArray();
        var motionMass = checked(targetMass * Scale);
        var sum = adjusted.Sum();
        var ideal = adjusted.Select((w,i) =>
        {
            var rankedSlots = w * motionMass / sum;
            return mode == ContextualLocalSelectionMode.HistoryRelativeModerated
                ? (rankedSlots + baseline[i] * Scale) / 2m : rankedSlots;
        }).ToArray();
        var integer = ideal.Select(w => (int)decimal.Floor(w)).ToArray();
        // Largest remainder, deterministic stable catalogue order for ties.
        // With max 8 observations, penalty <=24 and the tiny catalogue, every
        // playable candidate retains at least one slot. Fail closed to legacy
        // on a violated assumption rather than dropping a candidate.
        var remainder = motionMass - integer.Sum();
        if (remainder < 0 || remainder > integer.Length || integer.Any(x => x < 1))
            return extra ? new(Array.AsReadOnly(new int[eligible.Count]), MotionIdleCatalog.StillWeight) : Legacy();
        foreach(var i in Enumerable.Range(0,integer.Length)
            .OrderByDescending(i=>ideal[i]-integer[i]).ThenBy(i=>i).Take(remainder))
            integer[i]++;
        return new(Array.AsReadOnly(integer), MotionIdleCatalog.StillWeight * Scale);
    }
}
