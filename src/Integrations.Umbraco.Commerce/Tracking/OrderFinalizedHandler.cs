using System.Threading;
using System.Threading.Tasks;
using Umbraco.Commerce.Common.Events;
using Umbraco.Commerce.Core.Events.Notification;

namespace Relewise.Integrations.Umbraco.Commerce.Tracking;

internal sealed class OrderFinalizedHandler(CommerceTrackingScope scope)
    : NotificationEventHandlerBase<OrderFinalizedNotification>
{
    public override Task HandleAsync(OrderFinalizedNotification notification, CancellationToken token)
    {
        return scope.RunAsync(
            nameof(OrderFinalizedNotification),
            notification.Order.Id,
            tracking => tracking.FinalizedAsync(notification.Order, CancellationToken.None));
    }
}
