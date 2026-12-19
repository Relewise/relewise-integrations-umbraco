using System;
using System.Threading;
using System.Threading.Tasks;
using Relewise.Client;
using Relewise.Client.Extensions;
using Relewise.Integrations.Umbraco.NotificationHandlers;

namespace Relewise.Integrations.Umbraco.Indexing;

internal sealed class DeletionBatch(DeletedEntity[] entities)
{
    public DeletedEntity[] Entities { get; } = entities;
    public int Completed { get; private set; }

    public async Task SendAsync(IRelewiseClientFactory clients, ITracker tracker, CancellationToken token)
    {
        int limit = ExportBatch.RequestLimit(tracker);
        while (Completed < Entities.Length)
        {
            token.ThrowIfCancellationRequested();
            int size = Math.Min(limit, Entities.Length - Completed);
            // Bound the OR filter for availability queries. Owned deletions need no read.
            if (size > 100 && Array.FindIndex(Entities, Completed, size, entity => !entity.Synchronize) >= 0)
                size = 100;

            var chunk = new ArraySegment<DeletedEntity>(Entities, Completed, size);
            await EntityExportDelivery.DeleteAsync(clients, tracker, chunk, token);
            Completed += size;
        }
    }
}
