using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Relewise.Client;
using Relewise.Client.Requests;
using Relewise.Integrations.Umbraco.Mapping;

namespace Relewise.Integrations.Umbraco.Indexing;

// Holds delivery progress only while the writer owns the batch. Recovery stores identities, never mapped payloads.
internal sealed class ExportBatch(ExportChange[] changes)
{
    public ExportChange[] Changes { get; } = changes;
    public ExportSourceBatch? Prepared { get; private init; }

    public static ExportBatch FromDocuments(ExportSourceBatch documents)
    {
        ExportChange[] changes = [.. documents.Keys.Select(key =>
            documents.Documents.ContainsKey(key)
                ? new ExportChange(key, ExportChangeImpact.Refresh, Published: true)
                : new ExportChange(key, ExportChangeImpact.Remove))];
        return new ExportBatch(changes) { Prepared = documents };
    }

    public CacheExportOwnership? Ownership { get; init; }
    public bool Recovering { get; init; }
    public Dictionary<Guid, Exception> MappingErrors { get; } = new();
    public IEnumerable<Guid>? Remaining { get; private set; }
    public IEnumerable<ExportChange> Unconfirmed =>
        Remaining?.Select(key => new ExportChange(key, ExportChangeImpact.Refresh)) ?? Changes;

    public IEnumerable<Guid> Delivered { get; private set; } = [];

    public static int RequestLimit(ITracker tracker)
    {
        int limit = tracker.BatchSize;
        return limit > 0 ? limit : 1000;
    }

    public static async Task SendAsync(
        ITracker tracker,
        MappedEntity[] entities,
        Guid[] unavailable,
        ExportBatch? batch,
        CancellationToken token)
    {
        if (entities.Length == 0)
            return;

        int limit = RequestLimit(tracker);

        // Keep each update and its optional enable action together at SDK request boundaries.
        var start = 0;
        while (start < entities.Length)
        {
            token.ThrowIfCancellationRequested();
            int end = start;
            var count = 0;
            while (end < entities.Length)
            {
                int size = entities[end].Synchronize ? 2 : 1;
                if (end > start && count + size > limit)
                    break;

                count += size;
                end++;
            }

            List<Trackable> updates = EntityExportRequests.Updates(new ArraySegment<MappedEntity>(
                entities, start, end - start));
            batch?.Ownership?.Check();
            await tracker.TrackAsync(updates, token);
            start = end;

            // Collection has expanded each branch. Resume with individual nodes, including pending removals.
            if (batch != null)
            {
                batch.Delivered = entities.Take(end).Select(entity => entity.NodeKey);
                batch.Remaining = entities.Skip(end).Select(entity => entity.NodeKey).Concat(unavailable);
            }
        }
    }
}
