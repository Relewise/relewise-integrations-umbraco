using System.Threading;
using System.Threading.Tasks;
using Umbraco.Commerce.Common.Events;
using Umbraco.Commerce.Core.Events.Notification;

namespace Relewise.Integrations.Umbraco.Commerce.Tracking;

internal sealed class CustomerAssignedHandler(CommerceTrackingScope scope)
    : NotificationEventHandlerBase<OrderAssignedToCustomerNotification>
{
    public override Task HandleAsync(OrderAssignedToCustomerNotification notification, CancellationToken token)
    {
        return scope.RunAsync(
            nameof(OrderAssignedToCustomerNotification),
            notification.Order.Id,
            tracking => tracking.AssignedAsync(
                notification.Order.Id, notification.CustomerReference.To, CancellationToken.None));
    }
}
