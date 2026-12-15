using System.Threading;
using System.Threading.Tasks;
using Umbraco.Commerce.Common.Events;

namespace Relewise.Integrations.Umbraco.Commerce.Tracking;

internal sealed class BasketCommittedHandler(CommerceTrackingScope scope)
    : NotificationEventHandlerBase<BasketCommittedNotification>
{
    public override Task HandleAsync(BasketCommittedNotification notification, CancellationToken token)
    {
        // Commerce can forward the originating request's token. The basket change has already
        // committed, so a disconnect should not prevent the tracking attempt.
        return scope.RunAsync(
            nameof(BasketCommittedNotification),
            notification.OrderId,
            tracking => tracking.SendCartAsync(
                notification.OrderId, notification.Previous, CancellationToken.None));
    }
}
