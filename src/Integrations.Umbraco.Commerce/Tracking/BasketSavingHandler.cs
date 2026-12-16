using System.Threading;
using System.Threading.Tasks;
using Umbraco.Commerce.Common.Events;
using Umbraco.Commerce.Core.Events.Notification;

namespace Relewise.Integrations.Umbraco.Commerce.Tracking;

internal sealed class BasketSavingHandler(CommerceTrackingScope scope)
    : NotificationEventHandlerBase<OrderSavingNotification>
{
    public override Task HandleAsync(OrderSavingNotification notification, CancellationToken token)
    {
        return scope.RunAsync(
            nameof(OrderSavingNotification),
            notification.Order.Id,
            tracking => tracking.SavingAsync(notification.Order, token));
    }
}
