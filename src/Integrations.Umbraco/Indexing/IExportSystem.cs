using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Relewise.Client.DataTypes;
using Relewise.Integrations.Umbraco.NotificationHandlers;
using Umbraco.Cms.Core.Services;

namespace Relewise.Integrations.Umbraco.Indexing;

// The selected system owns scheduling, discovery and rebuilds; no particular queue or source is required.
internal interface IExportSystem
{
    bool UsesContentNotifications { get; }

    // Older Search binaries can still export but do not expose a recovery queue.
    Task RecoverAsync(IContentService content, CancellationToken token) =>
        throw new NotSupportedException("Update Relewise Search to the matching Core version to retry failed exports.");

    Task ExportAsync(
        IEnumerable<Guid> keys,
        ContentUpdate.UpdateKind? updateKind,
        long? version,
        CancellationToken token);

    Task RebuildAsync(bool permanentlyDelete, CancellationToken token);
    Task ApplyChangesAsync(IEnumerable<ExportChange> changes, CancellationToken token);
    void EnqueueChanges(IEnumerable<ExportChange> changes);
    void EnqueueDeletion(DeletedEntity[] entities, Guid[] parents);
}
