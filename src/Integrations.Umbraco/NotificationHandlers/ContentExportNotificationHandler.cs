using System.Collections.Generic;
using System.Linq;
using Relewise.Integrations.Umbraco.Indexing;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Scoping;

namespace Relewise.Integrations.Umbraco.NotificationHandlers;

internal sealed class ContentExportNotificationHandler(IExportSystem exports, ICoreScopeProvider scopes) :
    INotificationHandler<ContentPublishedNotification>,
    INotificationHandler<ContentUnpublishedNotification>,
    INotificationHandler<ContentMovedNotification>,
    INotificationHandler<ContentMovedToRecycleBinNotification>
{
    public void Handle(ContentPublishedNotification notification)
    {
        if (exports.UsesContentNotifications)
            Queue(BranchRoots(notification.PublishedEntities), ExportChangeImpact.RefreshWithDescendants);
    }

    public void Handle(ContentUnpublishedNotification notification)
    {
        if (exports.UsesContentNotifications)
            Queue(notification.UnpublishedEntities, ExportChangeImpact.Remove);
    }

    public void Handle(ContentMovedNotification notification)
    {
        if (exports.UsesContentNotifications)
        {
            Queue(
                notification.MoveInfoCollection.Select(item => item.Entity),
                ExportChangeImpact.RefreshWithDescendants);
        }
    }

    public void Handle(ContentMovedToRecycleBinNotification notification)
    {
        if (exports.UsesContentNotifications)
            Queue(notification.MoveInfoCollection.Select(item => item.Entity), ExportChangeImpact.Remove);
    }

    private static IEnumerable<IContent> BranchRoots(IEnumerable<IContent> contents)
    {
        IReadOnlyCollection<IContent> pages = contents as IReadOnlyCollection<IContent> ?? [.. contents];
        if (pages.Count <= EntityIndexingQueue.BatchSize)
            return pages;

        // Each batch expands descendants. Only skip children covered by a parent in this same publication.
        HashSet<int> ids = [.. pages.Select(page => page.Id)];
        return pages.Where(page => page.ParentId <= 0 || !ids.Contains(page.ParentId));
    }

    private void Queue(IEnumerable<IContent> contents, ExportChangeImpact impact)
    {
        ExportChange[] changes =
            [.. contents.Select(content => new ExportChange(content.Key, impact, content.Published))];
        if (scopes.Context is { } context)
        {
            // Wait for commit and published-cache updates; retain identities, not mutable IContent instances.
            List<ExportChange>? pending = context.Enlist(
                "Relewise:ContentExports",
                () => new List<ExportChange>(),
                (completed, items) =>
                {
                    if (completed && items != null)
                        exports.EnqueueChanges(items);
                });
            pending!.AddRange(changes);
        }
        else
        {
            exports.EnqueueChanges(changes);
        }
    }
}
