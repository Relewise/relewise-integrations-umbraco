using System;
using Umbraco.Commerce.Common.Events;

namespace Relewise.Integrations.Umbraco.Commerce.Tracking;

internal sealed class BasketCommittedNotification(Guid orderId, BasketSnapshot? previous) : INotificationEvent
{
    public Guid OrderId { get; } = orderId;
    public BasketSnapshot? Previous { get; } = previous;
}
