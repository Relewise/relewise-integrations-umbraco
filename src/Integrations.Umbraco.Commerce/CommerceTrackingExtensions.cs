using System;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Relewise.Integrations.Umbraco.Commerce.Tracking;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Notifications;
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
    /// Track full basket snapshots, finalized orders and verified customer identity transitions.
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
        services.AddDataProtection();
        services.TryAddTransient<IRelewiseOrderLineIdResolver, OrderLineIdResolver>();
        services.TryAddTransient<IRelewiseCustomerIdResolver, CustomerIdResolver>();
        services.AddSingleton<CommerceTrackingScope>();
        services.AddScoped<CommerceTracking>();
        services.AddScoped<VisitorIdentity>();
        services.AddTransient<INotificationAsyncHandler<MemberLoginSuccessNotification>, MemberLoginHandler>();

        commerce.WithNotificationEvent<OrderSavingNotification>().RegisterHandler<BasketSavingHandler>();
        commerce.WithNotificationEvent<BasketCommittedNotification>().RegisterHandler<BasketCommittedHandler>();
        commerce.WithNotificationEvent<OrderFinalizedNotification>().RegisterHandler<OrderFinalizedHandler>();
        commerce.WithNotificationEvent<OrderAssignedToCustomerNotification>()
            .RegisterHandler<CustomerAssignedHandler>();

        return commerce;
    }
}
