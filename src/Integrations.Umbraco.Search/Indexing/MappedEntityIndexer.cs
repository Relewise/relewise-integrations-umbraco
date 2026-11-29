using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Relewise.Integrations.Umbraco.Indexing;
using Umbraco.Cms.Core.Models;
#if !UMBRACO_SEARCH_ADDON
using Umbraco.Cms.Core.Search;
using Umbraco.Cms.Core.Search.Indexing;
#endif
#if UMBRACO_SEARCH_ADDON
using Umbraco.Cms.Search.Core.Models.Indexing;
using Umbraco.Cms.Search.Core.Services;
#endif

namespace Relewise.Integrations.Umbraco.Search.Indexing;

internal sealed class MappedEntityIndexer(UmbracoSearchExportSystem indexing, IndexMetadataService metadata) : IIndexer
{
    public Task AddOrUpdateAsync(
        string indexAlias,
        Guid id,
        UmbracoObjectTypes objectType,
        IEnumerable<Variation> variations,
        IEnumerable<IndexField> fields,
        ContentProtection? protection)
    {
        var batch = new ExportSourceBatch();
        batch.Keys.Add(id);
        batch.Documents[id] = IndexingKeyCollector.CreateDocument(variations, protection, fields);
        return indexing.ApplyDocumentsAsync(batch, token: default);
    }

    public Task DeleteAsync(string indexAlias, IEnumerable<Guid> ids)
    {
        var batch = new ExportSourceBatch();
        batch.Keys.UnionWith(ids);
        return indexing.ApplyDocumentsAsync(batch, token: default);
    }

    // Rebuild reconciliation belongs to the strategy, not a destructive reset of the remote Dataset.
    public Task ResetAsync(string indexAlias)
    {
        return Task.CompletedTask;
    }

    public Task<IndexMetadata> GetMetadataAsync(string indexAlias)
    {
        return metadata.GetMetadataAsync(indexAlias);
    }
}
