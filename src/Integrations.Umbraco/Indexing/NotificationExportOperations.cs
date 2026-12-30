using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Relewise.Client;
using Relewise.Client.DataTypes;
using Relewise.Client.Extensions;
using Relewise.Integrations.Umbraco.Mapping;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Models.PublishedContent;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Services.Navigation;
using Umbraco.Cms.Core.Web;
using PublicAccess = Umbraco.Cms.Core.Constants.Conventions.PublicAccess;

namespace Relewise.Integrations.Umbraco.Indexing;

// Each export owns its service scope; this system controls discovery and reconciliation.
// Rebuilds reconcile source metadata in Relewise without integration-owned database records.
internal sealed class NotificationExportOperations(
    IServiceScopeFactory scopeFactory,
    RelewiseUmbracoConfiguration configuration,
    ILogger<NotificationExportOperations> logger,
    IntegrationTransport transport,
    TimeProvider? clock = null) : EntityIndexingOperations(scopeFactory, transport, clock)
{
    protected override async Task RunAsync(
        IEnumerable<Guid> keys,
        bool rebuild,
        bool permanentlyDelete,
        ContentUpdate.UpdateKind? contentUpdateKind = null,
        long? feedVersion = null,
        ExportBatch? batch = null,
        CancellationToken token = default)
    {
        if (!configuration.Mappings.HasExports)
        {
            return;
        }

        token.ThrowIfCancellationRequested();

        long started = Stopwatch.GetTimestamp();
        var mappedCount = 0;

        try
        {
            await using AsyncServiceScope scope = ScopeFactory.CreateAsyncScope();
            IServiceProvider services = scope.ServiceProvider;

            using UmbracoContextReference context = services
                .GetRequiredService<IUmbracoContextFactory>()
                .EnsureUmbracoContext();

            var clients = services.GetRequiredService<IRelewiseClientFactory>();
            ITracker tracker = Transport.GetTracker(clients);
            var contentService = services.GetRequiredService<IContentService>();

            HashSet<Guid> requested = [.. keys];
            (ExportSourceBatch collected, HashSet<Guid> aggregateChildren) = await CollectAsync(
                services,
                context.UmbracoContext,
                contentService,
                requested,
                batch?.Changes,
                rebuild,
                token);
            requested.UnionWith(collected.Keys);
            await using var operation = new MappingOperation(services, token) { FullRebuild = rebuild };

            long version = NextVersion(feedVersion);

            string[] siteCultures = (await services.GetRequiredService<ILanguageService>().GetAllAsync())
                .Select(language => language.IsoCode)
                .ToArray();

            MappedExportBatch mappedBatch = await EntityExportMapping.MapAsync(
                configuration,
                context.UmbracoContext,
                operation,
                collected.Documents,
                siteCultures,
                version,
                contentUpdateKind,
                token);
            MappedEntity[] desired = mappedBatch.Entities;
            HashSet<Guid> unmapped = mappedBatch.Unmapped;
            mappedCount = desired.Length;

            // Only a completed full export may reconcile entities missing from its version.
            Guid[] unavailable =
            [
                .. requested.Except(desired.Select(entity => entity.NodeKey))
                    .Except(unmapped)
                    .Except(aggregateChildren)
            ];

            await ExportBatch.SendAsync(tracker, desired, unavailable, batch, token);
            token.ThrowIfCancellationRequested();

            if (rebuild || unavailable.Length > 0)
            {
                (Guid[] Keys, bool Delete)[] removals = rebuild
                    ? [(Keys: unavailable, Delete: permanentlyDelete)]
                    : ResolveRemovals(contentService, unavailable, token);

                await EntityExportDelivery.ReconcileAsync(
                    clients,
                    tracker,
                    EntityExportRequests.Reconcile(configuration, removals, rebuild ? version : null),
                    batch?.Ownership,
                    token);
            }
        }
        finally
        {
            logger.LogDebug(
                "Relewise export finished: rebuild={Rebuild}, mapped={Mapped}, " +
                "elapsedMilliseconds={ElapsedMilliseconds}",
                rebuild,
                mappedCount,
                Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
    }

    private async Task<(ExportSourceBatch Batch, HashSet<Guid> Variants)> CollectAsync(
        IServiceProvider services,
        IUmbracoContext context,
        IContentService contentService,
        HashSet<Guid> keys,
        ExportChange[]? changes,
        bool rebuild,
        CancellationToken token)
    {
        var batch = new ExportSourceBatch();
        var variants = new HashSet<Guid>();
        var navigation = services.GetRequiredService<IDocumentNavigationQueryService>();
        if (rebuild)
        {
            foreach (IContent root in contentService.GetRootContent())
            {
                keys.Add(root.Key);
                IncludeDescendants(contentService, root.Id, keys, token);
            }
        }

        foreach (ExportChange change in changes ?? [])
        {
            keys.Add(change.Id);
            if (change.Impact == ExportChangeImpact.Refresh)
                continue;

            token.ThrowIfCancellationRequested();
            if (navigation.TryGetDescendantsKeys(change.Id, out IEnumerable<Guid> descendants))
            {
                keys.UnionWith(descendants);
            }
            else if (contentService.GetById(change.Id) is { } editable)
            {
                // Recycled branches can disappear from navigation before we receive the refresh.
                IncludeDescendants(contentService, editable.Id, keys, token);
            }
        }

        bool hasVariants = configuration.Mappings.HasEntityType(typeof(ProductVariant));
        foreach (Guid key in hasVariants ? keys.ToArray() : Array.Empty<Guid>())
        {
            IPublishedContent? node = context.Content?.GetById(key);
            if (node != null && configuration.Mappings.TryGetMapping(
                                 node.ContentType.Alias,
                                 out MappingDefinition? mapping)
                             && mapping.EntityType == typeof(ProductVariant))
            {
                variants.Add(key);
                // Resolve by key: culture-sensitive Parent() can hide a published Product in background work.
                IPublishedContent? parent = navigation.TryGetParentKey(node.Key, out Guid? parentKey) &&
                                            parentKey.HasValue
                    ? context.Content?.GetById(preview: false, parentKey.Value)
                    : null;
                if (parent != null)
                {
                    keys.Add(parent.Key);
                }
            }
            else if (node == null && contentService.GetById(key) is { } editable &&
                     configuration.Mappings.TryGetMapping(editable.ContentType.Alias, out MappingDefinition? removed) &&
                     removed.EntityType == typeof(ProductVariant) && context.Content?.GetById(editable.ParentId) is
                     { } parent)
            {
                variants.Add(key);
                keys.Add(parent.Key);
            }
        }

        var publication = new PublishedCultureResolver(navigation, context.Content);
        IPublicAccessService? publicAccess = null;
        IMemberService? members = null;
        IMemberGroupService? groups = null;
        var identities = new Dictionary<(string Type, string Value), Guid?>();
        foreach (Guid key in keys)
        {
            token.ThrowIfCancellationRequested();
            batch.Keys.Add(key);
            IPublishedContent? node = context.Content?.GetById(key);
            if (node == null)
                continue;

            string?[] cultures = publication.Resolve(node);
            publicAccess ??= services.GetRequiredService<IPublicAccessService>();
            PublicAccessEntry? protection = publicAccess.GetEntryForContent(node.Path);
            var access = new List<Guid>();
            foreach (PublicAccessRule rule in protection?.Rules ?? [])
            {
                if (rule.RuleValue == null || rule.RuleType == null)
                    continue;
                (string, string) identity = (rule.RuleType, rule.RuleValue);
                if (!identities.TryGetValue(identity, out Guid? id))
                {
                    switch (rule.RuleType)
                    {
                        case PublicAccess.MemberUsernameRuleType:
                            members ??= services.GetRequiredService<IMemberService>();
                            id = members.GetByUsername(rule.RuleValue)?.Key;
                            break;
                        case PublicAccess.MemberRoleRuleType:
                            groups ??= services.GetRequiredService<IMemberGroupService>();
                            id = (await groups.GetByNameAsync(rule.RuleValue))?.Key;
                            break;
                    }

                    identities.Add(identity, id);
                }

                if (id.HasValue)
                    access.Add(id.Value);
            }

            batch.Documents[key] = new ExportSourceDocument(
                cultures,
                [.. cultures.Select(culture => culture?.ToLowerInvariant() ?? "")],
                protection == null ? null : [.. access]);
        }

        return (batch, variants);
    }

    private static void IncludeDescendants(
        IContentService content,
        int parentId,
        HashSet<Guid> keys,
        CancellationToken token)
    {
        const int pageSize = 1000;
        var page = 0;
        long total;
        do
        {
            token.ThrowIfCancellationRequested();
            keys.UnionWith(content.GetPagedDescendants(parentId, page++, pageSize, out total).Select(node => node.Key));
        } while ((long)page * pageSize < total);
    }
}
