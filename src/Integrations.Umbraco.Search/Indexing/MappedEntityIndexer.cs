using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Relewise.Integrations.Umbraco.Indexing;
using Umbraco.Cms.Core.Models;
#if !UMBRACO_SEARCH_ADDON
using Umbraco.Cms.Core.Search.Indexing;
#endif
#if UMBRACO_SEARCH_ADDON
using Umbraco.Cms.Search.Core.Models.Indexing;
#endif

namespace Relewise.Integrations.Umbraco.Search.Indexing;

internal sealed class MappedEntityIndexer(
    UmbracoSearchExportSystem indexing,
    IndexMetadataService metadata) : SearchIndexer, IRelewiseIndexer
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
        var batch = new ExportSourceBatch();
        batch.Keys.Add(id);
        batch.Documents[id] = IndexingKeyCollector.CreateDocument(variations, protection, fields);
        return indexing.ApplyDocumentsAsync(batch, token);
    }

    public override Task DeleteAsync(string indexAlias, IEnumerable<Guid> ids, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var batch = new ExportSourceBatch();
        batch.Keys.UnionWith(ids);
        return indexing.ApplyDocumentsAsync(batch, token);
    }

    public override Task<IndexMetadata> GetMetadataAsync(string indexAlias, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // Each caller can stop waiting without cancelling the shared metadata read.
        return metadata.GetMetadataAsync(indexAlias).WaitAsync(token);
    }
}
