using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Relewise.Client.DataTypes;
using Relewise.Integrations.Umbraco.Mapping;
using Relewise.Integrations.Umbraco.NotificationHandlers;
using Umbraco.Cms.Core.HostedServices;

namespace Relewise.Integrations.Umbraco.Indexing;

// Umbraco owns the worker. Only immutable change records/identities are retained between callbacks.
internal sealed class EntityIndexingQueue(
    IEntityIndexingOperations indexing,
    IBackgroundTaskQueue queue,
    IHostApplicationLifetime lifetime,
    ILogger<EntityIndexingQueue> logger,
    ContentCacheExportPolicy? cachePolicy)
{
    // Retain the constructor used by the separately packaged Search integration.
    public EntityIndexingQueue(
        IEntityIndexingOperations indexing,
        IBackgroundTaskQueue queue,
        IHostApplicationLifetime lifetime,
        ILogger<EntityIndexingQueue> logger)
        : this(indexing, queue, lifetime, logger, cachePolicy: null)
    {
    }

    public const int BatchSize = 100;
    private readonly Lock _sync = new();
    private readonly Queue<Work> _pending = new();
    private readonly SemaphoreSlim _processing = new(1, 1);
    private readonly AsyncLocal<Execution?> _execution = new();
    private SubscriberChanges? _subscriber;
    private PendingChanges? _tail;
    private bool _flushQueued;
    private bool? _wasOwner;
    private bool _reportedExpiry;

    public Task ApplyChangesAsync(IEnumerable<ExportChange> changes, CancellationToken token)
    {
        ExportChange[][] batches = [.. changes.Chunk(BatchSize)];

        // Umbraco already scheduled this work; use the same writer without another background handoff.
        return ExecuteAsync(async cancellation =>
        {
            foreach (ExportChange[] batch in batches)
            {
                cancellation.ThrowIfCancellationRequested();
                await indexing.ApplyChangesAsync(new ExportBatch(batch), cancellation);
            }
        }, token);
    }

    // Called under _sync. Drain before accepting newer edits so the writer coalesces them by key.
    private bool TryResumeExports()
    {
        if (cachePolicy == null)
            return true;

        bool? owner = cachePolicy.Ownership;
        _wasOwner = owner ?? _wasOwner;
        if (owner == true)
        {
            if (_subscriber != null)
                AppendChanges(_subscriber.Take());

            _reportedExpiry = false;
            return true;
        }

        if (owner == false && _subscriber != null)
            _subscriber.AwaitingElection = false;

        return false;
    }

    public void EnqueueChanges(IEnumerable<ExportChange> changes)
    {
        ExportChange[] snapshot = [.. changes];
        if (snapshot.Length == 0)
            return;

        lock (_sync)
        {
            if (!TryResumeExports())
            {
                RememberSubscriberChanges(snapshot, interrupted: _wasOwner == true);
                return;
            }

            AppendChanges(snapshot);
        }

        ScheduleFlush(allowBatching: true);
    }

    private void AppendChanges(ExportChange[] changes)
    {
        if (changes.Length == 0)
            return;

        if (_tail == null)
        {
            _tail = new PendingChanges();
            _pending.Enqueue(_tail);
        }

        foreach (ExportChange change in changes)
            _tail.Add(change);
    }

    private async Task ApplyQueuedChangesAsync(ExportChange[] changes, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (cachePolicy == null)
        {
            await indexing.ApplyChangesAsync(new ExportBatch(changes), token);
            return;
        }

        var ownership = new CacheExportOwnership(cachePolicy);
        var batch = new ExportBatch(changes) { Ownership = ownership };
        try
        {
            await ownership.ApplyAsync(indexing, batch, token);
        }
        catch (Exception) when (ownership.Lost && !token.IsCancellationRequested)
        {
            lock (_sync)
                RememberSubscriberChanges([.. batch.Unconfirmed], interrupted: true);
        }
    }

    private void RememberSubscriberChanges(ExportChange[] changes, bool interrupted)
    {
        if (_subscriber == null)
        {
            _subscriber = new SubscriberChanges(cachePolicy!, logger, WarnReplayExpired)
            {
                AwaitingElection = _wasOwner == null
            };
            // Do not keep the incoming Umbraco request or its ambient scope alive during election.
            using (ExecutionContext.SuppressFlow())
                _ = WatchPromotionAsync(_subscriber, lifetime.ApplicationStopping);
        }

        _subscriber.Remember(changes, interrupted);
    }

    private void WarnReplayExpired()
    {
        if (!_reportedExpiry)
        {
            _reportedExpiry = true;
            logger.LogWarning(
                "Automatic replay expired for unconfirmed changes. Run Export all mapped entities " +
                "on the publisher and verify permanent deletions separately.");
        }
    }

    private async Task WatchPromotionAsync(SubscriberChanges subscriber, CancellationToken token)
    {
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), token).ConfigureAwait(false);

                bool finished;
                lock (_sync)
                {
                    token.ThrowIfCancellationRequested();
                    if (!TryResumeExports())
                        subscriber.Expire();

                    finished = subscriber.Count == 0;
                    if (finished)
                        _subscriber = null;
                }

                ScheduleFlush(allowBatching: finished);
                if (finished)
                    return;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // The next process starts with an empty in-memory queue.
        }
        catch (Exception error)
        {
            lock (_sync)
            {
                _subscriber = null;
            }

            logger.LogError(error, "Could not check publisher ownership. Verify changes after failover.");
        }
    }

    public void EnqueueDeletion(DeletedEntity[] entities, Guid[] parents)
    {
        var snapshot = new Deletion([.. entities], [.. parents]);

        lock (_sync)
        {
            if (_subscriber != null)
            {
                foreach (DeletedEntity entity in snapshot.Entities)
                    _subscriber.Forget(entity.NodeKey);
            }

            _tail = null;
            _pending.Enqueue(snapshot);
        }

        ScheduleFlush(allowBatching: parents.Length == 0);
    }

    public Task ExportAsync(
        IEnumerable<Guid> keys,
        ContentUpdate.UpdateKind? updateKind = null,
        long? version = null,
        CancellationToken token = default)
    {
        Guid[] identities = [.. keys];

        return ExecuteAsync(cancellation => indexing.ExportAsync(identities, updateKind, version, cancellation), token);
    }

    public Task RebuildAsync(bool permanentlyDelete = false, CancellationToken token = default) =>
        ExecuteAsync(cancellation => indexing.RebuildAsync(permanentlyDelete, cancellation), token);

    public async Task ExecuteAsync(Func<CancellationToken, Task> action, CancellationToken token)
    {
        if (_execution.Value is { Active: true })
        {
            throw new InvalidOperationException(
                "An explicit export or rebuild cannot be started recursively from an indexing mapper or converter.");
        }

        // Queued work retains the caller's token; the linked source belongs only to this wait.
        var boundary = new Boundary(action, token);

        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.ApplicationStopping);

        waiting.Token.ThrowIfCancellationRequested();

        lock (_sync)
        {
            if (_subscriber != null)
                TryResumeExports();

            _tail = null;
            _pending.Enqueue(boundary);
        }

        // A rebuild may itself run on Umbraco's worker: execute inline rather than awaiting that same queue.
        try
        {
            await _processing.WaitAsync(waiting.Token);

            try
            {
                while (!boundary.Completion.Task.IsCompleted)
                {
                    // Finish the current operation's scope before returning, but leave other callers' queued work
                    // intact.
                    waiting.Token.ThrowIfCancellationRequested();

                    await ProcessAsync(
                        TakeNext() ?? throw new InvalidOperationException("The queued indexing operation is missing."),
                        lifetime.ApplicationStopping);
                }
            }
            finally
            {
                _processing.Release();
            }

            await boundary.Completion.Task;
        }
        catch (OperationCanceledException) when (waiting.IsCancellationRequested)
        {
            // Another writer may already be using the caller's scope. Wait for it to finish in that case.
            if (boundary.TakeAction() == null)
            {
                await boundary.Completion.Task;
                return;
            }

            boundary.Completion.TrySetCanceled(waiting.Token);

            throw;
        }
    }

    // There is at most one outstanding flush in Umbraco's queue. Do not invoke the queue under _sync.
    private void ScheduleFlush(bool allowBatching = false)
    {
        lock (_sync)
        {
            if (allowBatching)
                cachePolicy?.RecordChange();

            if (_flushQueued || _pending.Count == 0)
            {
                return;
            }

            _flushQueued = true;
        }

        _ = ScheduleAsync(allowBatching, lifetime.ApplicationStopping);
    }

    private async Task ScheduleAsync(bool allowBatching, CancellationToken token)
    {
        try
        {
            if (allowBatching && cachePolicy != null)
                await cachePolicy.WaitForBatchAsync(token).ConfigureAwait(false);

            for (var attempt = 0; ; attempt++)
            {
                token.ThrowIfCancellationRequested();

                try
                {
                    queue.QueueBackgroundWorkItem(FlushAsync);
                    return;
                }
                catch (Exception error) when (attempt < 2 && !token.IsCancellationRequested)
                {
                    logger.LogWarning(error, "Retrying scheduling of pending Relewise exports.");
                    await Task.Delay(TimeSpan.FromMilliseconds(250 << attempt), token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Umbraco is stopping.
        }
        catch (Exception error)
        {
            lock (_sync)
            {
                _flushQueued = false;
            }

            logger.LogError(
                error,
                "Could not schedule exports. Run Export all mapped entities in the Relewise dashboard " +
                "and verify permanent deletions separately.");
        }
    }

    private async Task FlushAsync(CancellationToken token)
    {
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.ApplicationStopping);

        var entered = false;

        try
        {
            await _processing.WaitAsync(stopping.Token);

            entered = true;

            Work? work = TakeNext();

            if (work != null)
            {
                await ProcessAsync(work, stopping.Token);
            }
        }
        finally
        {
            if (entered)
            {
                _processing.Release();
            }

            lock (_sync)
            {
                _flushQueued = false;
            }

            if (!lifetime.ApplicationStopping.IsCancellationRequested)
            {
                ScheduleFlush();
            }
        }
    }

    private Work? TakeNext()
    {
        lock (_sync)
        {
            if (!_pending.TryPeek(out Work? work))
                return null;

            if (work is Deletion { Parents.Length: 0 })
                return TakeDeletionBatch();

            if (work is not PendingChanges pending)
                return _pending.Dequeue();

            Changes batch = pending.TakeBatch();
            if (pending.IsEmpty)
            {
                _pending.Dequeue();
                if (ReferenceEquals(pending, _tail))
                    _tail = null;
            }

            return batch;
        }
    }

    // Umbraco can notify once per deleted child. Never cross a parent refresh or an explicit operation.
    private Deletion TakeDeletionBatch()
    {
        var first = (Deletion)_pending.Dequeue();
        List<DeletedEntity>? combined = null;
        while (_pending.TryPeek(out Work? work) && work is Deletion { Parents.Length: 0 } next &&
               (combined?.Count ?? first.Entities.Length) + next.Entities.Length <= BatchSize)
        {
            combined ??= [.. first.Entities];
            combined.AddRange(next.Entities);
            _pending.Dequeue();
        }

        return combined == null ? first : new Deletion([.. combined], []);
    }

    private async Task ProcessAsync(
        Work work,
        CancellationToken token)
    {
        Execution? previous = _execution.Value;
        var current = new Execution();

        _execution.Value = current;

        try
        {
            switch (work)
            {
                case Changes changes:
                    await ApplyQueuedChangesAsync(changes.Items, token);
                    break;
                case Deletion deletion:
                    if (deletion.Entities.Length > 0)
                        await indexing.DeleteAsync(deletion.Entities, token);

                    if (deletion.Parents.Length > 0)
                    {
                        await indexing.ExportAsync(deletion.Parents, token: token);
                    }

                    break;
                case Boundary boundary:
                    Func<CancellationToken, Task>? action = boundary.TakeAction();
                    using (var linked = CancellationTokenSource.CreateLinkedTokenSource(token, boundary.Token))
                    {
                        if (action == null || linked.IsCancellationRequested)
                        {
                            boundary.Completion.TrySetCanceled(linked.Token);
                            break;
                        }

                        await action(linked.Token);
                    }

                    boundary.Completion.TrySetResult();
                    break;
            }
        }
        catch (Exception error)
        {
            var mapping = error as EntityMappingException;
            Exception cause = mapping?.InnerException ?? error;
            bool cancelled =
                error is OperationCanceledException &&
                (token.IsCancellationRequested || work is Boundary { Token.IsCancellationRequested: true });

            if (work is Boundary boundary)
            {
                if (cancelled)
                {
                    boundary.Completion.TrySetCanceled(boundary.Token.IsCancellationRequested ? boundary.Token : token);
                }
                else
                {
                    boundary.Completion.TrySetException(cause);
                    // Observe even if its caller cancelled while waiting for the writer.
                    _ = boundary.Completion.Task.Exception;
                }
            }

            if (!cancelled || (work is not Boundary && !lifetime.ApplicationStopping.IsCancellationRequested))
            {
                const string guidance = "Fix the cause and run Export all mapped entities in the " +
                                        "Relewise dashboard. Verify permanent deletions separately.";
                if (mapping != null)
                {
                    logger.LogError(
                        cause,
                        "Relewise mapping failed for node {NodeKey} ({DocumentTypeAlias}). " + guidance,
                        mapping.NodeKey,
                        mapping.DocumentTypeAlias);
                }
                else
                {
                    logger.LogError(error, "Relewise indexing failed. " + guidance);
                }
            }
        }
        finally
        {
            current.Active = false;

            _execution.Value = previous;
        }
    }

    private sealed class Execution
    {
        public volatile bool Active = true;
    }

    private abstract record Work;

    // Coalesce only work still waiting between two deletion or explicit export boundaries.
    private sealed record PendingChanges : Work
    {
        private readonly Queue<Guid> _order = new();
        private readonly Dictionary<Guid, ExportChange> _changes = new();

        public bool IsEmpty => _order.Count == 0;

        public void Add(ExportChange change)
        {
            if (_changes.TryAdd(change.Id, change))
            {
                _order.Enqueue(change.Id);
                return;
            }

            _changes[change.Id] = change.PreserveScope(_changes[change.Id]);
        }

        public Changes TakeBatch()
        {
            var items = new ExportChange[Math.Min(BatchSize, _order.Count)];
            for (var i = 0; i < items.Length; i++)
            {
                Guid key = _order.Dequeue();
                items[i] = _changes[key];
                _changes.Remove(key);
            }

            return new Changes(items);
        }
    }

    private sealed record Changes(ExportChange[] Items) : Work;

    private sealed record Deletion(DeletedEntity[] Entities, Guid[] Parents) : Work;

    private sealed record Boundary : Work
    {
        private Func<CancellationToken, Task>? _action;

        public Boundary(Func<CancellationToken, Task> action, CancellationToken token)
        {
            _action = action;
            Token = token;
        }

        public CancellationToken Token { get; }

        public Func<CancellationToken, Task>? TakeAction() => Interlocked.Exchange(ref _action, null);

        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
