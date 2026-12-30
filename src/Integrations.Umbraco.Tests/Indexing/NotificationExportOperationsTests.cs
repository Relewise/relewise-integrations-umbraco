using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Moq;
using Moq.Language.Flow;
using Relewise.Client;
using Relewise.Client.DataTypes;
using Relewise.Client.Extensions;
using Relewise.Client.Requests;
using Relewise.Client.Requests.Queries;
using Relewise.Client.Responses;
using Relewise.Integrations.Umbraco.Indexing;
using Relewise.Integrations.Umbraco.Mapping;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.HostedServices;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Models.PublishedContent;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Persistence.Querying;
using Umbraco.Cms.Core.PublishedCache;
using Umbraco.Cms.Core.Scoping;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Services.Changes;
using Umbraco.Cms.Core.Services.Navigation;
using Umbraco.Cms.Core.Sync;
using Umbraco.Cms.Core.Web;
using Payload = Umbraco.Cms.Core.Cache.ContentCacheRefresher.JsonPayload;
using PublicAccess = Umbraco.Cms.Core.Constants.Conventions.PublicAccess;

namespace Relewise.Integrations.Umbraco.Tests.Indexing;

public class NotificationExportOperationsTests
{
    [Theory]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public async Task OnlyCulturesWithAPublishedAncestorPathAreExported(
        bool rebuild,
        bool englishPublished,
        bool danishPublished)
    {
        await using var fixture = new Fixture(configureMapping: options => options.MapBrand("article", mapping =>
        {
            mapping.AdministrativeActions = AdministrativeActionPolicy.None();
            mapping.UseMapper<CultureMapper>();
        }));
        IPublishedContent node = fixture.PublishedArticle();
        var ancestor = new Mock<IPublishedContent>();
        ancestor.SetupGet(value => value.ContentType.Variations).Returns(ContentVariation.Culture);
        string[] available = [.. new[] { "en-US", "da-DK" }.Where(culture =>
            culture == "en-US" ? englishPublished : danishPublished)];
        ancestor.SetupGet(value => value.Cultures).Returns(available.ToDictionary(
            culture => culture,
            culture => new PublishedCultureInfo(culture, culture, culture, DateTime.UnixEpoch)));
        var ancestorKey = Guid.NewGuid();
        IEnumerable<Guid> ancestors = [ancestorKey];
        fixture.Navigation.Setup(value => value.TryGetAncestorsKeys(node.Key, out ancestors)).Returns(true);
        fixture.Cache.Setup(value => value.GetById(false, ancestorKey)).Returns(ancestor.Object);

        if (rebuild)
        {
            await fixture.Exports.RebuildAsync();
        }
        else
        {
            await fixture.Exports.ApplyChangesAsync(
                new ExportBatch([new ExportChange(node.Key, ExportChangeImpact.Remove, true)]),
                CancellationToken.None);
        }

        BrandUpdate[] updates = [.. fixture.Sent.OfType<BrandUpdate>()];
        if (englishPublished)
        {
            BrandUpdate update = Assert.Single(updates);
            string[] expected = danishPublished ? ["en-US", "da-DK"] : ["en-US"];
            Assert.NotNull(update.Brand.Data);
            Assert.Equal(expected, update.Brand.Data["mappedCultures"]!.ValueAs<List<string>>());
        }
        else
        {
            Assert.Empty(updates);
        }
    }

    [Theory]
    [InlineData(false, false, null, null, 1, 0)]
    [InlineData(true, false, null, null, 0, 1)]
    [InlineData(true, true, null, null, 0, 0)]
    [InlineData(false, false, true, false, 0, 1)]
    [InlineData(true, false, false, true, 1, 0)]
    [InlineData(true, false, null, true, 0, 0)]
    [InlineData(true, true, null, false, 0, 1)]
    public async Task OnlyTheSelectedSourceSendsRequestsAndDeletionRemainsIndependent(
        bool configuredCache,
        bool configuredDisabled,
        bool? useCache,
        bool? disable,
        int publishWrites,
        int cacheWrites)
    {
        var roles = new Mock<IServerRoleAccessor>();
        roles.SetupGet(value => value.CurrentServerRole).Returns(ServerRole.Single);
        var requests = new RequestCounter();
        using var client = new HttpClient(requests);
        var tracker = new Tracker(Guid.NewGuid(), "test", "https://localhost/") { OverriddenHttpClient = client };
        var clients = new Mock<IRelewiseClientFactory>(MockBehavior.Strict);
        clients.Setup(value => value.GetClient<ITracker>(Constants.ClientNames.Integration)).Returns(tracker);

        await using var fixture = new Fixture(services =>
        {
            var builder = new UmbracoSearchTestBuilder(services);
            services.AddSingleton(builder.Config);
            builder.Config["Relewise:Umbraco:UseContentCacheNotifications"] = configuredCache.ToString();
            builder.Config["Relewise:Umbraco:DisableContentCacheExports"] = configuredDisabled.ToString();
            builder.AddRelewise();
            builder.AddRelewise(options =>
            {
                if (useCache.HasValue)
                    options.UseContentCacheNotifications = useCache.Value;
                if (disable.HasValue)
                    options.DisableContentCacheExports = disable.Value;
            });

            services.AddSingleton(Mock.Of<IHostApplicationLifetime>());
            services.AddSingleton(Mock.Of<IBackgroundTaskQueue>());
            services.AddSingleton(Mock.Of<ICoreScopeProvider>());
            services.AddSingleton(new ContentCacheExportPolicy(roles.Object));
            services.AddSingleton(clients.Object);
        }, options => options.MapBrand("article", mapping => mapping.UseMapper<CultureMapper>()));

        IPublishedContent page = fixture.PublishedArticle();
        var editable = Mock.Of<IContent>(item =>
            item.Id == 42 && item.Key == page.Key && item.Published && item.ContentType.Alias == "article");

        fixture.Content.Setup(service => service.GetByIds(It.IsAny<IEnumerable<int>>())).Returns([editable]);

        // Drain between signals so queue coalescing cannot hide a duplicate export.
        await fixture.DispatchAsync(new ContentPublishedNotification(editable, new EventMessages()));
        Assert.Equal(publishWrites, requests.Count);

        Payload[] payload =
        [
            new() { Id = 42, ChangeTypes = TreeChangeTypes.RefreshNode },
            new() { Id = 42, ChangeTypes = TreeChangeTypes.RefreshBranch },
            new() { Id = 43, ChangeTypes = TreeChangeTypes.RefreshNode, Blueprint = true }
        ];
        await fixture.DispatchAsync(new ContentCacheRefresherNotification(payload, MessageType.RefreshByPayload));
        Assert.Equal(publishWrites + cacheWrites, requests.Count);
        fixture.Content.Verify(service => service.GetByIds(It.IsAny<IEnumerable<int>>()), Times.Exactly(cacheWrites));
        fixture.Content.Verify(
            service => service.GetByIds(It.Is<IEnumerable<int>>(ids => ids.SequenceEqual(new[] { 42 }))),
            Times.Exactly(cacheWrites));

        await fixture.DispatchAsync(new ContentDeletedNotification(editable, new EventMessages()));
        Assert.Equal(publishWrites + cacheWrites + 1, requests.Count);
        roles.VerifyGet(value => value.CurrentServerRole, cacheWrites == 0 ? Times.Never() : Times.AtLeastOnce());
        clients.Verify(value => value.GetClient<IDataAccessor>(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task FullExportWorksWithoutUmbracoSearchAndReconcilesMappedEntities()
    {
        await using var fixture = new Fixture();
        await fixture.Exports.RebuildAsync();
        var action = Assert.IsType<ContentAdministrativeAction>(Assert.Single(fixture.Sent));
        Assert.Equal(ContentAdministrativeAction.UpdateKind.Disable, action.Kind);
        fixture.Content.Verify(value => value.GetRootContent(), Times.Once);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingPublishedContentIsDisabledOrDeletedAccordingToSourceAvailability(bool deleted)
    {
        await using var fixture = new Fixture();
        var key = Guid.NewGuid();
        if (!deleted)
        {
            fixture.Content.Setup(value => value.GetById(key))
                .Returns(Mock.Of<IContent>(value => value.ContentType.Alias == "article"));
        }

        await fixture.Exports.ExportAsync([key]);
        var action = Assert.IsType<ContentAdministrativeAction>(Assert.Single(fixture.Sent));
        Assert.Equal(
            deleted ? ContentAdministrativeAction.UpdateKind.Delete : ContentAdministrativeAction.UpdateKind.Disable,
            action.Kind);
    }

    [Fact]
    public async Task BranchUsesNavigationAndBatchesAvailabilityChecksForMissingPages()
    {
        await using var fixture = new Fixture();
        var key = Guid.NewGuid();
        IEnumerable<Guid> descendants = Enumerable.Range(0, 1000).Select(_ => Guid.NewGuid()).ToArray();
        fixture.Navigation.Setup(value => value.TryGetDescendantsKeys(key, out descendants)).Returns(true);

        var sizes = new List<int>();
        fixture.Content.Setup(service => service.GetByIds(It.IsAny<IEnumerable<Guid>>()))
            .Returns((IEnumerable<Guid> keys) =>
            {
                Guid[] batch = [.. keys];
                sizes.Add(batch.Length);
                Guid first = batch[0];
                return new[] { Mock.Of<IContent>(item => item.Key == first) };
            });

        await fixture.Exports.ApplyChangesAsync(
            new ExportBatch([new ExportChange(key, ExportChangeImpact.RefreshWithDescendants)]),
            CancellationToken.None);

        Assert.Equal([500, 500, 1], sizes);
        fixture.Content.Verify(value => value.GetById(It.IsAny<Guid>()), Times.Never);
        ContentAdministrativeAction.UpdateKind[] kinds =
            [.. fixture.Sent.Cast<ContentAdministrativeAction>().Select(action => action.Kind)];
        Assert.Equal(2, kinds.Length);
        Assert.Contains(ContentAdministrativeAction.UpdateKind.Disable, kinds);
        Assert.Contains(ContentAdministrativeAction.UpdateKind.Delete, kinds);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task MappingFailureLogsTheSourceAndPreservesTheOriginalException(bool cancel, bool timeout)
    {
        using var stopping = new CancellationTokenSource();
        Exception error = timeout
            ? new TaskCanceledException("Mapper dependency timed out", new TimeoutException())
            : new FormatException("Invalid field");
        var mapper = new Mock<IEntityMapper<Brand>>();
        ISetup<IEntityMapper<Brand>, Task> setup = mapper.Setup(value =>
            value.MapAsync(It.IsAny<EntityMappingContext<Brand>>(), It.IsAny<CancellationToken>()));
        if (cancel)
        {
            setup.Callback(stopping.Cancel).ThrowsAsync(new OperationCanceledException(stopping.Token));
        }
        else
        {
            setup.ThrowsAsync(error);
        }

        await using var fixture = new Fixture(
            services => services.AddSingleton(mapper.Object),
            options => options.MapBrand("article", mapping =>
            {
                mapping.AdministrativeActions = AdministrativeActionPolicy.None();
                mapping.UseMapper<IEntityMapper<Brand>>();
            }));
        IPublishedContent node = fixture.PublishedArticle();
        IEnumerable<Guid> ancestors = [];
        fixture.Navigation.Setup(value => value.TryGetAncestorsKeys(node.Key, out ancestors)).Returns(true);

        var logger = new Mock<ILogger<EntityIndexingQueue>>();
        var queue = new EntityIndexingQueue(
            fixture.Exports,
            Mock.Of<IBackgroundTaskQueue>(),
            Mock.Of<IHostApplicationLifetime>(),
            logger.Object);

        Task export = queue.RebuildAsync(token: stopping.Token);
        if (cancel)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => export);
            Assert.Empty(logger.Invocations);
        }
        else
        {
            Assert.Same(error, await Assert.ThrowsAsync(error.GetType(), () => export));
            IInvocation log = Assert.Single(logger.Invocations);
            Assert.Equal(LogLevel.Error, log.Arguments[0]);
            Assert.Same(error, log.Arguments[3]);
            var fields = Assert.IsAssignableFrom<IReadOnlyList<KeyValuePair<string, object?>>>(log.Arguments[2]);
            Assert.Contains(new KeyValuePair<string, object?>("NodeKey", node.Key), fields);
            Assert.Contains(new KeyValuePair<string, object?>("DocumentTypeAlias", "article"), fields);
            Assert.Contains("Export all mapped entities", log.Arguments[2]?.ToString());
        }

        Assert.Empty(fixture.Sent);
    }

    [Fact]
    public async Task CancelledExportDoesNotReadContentOrSendUpdates()
    {
        await using var fixture = new Fixture();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            fixture.Exports.RebuildAsync(token: new CancellationToken(true)));
        fixture.Content.VerifyNoOtherCalls();
        Assert.Empty(fixture.Sent);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CollectionResolvesAccessServicesOncePerExportAndOnlyForRequiredRules(bool restricted)
    {
        var navigationResolutions = 0;
        var accessResolutions = 0;
        var memberResolutions = 0;
        var groupResolutions = 0;
        var access = new Mock<IPublicAccessService>();
        if (restricted)
        {
            var entry = new PublicAccessEntry(
                Guid.NewGuid(),
                protectedNodeId: 42,
                loginNodeId: 43,
                noAccessNodeId: 44,
                []);
            entry.AddRule("first", PublicAccess.MemberUsernameRuleType);
            entry.AddRule("second", PublicAccess.MemberUsernameRuleType);
            entry.AddRule("buyers", PublicAccess.MemberRoleRuleType);
            entry.AddRule("editors", PublicAccess.MemberRoleRuleType);
            access.Setup(value => value.GetEntryForContent(It.IsAny<string>())).Returns(entry);
        }

        await using var fixture = new Fixture(services =>
        {
            services.AddTransient(_ =>
            {
                navigationResolutions++;
                return Mock.Of<IDocumentNavigationQueryService>();
            });
            services.AddTransient(_ =>
            {
                accessResolutions++;
                return access.Object;
            });
            services.AddTransient(_ =>
            {
                memberResolutions++;
                return Mock.Of<IMemberService>();
            });
            services.AddTransient(_ =>
            {
                groupResolutions++;
                return Mock.Of<IMemberGroupService>();
            });
        });

        Guid[] keys = [fixture.PublishedArticle().Key, fixture.PublishedArticle().Key];
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            await fixture.Exports.ExportAsync(keys);
            Assert.Equal(attempt, navigationResolutions);
            Assert.Equal(attempt, accessResolutions);
            Assert.Equal(restricted ? attempt : 0, memberResolutions);
            Assert.Equal(restricted ? attempt : 0, groupResolutions);
        }

        access.Verify(value => value.GetEntryForContent(It.IsAny<string>()), Times.Exactly(4));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ContentServicesAreResolvedAndAsynchronouslyDisposedPerOperation(bool fail)
    {
        var disposals = new List<bool>();
        await using var fixture = new Fixture(services => services.AddScoped<IContentService>(_ =>
        {
            int index = disposals.Count;
            disposals.Add(false);
            var content = new Mock<IContentService>();
            content.Setup(value => value.GetRootContent())
                .Returns(() =>
                {
                    Assert.False(disposals[index]);
                    if (fail)
                        throw new InvalidOperationException("Source failure");
                    return [];
                });
            content.As<IAsyncDisposable>()
                .Setup(value => value.DisposeAsync())
                .Returns(async () =>
                {
                    await Task.Yield();
                    disposals[index] = true;
                });
            return content.Object;
        }));

        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (fail)
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Exports.RebuildAsync());
            }
            else
            {
                await fixture.Exports.RebuildAsync();
            }

            Assert.Equal(attempt + 1, disposals.Count);
            Assert.All(disposals, disposed => Assert.True(disposed));
        }

        if (fail)
            Assert.Empty(fixture.Sent);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly ServiceProvider _services;
        public Mock<IContentService> Content { get; } = new();
        public Mock<IPublishedContentCache> Cache { get; } = new();
        public Mock<IDocumentNavigationQueryService> Navigation { get; } = new();
        public List<Trackable> Sent { get; } = [];
        public NotificationExportOperations Exports { get; }

        public Fixture(
            Action<IServiceCollection>? configure = null,
            Action<RelewiseUmbracoOptionsBuilder>? configureMapping = null)
        {
            Content.Setup(value => value.GetRootContent()).Returns([]);
            var languages = new Mock<ILanguageService>();
            languages.Setup(value => value.GetAllAsync()).ReturnsAsync(Array.Empty<ILanguage>());
            var tracker = new Mock<ITracker>();
            tracker.Setup(value => value.TrackAsync(It.IsAny<IEnumerable<Trackable>>(), It.IsAny<CancellationToken>()))
                .Callback<IEnumerable<Trackable>, CancellationToken>((items, _) => Sent.AddRange(items))
                .Returns(Task.CompletedTask);
            var reader = new Mock<IDataAccessor>();
            reader.Setup(value => value.QueryAsync(It.IsAny<ContentQuery>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ContentDetailsCollectionResponse([], 0));
            var clients = new Mock<IRelewiseClientFactory>();
            clients.Setup(value => value.GetClient<ITracker>(Constants.ClientNames.Integration))
                .Returns(tracker.Object);
            clients.Setup(value => value.GetClient<IDataAccessor>(It.IsAny<string>())).Returns(reader.Object);
            var contexts = new Mock<IUmbracoContextFactory>();
            var context = new Mock<IUmbracoContext>();
            context.SetupGet(value => value.Content).Returns(Cache.Object);
            contexts.Setup(value => value.EnsureUmbracoContext())
                .Returns(() =>
                    new UmbracoContextReference(context.Object, false, Mock.Of<IUmbracoContextAccessor>()));
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<RelewiseUmbracoConfiguration.Configure>((options, _) =>
            {
                if (configureMapping == null)
                {
                    options.MapContent("article");
                }
                else
                {
                    configureMapping(options);
                }
            });
            services.AddSingleton<RelewiseUmbracoConfiguration>();
            services.AddSingleton(Content.Object);
            services.AddSingleton(languages.Object);
            services.AddSingleton(clients.Object);
            services.AddSingleton(contexts.Object);
            services.AddSingleton(Navigation.Object);
            services.AddSingleton(Mock.Of<IPublicAccessService>());
            services.AddSingleton<IntegrationTransport>();
            services.AddSingleton<NotificationExportOperations>();
            configure?.Invoke(services);
            _services = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
            Exports = _services.GetRequiredService<NotificationExportOperations>();
        }

        public ValueTask DisposeAsync() => _services.DisposeAsync();

        public async Task DispatchAsync<T>(T notification) where T : INotification
        {
            INotificationHandler<T> handler = Assert.Single(_services.GetServices<INotificationHandler<T>>());
            handler.Handle(notification);

            var exports = _services.GetRequiredService<IExportSystem>();
            await exports.ApplyChangesAsync([], CancellationToken.None);
        }

        public IPublishedContent PublishedArticle()
        {
            var type = new Mock<IPublishedContentType>();
            type.SetupGet(value => value.Alias).Returns("article");
            type.SetupGet(value => value.Variations).Returns(ContentVariation.Culture);
            var node = new Mock<IPublishedContent>();
            node.SetupGet(value => value.Id).Returns(42);
            node.SetupGet(value => value.Key).Returns(Guid.NewGuid());
            node.SetupGet(value => value.Path).Returns("-1,42");
            node.SetupGet(value => value.ContentType).Returns(type.Object);
            node.SetupGet(value => value.Cultures).Returns(new Dictionary<string, PublishedCultureInfo>
            {
                ["en-US"] = new("en-US", "English", "english", DateTime.UnixEpoch),
                ["da-DK"] = new("da-DK", "Danish", "danish", DateTime.UnixEpoch)
            });
            Cache.Setup(value => value.GetById(node.Object.Key)).Returns(node.Object);

            var editable = Mock.Of<IContent>(value => value.Key == node.Object.Key && value.Id == 42);
            Content.Setup(value => value.GetById(node.Object.Key)).Returns(editable);
            Content.Setup(value => value.GetRootContent()).Returns([editable]);
            Content.Setup(value => value.GetPagedDescendants(
                    42, 0, 1000, out It.Ref<long>.IsAny, It.IsAny<IQuery<IContent>?>(), It.IsAny<Ordering?>()))
                .Returns([]);
            return node.Object;
        }
    }

    private sealed class RequestCounter : HttpMessageHandler
    {
        public int Count { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Count++;
            return Task.FromResult(new HttpResponseMessage());
        }
    }

    private sealed class CultureMapper : IEntityMapper<Brand>
    {
        public Task MapAsync(EntityMappingContext<Brand> context, CancellationToken token)
        {
            context.Entity.Data!["mappedCultures"] = context.CulturesToPublish.ToArray();
            return Task.CompletedTask;
        }
    }
}
