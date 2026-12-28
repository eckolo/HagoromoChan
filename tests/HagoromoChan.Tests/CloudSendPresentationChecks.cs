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

    public static void UnifiedConnectionObservation()
    {
        var dot = new RelayStatus("hagoromo-mini", true, null, 2, 3, null);
        ConnectionStatusPresentation View(RelayStatus? relay, bool failed, CloudSendQueueSummary? external) =>
            ConnectionStatusPresentation.Create(relay, failed, false, failed ? "中継未確認" : null,
                "", 0, false, "", "管理の詳細", false, false, null, null,
                CloudSendPresentation.ObservedConnectionActivity(external),
                notices: CloudSendPresentation.ObservedConnectionNotice(external) is { } notice ? [notice] : []);
        var mixed = new CloudSendQueueSummary(true, 4, 5, 1, 2, 3, 1);
        var shared = View(dot, false, mixed);
        Require(shared.Waiting && shared.Queue.Contains("送信待ち 6 件　返信待ち 8 件") &&
            shared.Queue.Contains("受付確認中 1 件") && shared.Queue.Contains("成否不明 2 件") &&
            shared.Queue.Contains("関連先不明 3 件") && shared.Queue.Contains("送信失敗 1 件") &&
            !shared.Queue.Contains("クラウド") && !shared.Queue.Contains("Chat") && !shared.Queue.Contains("Work"),
            "M19's observed source enters the same connection view without separate conversation-type counts.");
        var staleDot = View(dot, true, mixed);
        Require(staleDot.Waiting && !staleDot.LocallySubscribed && !staleDot.RetryAvailable &&
            staleDot.Queue.Contains("送信待ち 4 件　返信待ち 5 件") && staleDot.Queue.Contains("中継の送信・返信状態は未確認") &&
            !staleDot.Queue.Contains("送信待ち 6 件"), "A current external summary cannot renew failed local counts.");
        var uncertainty = View(dot with { QueuedCount = 0, AwaitingReplyCount = 0 }, false,
            mixed with { QueuedCount = 0, AwaitingReplyCount = 0, CheckingCount = 0 });
        Require(!uncertainty.Waiting && uncertainty.ShouldShowCompact &&
            uncertainty.WarningDisplay.Contains("送信：成否不明 2件") &&
            uncertainty.WarningDisplay.Contains("関連先：不明 3件") &&
            uncertainty.WarningDisplay.Contains("送信：失敗 1件") &&
            !uncertainty.CopyText.Contains("確認が必要") && uncertainty.CopyText.Contains("送信失敗 1 件"),
            "Unknown, ambiguous and rejected cloud sends are attention, not an active wait.");
        var unavailableSender = View(dot, true, mixed with { Available = false });
        Require(unavailableSender.Waiting && unavailableSender.Queue.Contains("送信待ち 4 件　返信待ち 5 件") &&
            unavailableSender.WarningDisplay.Contains("送信購読：利用不可") &&
            unavailableSender.Warnings.Contains("購読は未確認／利用不可") &&
            unavailableSender.CopyText.Contains("成否不明 2 件") && !unavailableSender.Queue.Contains("送信待ち 6 件"),
            "Current authorized ledger counts survive sender unavailability; the sender warning is independent of waiting.");
        var unavailableUncertainty = View(dot with { QueuedCount = 0, AwaitingReplyCount = 0 }, false,
            mixed with { Available = false, QueuedCount = 0, AwaitingReplyCount = 0, CheckingCount = 0 });
        Require(!unavailableUncertainty.Waiting && unavailableUncertainty.ShouldShowCompact &&
            unavailableUncertainty.WarningDisplay.Contains("送信購読：利用不可") &&
            unavailableUncertainty.Warnings.Contains("購読は未確認／利用不可") &&
            unavailableUncertainty.CopyText.Contains("成否不明 2 件"),
            "The same unavailable source with uncertain outcomes only raises attention, not active wait.");
        foreach (var absent in new CloudSendQueueSummary?[] { null, CloudSendQueueSummary.Empty })
        {
            var unavailable = View(dot, true, absent);
            Require(!unavailable.Waiting && unavailable.Queue.Contains("未確認") &&
                !unavailable.Queue.Contains("送信待ち 4 件") && !unavailable.CopyText.Contains("成否不明 2 件") &&
                !unavailable.Warnings.Contains("確認済み要求"),
                "Failed poll or Empty response must not carry over an earlier external observation.");
        }
        var restored = View(dot with { QueuedCount = 0, AwaitingReplyCount = 0 }, false,
            new CloudSendQueueSummary(true, 0, 0, 0, 0, 0, 0));
        Require(!restored.Waiting && !restored.ShouldShowCompact && restored.Queue.Contains("送信待ち 0 件"),
            "Independent current observations with no wait recover to the compact idle state.");
        var selected = new CloudSendStatus(Guid.NewGuid(), "thread", CloudSendOrigin.UserSsp,
            CloudSendDelivery.Unknown, CloudSendCorrelation.Unknown, null, null, null, null);
        var selectedNotice = CloudSendPresentation.SelectedAttentionNotice(selected);
        Require(selectedNotice is { Display: "選択送信：成否不明" } &&
            selectedNotice.FullText.Contains("自動再送しません") && !selectedNotice.FullText.Contains("確認が必要") &&
            CloudSendPresentation.SelectedAttentionNotice(selected with { Delivery = CloudSendDelivery.Started }) is null,
            "Selected M19 notice retains safe full explanation and does not convert active or unknown into user action.");
        var selectedAmbiguous = CloudSendPresentation.SelectedAttentionNotice(selected with {
            Delivery = CloudSendDelivery.Accepted, Correlation = CloudSendCorrelation.Ambiguous });
        Require(selectedAmbiguous is { Display: "選択送信：関連先不明" } &&
            selectedAmbiguous.FullText.Contains("候補が重複"),
            "A selected ambiguous response keeps its reason without long compact prose.");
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
