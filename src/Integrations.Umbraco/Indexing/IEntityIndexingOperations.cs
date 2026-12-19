using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Relewise.Client.DataTypes;
using Relewise.Integrations.Umbraco.NotificationHandlers;

namespace Relewise.Integrations.Umbraco.Indexing;

internal interface IEntityIndexingOperations
{
    // Previously shipped Search packages implement the array and enumerable overloads.
    Task ApplyChangesAsync(ExportChange[] changes, CancellationToken token);
    Task DeleteAsync(IEnumerable<DeletedEntity> deleted, CancellationToken token);

    Task ApplyChangesAsync(ExportBatch batch, CancellationToken token) => ApplyChangesAsync(batch.Changes, token);
    Task DeleteAsync(DeletionBatch batch, CancellationToken token) => DeleteAsync(batch.Entities, token);

    Task ExportAsync(
        IEnumerable<Guid> keys,
        ContentUpdate.UpdateKind? contentUpdateKind = null,
        long? feedVersion = null,
        CancellationToken token = default);

    Task RebuildAsync(bool permanentlyDelete = false, CancellationToken token = default);
}
