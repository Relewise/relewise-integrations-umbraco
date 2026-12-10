using System;
using System.Collections.Generic;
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
#endif

namespace Relewise.Integrations.Umbraco.Search.Indexing;

internal sealed class IndexingKeyCollector(
    ExportSourceBatch batch,
    IDocumentNavigationQueryService navigation,
    bool captureFields,
    CancellationToken exportToken) : SearchIndexer(exportToken)
{
    public override Task AddOrUpdateAsync(
        string indexAlias,
        Guid id,
        UmbracoObjectTypes objectType,
        IEnumerable<Variation> variations,
        IEnumerable<IndexField> fields,
        ContentProtection? protection,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        batch.Keys.Add(id);
        batch.Documents[id] = CreateDocument(variations, protection, captureFields ? fields : []);

        return Task.CompletedTask;
    }

    public static ExportSourceDocument CreateDocument(
        IEnumerable<Variation> variations,
        ContentProtection? protection,
        IEnumerable<IndexField> fields)
    {
        Variation[] snapshot = [.. variations];
        return new ExportSourceDocument(
            [.. snapshot.Select(variation => variation.Culture)],
            [
                .. snapshot.Where(variation => variation.Segment == null)
                    .Select(variation => variation.Culture?.ToLowerInvariant() ?? string.Empty)
                    .Distinct()
            ],
            protection == null ? null : [.. protection.AccessIds])
        {
            MappingInput = new PreparedIndexFields(fields)
        };
    }

    public override Task DeleteAsync(string indexAlias, IEnumerable<Guid> ids, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        foreach (Guid id in ids)
        {
            batch.Keys.Add(id);
            batch.Documents.Remove(id);

            // Umbraco delegates branch removal to the indexer, including descendants still published themselves.
            if (navigation.TryGetDescendantsKeys(id, out IEnumerable<Guid> descendants))
            {
                foreach (Guid descendant in descendants)
                {
                    batch.Keys.Add(descendant);
                    batch.Documents.Remove(descendant);
                }
            }
        }

        return Task.CompletedTask;
    }
}
