#if UMBRACO_SEARCH_ADDON
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Search.Core.Models.Indexing;
using Umbraco.Cms.Search.Core.Services;

namespace Relewise.Integrations.Umbraco.Tests.Indexing;

// Exercise the same indexing cases on the older add-on, which has no per-callback token.
internal static class LegacyIndexerExtensions
{
    public static Task AddOrUpdateAsync(
        this IIndexer indexer,
        string indexAlias,
        Guid id,
        UmbracoObjectTypes objectType,
        IEnumerable<Variation> variations,
        IEnumerable<IndexField> fields,
        ContentProtection? protection,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return indexer.AddOrUpdateAsync(indexAlias, id, objectType, variations, fields, protection);
    }

    public static Task DeleteAsync(this IIndexer indexer, string indexAlias, IEnumerable<Guid> ids, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return indexer.DeleteAsync(indexAlias, ids);
    }
}
#endif
