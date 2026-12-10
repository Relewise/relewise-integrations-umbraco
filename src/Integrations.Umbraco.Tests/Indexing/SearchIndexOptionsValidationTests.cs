using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Relewise.Integrations.Umbraco.Search;
using Relewise.Integrations.Umbraco.Search.Indexing;
using Relewise.Integrations.Umbraco.Search.Searching;
using Umbraco.Cms.Core.Models;
#if !UMBRACO_SEARCH_ADDON
using Umbraco.Cms.Core.Search.Configuration;
using Umbraco.Cms.Core.Search.Indexing;
#endif
#if UMBRACO_SEARCH_ADDON
using Umbraco.Cms.Search.Core.Configuration;
using Umbraco.Cms.Search.Core.Services.ContentIndexing;
#endif

namespace Relewise.Integrations.Umbraco.Tests.Indexing;

public class SearchIndexOptionsValidationTests
{
    [Fact]
    public void UnrelatedNamedOptionsDoNotRequireTheDefaultIngestionRegistration()
    {
        ServiceCollection services = Services(enabled: true);
        using ServiceProvider provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptionsMonitor<IndexOptions>>();

        Assert.Null(options.Get("another-options-name").GetIndexRegistration(SearchExportOperations.IndexAlias));
        Assert.NotNull(options.CurrentValue.GetContentIndexRegistration(SearchExportOperations.IndexAlias));
    }

    [Fact]
    public void AnExistingIndexAliasIsNotOverwrittenByRelewise()
    {
        ServiceCollection services = Services(enabled: true);
        services.Configure<IndexOptions>(indexes =>
            indexes.RegisterIndex<IndexingKeyCollector, IRelewiseSearcher>(SearchExportOperations.IndexAlias));

        using ServiceProvider provider = services.BuildServiceProvider();
        var exception = Assert.Throws<InvalidOperationException>(() =>
            provider.GetRequiredService<IOptions<IndexOptions>>().Value);
        Assert.Contains("already registered", exception.Message);
    }

    [Theory]
    [InlineData("query-only")]
    [InlineData("indexer")]
    [InlineData("strategy")]
    [InlineData("origin")]
    [InlineData("scope")]
    public void ReplacingAutomaticIngestionIsRejectedAfterPostConfiguration(string change)
    {
        ServiceCollection services = Services(enabled: true);
        services.PostConfigure<IndexOptions>(indexes =>
        {
            switch (change)
            {
                case "query-only":
                    indexes.RegisterIndex<IRelewiseIndexer, IRelewiseSearcher>(SearchExportOperations.IndexAlias);
                    break;
                case "indexer":
                    indexes.RegisterContentIndex<IndexingKeyCollector, IRelewiseSearcher, MappedEntityChangeStrategy>(
                        SearchExportOperations.IndexAlias, sameOriginOnly: true, UmbracoObjectTypes.Document);
                    break;
                case "strategy":
                    indexes.RegisterContentIndex<IRelewiseIndexer, IRelewiseSearcher, IPublishedContentChangeStrategy>(
                        SearchExportOperations.IndexAlias, sameOriginOnly: true, UmbracoObjectTypes.Document);
                    break;
                default:
                    indexes.RegisterContentIndex<IRelewiseIndexer, IRelewiseSearcher, MappedEntityChangeStrategy>(
                        SearchExportOperations.IndexAlias,
                        sameOriginOnly: change != "origin",
                        change == "scope" ? UmbracoObjectTypes.Media : UmbracoObjectTypes.Document);
                    break;
            }
        });

        using ServiceProvider provider = services.BuildServiceProvider();
        var exception = Assert.Throws<OptionsValidationException>(() =>
            provider.GetRequiredService<IOptions<IndexOptions>>().Value);
        Assert.Contains("Keep the automatic Relewise content index", exception.Message);
    }

    [Fact]
    public void ReusingTheRelewiseStrategyWithAnotherIndexerIsRejected()
    {
        ServiceCollection services = Services(enabled: true);
        services.PostConfigure<IndexOptions>(indexes =>
            indexes.RegisterContentIndex<IndexingKeyCollector, IRelewiseSearcher, MappedEntityChangeStrategy>(
                "another-index", sameOriginOnly: true, UmbracoObjectTypes.Document));

        using ServiceProvider provider = services.BuildServiceProvider();
        var exception = Assert.Throws<OptionsValidationException>(() =>
            provider.GetRequiredService<IOptions<IndexOptions>>().Value);
        Assert.Contains("Use RegisterIndex()", exception.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AutomaticRegistrationsCannotBypassConfigureSearch(bool useStrategy)
    {
        ServiceCollection services = Services(enabled: false);
        services.PostConfigure<IndexOptions>(indexes =>
        {
            if (useStrategy)
            {
                indexes.RegisterContentIndex<IndexingKeyCollector, IRelewiseSearcher, MappedEntityChangeStrategy>(
                    SearchExportOperations.IndexAlias, sameOriginOnly: true, UmbracoObjectTypes.Document);
            }
            else
            {
                indexes.RegisterContentIndex<IRelewiseIndexer, IRelewiseSearcher, IPublishedContentChangeStrategy>(
                    SearchExportOperations.IndexAlias, sameOriginOnly: true, UmbracoObjectTypes.Document);
            }
        });

        using ServiceProvider provider = services.BuildServiceProvider();
        var exception = Assert.Throws<OptionsValidationException>(() =>
            provider.GetRequiredService<IOptions<IndexOptions>>().Value);
        Assert.Contains("Call ConfigureSearch()", exception.Message);
    }

    private static ServiceCollection Services(bool enabled)
    {
        var services = new ServiceCollection();
        services.AddSingleton<RelewiseUmbracoConfiguration.Configure>((options, _) =>
        {
            options.MapContent("article");
            if (enabled)
                options.ConfigureSearch();
        });
        services.AddSingleton<RelewiseUmbracoConfiguration>();
        SearchComposer.ConfigureIntegration(new UmbracoSearchTestBuilder(services));
        return services;
    }
}
