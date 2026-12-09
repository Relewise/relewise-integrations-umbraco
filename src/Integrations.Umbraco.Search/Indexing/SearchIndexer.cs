using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Umbraco.Cms.Core.Models;
#if !UMBRACO_SEARCH_ADDON
using Umbraco.Cms.Core.Search;
using Umbraco.Cms.Core.Search.Indexing;
#else
using Umbraco.Cms.Search.Core.Models.Indexing;
using Umbraco.Cms.Search.Core.Services;
#endif

namespace Relewise.Integrations.Umbraco.Search.Indexing;

internal abstract class SearchIndexer(CancellationToken exportToken = default) : IIndexer
{
    protected CancellationToken ExportToken { get; } = exportToken;

    public abstract Task AddOrUpdateAsync(
        string indexAlias,
        Guid id,
        UmbracoObjectTypes objectType,
        IEnumerable<Variation> variations,
        IEnumerable<IndexField> fields,
        ContentProtection? protection,
        CancellationToken token);

    public abstract Task DeleteAsync(string indexAlias, IEnumerable<Guid> ids, CancellationToken token);

    public Task ResetAsync(string indexAlias, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // Full exports reconcile missing entities after all batches succeed.
        return Task.CompletedTask;
    }

    public virtual Task<IndexMetadata> GetMetadataAsync(string indexAlias, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return Task.FromResult(new IndexMetadata(0, HealthStatus.Empty, "Relewise"));
    }

#if UMBRACO_SEARCH_ADDON
    // The 17/18 add-on has no callback token. Keep the enclosing export cancellable.
    Task IIndexer.AddOrUpdateAsync(
        string indexAlias,
        Guid id,
        UmbracoObjectTypes objectType,
        IEnumerable<Variation> variations,
        IEnumerable<IndexField> fields,
        ContentProtection? protection) =>
        AddOrUpdateAsync(indexAlias, id, objectType, variations, fields, protection, ExportToken);

    Task IIndexer.DeleteAsync(string indexAlias, IEnumerable<Guid> ids) => DeleteAsync(indexAlias, ids, ExportToken);

    Task IIndexer.ResetAsync(string indexAlias) => ResetAsync(indexAlias, ExportToken);

    Task<IndexMetadata> IIndexer.GetMetadataAsync(string indexAlias) => GetMetadataAsync(indexAlias, ExportToken);
#endif
}
