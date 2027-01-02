using System.IO;
using System.Text.Json;
using HagoromoChan.Contracts;

namespace HagoromoChan.Desktop;

public partial class MainWindow
{
    private readonly AssistantContextLocalObservation _assistantContext = new();
    private bool _assistantContextPolling;

    private bool AssistantContextOptedIn()
    {
        if (!string.IsNullOrEmpty(_managedSession))
            return Environment.GetEnvironmentVariable(RuntimeControl.AssistantContextVariable) == "on";
        try
        {
            var root=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"HagoromoChan");
            var profile=RuntimeProfile.Resolve(root,null,Environment.GetEnvironmentVariable("HAGOROMO_DATA_DIR"));
            return profile.AssistantContextEnabled && string.Equals(Path.TrimEndingDirectorySeparator(profile.Root),
                Path.TrimEndingDirectorySeparator(_runtimeDirectory),StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is IOException or ArgumentException or UnauthorizedAccessException)
        { return false; }
    }

    // The ordinary profile performs no additional HTTP traffic. Even opt-in
    // only observes the local mailbox; it never launches an external inquiry.
    private async Task PollAssistantContextAsync(CancellationToken token)
    {
        if (!AssistantContextOptedIn()) return;
        _assistantContextPolling = true;
        try
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    using var deadline=CancellationTokenSource.CreateLinkedTokenSource(token);
                    deadline.CancelAfter(TimeSpan.FromMilliseconds(AssistantContextLocalObservation.MaxRoundTripMs));
                    var begin=Environment.TickCount64; var beginUtc=DateTimeOffset.UtcNow;
                    var view=await _relay.GetAssistantContextViewAsync(deadline.Token);
                    // Missing view is a transport failure, not opt-out. A valid
                    // disabled view clears the retained background in Observe.
                    // Continue polling without issuing a remote request.
                    _assistantContext.Observe(view,begin,beginUtc,Environment.TickCount64,DateTimeOffset.UtcNow);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
                catch (Exception error) when (IsRecoverable(error) || error is JsonException or ArgumentException or OperationCanceledException)
                { _assistantContext.Clear(); }
                await Task.Delay(1000,token);
            }
        }
        finally { _assistantContextPolling = false; _assistantContext.ClearBackground(); }
    }
}
