using System.IO;
using System.Text.Json;
using HagoromoChan.Contracts;

namespace HagoromoChan.Desktop;

internal sealed record PendingCloudInput(Guid RequestId, CloudSendTarget Target, string Text);

// A separate local submission journal. A lost HTTP response is reconciled by
// the same local request ID, never by starting a new provider send.
internal sealed class CloudSendPendingStore(string dataDirectory)
{
    private readonly string root=Path.Combine(dataDirectory,"cloud-send-pending");
    private static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web);
    private string PathFor(string threadId)
    {
        if(!Guid.TryParseExact(threadId,"D",out var id)||id==Guid.Empty)
            throw new InvalidDataException("不正なクラウド会話IDです。");
        return Path.Combine(root,id.ToString("D")+".json");
    }
    internal PendingCloudInput? Load(CloudSendTarget target)
    {
        var path=PathFor(target.ThreadId);
        try
        {
            using var stream=File.OpenRead(path);
            if(stream.Length>512*1024) throw new InvalidDataException("クラウド送信記録が大きすぎます。");
            var entry=JsonSerializer.Deserialize<PendingCloudInput>(stream,Json);
            if(entry is null || entry.RequestId==Guid.Empty || entry.Target!=target ||
                !CloudSendPresentation.Fits(entry.Text))
                throw new InvalidDataException("別会話または不正なクラウド送信記録です。送信を中止します。");
            return entry;
        }
        catch(FileNotFoundException){return null;}
        catch(DirectoryNotFoundException){return null;}
    }
    internal void Save(PendingCloudInput entry)
    {
        if(entry.RequestId==Guid.Empty || !CloudSendPresentation.Fits(entry.Text))
            throw new InvalidDataException("クラウド送信記録が不正です。");
        var prior=Load(entry.Target);
        if(prior is not null)
        {
            if(prior!=entry)throw new InvalidDataException("別の送信受付を確認中です。");
            return;
        }
        Directory.CreateDirectory(root);
        var path=PathFor(entry.Target.ThreadId);
        var temporary=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            using(var stream=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None,4096,FileOptions.WriteThrough))
            {
                JsonSerializer.Serialize(stream,entry,Json);
                stream.Flush(flushToDisk:true);
            }
            File.Move(temporary,path);
        }
        finally{if(File.Exists(temporary))File.Delete(temporary);}
    }
    internal void Clear(PendingCloudInput entry)
    {
        var prior=Load(entry.Target);
        if(prior is not null && prior!=entry)throw new InvalidDataException("別のクラウド送信記録を削除できません。");
        if(prior is not null)File.Delete(PathFor(entry.Target.ThreadId));
    }
}

internal static class CloudSendPresentation
{
    internal static bool Fits(string? value)=>!string.IsNullOrWhiteSpace(value) &&
        System.Text.Encoding.UTF8.GetByteCount(value)<=64*1024;
    internal static bool BlocksNew(CloudSendStatus row)=>row.Delivery is not (CloudSendDelivery.Rejected or CloudSendDelivery.NotSent) &&
        !(row.Delivery==CloudSendDelivery.Accepted && row.Correlation==CloudSendCorrelation.AnswerCandidate);
    internal static bool ValidStopState(CloudSendStatus row)=> row.Delivery==CloudSendDelivery.NotSent
        ? row.StopReason is { } reason && Enum.IsDefined(reason) && row.StartedAt is null &&
            row.Origin==CloudSendOrigin.UserSsp && row.Correlation==CloudSendCorrelation.Unknown
        : row.StopReason is null;
    internal static bool Matches(PendingCloudInput pending,CloudSendStatus record)=>
        record.RequestId==pending.RequestId && record.ThreadId==pending.Target.ThreadId &&
        record.Origin==CloudSendOrigin.UserSsp;
    internal static string LocalInputId(Guid requestId)=>"cloud_local_"+requestId.ToString("N");
    // Presentation only: a known real row wins. Before an exact candidate
    // arrives, hide only the provisional card if the same original full text
    // appears after invocation began. This avoids duplicates without claiming
    // provenance, clearing an unknown outcome, or hiding provider history.
    internal static bool ShowLocalInput(CloudSendStatus row,string threadId,IEnumerable<CloudCachedMessage> history)
    {
        if(row.ThreadId!=threadId || row.Origin!=CloudSendOrigin.UserSsp ||
            row.RequestId==Guid.Empty || row.CreatedAt is null || !Fits(row.LocalInputText))return false;
        return !history.Any(item=>item.ThreadId==threadId && item.Entry is {Role:"user",BodyComplete:true} entry &&
            ((row.CandidateUserId==entry.SourceMessageId &&
                row.Correlation is CloudSendCorrelation.Candidate or CloudSendCorrelation.AnswerCandidate) ||
            (row.StartedAt is not null && entry.CreatedAt>=row.CreatedAt && entry.Text==row.LocalInputText)));
    }
    internal static string? OriginLabel(string threadId,string sourceMessageId,IEnumerable<CloudSendStatus> records)
    {
        var matches=records.Where(r=>r.ThreadId==threadId && r.CandidateUserId==sourceMessageId &&
            r.Correlation is CloudSendCorrelation.Candidate or CloudSendCorrelation.AnswerCandidate).ToArray();
        if(matches.Length!=1)return null;
        return matches[0].Origin switch
        {
            CloudSendOrigin.UserSsp=>"あなた（SSP推定）",
            CloudSendOrigin.DotSent=>"羽衣ちゃん（送信元推定）",
            _=>null
        };
    }
    // The ordinary composer keeps its established feedback behavior. The
    // external route reports its specific delivery state in the same
    // subscription/status surface instead of adding an input-only category.
    internal static bool UsesComposerFeedback(bool externalTarget)=>!externalTarget;
    internal static string? AttentionDetail(CloudSendStatus? row)
    {
        if(row is null)return null;
        return row.Delivery is CloudSendDelivery.Unknown or CloudSendDelivery.Rejected or CloudSendDelivery.NotSent ||
            row.Delivery==CloudSendDelivery.Accepted&&row.Correlation==CloudSendCorrelation.Ambiguous
            ? Describe(row):null;
    }

    // Summary.Available is the current sender subscription, not whether
    // the authorized ledger rows were observed. A successful response can
    // still contain extant requests while that sender is unavailable.
    // Null (failed poll) and Empty (unavailable, no observable rows) cannot
    // supply counts. A nonempty authorized summary is current evidence.
    internal static AdditionalConnectionActivity ObservedConnectionActivity(CloudSendQueueSummary? external) =>
        external is { } summary && (summary.Available || summary.HasOutstanding)
            ? new(true, summary.QueuedCount, summary.AwaitingReplyCount, summary.CheckingCount,
                summary.UnknownCount, summary.AmbiguousCount, summary.RejectedCount)
            : default;

    internal static string? ObservedConnectionAttention(CloudSendQueueSummary? external) =>
        external is { Available: false, HasOutstanding: true }
            ? "送信接続・購読は未確認／利用不可です（確認済み要求の状態を表示）" : null;

    internal static ConnectionStatusNotice? ObservedConnectionNotice(CloudSendQueueSummary? external) =>
        ObservedConnectionAttention(external) is { } full ? new("送信購読", "利用不可", full) : null;

    internal static ConnectionStatusNotice? SelectedAttentionNotice(CloudSendStatus? row)
    {
        var detail = AttentionDetail(row);
        if (row is null || detail is null) return null;
        return row.Delivery switch
        {
            CloudSendDelivery.Unknown => new("選択送信", "成否不明", detail),
            CloudSendDelivery.Rejected => new("選択送信", "拒否", detail),
            CloudSendDelivery.NotSent => new("選択送信", "未送信", detail),
            _ => new("選択送信", "関連先不明", detail)
        };
    }

    internal static string SharedQueueText(RelayStatus? ordinary,CloudSendQueueSummary? external,bool sending)
    {
        var queued=(long)(ordinary?.QueuedCount??0)+(external?.QueuedCount??0);
        var waiting=(long)(ordinary?.AwaitingReplyCount??0)+(external?.AwaitingReplyCount??0);
        var parts=new List<string>();
        if(queued>0||waiting>0)parts.Add($"送信待ち {queued} 件　返信待ち {waiting} 件");
        if(external is {CheckingCount:>0})parts.Add($"受付確認中 {external.CheckingCount} 件");
        if(external is {UnknownCount:>0})parts.Add($"成否不明 {external.UnknownCount} 件");
        if(external is {AmbiguousCount:>0})parts.Add($"関連先不明 {external.AmbiguousCount} 件");
        if(external is {RejectedCount:>0})parts.Add($"送信失敗 {external.RejectedCount} 件");
        if(parts.Count>0)return string.Join("　",parts);
        if(sending)return "送信受付を確認中…";
        return ordinary is {Subscribed:false}?"中継は起動しています":"";
    }

    internal static string NotSentDescription(CloudSendStopReason? reason)=>"未送信："+(reason switch
    {
        CloudSendStopReason.ProviderBusy=>"送信前に提供元の会話が応答中でした。",
        CloudSendStopReason.ProviderUnavailable=>"送信前に提供元の会話状態を確認できませんでした。",
        CloudSendStopReason.BoundaryChanged=>"送信前に提供元の会話が更新されました。",
        _=>"送信前に停止しました。"
    })+" 本文は履歴に残っています。必要なら原文をコピーし、新しい発言として入力してください。";

    internal static string Describe(CloudSendStatus row)=>row.Delivery switch
    {
        CloudSendDelivery.Preparing=>"送信待ち：正規会話を確認しています。",
        CloudSendDelivery.Queued=>"送信待ち：受付処理中です。",
        CloudSendDelivery.Started=>"送信結果を確認中です。自動再送しません。",
        CloudSendDelivery.Unknown=>"送信の成否不明。自動再送しません。"+
            (row.Correlation==CloudSendCorrelation.AnswerCandidate?" 関連した回答の候補を確認しました。":""),
        CloudSendDelivery.Rejected=>"送信は拒否されました。",
        CloudSendDelivery.NotSent=>NotSentDescription(row.StopReason),
        CloudSendDelivery.Accepted=>row.Correlation switch
        {
            CloudSendCorrelation.AnswerCandidate=>"関連した回答の候補を確認しました（推定）。",
            CloudSendCorrelation.Candidate=>"送信操作成功・関連回答を確認中。",
            CloudSendCorrelation.Ambiguous=>"送信操作成功・関連先不明（候補が重複）。",
            _=>"送信操作成功・対応先を確認中。"
        },
        _=>"送信状態未確認。"
    };
}
