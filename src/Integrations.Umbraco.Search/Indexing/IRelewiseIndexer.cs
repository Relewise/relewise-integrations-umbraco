#if !UMBRACO_SEARCH_ADDON
using Umbraco.Cms.Core.Search;
#endif
#if UMBRACO_SEARCH_ADDON
using Umbraco.Cms.Search.Core.Services;
#endif

namespace Relewise.Integrations.Umbraco.Search.Indexing;

/// <summary>
/// Identifies the Relewise indexer when registering indexes alongside other Umbraco search providers.
/// </summary>
public interface IRelewiseIndexer : IIndexer
{
}
