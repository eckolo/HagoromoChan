using HagoromoChan.Contracts;
using HagoromoChan.Desktop;

internal static class CloudSendPresentationChecks
{
    private static void Require(bool value,string message)
    {if(!value)throw new InvalidOperationException(message);}

    public static void SharedQueuePresentation()
    {
        var dot=new RelayStatus("hagoromo-mini",true,null,2,3,null);
        Require(CloudSendPresentation.SharedQueueText(dot,null,false)=="送信待ち 2 件　返信待ち 3 件",
            "Ordinary queue presentation stays identical.");
        var empty=CloudSendQueueSummary.Empty;
        Require(CloudSendPresentation.SharedQueueText(dot,empty,false)=="送信待ち 2 件　返信待ち 3 件",
            "An unavailable external sender does not invent waiting counts.");
        var shared=new CloudSendQueueSummary(true,4,5,1,2,3,1);
        var text=CloudSendPresentation.SharedQueueText(dot,shared,false);
        Require(text=="送信待ち 6 件　返信待ち 8 件　受付確認中 1 件　成否不明 2 件　関連先不明 3 件　送信失敗 1 件" &&
            !text.Contains("クラウド")&&!text.Contains("Chat")&&!text.Contains("Work"),
            "External and ordinary wait counts use exactly the same status presentation.");
        Require(CloudSendPresentation.SharedQueueText(null,empty,true)=="送信受付を確認中…" &&
            CloudSendPresentation.SharedQueueText(dot with {QueuedCount=0,AwaitingReplyCount=0,Subscribed=false},empty,false)
                =="中継は起動しています","Ordinary local sending and connection fallback are unchanged.");
        Require(!CloudSendPresentation.UsesComposerFeedback(true)&&CloudSendPresentation.UsesComposerFeedback(false),
            "External waiting must not create a special composer label; ordinary input unchanged.");
        var row=new CloudSendStatus(Guid.NewGuid(),"thread",CloudSendOrigin.UserSsp,
            CloudSendDelivery.Preparing,CloudSendCorrelation.Unknown,null,null,null,null);
        Require(CloudSendPresentation.AttentionDetail(row) is null &&
            CloudSendPresentation.AttentionDetail(row with {Delivery=CloudSendDelivery.Accepted,
                Correlation=CloudSendCorrelation.AnswerCandidate}) is null,
            "Routine preparing and an answer candidate need no extra selected-input status.");
        Require(CloudSendPresentation.AttentionDetail(row with {Delivery=CloudSendDelivery.Unknown})?.Contains("自動再送しません")==true &&
            CloudSendPresentation.AttentionDetail(row with {Delivery=CloudSendDelivery.Accepted,
                Correlation=CloudSendCorrelation.Ambiguous})?.Contains("関連先不明")==true,
            "Unknown and ambiguous states remain actionable status details.");
        Require(CloudSendPresentation.BlocksNew(row with {Delivery=CloudSendDelivery.Unknown}),
            "Hiding the composer status cannot unlock uncertain external sends.");
    }

    public static void PendingAndOriginIsolation()
    {
        var root=Path.Combine(Path.GetTempPath(),"cloud-send-pending-fixture-"+Guid.NewGuid().ToString("N"));
        try
        {
            var scope="fixture-owner";
            var targetA=new CloudSendTarget(Guid.NewGuid().ToString("D"),new("chatgpt",scope,"provider-a"),"chat");
            var targetB=new CloudSendTarget(Guid.NewGuid().ToString("D"),new("chatgpt",scope,"provider-b"),"chat");
            var a=new PendingCloudInput(Guid.NewGuid(),targetA,"同じ本文");
            var b=new PendingCloudInput(Guid.NewGuid(),targetB,"同じ本文");
            var pending=new CloudSendPendingStore(root);
            pending.Save(a);pending.Save(b);
            var restarted=new CloudSendPendingStore(root);
            Require(restarted.Load(targetA)==a && restarted.Load(targetB)==b,
                "Exact pending request IDs and separate drafts survive restart.");
            var status=new CloudSendStatus(a.RequestId,targetA.ThreadId,CloudSendOrigin.UserSsp,
                CloudSendDelivery.Accepted,CloudSendCorrelation.AnswerCandidate,"provider-user","provider-answer",
                DateTimeOffset.UnixEpoch,DateTimeOffset.UnixEpoch);
            Require(CloudSendPresentation.Matches(a,status) && !CloudSendPresentation.Matches(b,status),
                "A delayed receipt cannot clear the other same-text draft.");
            restarted.Clear(a);
            Require(restarted.Load(targetA) is null && restarted.Load(targetB)==b,"Clear only the exact pending file.");
            try
            {
                restarted.Load(targetB with {Identity=targetB.Identity with {AccountScope="different-account"}});
                throw new InvalidOperationException("Cross-account pending input was visible.");
            }
            catch(InvalidDataException){}
            Require(CloudSendPresentation.OriginLabel(targetA.ThreadId,"provider-user",[status])=="あなた（SSP推定）",
                "A scoped candidate is display-only inferred origin.");
            Require(CloudSendPresentation.OriginLabel(targetB.ThreadId,"provider-user",[status]) is null &&
                CloudSendPresentation.OriginLabel(targetA.ThreadId,"another-user",[status]) is null,
                "Other conversation and ordinary direct input remain unknown.");
            Require(CloudSendPresentation.OriginLabel(targetA.ThreadId,"provider-user",
                [status with {Correlation=CloudSendCorrelation.Ambiguous}]) is null,
                "Ambiguous evidence revokes origin.");
            Require(CloudSendPresentation.OriginLabel(targetA.ThreadId,"provider-user",
                [status with {Origin=CloudSendOrigin.DotSent}])=="羽衣ちゃん（送信元推定）",
                "A recorded Dot-origin candidate can be distinguished without modifying text.");
            Require(CloudSendPresentation.BlocksNew(status with {Delivery=CloudSendDelivery.Unknown}) &&
                !CloudSendPresentation.BlocksNew(status),"Unknown cannot be treated like an accepted related-answer candidate.");
        }
        finally
        {
            if(Directory.Exists(root))
            {
                var folder=Path.Combine(root,"cloud-send-pending");
                if(Directory.Exists(folder))
                {
                    foreach(var file in Directory.EnumerateFiles(folder))File.Delete(file);
                    Directory.Delete(folder);
                }
                Directory.Delete(root);
            }
        }
    }
}
