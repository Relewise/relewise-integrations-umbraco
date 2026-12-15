using System.Collections.Concurrent;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Relewise.Client;
using Relewise.Client.DataTypes;
using Relewise.Client.DataTypes.Search.Facets.Result;
using Relewise.Client.Extensions;
using Relewise.Client.Requests.Search;
using Relewise.Client.Responses.Search;
using Relewise.Integrations.Umbraco.Infrastructure.Mvc.Middlewares;
using Relewise.Integrations.Umbraco.Search;
using Relewise.Integrations.Umbraco.Search.Searching;
using Umbraco.Cms.Core.Configuration.Models;
using Umbraco.Cms.Core.Models.PublishedContent;
using Umbraco.Cms.Core.Routing;
#if !UMBRACO_SEARCH_ADDON
using Umbraco.Cms.Core.Search.Querying;
using Umbraco.Cms.Core.Search.Querying.Faceting;
#endif
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Web;
#if UMBRACO_SEARCH_ADDON
using Umbraco.Cms.Search.Core.Models.Searching;
using Umbraco.Cms.Search.Core.Models.Searching.Faceting;
#endif
using Umbraco.Cms.Web.Common.ApplicationBuilder;
using static Relewise.Integrations.Umbraco.Tests.Mapping.ContentIdentityTestSupport;
#if !UMBRACO_SEARCH_ADDON
using SearchConstants = Umbraco.Cms.Core.Constants.Search;
#endif
#if UMBRACO_SEARCH_ADDON
using SearchConstants = Umbraco.Cms.Search.Core.Constants;
#endif

namespace Relewise.Integrations.Umbraco.Tests.Tracking;

public class ContentTrackingTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AutomaticViewsUseExportIdentityAndDoNotTrackPreview(
        bool useKeys,
        bool preview)
    {
        var published = new Mock<IPublishedContent>();

        published.SetupGet(x => x.Id).Returns(1234);
        published.SetupGet(x => x.Key).Returns(SharedKey);

        var contentType = new Mock<IPublishedContentType>();

        contentType.SetupGet(x => x.Alias).Returns("article");
        published.SetupGet(x => x.ContentType).Returns(contentType.Object);

        var request = new Mock<IPublishedRequest>();

        request.SetupGet(x => x.PublishedContent).Returns(published.Object);

        var umbraco = new Mock<IUmbracoContext>();

        umbraco.SetupGet(x => x.PublishedRequest).Returns(request.Object);
        umbraco.SetupGet(x => x.InPreviewMode).Returns(preview);

        var factory = new Mock<IUmbracoContextFactory>();

        factory.Setup(x => x.EnsureUmbracoContext())
            .Returns(() =>
                new UmbracoContextReference(umbraco.Object, false, Mock.Of<IUmbracoContextAccessor>()));

        var tracker = new Mock<ITracker>();
        ContentView? captured = null;

        tracker.Setup(x => x.TrackAsync(It.IsAny<ContentView>(), It.IsAny<CancellationToken>()))
            .Callback<ContentView, CancellationToken>((view, _) => captured = view)
            .Returns(Task.CompletedTask);

        var services = new ServiceCollection();

        var clients = new Mock<IRelewiseClientFactory>(MockBehavior.Strict);
        clients.Setup(value => value.GetClient<ITracker>(Constants.ClientNames.BehavioralTracking))
            .Returns(tracker.Object);
        services.AddSingleton(factory.Object);
        services.AddSingleton(clients.Object);
        services.AddSingleton(
            new Mock<ITracker>(MockBehavior.Strict)
                .Object); // An unrelated default client must not receive views.

        var userLocator = new Mock<IRelewiseUserLocator>();

        userLocator.Setup(x => x.GetUserAsync()).ReturnsAsync(User.Anonymous());
        services.AddSingleton(userLocator.Object);

        using ServiceProvider provider = services.BuildServiceProvider();
        var nextCalled = false;
        var middleware = new RelewiseViewTrackingMiddleware(
            _ =>
            {
                nextCalled = true;
                return Task.CompletedTask;
            },
            Configuration(useKeys.ToString()));

        var completion = new ResponseCompletion();
        var http = new DefaultHttpContext { RequestServices = provider };
        http.Request.Method = HttpMethods.Get;
        http.Features.Set<IHttpResponseFeature>(completion);
        http.Response.ContentType = "text/html";
        await middleware.InvokeAsync(http);
        Assert.Null(captured); // Tracking must not delay the page handler.
        await completion.CompleteAsync();

        Assert.True(nextCalled);
        tracker.Verify(
            value => value.TrackAsync(It.IsAny<ContentView>(), It.IsAny<CancellationToken>()),
            preview ? Times.Never : Times.Once);

        if (preview)
        {
            Assert.Null(captured);
        }
        else
        {
            Assert.NotNull(captured);
            Assert.Equal(useKeys ? SharedKey.ToString("D") : "1234", captured.Content.Id);
        }
    }

    [Theory]
    [InlineData("temporary")]
    [InlineData("authenticated")]
    [InlineData("anonymous")]
    public async Task BehavioralViewsAndAllSearchRequestsShareTheRequestScopedUser(string identityKind)
    {
        var published = new Mock<IPublishedContent>();

        published.SetupGet(x => x.ContentType.Alias).Returns("article");
        published.SetupGet(x => x.Id).Returns(1234);
        published.SetupGet(x => x.Key).Returns(SharedKey);

        var request = new Mock<IPublishedRequest>();

        request.SetupGet(x => x.PublishedContent).Returns(published.Object);

        var umbraco = new Mock<IUmbracoContext>();

        umbraco.SetupGet(x => x.PublishedRequest).Returns(request.Object);

        var contexts = new Mock<IUmbracoContextFactory>();

        contexts.Setup(x => x.EnsureUmbracoContext())
            .Returns(() =>
                new UmbracoContextReference(umbraco.Object, false, Mock.Of<IUmbracoContextAccessor>()));

        var views = new ConcurrentBag<ContentView>();
        var tracker = new Mock<ITracker>();

        tracker.Setup(x => x.TrackAsync(It.IsAny<ContentView>(), It.IsAny<CancellationToken>()))
            .Callback<ContentView, CancellationToken>((view, _) => views.Add(view))
            .Returns(Task.CompletedTask);

        var searches = new ConcurrentBag<ContentSearchRequest>();
        var searcher = new Mock<Relewise.Client.Search.ISearcher>();

        searcher.Setup(x => x.SearchAsync(It.IsAny<ContentSearchRequest>(), It.IsAny<CancellationToken>()))
            .Callback<ContentSearchRequest, CancellationToken>((search, _) => searches.Add(search))
            .ReturnsAsync(
                new ContentSearchResponse
                {
                    Hits = 0,
                    Results = [],
                    Facets = new ContentFacetResult
                    {
                        Items =
                        [
                            new ContentDataDoubleValueFacetResult("number", [], null, []),
                            new ContentDataStringValueFacetResult("tag", [], null, [])
                        ]
                    }
                });

        var clients = new Mock<IRelewiseClientFactory>();

        clients.Setup(x => x.GetClient<ITracker>(Constants.ClientNames.BehavioralTracking)).Returns(tracker.Object);
        clients.Setup(x => x.GetClient<Relewise.Client.Search.ISearcher>(Constants.ClientNames.Integration))
            .Returns(searcher.Object);

        var accessor = new HttpContextAccessor();
        var locators = new ConcurrentBag<Mock<IRelewiseUserLocator>>();
        var services = new ServiceCollection();

        services.AddSingleton(contexts.Object);
        services.AddScoped<IRelewiseUserLocator>(_ =>
        {
            var locator = new Mock<IRelewiseUserLocator>();
            var user = (User)accessor.HttpContext!.Items["User"]!;

            locator.As<IDisposable>();
            locator.Setup(x => x.GetUserAsync())
                .Returns(async () =>
                {
                    await Task.Delay(5);
                    return user;
                });
            locators.Add(locator);

            return locator.Object;
        });
        services.AddSingleton(clients.Object);

        var store = new Mock<IKeyValueService>();

        services.Configure<GlobalSettings>(settings =>
            settings.Id = "identity-test");
        services.AddSingleton(store.Object);
        services.AddSingleton<RelewiseUmbracoConfiguration.Configure>((options, _) =>
        {
            options.MapContent("article");
            options.ConfigureSearch(search =>
            {
                search.AddContentProvider(
                    "articles",
                    fields =>
                    {
                        fields.MapData<string[]>("tag");
                        fields.MapData<int>("number");
                    });
                search.DefaultPublishedContentProviderAlias = "articles";
            });
        });
        services.AddSingleton<RelewiseUmbracoConfiguration>();

        using ServiceProvider root =
            services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var provider = new MappedEntitySearcher(
            root.GetRequiredService<RelewiseUmbracoConfiguration>(),
            root.GetRequiredService<IServiceScopeFactory>(),
            accessor);
        var middleware = new RelewiseViewTrackingMiddleware(_ => Task.CompletedTask, Configuration("true"));
        var requestScopes = root.GetRequiredService<IServiceScopeFactory>();

        await Task.WhenAll(
            Enumerable.Range(0, 12)
                .Select(async visitor =>
                {
                    try
                    {
                        User currentUser = identityKind switch
                        {
                            "temporary" => User.ByTemporaryId($"browser-{visitor}"),
                            "authenticated" => User.ByAuthenticatedId($"customer-{visitor}", $"browser-{visitor}"),
                            _ => User.Anonymous()
                        };
                        using IServiceScope scope = requestScopes.CreateScope();

                        accessor.HttpContext = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
                        accessor.HttpContext.Items["User"] = currentUser;
                        var completion = new ResponseCompletion();
                        accessor.HttpContext.Request.Method = HttpMethods.Get;
                        accessor.HttpContext.Features.Set<IHttpResponseFeature>(completion);
                        accessor.HttpContext.Response.ContentType = "text/html";
                        await middleware.InvokeAsync(accessor.HttpContext);
                        await completion.CompleteAsync();

                        var query = $"article-{visitor}";

                        await provider.SearchAsync(
                            SearchConstants.IndexAliases.PublishedContent,
                            query,
                            facets:
                            [
                                new KeywordFacet("tag"),
                                new IntegerExactFacet("number")
                            ],
                            culture: "en-US",
                            accessContext: new AccessContext(Guid.NewGuid(), []));
                        Assert.Contains(views, view => ReferenceEquals(currentUser, view.User));

                        ContentSearchRequest[] visitorSearches = [.. searches.Where(search => search.Term == query)];

                        Assert.Single(visitorSearches); // Results and all facet counts share the same search.
                        Assert.All(visitorSearches, search => Assert.Same(currentUser, search.User));
                    }
                    finally
                    {
                        accessor.HttpContext = null;
                    }
                }));
        Assert.Equal(12, views.Count);
        Assert.Equal(12, locators.Count);

        foreach (Mock<IRelewiseUserLocator> locator in locators)
        {
            // View + search; metadata must not identify a visitor.
            locator.Verify(x => x.GetUserAsync(), Times.Exactly(2));
            locator.As<IDisposable>().Verify(x => x.Dispose(), Times.Once);
        }
    }

    [Fact]
    public void TrackingRegistrationDoesNotResolveScopedIdentityAtStartup()
    {
        var services = new ServiceCollection();

        services.AddScoped<IRelewiseUserLocator>(_ =>
            throw new InvalidOperationException("Must only resolve during a request"));

        using ServiceProvider root =
            services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var builder = new Mock<IUmbracoApplicationBuilderContext>();

        builder.SetupGet(x => x.ApplicationServices).Returns(root);
        builder.SetupGet(x => x.AppBuilder).Returns(new ApplicationBuilder(root));

        builder.Object.TrackContentViews();
    }
}
