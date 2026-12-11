using System.Threading;
using System.Threading.Tasks;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Notifications;

namespace Relewise.Integrations.Umbraco.Commerce.Tracking;

internal sealed class MemberLoginHandler(CommerceTrackingScope scope)
    : INotificationAsyncHandler<MemberLoginSuccessNotification>
{
    public Task HandleAsync(MemberLoginSuccessNotification notification, CancellationToken token)
    {
        return scope.RunAsync(
            nameof(MemberLoginSuccessNotification),
            orderId: null,
            tracking => tracking.MemberLoginAsync(notification.MemberKey, token));
    }
}
