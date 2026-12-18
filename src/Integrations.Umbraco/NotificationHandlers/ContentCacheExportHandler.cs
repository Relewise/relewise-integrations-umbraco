using System.Linq;
using Relewise.Integrations.Umbraco.Indexing;
using Umbraco.Cms.Core.Cache;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Services.Changes;
using Umbraco.Cms.Core.Sync;

namespace Relewise.Integrations.Umbraco.NotificationHandlers;

internal sealed class ContentCacheExportHandler(IExportSystem exports, IContentService documents)
    : INotificationHandler<ContentCacheRefresherNotification>
{
    public void Handle(ContentCacheRefresherNotification notification)
    {
        if (!exports.UsesContentNotifications || notification.MessageType != MessageType.RefreshByPayload ||
            notification.MessageObject is not ContentCacheRefresher.JsonPayload[] payload)
            return;

        // Deploy batches cache refreshes after transfer. Hard deletes use DeletedEntityIndexingHandler.
        const TreeChangeTypes relevant = TreeChangeTypes.RefreshNode | TreeChangeTypes.RefreshBranch |
                                         TreeChangeTypes.Remove;
        int[] ids = payload
            .Where(item => !item.Blueprint && item.Id > 0 && (item.ChangeTypes & relevant) != 0)
            .Select(item => item.Id)
            .Distinct()
            .ToArray();

        if (ids.Length == 0)
            return;

        ExportChange[] changes = ids.Chunk(500)
            .SelectMany(batch => documents.GetByIds(batch))
            .Select(item => new ExportChange(item.Key, ExportChangeImpact.RefreshWithDescendants, item.Published))
            .ToArray();

        if (changes.Length > 0)
            exports.EnqueueChanges(changes);
    }
}
