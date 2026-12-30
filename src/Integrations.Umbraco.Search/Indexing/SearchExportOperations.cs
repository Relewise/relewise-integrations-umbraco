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
using Relewise.Client.Requests;
using Relewise.Integrations.Umbraco.Indexing;
using Relewise.Integrations.Umbraco.Mapping;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Models.PublishedContent;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Services.Navigation;
using Umbraco.Cms.Core.Web;

namespace Relewise.Integrations.Umbraco.Search.Indexing;

// Each export owns its service scope; this system controls discovery and reconciliation.
// Rebuilds reconcile source metadata in Relewise without integration-owned database records.
internal sealed class SearchExportOperations(
    IServiceScopeFactory scopeFactory,
    RelewiseUmbracoConfiguration configuration,
    ILogger<SearchExportOperations> logger,
    IntegrationTransport transport,
    TimeProvider? clock = null) : EntityIndexingOperations(scopeFactory, transport, clock)
{
    public const string IndexAlias = "Relewise_MappedEntities";

    public Task ApplyDocumentsAsync(ExportSourceBatch documents, CancellationToken token) =>
        ApplyChangesAsync(ExportBatch.FromDocuments(documents), token);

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
            var exportSource = services.GetRequiredService<UmbracoSearchExportSource>();

            await using var operation = new MappingOperation(services, token) { FullRebuild = rebuild };
            long version = NextVersion(feedVersion);
            string[] siteCultures = (await services.GetRequiredService<ILanguageService>().GetAllAsync())
                .Select(language => language.IsoCode)
                .ToArray();

            if (rebuild)
            {
                mappedCount = await RebuildAsync(
                    exportSource,
                    clients,
                    tracker,
                    context.UmbracoContext,
                    operation,
                    siteCultures,
                    version,
                    permanentlyDelete,
                    token);
                return;
            }

            HashSet<Guid> requested = [.. keys];
            ExportSourceBatch collected = batch?.Prepared ?? await exportSource.CollectAsync(
                batch?.Changes ??
                [
                    .. requested.Select(key => new ExportChange(key, ExportChangeImpact.Refresh, Published: true))
                ],
                token);

            requested.UnionWith(collected.Keys);

            var aggregateChildren = new HashSet<Guid>();
            var navigation = services.GetRequiredService<IDocumentNavigationQueryService>();

            // A child Variant contributes to its parent Product, rather than creating an independent entity.
            foreach (Guid key in requested.ToArray())
            {
                IPublishedContent? node = context.UmbracoContext.Content?.GetById(key);
                IPublishedContent? parent;

                if (node == null)
                {
                    IContent? editable = services.GetRequiredService<IContentService>().GetById(key);

                    if (editable == null ||
                        !configuration.Mappings.TryGetMapping(
                            editable.ContentType.Alias,
                            out MappingDefinition? removedMapping) ||
                        removedMapping.EntityType != typeof(ProductVariant))
                    {
                        continue;
                    }

                    parent = context.UmbracoContext.Content?.GetById(editable.ParentId);
                }
                else
                {
                    if (!configuration.Mappings.TryGetMapping(node.ContentType.Alias, out MappingDefinition? mapping) ||
                        mapping.EntityType != typeof(ProductVariant))
                    {
                        continue;
                    }

                    // Resolve by key: background exports have no active frontend culture.
                    parent = navigation.TryGetParentKey(node.Key, out Guid? parentKey) && parentKey.HasValue
                        ? context.UmbracoContext.Content?.GetById(preview: false, parentKey.Value)
                        : null;
                }

                aggregateChildren.Add(key);

                if (parent != null && !collected.Documents.ContainsKey(parent.Key))
                {
                    collected.Include(
                        await exportSource.CollectAsync(
                            [new ExportChange(parent.Key, ExportChangeImpact.Refresh, Published: true)],
                            token));
                }
            }

            // A native deletion may exclude a Variant whose CMS document is still published.
            operation.ExcludedSources.UnionWith(collected.Keys.Except(collected.Documents.Keys));
            PrepareMappingInputs(operation, exportSource, collected.Documents, token);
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

            if (unavailable.Length > 0)
            {
                (Guid[] Keys, bool Delete)[] removals =
                    ResolveRemovals(services.GetRequiredService<IContentService>(), unavailable, token);

                await EntityExportDelivery.ReconcileAsync(
                    clients,
                    tracker,
                    EntityExportRequests.Reconcile(configuration, removals, version: null),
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

    private async Task<int> RebuildAsync(
        UmbracoSearchExportSource source,
        IRelewiseClientFactory clients,
        ITracker tracker,
        IUmbracoContext context,
        MappingOperation operation,
        string[] siteCultures,
        long version,
        bool permanentlyDelete,
        CancellationToken token)
    {
        var mappedCount = 0;

        async Task WriteAsync(ExportSourceBatch batch, CancellationToken batchToken)
        {
            PrepareMappingInputs(operation, source, batch.Documents, batchToken);
            MappedExportBatch mapped = await EntityExportMapping.MapAsync(
                configuration,
                context,
                operation,
                batch.Documents,
                siteCultures,
                version,
                contentUpdateKind: null,
                batchToken);
            List<Trackable> updates = EntityExportRequests.Updates(mapped.Entities);
            if (updates.Count > 0)
            {
                await tracker.TrackAsync(updates, batchToken);
            }

            mappedCount += mapped.Entities.Length;
        }

        Guid[] removed = await source.RebuildAsync(WriteAsync, token);
        token.ThrowIfCancellationRequested();

        // Reconcile only after every batch succeeds. A later callback can withdraw an earlier written document.
        if (removed.Length > 0)
        {
            await EntityExportDelivery.ReconcileAsync(
                clients,
                tracker,
                EntityExportRequests.Reconcile(configuration, [(removed, permanentlyDelete)], version: null),
                token);
        }

        await EntityExportDelivery.ReconcileAsync(
            clients,
            tracker,
            EntityExportRequests.Reconcile(configuration, [([], permanentlyDelete)], version),
            token);
        return mappedCount;
    }

    private static void PrepareMappingInputs(
        MappingOperation operation,
        UmbracoSearchExportSource source,
        IReadOnlyDictionary<Guid, ExportSourceDocument> documents,
        CancellationToken token)
    {
        var requested = new Dictionary<Guid, object?>();
        operation.ResolveMappingInputAsync = async key =>
        {
            token.ThrowIfCancellationRequested();
            if (documents.TryGetValue(key, out ExportSourceDocument? document))
                return document.MappingInput;

            if (requested.TryGetValue(key, out object? cached))
                return cached;

            // A Product aggregates Variants before their own callbacks necessarily arrive. Collect only
            // explicitly mapped prepared inputs through the same framework strategy and notifications.
            ExportSourceBatch collected = await source.CollectAsync(
                [new ExportChange(key, ExportChangeImpact.Refresh, Published: true)], token);
            object? input = collected.Documents.GetValueOrDefault(key)?.MappingInput;
            requested.Add(key, input);
            return input;
        };
    }
}
