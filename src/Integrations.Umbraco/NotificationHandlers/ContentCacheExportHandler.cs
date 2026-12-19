using System;
using System.Collections.Generic;
using System.Linq;
using Relewise.Integrations.Umbraco.Indexing;
using Umbraco.Cms.Core.Cache;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Services.Changes;
using Umbraco.Cms.Core.Sync;

namespace Relewise.Integrations.Umbraco.NotificationHandlers;

internal sealed class ContentCacheExportHandler(
    IExportSystem exports,
    IContentService documents,
    IServerRoleAccessor roles)
    : INotificationHandler<ContentCacheRefresherNotification>
{
    public void Handle(ContentCacheRefresherNotification notification)
    {
        if (!exports.UsesContentNotifications || notification.MessageType != MessageType.RefreshByPayload ||
            notification.MessageObject is not ContentCacheRefresher.JsonPayload[] payload)
            return;

        var changes = new List<ExportChange>();
        var refreshes = new Dictionary<int, TreeChangeTypes>();
        foreach (ContentCacheRefresher.JsonPayload item in payload)
        {
            if (item.Blueprint)
                continue;

            // The editing server gets ContentDeletedNotification for each deleted page, including children.
            // Subscribers receive only the cache payload.
            if (item.ChangeTypes.HasFlag(TreeChangeTypes.Remove) && item.Key is { } key && key != Guid.Empty)
            {
                if (roles.CurrentServerRole == ServerRole.Subscriber)
                    changes.Add(new ExportChange(key, ExportChangeImpact.Remove, Published: false));

                continue;
            }

            const TreeChangeTypes relevant = TreeChangeTypes.RefreshNode | TreeChangeTypes.RefreshBranch |
                                             TreeChangeTypes.Remove;
            if (item.Id > 0 && (item.ChangeTypes & relevant) != 0)
            {
                TreeChangeTypes types = refreshes.GetValueOrDefault(item.Id) | item.ChangeTypes;
                // Publishing a new URL segment or removing a language affects the path below this page.
                if (item.PublishedCultures?.Any() == true || item.UnpublishedCultures?.Any() == true)
                    types |= TreeChangeTypes.RefreshBranch;

                refreshes[item.Id] = types;
            }
        }

        foreach (int[] batch in refreshes.Keys.Chunk(500))
        {
            foreach (IContent item in documents.GetByIds(batch))
            {
                TreeChangeTypes types = refreshes[item.Id];
                ExportChangeImpact impact = types == TreeChangeTypes.RefreshNode
                    ? ExportChangeImpact.Refresh
                    : ExportChangeImpact.RefreshWithDescendants;
                changes.Add(new ExportChange(item.Key, impact, item.Published));
            }
        }

        if (changes.Count > 0)
            exports.EnqueueChanges(changes);
    }
}
