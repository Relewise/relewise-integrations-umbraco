using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Relewise.Client.DataTypes;

namespace Relewise.Integrations.Umbraco.Indexing;

internal interface IEntityIndexingOperations
{
    Task ApplyChangesAsync(ExportBatch batch, CancellationToken token);

    Task ExportAsync(
        IEnumerable<Guid> keys,
        ContentUpdate.UpdateKind? contentUpdateKind = null,
        long? feedVersion = null,
        CancellationToken token = default);

    Task RebuildAsync(bool permanentlyDelete = false, CancellationToken token = default);
    Task DeleteAsync(DeletionBatch batch, CancellationToken token);
}
