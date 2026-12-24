using System.IO;
using HagoromoChan.Contracts;

namespace HagoromoChan.Desktop;

public partial class MainWindow
{
    private Guid? _cloudSession;
    private long _cloudGeneration;

    // Independent from Dot polling: slow external reads cannot delay reply
    // reconciliation or local sends. This loop never requests account access.
    private async Task PollCloudAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var view = await _relay.GetCloudViewAsync(cancellationToken);
                if (view.SessionId is not { } session)
                {
                    ClearCloudView();
                }
                else
                {
                    if (view.Provider is null || view.AccountScope is null || view.Catalog is null ||
                        view.History is null || view.States is null || session == Guid.Empty)
                        throw new InvalidDataException("クラウド会話の認可状態を確認できません。");
                    if (_cloudSession != session)
                    {
                        _cloudGeneration++;
                        _cloudSession = session;
                    }
                    // An authorized read is not itself a new-message event.
                    // New answer detection and persistent unread checkpoints
                    // require verified provider deltas, implemented separately.
                    _panels.UpdateCloudHistory(_cloudGeneration, view.Provider, view.AccountScope,
                        view.Catalog, view.History, view.States, []);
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
        _panels.ClearCloudHistory(++_cloudGeneration);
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
