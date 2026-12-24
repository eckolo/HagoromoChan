namespace HagoromoChan.Relay;

// Dedicated client instance keeps callback verification and route-specific
// signing rotation independent of the existing Dot subscription.
public sealed class CloudReaderWakeDispatcher(CloudReaderGateway gateway,
    CloudReaderMcpHandler reader, ILogger<CloudReaderWakeDispatcher>? logger = null) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await DispatchOnceAsync(stoppingToken); }
            catch (Exception error) when (error is Microsoft.Data.Sqlite.SqliteException or FormatException or IOException)
            {
                // A storage failure in the optional reader must not stop the
                // normal relay process. Do not log URLs, keys or record content.
                logger?.LogWarning("Cloud reader registration or delivery storage failed: {Reason}", error.GetType().Name);
            }
            await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
        }
    }

    public async Task DispatchOnceAsync(CancellationToken cancellationToken)
    {
        if (gateway.NextWake() is not { } next) return;
        try { await reader.SendWakeAsync(next.Subscription, next.Wake, cancellationToken); }
        catch (WebhookDeliveryException error) { gateway.WakeFailed(next.Wake, error.Retryable, error.Reason == "callback_expired"); }
    }
}
