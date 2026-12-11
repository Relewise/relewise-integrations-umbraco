using System.Threading;
using System.Threading.Tasks;
using Umbraco.Commerce.Common.Events;

namespace Relewise.Integrations.Umbraco.Commerce.Tracking;

internal sealed class BasketCommittedHandler(CommerceTrackingScope scope)
    : NotificationEventHandlerBase<BasketCommittedNotification>
{
    public override Task HandleAsync(BasketCommittedNotification notification, CancellationToken token)
    {
        return scope.RunAsync(
            nameof(BasketCommittedNotification),
            notification.OrderId,
            tracking => tracking.SendCartAsync(
                notification.OrderId, notification.Previous, CancellationToken.None));
    }
}
