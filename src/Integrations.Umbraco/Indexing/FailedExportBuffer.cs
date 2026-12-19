using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Relewise.Integrations.Umbraco.NotificationHandlers;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Sync;

namespace Relewise.Integrations.Umbraco.Indexing;

// Accessed exclusively by the serialized writer. Never keep mapped payloads, scopes or callbacks.
internal sealed class FailedExportBuffer(ILogger logger)
{
    private const int Capacity = 10_000;
    private readonly Dictionary<Guid, ExportChangeImpact> _changes = new();
    private readonly HashSet<DeletedEntity> _deletions = [];
    private readonly HashSet<Guid> _refreshKeys = [];
    private bool _overflowReported;

    public void RememberChanges(IEnumerable<ExportChange> changes)
    {
        foreach (ExportChange change in changes)
        {
            if (_changes.ContainsKey(change.Id))
            {
                if (change.Impact != ExportChangeImpact.Refresh)
                    _changes[change.Id] = ExportChangeImpact.RefreshWithDescendants;
            }
            else if (HasCapacity())
            {
                _changes.Add(change.Id, change.Impact == ExportChangeImpact.Refresh
                    ? ExportChangeImpact.Refresh
                    : ExportChangeImpact.RefreshWithDescendants);
            }
        }
    }

    public void RememberDeletion(DeletedEntity[] entities, Guid[] parents)
    {
        foreach (DeletedEntity entity in entities)
        {
            if (HasCapacity())
                _deletions.Add(entity);
        }

        foreach (Guid parent in parents)
        {
            if (HasCapacity())
                _refreshKeys.Add(parent);
        }
    }

    public async Task RecoverAsync(
        IEntityIndexingOperations indexing,
        IContentService content,
        ContentCacheExportPolicy? policy,
        int batchSize,
        CancellationToken token)
    {
        foreach (DeletedEntity[] batch in _deletions.ToArray().Chunk(batchSize))
        {
            token.ThrowIfCancellationRequested();
            // An ID can be recreated between the original failure and manual recovery.
            DeletedEntity[] missing = [.. batch.Where(entity => content.GetById(entity.NodeKey) == null)];
            foreach (DeletedEntity restored in batch.Except(missing))
            {
                _deletions.Remove(restored);
                _refreshKeys.Add(restored.NodeKey);
            }

            if (missing.Length > 0)
            {
                await indexing.DeleteAsync(missing, token);
                _deletions.ExceptWith(missing);
            }
        }

        foreach (Guid[] batch in _refreshKeys.ToArray().Chunk(batchSize))
        {
            token.ThrowIfCancellationRequested();
            await indexing.ExportAsync(batch, token: token);
            _refreshKeys.ExceptWith(batch);
        }

        foreach (Guid[] batch in _changes.Keys.ToArray().Chunk(batchSize))
        {
            token.ThrowIfCancellationRequested();
            if (policy != null && policy.Role is not (ServerRole.Single or ServerRole.SchedulingPublisher))
                throw new InvalidOperationException("Only the Umbraco publisher can recover cache exports.");

            // The published Search strategy may ignore a draft refresh. Explicitly reconcile removals.
            var current = new ExportChange[batch.Length];
            for (var index = 0; index < batch.Length; index++)
            {
                token.ThrowIfCancellationRequested();
                Guid key = batch[index];
                bool published = content.GetById(key) is { Published: true, Trashed: false };
                ExportChangeImpact impact = published ? _changes[key] : ExportChangeImpact.Remove;
                current[index] = new ExportChange(key, impact, published);
            }

            await indexing.ApplyChangesAsync(current, token);

            foreach (Guid key in batch)
                _changes.Remove(key);
        }
    }

    private bool HasCapacity()
    {
        if (_changes.Count + _deletions.Count + _refreshKeys.Count < Capacity)
        {
            _overflowReported = false;
            return true;
        }

        if (!_overflowReported)
        {
            _overflowReported = true;
            logger.LogError("Relewise recovery capacity exceeded. Run a full export and verify permanent deletions.");
        }

        return false;
    }
}
