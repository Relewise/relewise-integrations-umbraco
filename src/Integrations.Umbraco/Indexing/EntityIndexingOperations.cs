using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Relewise.Client;
using Relewise.Client.DataTypes;
using Relewise.Client.Extensions;
using Relewise.Integrations.Umbraco.NotificationHandlers;
using Umbraco.Cms.Core.Services;

namespace Relewise.Integrations.Umbraco.Indexing;

// The serialized writer shares delivery and versioning across notification and Search exports.
internal abstract class EntityIndexingOperations(IServiceScopeFactory scopeFactory, TimeProvider? clock)
    : IEntityIndexingOperations
{
    private long _lastAutomaticVersion;
    private long _lastExportVersion;

    protected IServiceScopeFactory ScopeFactory { get; } = scopeFactory;

    public Task ApplyChangesAsync(ExportChange[] changes, CancellationToken token) =>
        ApplyChangesAsync(new ExportBatch(changes), token);

    public Task DeleteAsync(IEnumerable<DeletedEntity> deleted, CancellationToken token) =>
        DeleteAsync(new DeletionBatch([.. deleted]), token);

    public Task ExportAsync(
        IEnumerable<Guid> keys,
        ContentUpdate.UpdateKind? contentUpdateKind = null,
        long? feedVersion = null,
        CancellationToken token = default)
    {
        return RunAsync(keys, rebuild: false, permanentlyDelete: false, contentUpdateKind, feedVersion, token: token);
    }

    public Task RebuildAsync(bool permanentlyDelete = false, CancellationToken token = default)
    {
        return RunAsync([], rebuild: true, permanentlyDelete: permanentlyDelete, token: token);
    }

    public Task ApplyChangesAsync(ExportBatch batch, CancellationToken token)
    {
        return RunAsync([], rebuild: false, permanentlyDelete: false, batch: batch, token: token);
    }

    public async Task DeleteAsync(DeletionBatch batch, CancellationToken token)
    {
        if (batch.Entities.Length == 0)
            return;

        token.ThrowIfCancellationRequested();

        await using AsyncServiceScope scope = ScopeFactory.CreateAsyncScope();

        var clients = scope.ServiceProvider.GetRequiredService<IRelewiseClientFactory>();
        ITracker tracker = IntegrationTransport.GetTracker(clients, scope.ServiceProvider);

        await batch.SendAsync(clients, tracker, token);
    }

    protected abstract Task RunAsync(
        IEnumerable<Guid> keys,
        bool rebuild,
        bool permanentlyDelete,
        ContentUpdate.UpdateKind? contentUpdateKind = null,
        long? feedVersion = null,
        ExportBatch? batch = null,
        CancellationToken token = default);

    protected static (Guid[] Keys, bool Delete)[] ResolveRemovals(
        IContentService content,
        Guid[] unavailable,
        CancellationToken token)
    {
        if (unavailable.Length == 1)
            return [(unavailable, content.GetById(unavailable[0]) == null)];

        var existing = new HashSet<Guid>();
        foreach (Guid[] batch in unavailable.Chunk(500))
        {
            token.ThrowIfCancellationRequested();
            existing.UnionWith(content.GetByIds(batch).Select(item => item.Key));
        }

        return unavailable.GroupBy(key => !existing.Contains(key))
            .Select(group => (group.ToArray(), group.Key))
            .ToArray();
    }

    protected long NextVersion(long? feedVersion)
    {
        if (feedVersion.HasValue)
        {
            _lastExportVersion = feedVersion.Value;
            return _lastExportVersion;
        }

        long now = (clock ?? TimeProvider.System).GetUtcNow().ToUnixTimeMilliseconds();
        _lastAutomaticVersion = Math.Max(now, _lastAutomaticVersion + 1);
        if (_lastAutomaticVersion == _lastExportVersion)
            _lastAutomaticVersion++;

        _lastExportVersion = _lastAutomaticVersion;
        return _lastExportVersion;
    }
}
