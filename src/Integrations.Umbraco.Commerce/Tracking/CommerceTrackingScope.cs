using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Relewise.Integrations.Umbraco.Commerce.Tracking;

// Commerce registers its notification handlers as singletons. Resolve the site's locator and
// replacement services in the request scope, or own a fresh scope for a background callback.
internal sealed class CommerceTrackingScope(
    IHttpContextAccessor http,
    IServiceScopeFactory scopes,
    ILogger<CommerceTrackingScope> logger)
{
    public async Task RunAsync(string eventType, Guid? orderId, Func<CommerceTracking, Task> handle)
    {
        try
        {
            if (http.HttpContext?.RequestServices is { } services)
            {
                await handle(services.GetRequiredService<CommerceTracking>());
                return;
            }

            await using AsyncServiceScope scope = scopes.CreateAsyncScope();
            await handle(scope.ServiceProvider.GetRequiredService<CommerceTracking>());
        }
        catch (Exception error)
        {
            logger.LogWarning(error, "Relewise Commerce {EventType} failed for order {OrderId}.", eventType, orderId);
        }
    }
}
