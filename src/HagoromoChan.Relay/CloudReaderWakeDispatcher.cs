namespace HagoromoChan.Relay;

// Dedicated client instance keeps callback verification and route-specific
// signing rotation independent of the existing Dot subscription.
public sealed class CloudReaderWakeDispatcher(CloudReaderGateway gateway,
    CloudReaderMcpHandler reader) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            await DispatchOnceAsync(stoppingToken);
            await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
        }
    }

    public async Task DispatchOnceAsync(CancellationToken cancellationToken)
    {
        if (gateway.NextWake() is not { } next) return;
        try { await reader.SendWakeAsync(next.Subscription, next.Wake, cancellationToken); }
        catch (WebhookDeliveryException error) { gateway.WakeFailed(next.Wake, error.Retryable); }
    }
}
