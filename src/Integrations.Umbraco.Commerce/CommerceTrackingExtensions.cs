using System;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Relewise.Integrations.Umbraco.Commerce.Tracking;
using Umbraco.Commerce.Core;
using Umbraco.Commerce.Core.Events.Notification;
using Umbraco.Commerce.Extensions;

namespace Relewise.Integrations.Umbraco.Commerce;

/// <summary>
/// Registers opt-in behavioral tracking for Umbraco Commerce.
/// </summary>
public static class CommerceTrackingExtensions
{
    /// <summary>
    /// Track full basket snapshots and finalized orders using the site's user locator.
    /// </summary>
    public static IUmbracoCommerceBuilder AddRelewiseTracking(this IUmbracoCommerceBuilder commerce)
    {
        ArgumentNullException.ThrowIfNull(commerce);

        IServiceCollection services = commerce.Services;
        if (services.Any(descriptor => descriptor.ServiceType == typeof(CommerceTracking)))
        {
            return commerce;
        }

        services.AddHttpContextAccessor();
        services.TryAddTransient<IRelewiseOrderLineIdResolver, OrderLineIdResolver>();
        services.AddSingleton<CommerceTrackingScope>();
        services.AddScoped<CommerceTracking>();

        commerce.WithNotificationEvent<OrderSavingNotification>().RegisterHandler<BasketSavingHandler>();
        commerce.WithNotificationEvent<BasketCommittedNotification>().RegisterHandler<BasketCommittedHandler>();
        commerce.WithNotificationEvent<OrderFinalizedNotification>().RegisterHandler<OrderFinalizedHandler>();

        return commerce;
    }
}
