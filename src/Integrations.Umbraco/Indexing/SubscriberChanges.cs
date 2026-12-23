using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Logging;

namespace Relewise.Integrations.Umbraco.Indexing;

// Owned by the queue under its lock. Keep only the keys and scope needed to reread the published cache.
internal sealed class SubscriberChanges(
    ContentCacheExportPolicy policy,
    ILogger logger,
    Action<ExportChange[]>? recover = null)
{
    private const int Capacity = 10_000;
    private readonly LinkedList<Entry> _recent = new();
    private readonly Dictionary<Guid, LinkedListNode<Entry>> _byKey = new();
    private readonly TimeSpan _retention = policy.Retention;
    private bool _warned;

    public bool AwaitingElection { get; set; }

    public int Count => _recent.Count;

    public void Remember(ExportChange[] changes, bool interrupted = false)
    {
        Expire();
        long now = policy.Timestamp;
        foreach (ExportChange change in changes)
        {
            if (_byKey.TryGetValue(change.Id, out LinkedListNode<Entry>? existing))
            {
                _recent.Remove(existing);
                existing.Value = new Entry(
                    change.PreserveScope(existing.Value.Change),
                    now,
                    interrupted || existing.Value.Interrupted);
                _recent.AddLast(existing);
                continue;
            }

            if (_recent.Count == Capacity)
            {
                // Prefer the latest edits, which are most likely to have missed the previous publisher.
                Forget(_recent.First!.Value.Change.Id);
                if (!_warned)
                {
                    _warned = true;
                    logger.LogWarning("Subscriber refresh capacity exceeded. Verify changes after publisher failover.");
                }
            }

            _byKey.Add(change.Id, _recent.AddLast(new Entry(change, now, interrupted)));
        }
    }

    public void Forget(Guid key)
    {
        if (_byKey.Remove(key, out LinkedListNode<Entry>? node))
            _recent.Remove(node);
    }

    public void Expire()
    {
        List<ExportChange>? expired = null;
        while (_recent.First is { } first && policy.Elapsed(first.Value.Seen) >= _retention)
        {
            if (AwaitingElection)
            {
                logger.LogWarning("Startup refreshes expired before election. Run an export on the publisher.");
                AwaitingElection = false;
            }

            if (first.Value.Interrupted)
                (expired ??= []).Add(first.Value.Change);

            Forget(first.Value.Change.Id);
        }

        if (expired != null)
            recover?.Invoke([.. expired]);

        if (_recent.Count < Capacity)
            _warned = false;
    }

    public ExportChange[] Take()
    {
        Expire();
        ExportChange[] changes = [.. _recent.Select(item => item.Change)];
        AwaitingElection = false;
        _recent.Clear();
        _byKey.Clear();
        return changes;
    }

    private readonly record struct Entry(ExportChange Change, long Seen, bool Interrupted);
}
