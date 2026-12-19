using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Relewise.Client.DataTypes;
using Relewise.Integrations.Umbraco.Indexing;
using Relewise.Integrations.Umbraco.NotificationHandlers;
using Relewise.Integrations.Umbraco.Search.Indexing;
using Umbraco.Cms.Core.HostedServices;
using Umbraco.Cms.Core.Services;

namespace Relewise.Integrations.Umbraco.Search;

internal sealed class UmbracoSearchExportSystem : IExportSystem
{
    private readonly EntityIndexingQueue _queue;
    private readonly SearchExportOperations _indexing;
    public bool UsesContentNotifications => false;

    public UmbracoSearchExportSystem(
        SearchExportOperations indexing,
        IBackgroundTaskQueue queue,
        IHostApplicationLifetime lifetime,
        ILogger<EntityIndexingQueue> logger)
    {
        _indexing = indexing;
        _queue = new EntityIndexingQueue(indexing, queue, lifetime, logger);
    }

    public Task RecoverAsync(IContentService content, CancellationToken token) =>
        _queue.RecoverAsync(content, token);

    public Task ExportAsync(
        IEnumerable<Guid> keys,
        ContentUpdate.UpdateKind? updateKind,
        long? version,
        CancellationToken token) => _queue.ExportAsync(keys, updateKind, version, token);

    public Task ApplyDocumentsAsync(ExportSourceBatch documents, CancellationToken token) =>
        _queue.ExecuteAsync(cancellation => _indexing.ApplyDocumentsAsync(documents, cancellation), token);

    public Task RebuildAsync(bool permanentlyDelete, CancellationToken token) =>
        _queue.RebuildAsync(permanentlyDelete, token);

    public Task ApplyChangesAsync(IEnumerable<ExportChange> changes, CancellationToken token) =>
        _queue.ApplyChangesAsync(changes, token);

    public void EnqueueChanges(IEnumerable<ExportChange> changes) => _queue.EnqueueChanges(changes);

    public void EnqueueDeletion(DeletedEntity[] entities, Guid[] parents) => _queue.EnqueueDeletion(entities, parents);
}
