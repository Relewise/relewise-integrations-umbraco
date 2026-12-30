using System.Reflection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Moq;
using Relewise.Integrations.Umbraco.Indexing;
using Relewise.Integrations.Umbraco.NotificationHandlers;
using Relewise.Integrations.Umbraco.Search;
using Relewise.Integrations.Umbraco.Search.Indexing;
using Relewise.Integrations.Umbraco.Search.Searching;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.HostedServices;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Scoping;
#if !UMBRACO_SEARCH_ADDON
using Umbraco.Cms.Core.Search;
using Umbraco.Cms.Core.Search.Configuration;
using Umbraco.Cms.Core.Search.Indexing;
#endif
using Umbraco.Cms.Core.Services.Navigation;
using Umbraco.Cms.Core.Sync;
#if UMBRACO_SEARCH_ADDON
using Umbraco.Cms.Search.Core.Configuration;
#endif
using Umbraco.Cms.Search.Core.DependencyInjection;
#if UMBRACO_SEARCH_ADDON
using Umbraco.Cms.Search.Core.Models.Configuration;
using Umbraco.Cms.Search.Core.Services;
using Umbraco.Cms.Search.Core.Services.ContentIndexing;
#endif
#if !UMBRACO_SEARCH_ADDON
using SearchConstants = Umbraco.Cms.Core.Constants.Search;
#endif
#if UMBRACO_SEARCH_ADDON
using SearchConstants = Umbraco.Cms.Search.Core.Constants;
#endif

namespace Relewise.Integrations.Umbraco.Tests.Indexing;

public class ExportSystemRegistrationTests
{
    [Fact]
    public void AnAdditionalAutomaticRelewiseRegistrationIsRejectedAfterPostConfiguration()
    {
        var services = new ServiceCollection();
        SearchComposer.ConfigureIntegration(new UmbracoSearchTestBuilder(services));
        services.AddSingleton<RelewiseUmbracoConfiguration.Configure>((options, _) =>
        {
            options.MapContent("article");
            options.ConfigureSearch(search => search.AddContentProvider("articles"));
        });
        services.AddSingleton<RelewiseUmbracoConfiguration>();
        services.PostConfigure<IndexOptions>(indexes =>
            indexes.RegisterContentIndex<IRelewiseIndexer, IRelewiseSearcher, IPublishedContentChangeStrategy>(
                SearchConstants.IndexAliases.PublishedContent,
                UmbracoObjectTypes.Document));

        using ServiceProvider provider = services.BuildServiceProvider();
        var exception = Assert.Throws<OptionsValidationException>(() =>
            provider.GetRequiredService<IOptions<IndexOptions>>().Value);
        Assert.Contains("Use RegisterIndex()", exception.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MixedProvidersResolveExplicitInterfacesWithoutChangingUnrelatedRegistrations(bool useDefault)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton(Mock.Of<IHostApplicationLifetime>());
        services.AddSingleton(Mock.Of<IBackgroundTaskQueue>());
        services.AddSingleton(Mock.Of<ICoreScopeProvider>());
        services.AddHttpContextAccessor();

        var otherIndexer = new Mock<IIndexer>(MockBehavior.Strict);
        var otherSearcher = new Mock<ISearcher>(MockBehavior.Strict);
        services.AddSingleton(otherIndexer.Object);
        services.AddSingleton(otherSearcher.Object);

        var builder = new UmbracoSearchTestBuilder(services);
        builder.AddSearchCore();
        SearchComposer.ConfigureIntegration(builder);
        builder.AddRelewise(options =>
        {
            options.MapContent("article");
            options.ConfigureSearch(search =>
            {
                search.AddContentProvider("articles");
                if (useDefault)
                    search.DefaultPublishedContentProviderAlias = "articles";
            });
        });
        services.Configure<IndexOptions>(indexes =>
            indexes.RegisterContentIndex<IIndexer, ISearcher, IPublishedContentChangeStrategy>(
                SearchConstants.IndexAliases.PublishedContent,
                sameOriginOnly: false,
                UmbracoObjectTypes.Document));
        services.PostConfigure<IndexOptions>(indexes =>
        {
            indexes.RegisterIndex<IIndexer, IRelewiseSearcher>("articles");
            indexes.RegisterIndex<IRelewiseIndexer, ISearcher>("external-search");
            indexes.RegisterIndex<IIndexer, ISearcher>("other-provider");
        });

        using ServiceProvider provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true });
        var indexers = provider.GetRequiredService<IIndexerResolver>();
        var searchers = provider.GetRequiredService<ISearcherResolver>();

        Assert.Same(otherIndexer.Object, indexers.GetIndexer("articles"));
        Assert.IsType<MappedEntitySearcher>(searchers.GetSearcher("articles"));
        Assert.IsType<MappedEntityIndexer>(indexers.GetIndexer("external-search"));
        Assert.Same(otherSearcher.Object, searchers.GetSearcher("external-search"));
        Assert.Same(otherIndexer.Object, indexers.GetIndexer("other-provider"));
        Assert.Same(otherSearcher.Object, searchers.GetSearcher("other-provider"));
        Assert.Same(otherIndexer.Object, indexers.GetIndexer(SearchConstants.IndexAliases.PublishedContent));
        if (useDefault)
        {
            Assert.IsType<MappedEntitySearcher>(searchers.GetSearcher(SearchConstants.IndexAliases.PublishedContent));
        }
        else
        {
            Assert.Same(otherSearcher.Object, searchers.GetSearcher(SearchConstants.IndexAliases.PublishedContent));
        }

        Assert.IsType<MappedEntityIndexer>(indexers.GetIndexer(SearchExportOperations.IndexAlias));
        Assert.IsType<MappedEntitySearcher>(searchers.GetSearcher(SearchExportOperations.IndexAlias));
        Assert.NotSame(
            provider.GetRequiredService<IRelewiseIndexer>(),
            provider.GetRequiredService<IRelewiseIndexer>());
        Assert.NotSame(
            provider.GetRequiredService<IRelewiseSearcher>(),
            provider.GetRequiredService<IRelewiseSearcher>());
        Assert.Single(provider.GetServices<IRelewiseIndexer>());
        Assert.Single(provider.GetServices<IRelewiseSearcher>());
        ContentIndexRegistration[] contentIndexes =
            provider.GetRequiredService<IOptions<IndexOptions>>().Value.GetContentIndexRegistrations();
        Assert.Equal(2, contentIndexes.Length);
        Assert.Single(contentIndexes, index => index.IndexAlias == SearchExportOperations.IndexAlias);
        otherIndexer.VerifyNoOtherCalls();
        otherSearcher.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DefaultQueryRoutingPreservesExistingIngestionOrAddsOnlyAQueryAlias(bool existingIndex)
    {
        var services = new ServiceCollection();
        services.AddSingleton<RelewiseUmbracoConfiguration.Configure>((options, _) =>
        {
            options.MapContent("article");
            options.ConfigureSearch(search =>
            {
                search.AddContentProvider("articles");
                search.DefaultPublishedContentProviderAlias = "articles";
            });
        });
        services.AddSingleton<RelewiseUmbracoConfiguration>();
        if (existingIndex)
        {
            services.Configure<IndexOptions>(indexes =>
                indexes.RegisterContentIndex<
                    IndexingKeyCollector,
                    MappedEntitySearcher,
                    IPublishedContentChangeStrategy>(
                    SearchConstants.IndexAliases.PublishedContent,
                    sameOriginOnly: false,
                    UmbracoObjectTypes.Document));
        }

        SearchComposer.ConfigureIntegration(new UmbracoSearchTestBuilder(services));
        using ServiceProvider provider = services.BuildServiceProvider();
        IndexOptions result = provider.GetRequiredService<IOptions<IndexOptions>>().Value;
        var published = Assert.IsAssignableFrom<IndexRegistration>(
            result.GetIndexRegistration(SearchConstants.IndexAliases.PublishedContent));

        Assert.Equal(typeof(IRelewiseSearcher), published.Searcher);
        Assert.Single(result.GetContentIndexRegistrations(),
            index => index.IndexAlias == SearchExportOperations.IndexAlias);
        if (existingIndex)
        {
            var content = Assert.IsType<ContentIndexRegistration>(published);
            Assert.Equal(typeof(IndexingKeyCollector), content.Indexer);
            Assert.Equal(typeof(IPublishedContentChangeStrategy), content.ContentChangeStrategy);
            Assert.False(content.SameOriginOnly);
        }
        else
        {
            Assert.Null(result.GetContentIndexRegistration(SearchConstants.IndexAliases.PublishedContent));
            Assert.Single(result.GetContentIndexRegistrations());
        }
    }

    [Fact]
    public void RepeatedBootstrapRegistersOneCachePolicyWithoutReadingTheServerRole()
    {
        var roles = new Mock<IServerRoleAccessor>();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(roles.Object);
        var builder = new UmbracoSearchTestBuilder(services);
        builder.AddRelewise();
        builder.AddRelewise();

        using ServiceProvider provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true });
        ContentCacheExportPolicy policy = Assert.Single(provider.GetServices<ContentCacheExportPolicy>());
        Assert.Same(policy, provider.GetRequiredService<ContentCacheExportPolicy>());
        roles.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void BootstrapSelectsOneSystemAndOnlyRegistersSearchWhenEnabled(int mode)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton(Mock.Of<IHostApplicationLifetime>());
        services.AddSingleton(Mock.Of<IBackgroundTaskQueue>());
        services.AddSingleton(Mock.Of<ICoreScopeProvider>());
        var builder = new UmbracoSearchTestBuilder(services);
        if (mode >= 0)
            SearchComposer.ConfigureIntegration(builder);
        var calls = 0;
        builder.AddRelewise(options =>
        {
            calls++;
            options.UseContentCacheNotifications = mode > 0;
            if (mode == 1)
                options.ConfigureSearch();
            if (mode >= 2)
            {
                options.ConfigureSearch(search =>
                {
                    search.AddContentProvider("articles");
                    if (mode == 3)
                        search.AddProductProvider("catalog");
                });
            }

            if (mode == 3)
                options.MapProduct("product");
            options.MapContent("article"); // Selection may precede mappings; validation runs after all callbacks.
        });

        if (mode <= 0)
        {
            services.AddSingleton(Mock.Of<IServerRoleAccessor>());
            services.AddSingleton<UmbracoSearchExportSystem>(_ => throw new InvalidOperationException("Wrong system"));
        }
        else
        {
            services.AddSingleton<NotificationExportSystem>(_ => throw new InvalidOperationException("Wrong system"));
        }

        using ServiceProvider provider =
            services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        IExportSystem selected = Assert.Single(provider.GetServices<IExportSystem>());
        Assert.Same(selected, provider.GetRequiredService<IExportSystem>());
        Assert.Equal(mode <= 0, selected.UsesContentNotifications);
        Assert.False(selected.UsesContentCacheNotifications);
        IndexOptions indexes = provider.GetRequiredService<IOptions<IndexOptions>>().Value;
        Assert.Equal(mode > 0, indexes.GetIndexRegistration(SearchExportOperations.IndexAlias) != null);
        Assert.Equal(mode >= 2, indexes.GetIndexRegistration("articles") != null);
        Assert.Equal(mode == 3, indexes.GetIndexRegistration("catalog") != null);
        Assert.Equal(1, calls);
    }

    [Fact]
    public void SearchActivationWithoutComposersExplainsHowToRegisterThePackage()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        new UmbracoSearchTestBuilder(services).AddRelewise(options =>
        {
            options.MapContent("article");
            options.ConfigureSearch();
        });
        using ServiceProvider provider = services.BuildServiceProvider();
        var error = Assert.Throws<InvalidOperationException>(() =>
            provider.GetRequiredService<IExportSystem>());
        Assert.Contains("AddComposers()", error.Message);
    }

    [Fact]
    public void SearchPackageDoesNotRequireCoreToBeConfigured()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Mock.Of<IHostApplicationLifetime>());
        services.AddSingleton(Mock.Of<IBackgroundTaskQueue>());
        services.AddScoped(_ => Mock.Of<IPublishedContentChangeStrategy>());
        services.AddSingleton(Mock.Of<IDocumentNavigationQueryService>());
        SearchComposer.ConfigureIntegration(new UmbracoSearchTestBuilder(services));
        using ServiceProvider provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
        IndexOptions indexes = provider.GetRequiredService<IOptions<IndexOptions>>().Value;
        Assert.Null(indexes.GetIndexRegistration(SearchExportOperations.IndexAlias));
        Assert.Null(provider.GetService<IExportSystem>());
    }

    [Fact]
    public void ConfigurationCallbacksRunOnceAfterTheContainerIsBuilt()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        var calls = 0;
        new UmbracoSearchTestBuilder(services).AddRelewise((options, provider) =>
        {
            calls++;
            Assert.Same(TimeProvider.System, provider.GetRequiredService<TimeProvider>());
            options.MapContent("article");
            options.ConfigureSearch();
        });
        services.AddSingleton(TimeProvider.System);
        Assert.Equal(0, calls);
        using ServiceProvider provider = services.BuildServiceProvider();
        Assert.Equal(0, calls);

        provider.GetRequiredService<RelewiseUmbracoConfiguration>();
        provider.GetRequiredService<RelewiseUmbracoConfiguration>();
        Assert.Equal(1, calls);
    }

    [Fact]
    public void SearchImplementationLivesInADependentAssembly()
    {
        Assembly core = typeof(RelewiseUmbracoConfiguration).Assembly;
        Assembly search = typeof(SearchConfigurationExtensions).Assembly;
        Assert.NotEqual(core, search);
        Assert.DoesNotContain(core.GetReferencedAssemblies(), name => name.Name == search.GetName().Name);
        Assert.Contains(search.GetReferencedAssemblies(), name => name.Name == core.GetName().Name);
    }

    [Fact]
    public void RepeatedBootstrapCallsRetainOneExportSystemAndOneContentNotificationHandler()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton(Mock.Of<IHostApplicationLifetime>());
        services.AddSingleton(Mock.Of<IBackgroundTaskQueue>());
        services.AddSingleton(Mock.Of<ICoreScopeProvider>());
        var builder = new UmbracoSearchTestBuilder(services);
        SearchComposer.ConfigureIntegration(builder);
        builder.AddRelewise(options => options.MapContent("article"));
        builder.AddRelewise(options => options.ConfigureSearch());
        using ServiceProvider provider =
            services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        Assert.IsType<UmbracoSearchExportSystem>(Assert.Single(provider.GetServices<IExportSystem>()));
        Assert.Single(provider.GetServices<INotificationHandler<ContentPublishedNotification>>());
    }

    [Fact]
    public void RepeatedConfigureSearchCallsAcrossCallbacksAreRejected()
    {
        var services = new ServiceCollection();
        services.AddSingleton<RelewiseUmbracoConfiguration.Configure>((options, _) => options.ConfigureSearch());
        services.AddSingleton<RelewiseUmbracoConfiguration.Configure>((options, _) => options.ConfigureSearch());
        using ServiceProvider provider = services.BuildServiceProvider();
        var error = Assert.Throws<InvalidOperationException>(() =>
            new RelewiseUmbracoConfiguration(provider));
        Assert.Contains("ConfigureSearch", error.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnlyTheNotificationSystemReceivesContentNotifications(bool notifications)
    {
        var exports = new Mock<IExportSystem>();
        exports.SetupGet(value => value.UsesContentNotifications).Returns(notifications);
        var received = new List<ExportChange>();
        exports.Setup(value => value.EnqueueChanges(It.IsAny<IEnumerable<ExportChange>>()))
            .Callback<IEnumerable<ExportChange>>(received.AddRange);
        var content = new Mock<IContent>();
        var key = Guid.NewGuid();
        content.SetupGet(value => value.Key).Returns(key);
        content.SetupGet(value => value.Published).Returns(true);
        var scopes = new Mock<ICoreScopeProvider>();
        var handler = new ContentExportNotificationHandler(exports.Object, scopes.Object);

        handler.Handle(new ContentPublishedNotification(content.Object, new EventMessages()));
        handler.Handle(new ContentMovedToRecycleBinNotification(
            [new MoveToRecycleBinEventInfo<IContent>(content.Object, "-1,42")], new EventMessages()));

        if (notifications)
        {
            Assert.Equal(
                [
                    new ExportChange(key, ExportChangeImpact.RefreshWithDescendants, Published: true),
                    new ExportChange(key, ExportChangeImpact.Remove, Published: true)
                ],
                received);
        }
        else
        {
            Assert.Empty(received);
            scopes.VerifyNoOtherCalls();
            exports.Verify(value => value.EnqueueChanges(It.IsAny<IEnumerable<ExportChange>>()), Times.Never);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LargePublicationKeepsIndependentRootsAndLaterChildChanges(bool parentFirst)
    {
        static IContent Page(int id, int parentId)
        {
            var page = new Mock<IContent>();
            page.SetupGet(value => value.Id).Returns(id);
            page.SetupGet(value => value.ParentId).Returns(parentId);
            page.SetupGet(value => value.Key).Returns(Guid.NewGuid());
            page.SetupGet(value => value.Published).Returns(true);
            return page.Object;
        }

        var exports = new Mock<IExportSystem>();
        exports.SetupGet(value => value.UsesContentNotifications).Returns(true);
        var received = new List<ExportChange>();
        exports.Setup(value => value.EnqueueChanges(It.IsAny<IEnumerable<ExportChange>>()))
            .Callback<IEnumerable<ExportChange>>(received.AddRange);
        var handler = new ContentExportNotificationHandler(exports.Object, Mock.Of<ICoreScopeProvider>());

        IContent root = Page(id: 1, parentId: -1);
        IContent child = Page(id: 2, parentId: 1);
        IContent independent = Page(id: 3, parentId: 900);
        IContent[] pages = [root, child, .. Enumerable.Range(4, 98).Select(id => Page(id, parentId: 2))];
        if (!parentFirst)
            Array.Reverse(pages);

        handler.Handle(new ContentPublishedNotification(pages.Append(independent).ToArray(), new EventMessages()));

        Assert.Equal(
            [
                new ExportChange(root.Key, ExportChangeImpact.RefreshWithDescendants, Published: true),
                new ExportChange(independent.Key, ExportChangeImpact.RefreshWithDescendants, Published: true)
            ],
            received);

        received.Clear();
        handler.Handle(new ContentPublishedNotification(child, new EventMessages()));
        Assert.Equal(
            new ExportChange(child.Key, ExportChangeImpact.RefreshWithDescendants, Published: true),
            Assert.Single(received));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ContentExportsWaitForCommitAndDiscardRolledBackChanges(bool completed)
    {
        var transaction = new TestScopeContext();
        var scopes = new Mock<ICoreScopeProvider>();
        scopes.SetupGet(value => value.Context).Returns(transaction);
        var exports = new Mock<IExportSystem>();
        exports.SetupGet(value => value.UsesContentNotifications).Returns(true);
        var key = Guid.NewGuid();
        var content = new Mock<IContent>();
        content.SetupGet(value => value.Key).Returns(key);
        content.SetupGet(value => value.Published).Returns(true);
        var handler = new ContentExportNotificationHandler(exports.Object, scopes.Object);

        handler.Handle(new ContentPublishedNotification(content.Object, new EventMessages()));
        exports.Verify(value => value.EnqueueChanges(It.IsAny<IEnumerable<ExportChange>>()), Times.Never);
        transaction.ScopeExit(completed);
        exports.Verify(
            value => value.EnqueueChanges(It.Is<IEnumerable<ExportChange>>(changes => changes.Single().Id == key)),
            completed ? Times.Once() : Times.Never());
    }

}
