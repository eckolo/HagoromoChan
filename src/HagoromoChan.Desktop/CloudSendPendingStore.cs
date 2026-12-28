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
    internal static bool BlocksNew(CloudSendStatus row)=>row.Delivery!=CloudSendDelivery.Rejected &&
        !(row.Delivery==CloudSendDelivery.Accepted && row.Correlation==CloudSendCorrelation.AnswerCandidate);
    internal static bool Matches(PendingCloudInput pending,CloudSendStatus record)=>
        record.RequestId==pending.RequestId && record.ThreadId==pending.Target.ThreadId &&
        record.Origin==CloudSendOrigin.UserSsp;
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
    internal static string Describe(CloudSendStatus row)=>row.Delivery switch
    {
        CloudSendDelivery.Preparing=>"クラウド送信待ち：正規会話を確認しています。",
        CloudSendDelivery.Queued=>"クラウド送信待ち：受付処理中です。",
        CloudSendDelivery.Started=>"クラウド送信結果を確認中です。自動再送しません。",
        CloudSendDelivery.Unknown=>"クラウド送信の成否不明。自動再送しません。"+
            (row.Correlation==CloudSendCorrelation.AnswerCandidate?" 関連した回答の候補を確認しました。":""),
        CloudSendDelivery.Rejected=>"クラウド送信は拒否されました。",
        CloudSendDelivery.Accepted=>row.Correlation switch
        {
            CloudSendCorrelation.AnswerCandidate=>"関連した回答の候補を確認しました（推定）。",
            CloudSendCorrelation.Candidate=>"クラウド送信操作成功・関連回答を確認中。",
            CloudSendCorrelation.Ambiguous=>"クラウド送信操作成功・関連先不明（候補が重複）。",
            _=>"クラウド送信操作成功・対応先を確認中。"
        },
        _=>"クラウド送信状態未確認。"
    };
}
