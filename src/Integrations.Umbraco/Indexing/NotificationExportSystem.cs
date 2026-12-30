using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Relewise.Client.DataTypes;
using Relewise.Integrations.Umbraco.NotificationHandlers;
using Umbraco.Cms.Core.HostedServices;

namespace Relewise.Integrations.Umbraco.Indexing;

internal sealed class NotificationExportSystem : IExportSystem
{
    private readonly EntityIndexingQueue _queue;

    public bool UsesContentNotifications { get; }
    public bool UsesContentCacheNotifications { get; }

    public NotificationExportSystem(
        NotificationExportOperations operations,
        IBackgroundTaskQueue queue,
        IHostApplicationLifetime lifetime,
        ILogger<EntityIndexingQueue> logger,
        RelewiseUmbracoConfiguration configuration,
        IServiceProvider services)
    {
        UsesContentNotifications = !configuration.UseContentCacheNotifications;
        UsesContentCacheNotifications = configuration.UseContentCacheNotifications &&
                                        !configuration.DisableContentCacheExports;

        ContentCacheExportPolicy? cachePolicy = UsesContentCacheNotifications
            ? ActivatorUtilities.CreateInstance<ContentCacheExportPolicy>(services)
            : null;
        _queue = new EntityIndexingQueue(operations, queue, lifetime, logger, cachePolicy);
    }

    public Task ExportAsync(
        IEnumerable<Guid> keys,
        ContentUpdate.UpdateKind? updateKind,
        long? version,
        CancellationToken token) => _queue.ExportAsync(keys, updateKind, version, token);

    public Task RebuildAsync(bool permanentlyDelete, CancellationToken token) =>
        _queue.RebuildAsync(permanentlyDelete, token);

    public Task ApplyChangesAsync(IEnumerable<ExportChange> changes, CancellationToken token) =>
        _queue.ApplyChangesAsync(changes, token);

    public void EnqueueChanges(IEnumerable<ExportChange> changes) => _queue.EnqueueChanges(changes);

    public void EnqueueDeletion(DeletedEntity[] entities, Guid[] parents) => _queue.EnqueueDeletion(entities, parents);
}
