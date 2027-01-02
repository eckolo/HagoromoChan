using System.IO;
using System.Text.Json;
using HagoromoChan.Contracts;

namespace HagoromoChan.Desktop;

public partial class MainWindow
{
    private readonly AssistantContextLocalObservation _assistantContext;
    private AssistantContextWitnessJournal? _assistantWitness;
    private bool _assistantContextPolling;
    private void RecordAssistantWitness(AssistantContextWitness item) => _assistantWitness?.Record(item);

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

    private bool AutomaticAssistantContextOptedIn()
    {
        var managed = !string.IsNullOrEmpty(_managedSession);
        if(managed && (Environment.GetEnvironmentVariable(RuntimeControl.AssistantContextVariable)!="on" ||
            Environment.GetEnvironmentVariable(RuntimeControl.AssistantContextAutomaticVariable)!="on"))return false;
        try
        {
            var root=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"HagoromoChan");
            var name=managed?Environment.GetEnvironmentVariable(RuntimeControl.ProfileNameVariable):null;
            var profile=RuntimeProfile.Resolve(root,name,Environment.GetEnvironmentVariable("HAGOROMO_DATA_DIR"));
            return profile.AssistantContextEnabled && profile.AssistantContextAutomaticEnabled &&
                string.Equals(Path.TrimEndingDirectorySeparator(profile.Root),
                    Path.TrimEndingDirectorySeparator(_runtimeDirectory),StringComparison.OrdinalIgnoreCase);
        }
        catch(Exception error) when(error is IOException or ArgumentException or UnauthorizedAccessException)
        { return false; }
    }

    private bool AssistantContextPresentationActive => _initialized && _mascotFirstFrame && IsVisible &&
        WindowState!=System.Windows.WindowState.Minimized && Opacity>0 && AnimationsEnabled &&
        !_reactionsClosed && !_localExitQueued && !_closing && !_exitRequested && !_restartInFlight && !_sessionEnding;

    // Default OFF: no extra GET. Manual-only opt-in only reads the local mailbox.
    // Automatic opt-in uses a coarse presentation observation, never each motion.
    private async Task PollAssistantContextAsync(CancellationToken token)
    {
        if (!AssistantContextOptedIn()) return;
        try
        {
            _assistantWitness=new AssistantContextWitnessJournal(_runtimeDirectory,AssistantContextWitnessWriter.Desktop);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { /* A diagnostic file cannot prevent the optional presentation loop. */ }
        _assistantContextPolling = true;
        bool automatic=AutomaticAssistantContextOptedIn();
        var pacing=new AssistantContextPresentationRefresh(Environment.TickCount64);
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
                    _assistantContext.Observe(view,begin,beginUtc,Environment.TickCount64,DateTimeOffset.UtcNow);
                    if(automatic && pacing.TryReserve(_assistantContext.RefreshHint, true,
                        AssistantContextPresentationActive,Environment.TickCount64) is Guid session)
                    {
                        // Recheck the local profile only at a prospective coarse
                        // request, and latch an observed opt-out until restart.
                        automatic=AutomaticAssistantContextOptedIn();
                        if(automatic && AssistantContextPresentationActive)
                        {
                            using var requestDeadline=CancellationTokenSource.CreateLinkedTokenSource(token);
                            requestDeadline.CancelAfter(TimeSpan.FromMilliseconds(AssistantContextLocalObservation.MaxRoundTripMs));
                            await _relay.RequestAutomaticAssistantContextAsync(session,requestDeadline.Token);
                        }
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
                catch (Exception error) when (IsRecoverable(error) || error is JsonException or ArgumentException or OperationCanceledException)
                { _assistantContext.Clear(); }
                await Task.Delay(1000,token);
            }
        }
        finally
        {
            _assistantContextPolling = false; _assistantContext.ClearBackground();
            var journal=_assistantWitness;
            _assistantWitness=null;
            if(journal is not null) await journal.DisposeAsync();
        }
    }
}
