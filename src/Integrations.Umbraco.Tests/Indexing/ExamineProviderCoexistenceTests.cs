using Examine.Lucene;
using Examine.Lucene.Directories;
using Examine.Lucene.Providers;
using Lucene.Net.Analysis.Standard;
using Lucene.Net.Store;
using Lucene.Net.Util;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Relewise.Client.Extensions;
using Relewise.Client.Requests.Search;
using Relewise.Client.Responses.Search;
using Relewise.Integrations.Umbraco.Indexing;
using Relewise.Integrations.Umbraco.Search;
using Relewise.Integrations.Umbraco.Search.Indexing;
using Relewise.Integrations.Umbraco.Search.Searching;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.HostedServices;
using Umbraco.Cms.Core.Models;
#if !UMBRACO_SEARCH_ADDON
using Umbraco.Cms.Core.Search;
using Umbraco.Cms.Core.Search.Configuration;
using Umbraco.Cms.Core.Search.Indexing;
using Umbraco.Cms.Core.Search.Querying;
#endif
#if UMBRACO_SEARCH_ADDON
using Umbraco.Cms.Infrastructure.Examine;
#endif
#if UMBRACO_SEARCH_ADDON
using Umbraco.Cms.Search.Core.Configuration;
#endif
using Umbraco.Cms.Search.Core.DependencyInjection;
#if UMBRACO_SEARCH_ADDON
using Umbraco.Cms.Search.Core.Models.Configuration;
using Umbraco.Cms.Search.Core.Models.Indexing;
using Umbraco.Cms.Search.Core.Models.Searching;
using Umbraco.Cms.Search.Core.Services;
using Umbraco.Cms.Search.Core.Services.ContentIndexing;
#endif
using Umbraco.Cms.Search.Provider.Examine.DependencyInjection;
using Umbraco.Cms.Search.Provider.Examine.Services;
using IExamineManager = Examine.IExamineManager;
using IIndex = Examine.IIndex;
#if !UMBRACO_SEARCH_ADDON
using SearchConstants = Umbraco.Cms.Core.Constants.Search;
#endif
#if UMBRACO_SEARCH_ADDON
using SearchConstants = Umbraco.Cms.Search.Core.Constants;
#endif

namespace Relewise.Integrations.Umbraco.Tests.Indexing;

public class ExamineProviderCoexistenceTests
{
    private static readonly string[] BackofficeAliases =
    [
        SearchConstants.IndexAliases.DraftContent,
        SearchConstants.IndexAliases.DraftMedia,
        SearchConstants.IndexAliases.DraftMembers,
#if !UMBRACO_SEARCH_ADDON
        SearchConstants.IndexAliases.DraftElements,
#endif
    ];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NativeIndexingDispatchesOneRelewiseExportForDeltaAndFullRebuild(bool rebuild)
    {
        IServiceCollection services = CreateServices(examineFirst: true);
        var scheduled = new Queue<Func<CancellationToken, Task>>();
        var queue = new Mock<IBackgroundTaskQueue>();
        queue.Setup(value => value.QueueBackgroundWorkItem(It.IsAny<Func<CancellationToken, Task>>()))
            .Callback<Func<CancellationToken, Task>>(scheduled.Enqueue);
        services.AddSingleton(queue.Object);
        services.AddSingleton(Mock.Of<IHostApplicationLifetime>());
        services.AddSingleton(Mock.Of<IEventAggregator>());
        services.AddSingleton(Mock.Of<IExamineManager>());
        services.AddSingleton(Mock.Of<IOriginProvider>(origin => origin.GetCurrent() == "local"));

        var published = new Mock<IPublishedContentChangeStrategy>();
        var drafts = new Mock<IDraftContentChangeStrategy>();
        services.AddSingleton(published.Object);
        services.AddSingleton(drafts.Object);
        var exports = new Mock<IExportSystem>(MockBehavior.Strict);
        exports.Setup(value => value.ApplyChangesAsync(
                It.IsAny<IEnumerable<ExportChange>>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        exports.Setup(value => value.RebuildAsync(permanentlyDelete: false, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        services.AddSingleton(exports.Object);

        using ServiceProvider provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true });
        var indexing = provider.GetRequiredService<IContentIndexingService>();
        var key = Guid.NewGuid();
        if (rebuild)
        {
            foreach (ContentIndexRegistration index in
                     provider.GetRequiredService<IOptions<IndexOptions>>().Value.GetContentIndexRegistrations())
            {
                indexing.Rebuild(index.IndexAlias, "local");
            }
        }
        else
        {
            indexing.Handle([ContentChange.Document(key, ChangeImpact.Refresh, ContentState.Published)], "local");
        }

        while (scheduled.TryDequeue(out Func<CancellationToken, Task>? work))
            await work(CancellationToken.None);
        if (rebuild)
        {
            exports.Verify(
                value => value.RebuildAsync(permanentlyDelete: false, It.IsAny<CancellationToken>()), Times.Once);
            published.Verify(value => value.RebuildAsync(
                It.IsAny<ContentIndexInfo>(), It.IsAny<CancellationToken>()), Times.Once);
            drafts.Verify(value => value.RebuildAsync(
                It.IsAny<ContentIndexInfo>(), It.IsAny<CancellationToken>()), Times.Exactly(BackofficeAliases.Length));
        }
        else
        {
            exports.Verify(value => value.ApplyChangesAsync(
                It.Is<IEnumerable<ExportChange>>(changes => changes.Single().Id == key),
                It.IsAny<CancellationToken>()), Times.Once);
            published.Verify(value => value.HandleAsync(
                It.IsAny<IEnumerable<ContentIndexInfo>>(),
                It.IsAny<IEnumerable<ContentChange>>(),
                It.IsAny<CancellationToken>()), Times.Once);
        }

        exports.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void PublicSearchUsesRelewiseAndBackofficeIndexesRetainExamine(bool examineFirst, bool explicitRegistration)
    {
        IServiceCollection services = CreateServices(examineFirst);
        if (explicitRegistration)
        {
            services.PostConfigure<IndexOptions>(indexes =>
                indexes.RegisterContentIndex<IExamineIndexer, IRelewiseSearcher, IPublishedContentChangeStrategy>(
                    SearchConstants.IndexAliases.PublishedContent,
                    UmbracoObjectTypes.Document));
        }

        using ServiceProvider provider = services.BuildServiceProvider();
        IndexOptions indexes = provider.GetRequiredService<IOptions<IndexOptions>>().Value;
        var published = Assert.IsType<ContentIndexRegistration>(
            indexes.GetContentIndexRegistration(SearchConstants.IndexAliases.PublishedContent));
        Assert.Equal(typeof(IRelewiseSearcher), published.Searcher);
        Assert.Equal(typeof(IExamineIndexer), published.Indexer);
        Assert.Equal(typeof(IPublishedContentChangeStrategy), published.ContentChangeStrategy);

        ContentIndexRegistration[] backoffice = indexes.GetContentIndexRegistrations()
            .Where(index => index.IndexAlias != SearchConstants.IndexAliases.PublishedContent &&
                            index.IndexAlias != SearchExportOperations.IndexAlias).ToArray();
        Assert.Equal(BackofficeAliases.Order(), backoffice.Select(index => index.IndexAlias).Order());
        foreach (ContentIndexRegistration index in backoffice)
        {
            Assert.Equal(typeof(IExamineIndexer), index.Indexer);
            Assert.Equal(typeof(IExamineSearcher), index.Searcher);
        }

        Assert.Single(indexes.GetContentIndexRegistrations(), index => index.Indexer == typeof(IRelewiseIndexer));
    }

    [Fact]
    public async Task BackofficeWritesAndQueriesUseExamineWhilePublicSearchCallsRelewiseOnce()
    {
        IServiceCollection services = CreateServices(examineFirst: true);
        services.AddHttpContextAccessor();

        var sdk = new Mock<Relewise.Client.Search.ISearcher>(MockBehavior.Strict);
        sdk.Setup(client => client.SearchAsync(It.IsAny<ContentSearchRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ContentSearchResponse { Hits = 0, Results = [] });
        var clients = new Mock<IRelewiseClientFactory>(MockBehavior.Strict);
        clients.Setup(factory => factory.GetClient<Relewise.Client.Search.ISearcher>(It.IsAny<string>()))
            .Returns(sdk.Object);
        services.AddSingleton(clients.Object);
        services.AddSingleton(Mock.Of<IHostApplicationLifetime>());
        services.AddSingleton(Mock.Of<Examine.IApplicationRoot>());
#if UMBRACO_SEARCH_ADDON
        // The add-on reuses this CMS service; this focused test host does not run the full CMS composer.
        services.AddSingleton<ConfigurationEnabledDirectoryFactory>();
#endif
        services.ConfigureAll<LuceneDirectoryIndexOptions>(options =>
        {
            options.DirectoryFactory = new GenericDirectoryFactory(_ => new RAMDirectory());
            options.Analyzer = new StandardAnalyzer(LuceneVersion.LUCENE_48);
        });
        var manager = new Mock<IExamineManager>(MockBehavior.Strict);
        services.AddSingleton(manager.Object);

        using ServiceProvider provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true });
        var indexers = provider.GetRequiredService<IIndexerResolver>();
        var searchers = provider.GetRequiredService<ISearcherResolver>();
        var index = new MemoryIndex(
            provider.GetRequiredService<ILoggerFactory>(),
            SearchConstants.IndexAliases.DraftContent,
            provider.GetRequiredService<IOptionsMonitor<LuceneDirectoryIndexOptions>>());
        using (index)
        {
            index.CreateIndex();
            IIndex? registered = index;
            manager.Setup(value => value.TryGetIndex(SearchConstants.IndexAliases.DraftContent, out registered))
                .Returns(true);
            var key = Guid.NewGuid();
            await indexers.GetIndexer(SearchConstants.IndexAliases.DraftContent)!.AddOrUpdateAsync(
                SearchConstants.IndexAliases.DraftContent,
                key,
                UmbracoObjectTypes.Document,
                [new Variation(Culture: null, Segment: null)],
                [new IndexField("heading", new IndexValue { Texts = ["backoffice"] }, Culture: null, Segment: null)],
                protection: null, default);
            index.WaitForChanges();

            SearchResult result = await searchers.GetSearcher(SearchConstants.IndexAliases.DraftContent)!.SearchAsync(
                SearchConstants.IndexAliases.DraftContent,
                query: "backoffice");
            Assert.Equal(key, Assert.Single(result.Documents).Id);
            sdk.VerifyNoOtherCalls();

            await searchers.GetSearcher(SearchConstants.IndexAliases.PublishedContent)!.SearchAsync(
                SearchConstants.IndexAliases.PublishedContent,
                query: "public",
                culture: "en-US");
            sdk.Verify(client => client.SearchAsync(
                It.Is<ContentSearchRequest>(request => request.Term == "public"),
                It.IsAny<CancellationToken>()), Times.Once);
            sdk.VerifyNoOtherCalls();
        }
    }

    private static IServiceCollection CreateServices(bool examineFirst)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        var builder = new UmbracoSearchTestBuilder(services);
        builder.AddSearchCore();
        if (examineFirst)
            builder.AddExamineSearchProvider();
        SearchComposer.ConfigureIntegration(builder);
        if (!examineFirst)
            builder.AddExamineSearchProvider();
        builder.AddRelewise(options =>
        {
            options.MapContent("article");
            options.ConfigureSearch(search =>
            {
                search.AddContentProvider("articles");
                search.DefaultPublishedContentProviderAlias = "articles";
            });
        });

        return services;
    }

    private sealed class MemoryIndex : LuceneIndex
    {
        public MemoryIndex(
            ILoggerFactory loggerFactory,
            string name,
            IOptionsMonitor<LuceneDirectoryIndexOptions> options) : base(loggerFactory, name, options)
        {
            RunAsync = false;
        }
    }
}
