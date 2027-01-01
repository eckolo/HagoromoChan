namespace HagoromoChan.Desktop;

// Meaning-level state and registered candidate identities only. No conversation
// text, thread/window IDs, artwork, raw input or authority to execute a motion.
internal enum ContextualSelectionContext { NormalIdle, UnreadIdle }
// DirectChoice remains a controlled comparison mode. RankOnly cannot turn a
// local no-action into a gesture, suppress an admitted gesture, or query a
// provider to make a decision which has only one eligible motion.
internal enum ContextualInferencePurpose { DirectChoice, RankOnly }
internal enum ContextualActionAge { WithinTenSeconds, WithinThirtySeconds, WithinNinetySeconds }
internal readonly record struct ContextualRecentAction(MotionTriggerId Trigger, ContextualActionAge Age);

// In-memory history of actual started playbacks, not of offers or requested
// events. No conversation IDs, exact wall-clock times, contents, or target coordinates
// leave the local selector. Ages are evaluated at the selection opportunity.
internal sealed class ContextualActionHistory
{
    internal const int Capacity = 8;
    internal const long RetentionMs = 90000;
    private readonly List<(MotionTriggerId Trigger, long At)> _started = [];

    internal static bool IsMeaningful(MotionTriggerId id) =>
        Enum.IsDefined(id) && id is not (MotionTriggerId.RestFallback or MotionTriggerId.IdleBackground);

    public void Started(MotionTriggerId trigger, long now)
    {
        if (!IsMeaningful(trigger) || now < 0) return;
        if (_started.Count > 0 && now < _started[^1].At) { Clear(); return; }
        if (_started.Count > 0 && _started[^1] == (trigger, now)) return;
        Prune(now);
        _started.Add((trigger, now));
        if (_started.Count > Capacity) _started.RemoveAt(0);
    }

    public IReadOnlyList<ContextualRecentAction> Snapshot(long now)
    {
        if (now < 0 || (_started.Count > 0 && now < _started[^1].At)) { Clear(); return []; }
        Prune(now);
        return Array.AsReadOnly(_started.AsEnumerable().Reverse().Select(item =>
            new ContextualRecentAction(item.Trigger, (now - item.At) switch
            {
                < 10000 => ContextualActionAge.WithinTenSeconds,
                < 30000 => ContextualActionAge.WithinThirtySeconds,
                _ => ContextualActionAge.WithinNinetySeconds
            })).ToArray());
    }

    private void Prune(long now) => _started.RemoveAll(item => now - item.At >= RetentionMs);
    public void Clear() => _started.Clear();

    internal static bool ValidSnapshot(IReadOnlyList<ContextualRecentAction> history)
    {
        if (history.Count > Capacity) return false;
        ContextualActionAge last = ContextualActionAge.WithinTenSeconds;
        foreach (var item in history)
        {
            if (!IsMeaningful(item.Trigger) || !Enum.IsDefined(item.Age) || (int)item.Age < (int)last) return false;
            last = item.Age;
        }
        return true;
    }
}
internal readonly record struct ContextualInferenceSnapshot(long RequestId, long Version,
    long Deadline, ContextualSelectionContext Context, ContextualFeature Features, IReadOnlyList<MotionTriggerId?> Candidates,
    IReadOnlyList<ContextualRecentAction> RecentActions, ContextualInferencePurpose Purpose = ContextualInferencePurpose.DirectChoice);
internal readonly record struct ContextualInferenceDecision(long RequestId, long Version, MotionTriggerId? Choice);
internal interface IContextualInference
{
    ValueTask<ContextualInferenceDecision> InferAsync(ContextualInferenceSnapshot snapshot, CancellationToken cancellationToken);
}

// null is an explicit eligible "do nothing", not an unresolved asynchronous
// request. The caller supplies a deterministic baseline and gates eligibility.
internal readonly record struct ContextualSelectionResult(bool Resolved, MotionTriggerId? Choice);
internal sealed class ContextualInferenceBoundary(IContextualInference? alternative = null, int budgetMs = ContextualInferenceBoundary.DefaultBudgetMs,
    ContextualInferencePurpose purpose = ContextualInferencePurpose.DirectChoice)
{
    internal const int DefaultBudgetMs = 100, MaximumBudgetMs = 2000;
    private readonly int _budget = budgetMs is >= 1 and <= MaximumBudgetMs ? budgetMs :
        throw new ArgumentOutOfRangeException(nameof(budgetMs));
    private readonly ContextualInferencePurpose _purpose = Enum.IsDefined(purpose) ? purpose :
        throw new ArgumentOutOfRangeException(nameof(purpose));
    private Task<ContextualInferenceDecision>? _flight;
    private CancellationTokenSource? _cancellation;
    private Task? _cancelling;
    private ContextualInferenceSnapshot? _snapshot;
    private long _validUntil;
    private MotionTriggerId? _fallback;
    private long _requestId;
    private bool _resolved;
    private MotionTriggerId? _choice;
    internal bool HasCompletedInference => _flight?.IsCompleted == true;

    public ContextualSelectionResult Select(long now, long version, long validUntil,
        ContextualSelectionContext context, MotionTriggerId? fallback, IReadOnlyList<MotionTriggerId?> candidates,
        ContextualFeature features = ContextualFeature.None, IReadOnlyList<ContextualRecentAction>? recentActions = null)
    {
        recentActions ??= [];
        // Candidate set is bounded and closed. Direct-choice comparisons
        // explicitly offer no-action; rank-only offers playable alternatives
        // only, after the local policy has selected a non-null motion. Nothing
        // reaches an adapter when the evidence or candidate identities are invalid.
        if (now < 0 || version < 0 || validUntil <= now || !Enum.IsDefined(context) ||
            (features & ~(ContextualFeature.RapidVisibleHistory | ContextualFeature.MultipleConfirmedReplies)) != 0 ||
            candidates.Count is < 1 or > 32 || !candidates.Contains(fallback) ||
            (_purpose == ContextualInferencePurpose.DirectChoice ? !candidates.Contains(null) :
                !fallback.HasValue || candidates.Contains(null)) ||
            candidates.Distinct().Count() != candidates.Count ||
            candidates.Any(c => c.HasValue && !Enum.IsDefined(c.Value)) || !ContextualActionHistory.ValidSnapshot(recentActions))
        { Discard(); return new(true, null); }

        if (alternative is null || _purpose == ContextualInferencePurpose.RankOnly && candidates.Count == 1)
        { Discard(); return new(true, fallback); }
        if (_snapshot is not { } previous || previous.Version != version ||
            previous.Context != context || previous.Features != features || _validUntil != validUntil || _fallback != fallback ||
            !previous.Candidates.SequenceEqual(candidates) || !previous.RecentActions.SequenceEqual(recentActions))
        {
            Discard();
            // A provider that ignores cancellation cannot create a queue or
            // influence a newer observation. Preserve the eligible baseline.
            if (_flight is not null) return new(true, fallback);
            var deadline = now + Math.Min((long)_budget, validUntil - now);
            var snapshot = new ContextualInferenceSnapshot(++_requestId, version, deadline, context, features,
                Array.AsReadOnly(candidates.ToArray()), Array.AsReadOnly(recentActions.ToArray()), _purpose);
            _snapshot = snapshot;
            _validUntil = validUntil;
            _fallback = fallback;
            _cancellation = new();
            var token = _cancellation.Token;
            _flight = Task.Run(async () =>
            {
                token.ThrowIfCancellationRequested();
                return await alternative.InferAsync(snapshot, token).ConfigureAwait(false);
            });
            return default;
        }

        if (!_resolved)
        {
            if (now >= previous.Deadline)
            {
                _choice = fallback;
                _resolved = true;
                CancelPending();
                ObserveCompleted();
            }
            else if (_flight is { IsCompleted: true } completed)
            {
                _choice = fallback;
                if (completed.IsCompletedSuccessfully)
                {
                    var decision = completed.Result;
                    if (decision.RequestId == previous.RequestId && decision.Version == version &&
                        candidates.Contains(decision.Choice))
                        _choice = decision.Choice;
                }
                _resolved = true;
                ObserveCompleted();
            }
            else return default;
        }
        return new(true, _choice);
    }

    public void Discard()
    {
        _snapshot = null;
        _resolved = false;
        CancelPending();
        ObserveCompleted();
    }

    private void CancelPending()
    {
        if (_flight is { IsCompleted: false } && _cancellation is not null && _cancelling is null)
            _cancelling = _cancellation.CancelAsync();
    }

    private void ObserveCompleted()
    {
        if (_flight is not { IsCompleted: true } completed || _cancelling is { IsCompleted: false }) return;
        _ = completed.Exception;
        _ = _cancelling?.Exception;
        _cancellation?.Dispose();
        _flight = null;
        _cancellation = null;
        _cancelling = null;
    }
}
