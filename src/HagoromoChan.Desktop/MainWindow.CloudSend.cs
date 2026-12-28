using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using HagoromoChan.Contracts;

namespace HagoromoChan.Desktop;

public partial class MainWindow
{
    private readonly CloudSendPendingStore _cloudPendingStore;
    private readonly Dictionary<string,PendingCloudInput?> _cloudPending=new(StringComparer.Ordinal);
    private readonly Dictionary<string,string> _cloudPendingErrors=new(StringComparer.Ordinal);
    private readonly Dictionary<string,CloudSendThreadView> _cloudSendViews=new(StringComparer.Ordinal);
    private readonly Dictionary<string,string> _cloudSendFeedback=new(StringComparer.Ordinal);
    private long _cloudSendViewGeneration=-1;
    private long _cloudLocalSubmissionVersion;
    private CloudSendQueueSummary? _cloudSendSummary;

    private void EnsureCloudSendGeneration()
    {
        if(_cloudSendViewGeneration==_cloudGeneration)return;
        _cloudSendViewGeneration=_cloudGeneration;
        _cloudSendViews.Clear();
        _cloudSendFeedback.Clear();
        _cloudSendSummary=null;
    }

    private PendingCloudInput? PendingCloudInputFor(CloudSendTarget target)
    {
        if(_cloudPending.TryGetValue(target.ThreadId,out var cached) && (cached is null||cached.Target==target))
            return cached;
        if(_cloudPendingErrors.ContainsKey(target.ThreadId))return null;
        try
        {
            var entry=_cloudPendingStore.Load(target);
            _cloudPending[target.ThreadId]=entry;
            return entry;
        }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            _cloudPendingErrors[target.ThreadId]="送信記録を読み込めません。別の宛先へ送信しません。";
            return null;
        }
    }
    private PendingCloudInput? CurrentCloudPending =>
        _panels.CloudDraftSendTarget is { } target ? PendingCloudInputFor(target):null;

    private CloudSendThreadView? CurrentCloudSendView
    {
        get
        {
            EnsureCloudSendGeneration();
            return _cloudSession.HasValue && _panels.CloudDraftSendTarget is { } target
                ? _cloudSendViews.GetValueOrDefault(target.ThreadId):null;
        }
    }

    private bool CanSendCloudDraft
    {
        get
        {
            if(_cloudSession is null || _panels.CloudDraftSendTarget is not { } target ||
                CurrentCloudSendView is not {Available:true} view || SelectedAttachments.Count!=0 ||
                AttachmentReselectionRequired)return false;
            var pending=PendingCloudInputFor(target);
            if(_cloudPendingErrors.ContainsKey(target.ThreadId))return false;
            return pending is not null ||
                (CloudSendPresentation.Fits(_panels.DraftText) && !view.Records.Any(CloudSendPresentation.BlocksNew));
        }
    }

    private IReadOnlyList<ConnectionStatusNotice> SelectedSendStatusNotices()
    {
        if(!_panels.DraftTargetsCloud)return [];
        if(_pending is not null || _storageBlocked)
            return [new("通常送信", "受付未確認", "通常会話の送信受付を確認中です。通常会話の入力から確認してください。")];
        if(_panels.CloudDraftSendTarget is not { } target)
            return [new("送信接続", "未確認", "選択中の会話の接続を確認できません。下書きは保持します。")];
        var pending=PendingCloudInputFor(target);
        if(!_panels.ComposerOpen && pending is null && !_cloudPendingErrors.ContainsKey(target.ThreadId) &&
            !_cloudSendFeedback.ContainsKey(target.ThreadId))return [];
        if(_cloudPendingErrors.TryGetValue(target.ThreadId,out var error))
            return [new("送信記録", "読込失敗", error)];
        if(SelectedAttachments.Count>0 || AttachmentReselectionRequired)
            return [new("添付", "未対応", "この送信先は添付送信に未対応です。本文と添付の下書きは保持します。")];
        if(pending is not null)
            return [new("送信受付", "未確認",
                "送信の受付未確認。入力欄の「再試行」で同じ依頼の受付だけを再確認できます。自動再送しません。"+
                (_cloudSendFeedback.TryGetValue(target.ThreadId,out var pendingFeedback)?"\n"+pendingFeedback:""))];
        if(!string.IsNullOrWhiteSpace(_panels.DraftText)&&!CloudSendPresentation.Fits(_panels.DraftText))
            return [new("本文", "上限超過", "この送信先の本文はUTF-8で64 KiBまでです。量を調整してください。下書きは保持します。")];
        var view=CurrentCloudSendView;
        var row=view?.Records.OrderByDescending(x=>x.CreatedAt).FirstOrDefault();
        // The same selected-state conditions as the old detail paragraph,
        // with a short row and the complete original explanation separated.
        var notice=CloudSendPresentation.SelectedAttentionNotice(row);
        if(view?.Available!=true)
        {
            var result = new List<ConnectionStatusNotice> {
                new("送信接続", "未確認", "選択中の会話の送信接続・購読を確認中です。下書きは保持します。")
            };
            if(notice is not null)result.Add(notice);
            return result;
        }
        if(_cloudSendFeedback.GetValueOrDefault(target.ThreadId) is { } feedback && !string.IsNullOrWhiteSpace(feedback))
            return [new("選択送信", "通知あり", feedback)];
        return notice is null ? [] : [notice];
    }

    private void CompleteLocalCloudSubmission(PendingCloudInput entry,CloudSendStatus result)
    {
        if(!CloudSendPresentation.Matches(entry,result) || !CloudSendPresentation.ValidStopState(result))
            throw new InvalidDataException("クラウド送信の受付が確定した宛先と一致しません。");
        _cloudPendingStore.Clear(entry);
        _cloudPending[entry.Target.ThreadId]=null;
        _cloudSendFeedback.Remove(entry.Target.ThreadId);
        // Only the exact destination's unchanged text is cleared. The scoped
        // durable receipt is independently projected as a display-only row.
        _panels.ClearAcceptedDraft(new ThreadDestination(false,entry.Target.ThreadId),entry.Text);
    }

    private async Task PollCloudSendAsync(CancellationToken token)
    {
        while(!token.IsCancellationRequested)
        {
            EnsureCloudSendGeneration();
            var changed=false;
            if(_cloudSession is { } session)
            {
                var generation=_cloudGeneration;
                try
                {
                    var summary=await _relay.GetCloudSendSummaryAsync(session,token);
                    if(generation==_cloudGeneration && _cloudSession==session)
                    {
                        if(summary.QueuedCount<0||summary.AwaitingReplyCount<0||summary.CheckingCount<0||
                            summary.UnknownCount<0||summary.AmbiguousCount<0||summary.RejectedCount<0)
                            throw new InvalidDataException("送信集計が不正です。");
                        if(_cloudSendSummary!=summary)
                        {
                            if(summary.HasOutstanding)_compactSuppressed=false;
                            _cloudSendSummary=summary;
                            changed=true;
                        }
                    }
                }
                catch(OperationCanceledException) when(token.IsCancellationRequested){return;}
                catch(Exception e) when(IsRecoverable(e)||e is ArgumentException)
                {
                    if(generation==_cloudGeneration&&_cloudSession==session&&_cloudSendSummary is not null)
                    {_cloudSendSummary=null;changed=true;}
                }
                if(generation!=_cloudGeneration || _cloudSession!=session)continue;
                foreach(var target in _panels.CloudSendPollTargets())
                {
                    var localVersion=_cloudLocalSubmissionVersion;
                    try
                    {
                        var view=await _relay.GetCloudSendViewAsync(session,target.ThreadId,token);
                        if(generation!=_cloudGeneration || _cloudSession!=session)break;
                        if(localVersion!=_cloudLocalSubmissionVersion)continue; // pre-receipt snapshot
                        if(view.Records is null || view.Records.Any(r=>r.ThreadId!=target.ThreadId ||
                            r.RequestId==Guid.Empty || !Enum.IsDefined(r.Delivery) || !Enum.IsDefined(r.Correlation) || !CloudSendPresentation.ValidStopState(r)) ||
                            view.Records.Select(r=>r.RequestId).Distinct().Count()!=view.Records.Length)
                            throw new InvalidDataException("クラウド送信状態が一致しません。");
                        if(!_cloudSendViews.TryGetValue(target.ThreadId,out var prior) ||
                            prior.Available!=view.Available || !prior.Records.SequenceEqual(view.Records))changed=true;
                        _cloudSendViews[target.ThreadId]=view;
                        _panels.SetCloudSendStatuses(generation,target,view.Records);
                        var pending=PendingCloudInputFor(target);
                        if(pending is not null)
                        {
                            var found=view.Records.SingleOrDefault(r=>r.RequestId==pending.RequestId);
                            if(found is not null){CompleteLocalCloudSubmission(pending,found);changed=true;}
                            else if(!_sending && _panels.CloudDraftSendTarget==target &&
                                string.IsNullOrEmpty(_panels.DraftText))
                                _panels.RestoreDraft(new ThreadDestination(false,target.ThreadId),pending.Text);
                        }
                    }
                    catch(OperationCanceledException) when(token.IsCancellationRequested){return;}
                    catch(Exception e) when(IsRecoverable(e)||e is ArgumentException)
                    {
                        if(generation==_cloudGeneration&&_cloudSession==session &&
                            localVersion==_cloudLocalSubmissionVersion)
                        {
                            changed|=_cloudSendViews.Remove(target.ThreadId);
                            _panels.SetCloudSendStatuses(generation,target,[]);
                        }
                    }
                }
            }
            if(changed)RefreshComposer();
            await Task.Delay(TimeSpan.FromSeconds(2),token);
        }
    }

    private async Task SendCloudDraftAsync()
    {
        if(!CanSendCloudDraft || _cloudSession is not { } session ||
            _panels.CloudDraftSendTarget is not { } target)return;
        var generation=_cloudGeneration;
        var presentation=_panels.CaptureSendPresentation();
        var previous=PendingCloudInputFor(target);
        var entry=previous??new PendingCloudInput(Guid.NewGuid(),target,_panels.DraftText);
        _sending=true;
        RefreshComposer();
        try
        {
            _cloudPendingStore.Save(entry);
            _cloudPending[target.ThreadId]=entry;
            if(_cloudSession!=session || _cloudGeneration!=generation)
                return; // Retained request, no provider side effect.
            var receipt=await _relay.SubmitCloudSendAsync(new(session,target.ThreadId,entry.RequestId,entry.Text),
                _lifetime.Token);
            if(_cloudSession==session && _cloudGeneration==generation)
            {
                CompleteLocalCloudSubmission(entry,receipt);
                _cloudLocalSubmissionVersion++;
                var existing=_cloudSendViews.GetValueOrDefault(target.ThreadId);
                var records=(existing?.Records??[]).Where(r=>r.RequestId!=receipt.RequestId).Append(receipt).ToArray();
                _cloudSendViews[target.ThreadId]=new(existing?.Available==true,records);
                _panels.SetCloudSendStatuses(generation,target,records);
                _panels.ShowAcceptedMessage(CloudSendPresentation.LocalInputId(entry.RequestId),presentation);
                _compactSuppressed=false;
            }
            // Otherwise the durable journal is reconciled when this same
            // account/conversation is visible again; never touch a new draft.
        }
        catch(OperationCanceledException) when(_lifetime.IsCancellationRequested){}
        catch(Exception e) when(IsRecoverable(e)||e is ArgumentException)
        {
            if(_cloudSession==session && _cloudGeneration==generation)
            {
                _compactSuppressed=false;
                _cloudSendFeedback[target.ThreadId]="受付状態を確認できません。下書きを残し、同じ依頼ID以外で送信しません。";
                if(previous is null && e is HttpRequestException {StatusCode:HttpStatusCode.BadRequest or HttpStatusCode.Forbidden or HttpStatusCode.Conflict})
                {
                    // These are explicit local pre-registration rejections.
                    // Never clear an older request whose local receipt was lost.
                    try{_cloudPendingStore.Clear(entry);_cloudPending[target.ThreadId]=null;
                        _cloudSendFeedback[target.ThreadId]="未送信：中継に拒否されました。下書きは保持します。";}
                    catch(Exception clearError) when(IsRecoverable(clearError)){}
                }
            }
        }
        finally{_sending=false;RefreshComposer();}
    }
}
