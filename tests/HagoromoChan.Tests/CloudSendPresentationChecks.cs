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
            var created=DateTimeOffset.UnixEpoch.AddMinutes(1);
            var local=status with {CreatedAt=created,StartedAt=null,
                Delivery=CloudSendDelivery.Preparing,Correlation=CloudSendCorrelation.Unknown,
                CandidateUserId=null,CandidateAnswerId=null,LocalInputText=a.Text};
            var thread=new CloudConversationThread(targetA.ThreadId,
                new(targetA.Identity,"chat","Fixture",true,null,null,created,null,null));
            var foreign=new CloudConversationThread(targetB.ThreadId,
                new(targetB.Identity,"chat","Fixture",true,null,null,created,null,null));
            CloudCachedMessage Original(string threadId,string sourceId,DateTimeOffset time,string body)=>
                new("stored_"+sourceId,threadId,new(sourceId,"user",body,time,time,null,true,false));
            HistoryRow[] Project(string threadId,CloudSendStatus[] sends,params CloudCachedMessage[] real)=>
                ConversationHistory.Project([],new HashSet<string>(),false,threadId,[thread,foreign],
                    real,cloudSends:sends);
            var optimistic=Project(targetA.ThreadId,[local]).Single();
            Require(optimistic.LocalCloudSubmission && optimistic.CloudEntry is null &&
                optimistic.Id==CloudSendPresentation.LocalInputId(a.RequestId) &&
                optimistic.Message?.Text==a.Text && optimistic.Message.CreatedAt==created &&
                !optimistic.Bookmarkable,"One local durable receipt is an ordinary user bubble, not provider evidence.");
            Require(Project(targetB.ThreadId,[local]).Length==0 &&
                Project(targetA.ThreadId,[local with {Origin=CloudSendOrigin.DotSent}]).Length==0 &&
                Project(targetA.ThreadId,[local with {LocalInputText=null}]).Length==0,
                "Other scopes, metadata-only receipts and unaccepted/no-text rows cannot project local inputs.");
            var older=Original(targetA.ThreadId,"old",created.AddSeconds(-1),a.Text);
            var newer=Original(targetA.ThreadId,"new",created.AddSeconds(1),a.Text);
            var other=Original(targetB.ThreadId,"other",created.AddSeconds(1),a.Text);
            var unknown=local with {Delivery=CloudSendDelivery.Unknown,StartedAt=created};
            Require(Project(targetA.ThreadId,[unknown],older,other).Length==2 &&
                Project(targetA.ThreadId,[unknown],older,other).Any(r=>r.LocalCloudSubmission),
                "Unknown send retains local input across other threads and earlier identical text.");
            var displayed=Project(targetA.ThreadId,[unknown],older,newer);
            Require(displayed.Length==2 && displayed.All(r=>!r.LocalCloudSubmission) &&
                CloudSendPresentation.BlocksNew(unknown),
                "Actual same-text history wins without turning unknown into acceptance or deleting real rows.");
            var candidate=unknown with {Correlation=CloudSendCorrelation.Candidate,CandidateUserId="new"};
            var edited=newer with {Entry=newer.Entry with {Text="provider edit"}};
            Require(Project(targetA.ThreadId,[candidate],edited).Single().Message?.Text=="provider edit",
                "Exact candidate ID takes precedence when a real complete user row arrives.");
            Require(Project(targetA.ThreadId,[unknown],newer with {Entry=newer.Entry with {BodyComplete=false}})
                .Any(r=>r.LocalCloudSubmission),"Incomplete provider text is not a complete replacement.");
            Require(Project(targetA.ThreadId,[unknown with {LocalInputText=null}]).Length==0,
                "An already synchronized durable receipt cannot reappear during older paging.");
            var notSent=local with {Delivery=CloudSendDelivery.NotSent,StopReason=CloudSendStopReason.BoundaryChanged};
            Require(CloudSendPresentation.ValidStopState(notSent)&&!CloudSendPresentation.BlocksNew(notSent) &&
                CloudSendPresentation.AttentionDetail(notSent)?.Contains("未送信")==true &&
                CloudSendPresentation.AttentionDetail(notSent)?.Contains("新しい発言")==true,
                "Confirmed local stop is displayed with a reason and an explicit new-input option.");
            Require(!CloudSendPresentation.ValidStopState(notSent with {StartedAt=created}) &&
                !CloudSendPresentation.ValidStopState(unknown with {StopReason=CloudSendStopReason.ProviderBusy}) &&
                CloudSendPresentation.BlocksNew(unknown),
                "A consumed invocation or unknown result cannot be recast as not sent.");
            var stopped=Project(targetA.ThreadId,[notSent],newer);
            Require(stopped.Length==2 && stopped.Single(r=>r.LocalCloudSubmission).LocalCloudStopReason==
                CloudSendStopReason.BoundaryChanged && stopped.Single(r=>r.LocalCloudSubmission).Message?.Text==a.Text,
                "Definitely unsent local original remains available even beside an identical real direct input.");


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
