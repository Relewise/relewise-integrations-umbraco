// Retain legacy converter registration order; the execution pipeline awaits async built-ins.

#pragma warning disable CS0618
using System;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Relewise.Client;
using Relewise.Client.Extensions;
using Relewise.Client.Extensions.DependencyInjection;
using Relewise.Integrations.Umbraco.Indexing;
using Relewise.Integrations.Umbraco.NotificationHandlers;
using Relewise.Integrations.Umbraco.PropertyValueConverters;
using Relewise.Integrations.Umbraco.Services;
using Umbraco.Cms.Core.DependencyInjection;
using Umbraco.Cms.Core.Notifications;

namespace Relewise.Integrations.Umbraco;

/// <summary>
/// Extensions methods for setting up Relewise in a <see cref="IServiceCollection"/>.
/// </summary>
public static class UmbracoBuilderExtensions
{
    /// <summary>
    /// Registers services and configures <see cref="RelewiseUmbracoOptionsBuilder"/>.
    /// </summary>
    /// <param name="builder">The <see cref="IUmbracoBuilder"/></param>
    /// <param name="configure">A delegate to configure <see cref="RelewiseUmbracoOptionsBuilder"/></param>
    /// <returns>The <see cref="IUmbracoBuilder"/></returns>
    public static IUmbracoBuilder AddRelewise(
        this IUmbracoBuilder builder,
        Action<RelewiseUmbracoOptionsBuilder>? configure = null)
    {
        configure ??= _ => { };

        return builder.AddRelewise((optionsBuilder, _) => configure(optionsBuilder));
    }

    /// <summary>
    /// Registers services and configures <see cref="RelewiseUmbracoOptionsBuilder"/>.
    /// </summary>
    /// <param name="builder">The <see cref="IUmbracoBuilder"/></param>
    /// <param name="configure">A delegate to configure <see cref="RelewiseUmbracoOptionsBuilder"/> which also includes
    /// the <see cref="IServiceProvider"/> if you need to do service lookups part of this configuration.</param>
    /// <returns>The <see cref="IUmbracoBuilder"/></returns>
    public static IUmbracoBuilder AddRelewise(
        this IUmbracoBuilder builder,
        Action<RelewiseUmbracoOptionsBuilder, IServiceProvider> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);

        builder.Services.AddRelewise(x => x.Named.Add(
            Constants.ClientNames.Integration,
            clientOptions =>
            {
                clientOptions.Tracker.Timeout = TimeSpan.FromMinutes(2);
            }));

        // Resolve after all SDK registrations so named integration overrides apply in either registration order.
        builder.Services.TryAddKeyedSingleton<ITracker>(Constants.ClientNames.BehavioralTracking, (services, _) =>
        {
            var clients = services.GetRequiredService<IRelewiseClientFactory>();
            var integration = clients.GetClient<ITracker>(Constants.ClientNames.Integration);

            // A custom tracker owns its delivery policy and may have no corresponding SDK options.
            if (integration.GetType() != typeof(Tracker))
                return integration;

            RelewiseClientOptions options = clients.GetOptions<ITracker>(Constants.ClientNames.Integration);
            return new Tracker(options.DatasetId, options.ApiKey, integration.ServerUrl, TimeSpan.FromSeconds(2))
            {
                OverriddenHttpClient = integration.OverriddenHttpClient,
                UseFastBinarySerializer = integration.UseFastBinarySerializer,
                OutputTraceEnabled = integration.OutputTraceEnabled
            };
        });

        builder.Services.AddSingleton(new RelewiseUmbracoConfiguration.Configure(configure));

        builder.Services.TryAddSingleton(s => new RelewiseUmbracoConfiguration(s));

        builder.Services.TryAddSingleton<IContentMapper, ContentMapper>();
        builder.Services.TryAddSingleton<IExportContentService, ExportContentService>();
        builder.Services.TryAddSingleton<IRelewisePropertyConverter, RelewisePropertyConverter>();
        builder.Services.TryAddSingleton<IRelewiseUserLocator, DefaultAnonymousUserLocator>();

        builder.Services
            .AddValueConverter<TextFieldPropertyValueConverter>()
            .AddValueConverter<RichTextEditorPropertyValueConverter>()
            .AddValueConverter<CheckboxPropertyValueConverter>()
            .AddValueConverter<IntegerPropertyValueConverter>()
            .AddValueConverter<DecimalPropertyValueConverter>()
            .AddValueConverter<TagsPropertyValueConverter>()
            .AddValueConverter<BlockListPropertyValueConverter>();

        builder.AddNotificationHandler<ContentDeletedNotification, DeletedEntityIndexingHandler>();
        builder.Services.AddHttpContextAccessor();
        builder.Services.TryAddSingleton<NotificationExportOperations>();
        builder.Services.TryAddSingleton<NotificationExportSystem>();
        builder.Services.TryAddSingleton<IExportSystem>(services =>
            services.GetRequiredService<RelewiseUmbracoConfiguration>().ExportSystemConfiguration?.Resolve(services)
            ?? services.GetRequiredService<NotificationExportSystem>());
        builder.AddNotificationHandler<ContentPublishedNotification, ContentExportNotificationHandler>();
        builder.AddNotificationHandler<ContentUnpublishedNotification, ContentExportNotificationHandler>();
        builder.AddNotificationHandler<ContentMovedNotification, ContentExportNotificationHandler>();
        builder.AddNotificationHandler<ContentMovedToRecycleBinNotification, ContentExportNotificationHandler>();

        return builder;
    }
}
