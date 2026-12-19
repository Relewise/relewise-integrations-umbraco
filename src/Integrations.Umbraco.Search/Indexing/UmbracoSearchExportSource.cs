using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Relewise.Integrations.Umbraco.Indexing;
using Umbraco.Cms.Core.Models;
#if !UMBRACO_SEARCH_ADDON
using Umbraco.Cms.Core.Search.Indexing;
#endif
using Umbraco.Cms.Core.Services.Navigation;
#if UMBRACO_SEARCH_ADDON
using Umbraco.Cms.Search.Core.Models.Indexing;
using Umbraco.Cms.Search.Core.Services.ContentIndexing;
#endif

namespace Relewise.Integrations.Umbraco.Search.Indexing;

internal sealed class UmbracoSearchExportSource(
    IPublishedContentChangeStrategy strategy,
    IDocumentNavigationQueryService navigation,
    RelewiseUmbracoConfiguration? configuration = null)
{
    private bool CaptureFields => configuration == null || configuration.Mappings.Any(m => m.RequiresPreparedFields);

    public async Task<ExportSourceBatch> CollectAsync(ExportChange[] changes, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();

        var batch = new ExportSourceBatch();
        var collector = new IndexingKeyCollector(batch, navigation, CaptureFields, token);

        await strategy.HandleAsync(
            [new ContentIndexInfo(SearchExportOperations.IndexAlias, [UmbracoObjectTypes.Document], collector)],
            changes.Select(ToChange),
            token);

        // Permanent deletions can arrive through the draft flow and be ignored by the published strategy.
        batch.Keys.UnionWith(
            changes.Where(change => change.Impact == ExportChangeImpact.Remove)
                .Select(change => change.Id));

        return batch;
    }

    public async Task<Guid[]> RebuildAsync(
        Func<ExportSourceBatch, CancellationToken, Task> write,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var indexer = new RebuildBatchIndexer(navigation, write, CaptureFields, token);

        await strategy.RebuildAsync(
            new ContentIndexInfo(SearchExportOperations.IndexAlias, [UmbracoObjectTypes.Document], indexer),
            token);

        // Some framework strategies return on cancellation rather than throwing. Never reconcile that rebuild.
        token.ThrowIfCancellationRequested();
        await indexer.FlushAsync();
        return indexer.Removed.ToArray();
    }

    public static ExportChange FromChange(ContentChange change)
    {
        ExportChangeImpact impact = change.ChangeImpact switch
        {
            ChangeImpact.Refresh => ExportChangeImpact.Refresh,
            ChangeImpact.RefreshWithDescendants => ExportChangeImpact.RefreshWithDescendants,
            ChangeImpact.Remove => ExportChangeImpact.Remove,
            _ => throw new ArgumentOutOfRangeException(nameof(change))
        };

        return new ExportChange(change.Id, impact, change.ContentState == ContentState.Published);
    }

    private static ContentChange ToChange(ExportChange change)
    {
        ChangeImpact impact = change.Impact switch
        {
            ExportChangeImpact.Refresh => ChangeImpact.Refresh,
            ExportChangeImpact.RefreshWithDescendants => ChangeImpact.RefreshWithDescendants,
            ExportChangeImpact.Remove => ChangeImpact.Remove,
            _ => throw new ArgumentOutOfRangeException(nameof(change))
        };

        return ContentChange.Document(
            change.Id,
            impact,
            change.Published switch
            {
                true => ContentState.Published,
                false => ContentState.Draft,
                null => throw new ArgumentException("Search requires a publication state.", nameof(change))
            });
    }
}
