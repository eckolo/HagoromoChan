using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace HagoromoChan.Relay;

public sealed class CloudSendWakeDispatcher(CloudSendGateway gateway,CloudSendMcpHandler sender,
    ILogger<CloudSendWakeDispatcher>? logger=null) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken token)
    {
        while(!token.IsCancellationRequested)
        {
            try
            {
                if(gateway.NextWake() is { } next)
                    await sender.SendWakeAsync(next.Subscription,next.Wake,token);
            }
            catch(OperationCanceledException) when(token.IsCancellationRequested){return;}
            catch(Exception error)
            {
                // No body, secret, destination or request ID in logs. Wake retry
                // is safe, the provider send is not reissued by a consumed claim.
                logger?.LogWarning("Cloud send wake unavailable: {ErrorType}",error.GetType().Name);
            }
            await Task.Delay(TimeSpan.FromSeconds(2),token);
        }
    }
}
