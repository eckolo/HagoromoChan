using System.IO;
using HagoromoChan.Contracts;

namespace HagoromoChan.Desktop;

public partial class MainWindow
{
    private Guid? _cloudSession;
    private long _cloudGeneration;
    private long? _cloudRevision;
    private string? _cloudCatalogNotice;

    // Independent from Dot polling: slow external reads cannot delay reply
    // reconciliation or local sends. This loop never requests account access.
    private async Task PollCloudAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var view = await _relay.GetCloudViewAsync(_cloudSession, _cloudRevision, cancellationToken);
                if (view is null)
                {
                    // The same authorized revision is already displayed.
                }
                else if (view.SessionId is not { } session)
                {
                    ClearCloudView();
                }
                else
                {
                    if (view.Provider is null || view.AccountScope is null || view.Catalog is null ||
                        view.History is null || view.States is null || session == Guid.Empty)
                        throw new InvalidDataException("クラウド会話の認可状態を確認できません。");
                    var sameSession = _cloudSession == session;
                    var prior = _panels.CloudUnreadIds.ToHashSet(StringComparer.Ordinal);
                    if (!sameSession)
                    {
                        _cloudGeneration++;
                        _cloudSession = session;
                    }
                    // Only the separately persisted, verified new-answer IDs
                    // are unread. Initial/backfill history cannot add badges.
                    _panels.UpdateCloudHistory(_cloudGeneration, view.Provider, view.AccountScope,
                        view.Catalog, view.History, view.States, view.UnreadIds ?? []);
                    _cloudRevision = view.Revision > 0 ? view.Revision : null;
                    _cloudCatalogNotice = string.Join("・", new[]
                    {
                        view.CatalogNotice,
                        view.PendingRefreshCount > 0 ? $"履歴の更新候補 {view.PendingRefreshCount} 件（未確認）" : null
                    }.Where(value => !string.IsNullOrWhiteSpace(value)));
                    if (sameSession && _panels.CloudUnreadIds.Any(id => !prior.Contains(id)))
                        _compactSuppressed = false;
                    // Do not present a different conversation or resolve a
                    // Dot request just because an external answer is unread.
                    _reactions.SetUnread(_panels.CombinedUnreadCount > 0, Environment.TickCount64);
                    RefreshStatus();
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
            catch (Exception error) when (IsRecoverable(error) || error is ArgumentException)
            {
                // An older Relay, loss of authorization, malformed scope, or
                // transport failure cannot leave another scope visible.
                ClearCloudView();
            }
            await Task.Delay(TimeSpan.FromSeconds(_cloudSession.HasValue ? 2 : 5), cancellationToken);
        }
    }

    private void ClearCloudView()
    {
        if (_cloudSession is null) return;
        _cloudSession = null;
        _cloudRevision = null;
        _cloudCatalogNotice = null;
        _panels.ClearCloudHistory(++_cloudGeneration);
        _reactions.SetUnread(_panels.CombinedUnreadCount > 0, Environment.TickCount64);
        RefreshStatus();
    }

    private async void MarkCloudRead(IReadOnlyList<string> messages)
    {
        if (_cloudSession is not { } s || messages.Count == 0) return;
        try
        {
            foreach (var batch in messages.Distinct(StringComparer.Ordinal).Chunk(1000))
                await _relay.MarkCloudReadAsync(new CloudReadMarkRequest(s, batch), _lifetime.Token);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error) when (IsRecoverable(error)) { }
    }

    private async void RequestCloudHistory(string threadId, string? beforeMessageId)
    {
        if (_cloudSession is not { } s) return;
        try
        {
            await _relay.RequestCloudHistoryAsync(new CloudReadHistoryRequest(s, threadId, beforeMessageId),
                _lifetime.Token);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error) when (IsRecoverable(error))
        {
            // The next independent poll revalidates authorization and
            // reports the stored request status. Never retry as a Dot send.
        }
        finally
        {
            if (_cloudSession == s) _panels.ReleaseCloudHistoryRequest(threadId, beforeMessageId);
        }
    }
}
