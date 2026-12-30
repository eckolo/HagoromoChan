using HagoromoChan.Contracts;

namespace HagoromoChan.Desktop;

public partial class MainWindow
{
    private readonly ReaderWorkActivityObservation _readerActivity = new();
    private long _readerActivityRequestAt = long.MinValue / 2;
    private Guid? _readerActivityUnsupportedSession;

    private ReaderWorkActivityEvidence? GetVerifiedReaderActivity(long now) =>
        AnimationsEnabled && !_reactionsClosed
            ? _readerActivity.Current(_cloudSession, _panels.VisibleReaderActivityThread, now)
            : null;

    // This small endpoint is independent of the ordinary cloud-view and Dot
    // loops: the latter may legitimately be waiting for a store or provider.
    // Loading/Catalog phase only bounds when we sample; it is never evidence.
    private async Task PollReaderActivityAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var session = _cloudSession;
            var now = Environment.TickCount64;
            var shouldSample = session.HasValue && session != _readerActivityUnsupportedSession && AnimationsEnabled && !_reactionsClosed &&
                (_cloudSyncStatus?.Phase == "initial" ||
                 _panels.ReaderActivityHistoryLoading ||
                 now - _readerActivityRequestAt < 5000);
            if (shouldSample)
            {
                try
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    deadline.CancelAfter(TimeSpan.FromSeconds(1));
                    var beginUtc = DateTimeOffset.UtcNow;
                    var begin = Environment.TickCount64;
                    var snapshot = await _relay.GetCloudReaderActivityAsync(deadline.Token);
                    _readerActivity.Observe(snapshot, _cloudSession == session ? session : null,
                        beginUtc, DateTimeOffset.UtcNow, begin, Environment.TickCount64);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
                catch (System.Net.Http.HttpRequestException error) when (error.StatusCode is
                    System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.MethodNotAllowed)
                {
                    _readerActivityUnsupportedSession = session;
                    _readerActivity.Clear(_cloudSession);
                }
                catch (Exception error) when (IsRecoverable(error) || error is ArgumentException)
                {
                    // Unsupported older relay, stale token or uncertain
                    // transport only suppresses the optional animation.
                    _readerActivity.Clear(_cloudSession);
                }
            }
            else _readerActivity.Clear(session);
            await Task.Delay(shouldSample ? 500 : 2000, cancellationToken);
        }
    }
}
