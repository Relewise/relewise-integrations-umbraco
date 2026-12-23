using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Relewise.Integrations.Umbraco.NotificationHandlers;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Services;

namespace Relewise.Integrations.Umbraco.Indexing;

// Accessed exclusively by the serialized writer. Never keep mapped payloads, scopes or callbacks.
internal sealed class FailedExportBuffer(ILogger logger)
{
    private const int Capacity = 10_000;
    private readonly Dictionary<Guid, ExportChangeImpact> _changes = new();
    private readonly HashSet<DeletedEntity> _deletions = [];
    private readonly HashSet<Guid> _refreshKeys = [];
    private bool _overflowReported;

    public async Task ApplyAsync(
        IEntityIndexingOperations indexing,
        ExportBatch batch,
        CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            if (batch.Ownership == null)
            {
                await indexing.ApplyChangesAsync(batch, token);
            }
            else
            {
                await batch.Ownership.ApplyAsync(indexing, batch, token);
            }
        }
        catch
        {
            ExportChange[] pending = batch.Changes;
            if (batch.Remaining != null)
            {
                CompleteChanges(batch);
                pending = [.. batch.Remaining.Select(key => new ExportChange(key, ExportChangeImpact.Refresh))];
            }

            if (!token.IsCancellationRequested && batch.Ownership?.TryDefer(pending) == true)
                return;

            RememberChanges(pending);
            throw;
        }

        CompleteChanges(batch);
        if (batch.MappingErrors.Count > 0)
            throw new AggregateException("Some Umbraco nodes could not be mapped.", batch.MappingErrors.Values);
    }

    private void CompleteChanges(ExportBatch batch)
    {
        if (_deletions.Count > 0)
        {
            HashSet<Guid> refreshed = [.. batch.Delivered];
            _deletions.RemoveWhere(entity => refreshed.Contains(entity.NodeKey));
        }

        if (_changes.Count > 0 || _refreshKeys.Count > 0)
            CompleteRefresh(batch.Delivered);

        foreach (ExportChange change in batch.Changes)
        {
            if (change.Impact != ExportChangeImpact.Refresh ||
                _changes.GetValueOrDefault(change.Id) == ExportChangeImpact.Refresh)
                _changes.Remove(change.Id);

            _refreshKeys.Remove(change.Id);
        }

        if (batch.MappingErrors.Count > 0)
        {
            RememberChanges(batch.MappingErrors.Keys.Select(key =>
                new ExportChange(key, ExportChangeImpact.Refresh)));
        }
    }

    public void CompleteRebuild(bool permanentlyDelete)
    {
        _changes.Clear();
        _refreshKeys.Clear();
        if (permanentlyDelete)
            _deletions.Clear();
    }

    public void CompleteRefresh(IEnumerable<Guid> keys)
    {
        foreach (Guid key in keys)
        {
            if (_changes.GetValueOrDefault(key) == ExportChangeImpact.Refresh)
                _changes.Remove(key);

            _refreshKeys.Remove(key);
        }
    }

    public async Task DeleteAsync(
        IEntityIndexingOperations indexing,
        DeletedEntity[] entities,
        CancellationToken token)
    {
        var batch = new DeletionBatch(entities);
        try
        {
            token.ThrowIfCancellationRequested();
            await indexing.DeleteAsync(batch, token);
        }
        catch
        {
            CompleteDeletion(entities, batch.Completed);
            foreach (DeletedEntity entity in entities.Skip(batch.Completed))
            {
                if (HasCapacity())
                    _deletions.Add(entity);
            }

            throw;
        }

        CompleteDeletion(entities, entities.Length);
    }

    private void CompleteDeletion(DeletedEntity[] entities, int count)
    {
        for (var index = 0; index < count; index++)
        {
            DeletedEntity entity = entities[index];
            _deletions.Remove(entity);
            _refreshKeys.Remove(entity.NodeKey);
            if (_changes.GetValueOrDefault(entity.NodeKey) == ExportChangeImpact.Refresh)
                _changes.Remove(entity.NodeKey);
        }
    }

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

    public void RememberParents(Guid[] parents)
    {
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
        var errors = new List<Exception>();

        async Task AttemptAsync(Func<Task> action)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                await action();
            }
            catch (Exception error) when (!token.IsCancellationRequested)
            {
                // A failed batch stays pending. Independent batches must still get their turn.
                errors.Add(error);
            }
        }

        foreach (DeletedEntity[] batch in _deletions.ToArray().Chunk(batchSize))
            await AttemptAsync(() => RecoverDeletionsAsync(indexing, content, batch, token));

        foreach (Guid[] batch in _refreshKeys.ToArray().Chunk(batchSize))
        {
            await AttemptAsync(async () =>
            {
                await indexing.ExportAsync(batch, token: token);
                CompleteRefresh(batch);
            });
        }

        foreach (Guid[] batch in _changes.Keys.ToArray().Chunk(batchSize))
        {
            if (policy != null && !policy.IsOwner)
            {
                errors.Add(new InvalidOperationException("Only the Umbraco publisher can recover cache exports."));
                break;
            }

            await AttemptAsync(() =>
            {
                // An earlier recovered branch may have covered some of these keys.
                Guid[] pending = [.. batch.Where(_changes.ContainsKey)];
                if (pending.Length == 0)
                    return Task.CompletedTask;

                var changes = new ExportBatch(CurrentChanges(content, pending, token))
                {
                    Recovering = true,
                    Ownership = policy == null ? null : new CacheExportOwnership(policy)
                };
                return ApplyAsync(indexing, changes, token);
            });
        }

        if (errors.Count == 1)
            ExceptionDispatchInfo.Throw(errors[0]);

        if (errors.Count > 1)
            throw new AggregateException("Multiple Relewise recovery batches failed.", errors);
    }

    private async Task RecoverDeletionsAsync(
        IEntityIndexingOperations indexing,
        IContentService content,
        DeletedEntity[] batch,
        CancellationToken token)
    {
        HashSet<Guid> existing = [.. ReadNodes(content, [.. batch.Select(entity => entity.NodeKey)])
            .Select(node => node.Key)];
        DeletedEntity[] missing = [.. batch.Where(entity => !existing.Contains(entity.NodeKey))];
        foreach (DeletedEntity restored in batch.Except(missing))
        {
            _deletions.Remove(restored);
            _refreshKeys.Add(restored.NodeKey);
        }

        if (missing.Length > 0)
        {
            await DeleteAsync(indexing, missing, token);
        }
    }

    private ExportChange[] CurrentChanges(IContentService content, Guid[] batch, CancellationToken token)
    {
        // The published Search strategy may ignore a draft refresh. Explicitly reconcile removals.
        HashSet<Guid> publishedKeys = [.. ReadNodes(content, batch)
            .Where(node => node.Published && !node.Trashed)
            .Select(node => node.Key)];
        var current = new ExportChange[batch.Length];
        for (var index = 0; index < batch.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            Guid key = batch[index];
            bool published = publishedKeys.Contains(key);
            ExportChangeImpact impact = published ? _changes[key] : ExportChangeImpact.Remove;
            current[index] = new ExportChange(key, impact, published);
        }

        return current;
    }

    private static IEnumerable<IContent> ReadNodes(IContentService content, Guid[] keys)
    {
        if (keys.Length > 1)
            return content.GetByIds(keys);

        return content.GetById(keys[0]) is { } node ? [node] : [];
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
