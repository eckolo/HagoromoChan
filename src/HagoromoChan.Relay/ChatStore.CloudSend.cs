using System.Text.Json;
using HagoromoChan.Contracts;
using Microsoft.Data.Sqlite;

namespace HagoromoChan.Relay;

// Internal persistence seam. A future gateway must supply a current, independently
// authorized send binding and provider boundary; neither comes from UI/wake data.
// Do not expose this seam as a general-purpose MCP command.
public sealed partial class ChatStore
{
    private void InitializeCloudSendLedger()
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS cloud_send_ledger (
                request_id TEXT PRIMARY KEY NOT NULL,
                thread_id TEXT NOT NULL REFERENCES cloud_conversations(thread_id),
                record_json TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS cloud_send_thread ON cloud_send_ledger(thread_id);
            CREATE TABLE IF NOT EXISTS cloud_send_registration (
                binding TEXT PRIMARY KEY NOT NULL,
                subscription_json TEXT NOT NULL
            );
            """;
        cmd.ExecuteNonQuery();
    }

    public void SaveCloudSenderRegistration(string binding, Subscription registration)
    {
        lock (gate)
        {
            ThrowIfDisposed();
            using var cmd=connection.CreateCommand();
            // Only one separate sender registration; replacing a grant cannot
            // resurrect a registration from a different account.
            using var tx=connection.BeginTransaction();
            cmd.Transaction=tx;
            cmd.CommandText="DELETE FROM cloud_send_registration";
            cmd.ExecuteNonQuery();
            cmd.CommandText="INSERT INTO cloud_send_registration(binding,subscription_json) VALUES($binding,$json)";
            cmd.Parameters.AddWithValue("$binding",binding);
            cmd.Parameters.AddWithValue("$json",JsonSerializer.Serialize(registration));
            cmd.ExecuteNonQuery();
            tx.Commit();
        }
    }

    public Subscription? ReadCloudSenderRegistration(string binding)
    {
        lock (gate)
        {
            ThrowIfDisposed();
            using var cmd=connection.CreateCommand();
            cmd.CommandText="SELECT subscription_json FROM cloud_send_registration WHERE binding=$binding";
            cmd.Parameters.AddWithValue("$binding",binding);
            return cmd.ExecuteScalar() is string value ? JsonSerializer.Deserialize<Subscription>(value) : null;
        }
    }

    public void RemoveCloudSenderRegistration(string binding)
    {
        lock (gate)
        {
            ThrowIfDisposed();
            using var cmd=connection.CreateCommand();
            cmd.CommandText="DELETE FROM cloud_send_registration WHERE binding=$binding";
            cmd.Parameters.AddWithValue("$binding",binding);
            cmd.ExecuteNonQuery();
        }
    }

    private static void ValidateCloudSendKey(string? id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 512 ||
            id != id.Trim() || id.Any(char.IsControl))
            throw new ValidationException("Invalid cloud send identifier.");
    }

    private static void ValidateCloudSendBoundary(CloudSendBoundary boundary)
    {
        ArgumentNullException.ThrowIfNull(boundary);
        if (boundary.KnownTurnIds is null || boundary.KnownUserIds is null ||
            boundary.KnownTurnIds.Length > 512 || boundary.KnownUserIds.Length > 512 ||
            boundary.KnownTurnIds.Distinct(StringComparer.Ordinal).Count() != boundary.KnownTurnIds.Length ||
            boundary.KnownUserIds.Distinct(StringComparer.Ordinal).Count() != boundary.KnownUserIds.Length ||
            (boundary.VerifiedEmpty
                ? boundary.LatestTurnId is not null || boundary.KnownTurnIds.Length != 0 || boundary.KnownUserIds.Length != 0
                : boundary.LatestTurnId is null || !boundary.KnownTurnIds.Contains(boundary.LatestTurnId, StringComparer.Ordinal)))
            throw new ValidationException("Unverified cloud send boundary.");
        foreach (var key in boundary.KnownTurnIds.Concat(boundary.KnownUserIds)) ValidateCloudSendKey(key);
    }

    private void ValidateCloudSendTarget(CloudSendTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        ValidateCloudIdentity(target.Identity);
        ValidateCloudSendKey(target.ThreadId);
        if (target.Kind is not ("chat" or "work") ||
            !ListCloudConversations(target.Identity.Provider, target.Identity.AccountScope)
                .Any(t => t.ThreadId == target.ThreadId && t.Metadata.Identity == target.Identity &&
                    t.Metadata.Kind == target.Kind))
            throw new ValidationException("Cloud send destination is not the exact catalog binding.");
    }

    private static bool SameCloudSendBoundary(CloudSendBoundary a, CloudSendBoundary b) =>
        a.LatestTurnId == b.LatestTurnId && a.VerifiedEmpty == b.VerifiedEmpty &&
        a.KnownTurnIds.SequenceEqual(b.KnownTurnIds, StringComparer.Ordinal) &&
        a.KnownUserIds.SequenceEqual(b.KnownUserIds, StringComparer.Ordinal);

    private static CloudSendRecord DecodeCloudSend(string json) =>
        JsonSerializer.Deserialize<CloudSendRecord>(json) ??
            throw new InvalidOperationException("Invalid cloud send ledger record.");

    private CloudSendRecord? ReadCloudSend(Guid requestId, SqliteTransaction transaction)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "SELECT record_json FROM cloud_send_ledger WHERE request_id=$id";
        cmd.Parameters.AddWithValue("$id", requestId.ToString("D"));
        return cmd.ExecuteScalar() is string json ? DecodeCloudSend(json) : null;
    }

    private CloudSendRecord RequireCloudSend(Guid requestId, CloudSendTarget target, string binding,
        SqliteTransaction transaction)
    {
        var entry = ReadCloudSend(requestId, transaction) ?? throw new KeyNotFoundException();
        if (entry.Intent.Target != target || entry.GrantBinding != binding)
            throw new UnauthorizedAccessException("Cloud send binding mismatch.");
        return entry;
    }

    private void WriteCloudSend(CloudSendRecord record, SqliteTransaction transaction, bool insert = false)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = insert
            ? "INSERT INTO cloud_send_ledger(request_id,thread_id,record_json) VALUES($id,$thread,$json)"
            : "UPDATE cloud_send_ledger SET record_json=$json WHERE request_id=$id";
        cmd.Parameters.AddWithValue("$id", record.Intent.RequestId.ToString("D"));
        cmd.Parameters.AddWithValue("$json", JsonSerializer.Serialize(record));
        if (insert) cmd.Parameters.AddWithValue("$thread", record.Intent.Target.ThreadId);
        if (cmd.ExecuteNonQuery() != 1) throw new InvalidOperationException("Cloud send ledger write failed.");
    }

    // At most one unresolved submission per scoped destination. An ambiguous
    // result isn't an invitation to send again; different threads may progress.
    public CloudSendRecord RegisterCloudSend(CloudSendIntent intent, string binding, CloudSendBoundary boundary) =>
        RegisterCloudSendCore(intent, binding, boundary, null);

    public CloudSendRecord PrepareCloudSend(CloudSendIntent intent, string binding) =>
        RegisterCloudSendCore(intent, binding, null, null);

    public CloudSendRecord RecordDotOrigin(CloudSendIntent intent,string binding,CloudSendBoundary boundary,
        CloudSendDelivery delivery,string? acceptedConversationId)
    {
        if(intent.Origin!=CloudSendOrigin.DotSent || delivery is not (CloudSendDelivery.Accepted or CloudSendDelivery.Unknown) ||
            (delivery==CloudSendDelivery.Accepted ? acceptedConversationId!=intent.Target.Identity.ConversationId : acceptedConversationId is not null))
            throw new ValidationException("Invalid Dot origin receipt.");
        return RegisterCloudSendCore(intent,binding,boundary,delivery);
    }

    private CloudSendRecord RegisterCloudSendCore(CloudSendIntent intent, string binding, CloudSendBoundary? boundary,
        CloudSendDelivery? trackedDelivery)
    {
        ArgumentNullException.ThrowIfNull(intent);
        ValidateCloudSendKey(binding);
        if (boundary is not null) ValidateCloudSendBoundary(boundary);
        if (intent.RequestId == Guid.Empty || string.IsNullOrWhiteSpace(intent.Text) ||
            System.Text.Encoding.UTF8.GetByteCount(intent.Text) > 64 * 1024 ||
            !Enum.IsDefined(intent.Origin) || (trackedDelivery is null && intent.Origin != CloudSendOrigin.UserSsp) ||
            (trackedDelivery is not null && (intent.Origin != CloudSendOrigin.DotSent || boundary is null)))
            throw new ValidationException("Invalid cloud send intent.");
        lock (gate)
        {
            ThrowIfDisposed();
            ValidateCloudSendTarget(intent.Target);
            using var tx = connection.BeginTransaction();
            var prior = ReadCloudSend(intent.RequestId, tx);
            if (prior is not null)
            {
                if (prior.Intent != intent || prior.GrantBinding != binding ||
                    (boundary is not null && (prior.Boundary is null || !SameCloudSendBoundary(prior.Boundary, boundary))) ||
                    (trackedDelivery is { } tracked && prior.Delivery != tracked))
                    throw new ConflictException("A cloud send request cannot be changed.");
                tx.Commit();
                return prior;
            }
            using (var query = connection.CreateCommand())
            {
                query.Transaction = tx;
                query.CommandText = "SELECT record_json FROM cloud_send_ledger WHERE thread_id=$thread";
                query.Parameters.AddWithValue("$thread", intent.Target.ThreadId);
                using var rows = query.ExecuteReader();
                while (rows.Read())
                {
                    var active = DecodeCloudSend(rows.GetString(0));
                    if (active.Delivery is not (CloudSendDelivery.Rejected or CloudSendDelivery.NotSent) &&
                        !(active.Delivery == CloudSendDelivery.Accepted &&
                            active.Correlation == CloudSendCorrelation.AnswerCandidate))
                        throw new ConflictException("The conversation contains an unresolved cloud send.");
                }
            }
            var entry = new CloudSendRecord(intent, binding, boundary is null ? null : boundary with
            {
                KnownTurnIds = boundary.KnownTurnIds.ToArray(), KnownUserIds = boundary.KnownUserIds.ToArray()
            }, trackedDelivery ?? (boundary is null ? CloudSendDelivery.Preparing : CloudSendDelivery.Queued), CloudSendCorrelation.Unknown,
                CreatedAt:DateTimeOffset.UtcNow);
            WriteCloudSend(entry, tx, insert: true);
            tx.Commit();
            return entry;
        }
    }

    public CloudSendRecord BindCloudSendBoundary(Guid requestId, CloudSendTarget target, string binding,
        CloudSendBoundary boundary)
    {
        ValidateCloudSendBoundary(boundary);
        lock (gate)
        {
            ThrowIfDisposed();
            ValidateCloudSendTarget(target);
            using var tx = connection.BeginTransaction();
            var record = RequireCloudSend(requestId, target, binding, tx);
            if (record.Boundary is not null)
            {
                if (!SameCloudSendBoundary(record.Boundary, boundary))
                    throw new ConflictException("Cloud send boundary cannot change.");
                tx.Commit();
                return record;
            }
            if (record.Delivery != CloudSendDelivery.Preparing)
                throw new ConflictException("Cloud send cannot prepare.");
            var result = record with { Delivery = CloudSendDelivery.Queued, Boundary = boundary with
            {
                KnownTurnIds = boundary.KnownTurnIds.ToArray(), KnownUserIds = boundary.KnownUserIds.ToArray()
            }};
            WriteCloudSend(result, tx);
            tx.Commit();
            return result;
        }
    }

    // Display-only duplicate suppression across the complete durable cache,
    // including pages currently outside Desktop's visible range. This never
    // changes delivery/correlation or returns provider text as a receipt.
    internal bool HasCloudLocalInputReplacement(CloudSendRecord record)
    {
        var target=record.Intent.Target;
        var candidate=record.Correlation is CloudSendCorrelation.Candidate or CloudSendCorrelation.AnswerCandidate
            ? record.CandidateUserId : null;
        if(record.Intent.Origin!=CloudSendOrigin.UserSsp ||
            candidate is null && (record.StartedAt is null || record.CreatedAt is null))return false;
        lock(gate)
        {
            ThrowIfDisposed();
            using var tx=connection.BeginTransaction();
            var thread=FindCloudThread(target.Identity,tx);
            if(thread is null || thread.ThreadId!=target.ThreadId)return false;
            using var cmd=connection.CreateCommand();
            cmd.Transaction=tx;
            cmd.CommandText="""
                SELECT 1 FROM cloud_history_display
                WHERE thread_id=$thread AND role='user' AND body_complete=1
                AND (source_message_id=$candidate OR ($started=1 AND created_ticks >= $created AND body=$body COLLATE BINARY))
                LIMIT 1
                """;
            cmd.Parameters.AddWithValue("$thread",target.ThreadId);
            cmd.Parameters.AddWithValue("$candidate",(object?)candidate??DBNull.Value);
            cmd.Parameters.AddWithValue("$started",record.StartedAt is not null && record.CreatedAt is not null?1:0);
            cmd.Parameters.AddWithValue("$created",record.CreatedAt?.UtcTicks??0L);
            cmd.Parameters.AddWithValue("$body",record.Intent.Text);
            return cmd.ExecuteScalar() is not null;
        }
    }

    public CloudSendRecord[] ListCloudSendRecords(string binding, string accountScope, string? threadId = null)
    {
        ValidateCloudSendKey(binding);
        ValidateCloudSendKey(accountScope);
        lock (gate)
        {
            ThrowIfDisposed();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT record_json FROM cloud_send_ledger WHERE json_extract(record_json,'$.GrantBinding')=$binding " +
                "AND json_extract(record_json,'$.Intent.Target.Identity.AccountScope')=$scope" +
                (threadId is null?"":" AND thread_id=$thread");
            cmd.Parameters.AddWithValue("$binding",binding);
            cmd.Parameters.AddWithValue("$scope",accountScope);
            if (threadId is not null) cmd.Parameters.AddWithValue("$thread", threadId);
            using var rows = cmd.ExecuteReader();
            var result = new List<CloudSendRecord>();
            while (rows.Read())
            {
                var row = DecodeCloudSend(rows.GetString(0));
                if (row.GrantBinding == binding && row.Intent.Target.Identity.AccountScope == accountScope)
                    result.Add(row);
            }
            return result.ToArray();
        }
    }

    public CloudSendRecord? GetCloudSendForGrant(Guid requestId,string binding,string accountScope)
    {
        lock(gate)
        {
            ThrowIfDisposed();
            using var tx=connection.BeginTransaction();
            var row=ReadCloudSend(requestId,tx);
            tx.Commit();
            return row is not null && row.GrantBinding==binding && row.Intent.Target.Identity.AccountScope==accountScope
                ? row:null;
        }
    }

    public CloudSendRecord GetCloudSend(Guid requestId, CloudSendTarget target, string binding)
    {
        lock (gate)
        {
            ThrowIfDisposed();
            ValidateCloudSendTarget(target);
            using var tx = connection.BeginTransaction();
            var record = RequireCloudSend(requestId, target, binding, tx);
            tx.Commit();
            return record;
        }
    }

    // Commit before the external invocation. After a crash even Started is
    // non-replayable, including a crash before the worker called the provider.
    public bool TryClaimCloudSend(Guid requestId, CloudSendTarget target, string binding)
    {
        lock (gate)
        {
            ThrowIfDisposed();
            ValidateCloudSendTarget(target);
            using var tx = connection.BeginTransaction();
            var record = RequireCloudSend(requestId, target, binding, tx);
            if (record.Delivery != CloudSendDelivery.Queued || record.Intent.Origin != CloudSendOrigin.UserSsp ||
                record.StartedAt is not null || record.StopReason is not null) return false;
            WriteCloudSend(record with { Delivery = CloudSendDelivery.Started, StartedAt = DateTimeOffset.UtcNow }, tx);
            tx.Commit();
            return true;
        }
    }

    // A confirmed local STOP is neither a provider rejection nor an unknown
    // send result. Serialize with TryClaimCloudSend in the same durable ledger;
    // once the claim was consumed, no preclaim terminal result is possible.
    internal CloudSendRecord StopUnclaimedCloudSend(CloudSendIntent expected,string binding,
        CloudSendDelivery expectedDelivery,CloudSendStopReason reason)
    {
        if(expectedDelivery is not (CloudSendDelivery.Preparing or CloudSendDelivery.Queued) ||
            !Enum.IsDefined(reason) || expected.Origin!=CloudSendOrigin.UserSsp ||
            reason==CloudSendStopReason.BoundaryChanged && expectedDelivery!=CloudSendDelivery.Queued)
            throw new ValidationException("Invalid preclaim stop.");
        lock(gate)
        {
            ThrowIfDisposed();
            ValidateCloudSendTarget(expected.Target);
            using var tx=connection.BeginTransaction();
            var record=RequireCloudSend(expected.RequestId,expected.Target,binding,tx);
            if(record.Intent!=expected || record.Delivery!=expectedDelivery ||
                record.StartedAt is not null || record.Correlation!=CloudSendCorrelation.Unknown ||
                record.StopReason is not null)
                throw new ConflictException("Cloud send is not unclaimed.");
            var result=record with {Delivery=CloudSendDelivery.NotSent,StopReason=reason};
            WriteCloudSend(result,tx);
            tx.Commit();
            return result;
        }
    }

    // Accepted means the provider returned success for exactly this destination,
    // not that we have a provider turn ID. Unknown cannot be promoted by history.
    public CloudSendRecord FinishCloudSend(Guid requestId, CloudSendTarget target, string binding,
        CloudSendDelivery delivery, string? acceptedConversationId = null)
    {
        if (delivery is not (CloudSendDelivery.Accepted or CloudSendDelivery.Unknown or CloudSendDelivery.Rejected) ||
            (delivery == CloudSendDelivery.Accepted
                ? acceptedConversationId != target.Identity.ConversationId : acceptedConversationId is not null))
            throw new ValidationException("Invalid cloud send operation result.");
        lock (gate)
        {
            ThrowIfDisposed();
            ValidateCloudSendTarget(target);
            using var tx = connection.BeginTransaction();
            var record = RequireCloudSend(requestId, target, binding, tx);
            if (record.Delivery == delivery) { tx.Commit(); return record; }
            if (record.Delivery != CloudSendDelivery.Started)
                throw new ConflictException("Cloud send result cannot change after recording.");
            var result = record with { Delivery = delivery };
            WriteCloudSend(result, tx);
            tx.Commit();
            return result;
        }
    }

    public CloudSendRecord ObserveCloudSend(Guid requestId, CloudSendTarget target, string binding,
        CloudSendObservation evidence, DateTimeOffset? observedSourceRevision = null)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        lock (gate)
        {
            ThrowIfDisposed();
            ValidateCloudSendTarget(target);
            using var tx = connection.BeginTransaction();
            var record = RequireCloudSend(requestId, target, binding, tx);
            if (evidence.Target != target) throw new ValidationException("Cloud send observation mismatch.");
            if (record.Delivery is CloudSendDelivery.Preparing or CloudSendDelivery.Queued or CloudSendDelivery.Rejected or CloudSendDelivery.NotSent)
                throw new ConflictException("Cloud send not invoked.");
            var result = CloudSendMatching.Apply(record, evidence) with { ObservedSourceRevision = observedSourceRevision ?? record.ObservedSourceRevision };
            WriteCloudSend(result, tx);
            tx.Commit();
            return result;
        }
    }
}

// No clock or body-only heuristic; evidence must cover the complete post-boundary
// range. Related answers remain candidates, not authenticated receipt IDs.
internal static class CloudSendMatching
{
    public static CloudSendRecord Apply(CloudSendRecord record, CloudSendObservation evidence)
    {
        CloudSendRecord Reset(CloudSendCorrelation state) => record with
        {
            Correlation = state, CandidateTurnId = null, CandidateUserId = null, CandidateAnswerId = null
        };
        if (record.Correlation == CloudSendCorrelation.Ambiguous) return record;
        var boundary = record.Boundary ?? throw new InvalidOperationException("Cloud send boundary is not verified.");
        if (!evidence.CompleteRange || evidence.NewTurns is null || evidence.NewTurns.Length > 512 ||
            (boundary.VerifiedEmpty
                ? !evidence.ReachedVerifiedEmpty || evidence.ReachedBoundaryTurnId is not null
                : evidence.ReachedVerifiedEmpty || evidence.ReachedBoundaryTurnId != boundary.LatestTurnId) ||
            evidence.NewTurns.Any(t => t is null || string.IsNullOrWhiteSpace(t.TurnId) ||
                string.IsNullOrWhiteSpace(t.UserId) ||
                boundary.KnownTurnIds.Contains(t.TurnId, StringComparer.Ordinal) ||
                boundary.KnownUserIds.Contains(t.UserId, StringComparer.Ordinal) ||
                !t.AllItemsKnown || !t.UserTextComplete || t.UserText is null ||
                t.CompleteAgentIds is null || t.CompleteAgentIds.Any(string.IsNullOrWhiteSpace) ||
                t.AgentItemCount is { } count && (count < t.CompleteAgentIds.Length || count > 100)) ||
            evidence.NewTurns.Select(t => t.TurnId).Distinct(StringComparer.Ordinal).Count() != evidence.NewTurns.Length ||
            evidence.NewTurns.Select(t => t.UserId).Distinct(StringComparer.Ordinal).Count() != evidence.NewTurns.Length ||
            evidence.NewTurns.SelectMany(t => t.CompleteAgentIds).Distinct(StringComparer.Ordinal).Count() !=
                evidence.NewTurns.Sum(t => t.CompleteAgentIds.Length))
            return Reset(record.CandidateTurnId is null ? CloudSendCorrelation.Unknown : CloudSendCorrelation.Ambiguous);

        var candidates = evidence.NewTurns.Where(t => t.UserText == record.Intent.Text).ToArray();
        if (candidates.Length > 1) return Reset(CloudSendCorrelation.Ambiguous);
        if (candidates.Length == 0) return Reset(record.CandidateTurnId is null ? CloudSendCorrelation.Unknown : CloudSendCorrelation.Ambiguous);
        var match = candidates[0];
        if (record.CandidateTurnId is not null &&
            (record.CandidateTurnId != match.TurnId || record.CandidateUserId != match.UserId))
            return Reset(CloudSendCorrelation.Ambiguous);
        var agentCount=match.AgentItemCount ?? match.CompleteAgentIds.Length;
        var answer = match.Completed && agentCount==1 && match.CompleteAgentIds.Length == 1 ? match.CompleteAgentIds[0] : null;
        if (agentCount > 1 || (record.CandidateAnswerId is not null &&
            answer != record.CandidateAnswerId))
            return Reset(CloudSendCorrelation.Ambiguous);
        return record with
        {
            Correlation = answer is null ? CloudSendCorrelation.Candidate : CloudSendCorrelation.AnswerCandidate,
            CandidateTurnId = match.TurnId, CandidateUserId = match.UserId, CandidateAnswerId = answer
        };
    }
}
