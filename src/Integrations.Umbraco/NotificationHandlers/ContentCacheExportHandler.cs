using System;
using System.Collections.Generic;
using System.Linq;
using Relewise.Integrations.Umbraco.Indexing;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Services.Changes;
using Umbraco.Cms.Core.Sync;
using Payload = Umbraco.Cms.Core.Cache.ContentCacheRefresher.JsonPayload;

namespace Relewise.Integrations.Umbraco.NotificationHandlers;

internal sealed class ContentCacheExportHandler(
    IExportSystem exports,
    IContentService documents,
    ContentCacheExportPolicy policy)
    : INotificationHandler<ContentCacheRefresherNotification>
{
    public void Handle(ContentCacheRefresherNotification notification)
    {
        if (!exports.UsesContentNotifications || notification.MessageType != MessageType.RefreshByPayload ||
            notification.MessageObject is not Payload[] payload ||
            policy.Role == ServerRole.Subscriber)
            return;

        var refreshes = new Dictionary<int, (Guid Key, TreeChangeTypes Types)>();
        foreach (Payload item in payload)
        {
            // Permanent deletion belongs to the originating editor. Its deletion notifications include
            // every child, whereas a cache removal can describe only the root.
            const TreeChangeTypes relevant = TreeChangeTypes.RefreshNode | TreeChangeTypes.RefreshBranch;
            if (item.Blueprint || item.Id <= 0 || (item.ChangeTypes & relevant) == 0 ||
                item.ChangeTypes.HasFlag(TreeChangeTypes.Remove))
                continue;

            (Guid key, TreeChangeTypes types) = refreshes.GetValueOrDefault(item.Id);
            types |= item.ChangeTypes;
            if (item.Key is { } supplied && supplied != Guid.Empty)
                key = supplied;

            // Publishing a new URL segment or removing a language affects the path below this page.
            if (item.PublishedCultures?.Any() == true || item.UnpublishedCultures?.Any() == true)
                types |= TreeChangeTypes.RefreshBranch;

            refreshes[item.Id] = (key, types);
        }

        var changes = new List<ExportChange>(refreshes.Count);
        var missing = new List<int>();
        foreach ((int id, (Guid key, TreeChangeTypes types)) in refreshes)
        {
            if (key == Guid.Empty)
            {
                missing.Add(id);
            }
            else
            {
                changes.Add(Refresh(key, types));
            }
        }

        foreach (int[] batch in missing.Chunk(500))
        {
            foreach (IContent item in documents.GetByIds(batch))
                changes.Add(Refresh(item.Key, refreshes[item.Id].Types));
        }

        if (changes.Count > 0)
            exports.EnqueueChanges(changes);
    }

    private static ExportChange Refresh(Guid key, TreeChangeTypes types)
    {
        ExportChangeImpact impact = types.HasFlag(TreeChangeTypes.RefreshBranch)
            ? ExportChangeImpact.RefreshWithDescendants
            : ExportChangeImpact.Refresh;
        return new ExportChange(key, impact, Published: null);
    }
}
