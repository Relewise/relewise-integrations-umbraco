using System;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Models;
#if !UMBRACO_SEARCH_ADDON
using Umbraco.Cms.Core.Search.Configuration;
#endif
#if UMBRACO_SEARCH_ADDON
using Umbraco.Cms.Search.Core.Configuration;
using Umbraco.Cms.Search.Core.Models.Configuration;
#endif

namespace Relewise.Integrations.Umbraco.Search.Indexing;

// Options validation runs after every post-configuration callback, including application overrides.
internal sealed class SearchIndexOptionsValidator(IServiceProvider services) : IValidateOptions<IndexOptions>
{
    public ValidateOptionsResult Validate(string? name, IndexOptions options)
    {
        if (name != Options.DefaultName)
            return ValidateOptionsResult.Skip;

        bool enabled = services.GetService<RelewiseUmbracoConfiguration>()?.UsesUmbracoSearch() == true;
        ContentIndexRegistration[] automatic = options.GetContentIndexRegistrations()
            .Where(index => typeof(IRelewiseIndexer).IsAssignableFrom(index.Indexer) ||
                            index.ContentChangeStrategy == typeof(MappedEntityChangeStrategy))
            .ToArray();

        if (!enabled)
        {
            return automatic.Length == 0
                ? ValidateOptionsResult.Success
                : ValidateOptionsResult.Fail(
                    "Call ConfigureSearch() to enable Relewise indexing instead of registering an automatic " +
                    "Relewise content index directly.");
        }

        ContentIndexRegistration? managed = options.GetContentIndexRegistration(SearchExportOperations.IndexAlias);
        if (managed == null || managed.Indexer != typeof(IRelewiseIndexer) ||
            managed.ContentChangeStrategy != typeof(MappedEntityChangeStrategy) || !managed.SameOriginOnly ||
            !managed.ContainedObjectTypes.SequenceEqual([UmbracoObjectTypes.Document]))
        {
            return ValidateOptionsResult.Fail(
                "Keep the automatic Relewise content index created by ConfigureSearch() unchanged. " +
                "Configure query providers independently of its indexer, change strategy, document scope and origin.");
        }

        return automatic.Length == 1
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(
                "ConfigureSearch() manages automatic Relewise indexing. Use RegisterIndex() for additional query " +
                "aliases instead of RegisterContentIndex() to avoid exporting the same document more than once.");
    }
}
