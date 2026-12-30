using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Newtonsoft.Json;
using Relewise.Client;
using Relewise.Client.DataTypes;
using Relewise.Client.Extensions;
using Relewise.Client.Requests;
using Relewise.Client.Requests.Conditions;
using Relewise.Client.Requests.Filters;
using Relewise.Client.Requests.Queries;
using Relewise.Client.Responses;
using Relewise.Integrations.Umbraco.Indexing;
using Relewise.Integrations.Umbraco.Mapping;
using Relewise.Integrations.Umbraco.NotificationHandlers;
using Relewise.Integrations.Umbraco.Search;
using Relewise.Integrations.Umbraco.Search.Indexing;
using Relewise.Integrations.Umbraco.Search.Mapping;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.HostedServices;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Models.PublishedContent;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.PublishedCache;
using Umbraco.Cms.Core.Scoping;
#if !UMBRACO_SEARCH_ADDON
using Umbraco.Cms.Core.Search.Indexing;
#endif
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Services.Navigation;
using Umbraco.Cms.Core.Web;
#if UMBRACO_SEARCH_ADDON
using Umbraco.Cms.Search.Core.Models.Indexing;
using Umbraco.Cms.Search.Core.Services.ContentIndexing;
#endif

namespace Relewise.Integrations.Umbraco.Tests.Indexing;

public class SearchExportOperationsTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SourceIsResolvedAndAsynchronouslyDisposedPerExport(bool fail)
    {
        var sources = new List<ScopedPublishedStrategy>();
        await using var fixture = new Fixture(
            configureServices: services =>
                services.AddScoped<IPublishedContentChangeStrategy>(_ =>
                {
                    var source = new ScopedPublishedStrategy(fail);
                    sources.Add(source);
                    return source;
                }));

        for (var i = 0; i < 2; i++)
        {
            if (fail)
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Writer.ExportAsync([]));
            }
            else
            {
                await fixture.Writer.ExportAsync([]);
            }

            Assert.Equal(i + 1, sources.Count);
            Assert.All(sources, source => Assert.True(source.Disposed));
        }

        fixture.Strategy.VerifyNoOtherCalls();
        Assert.Empty(fixture.Tracked);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancelledOperationsDoNotReadOrWriteEntities(bool delete)
    {
        await using var fixture = new Fixture();
        var token = new CancellationToken(true);

        var entity = new DeletedEntity(typeof(Product), "sku", Guid.NewGuid(), Synchronize: true);
        Task operation = delete
            ? fixture.Writer.DeleteAsync([entity], token)
            : fixture.Writer.ExportAsync([Guid.NewGuid()], token: token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);
        Assert.Empty(fixture.Tracked);
        fixture.Reader.VerifyNoOtherCalls();
        fixture.Strategy.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task RawDraftRemovalIsReconciledEvenWhenThePublishedStrategyIgnoresIt()
    {
        await using var fixture = new Fixture();
        Guid removed = Guid.NewGuid(), draft = Guid.NewGuid();

        await fixture.Writer.ApplyChangesAsync(
            new ExportBatch([
                new ExportChange(removed, ExportChangeImpact.Remove),
                new ExportChange(draft, ExportChangeImpact.Refresh)
            ]),
            CancellationToken.None);

        var cleanup =
            Assert.IsType<ContentAdministrativeAction>(Assert.Single(Assert.Single(fixture.Tracked)));
        string filters = JsonConvert.SerializeObject(cleanup.Filters);

        Assert.Contains(removed.ToString("D"), filters);
        Assert.DoesNotContain(draft.ToString("D"), filters);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnavailableMetadataNeverReplacesBusinessCollections(bool product)
    {
        await using var fixture = new Fixture();

        fixture.Reader.Setup(value => value.QueryAsync(It.IsAny<ProductQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProductDetailsCollectionResponse([new ProductResultDetails("external")], 1));
        fixture.Reader.Setup(value => value.QueryAsync(It.IsAny<ContentQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ContentDetailsCollectionResponse([new ContentResultDetails("external")], 1));
        await fixture.Writer.DeleteAsync(
            [
                new DeletedEntity(
                    product ? typeof(Product) : typeof(Client.DataTypes.Content),
                    "external",
                    Guid.NewGuid(),
                    Synchronize: false)
            ],
            CancellationToken.None);

        Trackable action = Assert.Single(Assert.Single(fixture.Tracked));

        if (product)
        {
            var update = Assert.IsType<ProductUpdate>(action);

            Assert.Null(update.Product.Assortments);
            Assert.Null(update.Product.CategoryPaths);
            Assert.False(update.ReplaceExistingVariants);
            Assert.Equal("rwUmbracoPublished", Assert.Single(update.Product.Data!).Key);
        }
        else
        {
            var update = Assert.IsType<ContentUpdate>(action);

            Assert.Null(update.Content.Assortments);
            Assert.Null(update.Content.CategoryPaths);
            Assert.Equal("rwUmbracoPublished", Assert.Single(update.Content.Data!).Key);
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task DeletionIsQueuedOnlyAfterSuccessfulCommit(bool completed, bool reuseId)
    {
        await using var fixture = new Fixture(options => options.MapContent("article", mapping =>
        {
            if (reuseId)
                mapping.IdFromProperty("sku");
        }));
        var transaction = new TestScopeContext();
        var scopes = new Mock<ICoreScopeProvider>();

        scopes.SetupGet(value => value.Context).Returns(transaction);

        var queue = new Mock<IBackgroundTaskQueue>();
        Func<CancellationToken, Task>? work = null;

        queue.Setup(value => value.QueueBackgroundWorkItem(It.IsAny<Func<CancellationToken, Task>>()))
            .Callback<Func<CancellationToken, Task>>(value => work = value);

        static IContent Article(int id)
        {
            var node = new Mock<IContent>();
            node.SetupGet(value => value.ContentType.Alias).Returns("article");
            node.SetupGet(value => value.Id).Returns(id);
            node.SetupGet(value => value.Key).Returns(Guid.NewGuid());
            node.Setup(value => value.GetValue("sku", culture: null, segment: null, published: false))
                .Returns("reused");
            return node.Object;
        }

        var writer = new EntityIndexingQueue(
            fixture.Writer,
            queue.Object,
            Mock.Of<IHostApplicationLifetime>(),
            NullLogger<EntityIndexingQueue>.Instance);
        var exports = new Mock<IExportSystem>();
        exports.Setup(value => value.EnqueueDeletion(It.IsAny<DeletedEntity[]>(), It.IsAny<Guid[]>()))
            .Callback<DeletedEntity[], Guid[]>(writer.EnqueueDeletion);
        var handler = new DeletedEntityIndexingHandler(
            fixture.Services.GetRequiredService<RelewiseUmbracoConfiguration>(),
            Mock.Of<IContentService>(),
            scopes.Object,
            exports.Object,
            NullLogger<DeletedEntityIndexingHandler>.Instance);

        IContent original = Article(42);
        IContent replacement = Article(43);
        handler.Handle(new ContentDeletedNotification(original, new EventMessages()));
        if (reuseId)
        {
            handler.Handle(new ContentDeletedNotification(replacement, new EventMessages()));
            handler.Handle(new ContentDeletedNotification(replacement, new EventMessages()));
        }

        Assert.Null(work);
        transaction.ScopeExit(completed);

        if (completed)
        {
            Assert.NotNull(work);
            await work(CancellationToken.None);
            Trackable[] actions = Assert.Single(fixture.Tracked);
            Assert.Equal(reuseId ? 2 : 1, actions.Length);
            Assert.Contains(original.Key.ToString(), JsonConvert.SerializeObject(actions[0]));
            if (reuseId)
            {
                Assert.All(actions, action => Assert.Contains("reused", JsonConvert.SerializeObject(action)));
                Assert.Contains(replacement.Key.ToString(), JsonConvert.SerializeObject(actions[1]));
            }
            else
            {
                Assert.Contains("42", JsonConvert.SerializeObject(actions[0]));
            }
        }
        else
        {
            Assert.Null(work);
        }
    }

    [Fact]
    public async Task TerminalDeletionUsesTheCapturedCanonicalIdentityWithoutARead()
    {
        await using var fixture = new Fixture();

        var entity = new DeletedEntity(
            typeof(Client.DataTypes.Content),
            "external-id",
            Guid.NewGuid(),
            Synchronize: true);
        await fixture.Writer.DeleteAsync([entity], CancellationToken.None);

        var action =
            Assert.IsType<ContentAdministrativeAction>(Assert.Single(Assert.Single(fixture.Tracked)));

        Assert.Equal(ContentAdministrativeAction.UpdateKind.Delete, action.Kind);
        Assert.Contains("external-id", JsonConvert.SerializeObject(action.Filters));
        fixture.Reader.Verify(
            value => value.QueryAsync(It.IsAny<ContentQuery>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task TerminalDeletionDoesNotDeleteAnExternallyManagedProduct()
    {
        await using var fixture = new Fixture();

        fixture.Reader.Setup(value => value.QueryAsync(It.IsAny<ProductQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProductDetailsCollectionResponse([], null));
        var entity = new DeletedEntity(typeof(Product), "external-product", Guid.NewGuid(), Synchronize: false);
        await fixture.Writer.DeleteAsync([entity], CancellationToken.None);
        Assert.Empty(fixture.Tracked);
        fixture.Reader.Verify(
            value => value.QueryAsync(It.IsAny<ProductQuery>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task RebuildWithoutLocalRecordsScopesReconciliationToMappedSources()
    {
        await using var fixture = new Fixture();

        await fixture.Writer.RebuildAsync();

        var cleanup =
            Assert.IsType<ContentAdministrativeAction>(Assert.Single(Assert.Single(fixture.Tracked)));

        Assert.Equal(ContentAdministrativeAction.UpdateKind.Disable, cleanup.Kind);

        string json = JsonConvert.SerializeObject(cleanup.Filters);

        Assert.DoesNotContain("rwUmbracoSite", json);
        Assert.Contains("rwUmbracoNodeKey", json);
        Assert.Contains("HasValueCondition", json);
        Assert.Contains("article", json);
        Assert.Contains("UmbracoVersionId", json);
        Assert.DoesNotContain("rwUmbracoExportGeneration", json);
        Assert.Null(fixture.Services.GetService<IKeyValueService>());
    }

    [Fact]
    public async Task FailedRebuildNeverReconcilesAndReleasesTheWriter()
    {
        await using var fixture = new Fixture();

        fixture.Strategy.Setup(value => value.RebuildAsync(It.IsAny<ContentIndexInfo>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Fixture export failed"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Writer.RebuildAsync());
        Assert.Empty(fixture.Tracked);
        fixture.Strategy.Setup(value => value.RebuildAsync(It.IsAny<ContentIndexInfo>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        await fixture.Writer.RebuildAsync().WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Single(fixture.Tracked);
    }

    [Fact]
    public async Task FullExportsUseDistinctNumericVersionsWhenTheClockDoesNotAdvance()
    {
        DateTimeOffset time = DateTimeOffset.FromUnixTimeMilliseconds(1800000000000);
        await using var fixture = new Fixture(clock: new FrozenClock(time));

        await fixture.Writer.RebuildAsync();
        await fixture.Writer.RebuildAsync();

        var versions = new List<double>();

        foreach (Trackable[] batch in fixture.Tracked)
        {
            var action = Assert.IsType<ContentAdministrativeAction>(Assert.Single(batch));
            DataFilter version = action.Filters.Items!.OfType<DataFilter>()
                .Single(filter => filter.Key == "UmbracoVersionId");
            var condition = Assert.IsType<EqualsCondition>(Assert.Single(version.Conditions!.Items!));

            Assert.True(condition.Negated);
            Assert.False(version.FilterOutIfKeyIsNotFound);
            versions.Add(condition.Value.ValueAs<double>());
        }

        Assert.Equal(new[] { time.ToUnixTimeMilliseconds(), time.ToUnixTimeMilliseconds() + 1d }, versions);
    }

    [Fact]
    public async Task CancelledFullExportDoesNotRunVersionReconciliation()
    {
        await using var fixture = new Fixture();
        using var cancellation = new CancellationTokenSource();

        fixture.Strategy.Setup(value => value.RebuildAsync(It.IsAny<ContentIndexInfo>(), It.IsAny<CancellationToken>()))
            .Callback(cancellation.Cancel)
            .Returns(Task.CompletedTask);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            fixture.Writer.RebuildAsync(token: cancellation.Token));

        Assert.Empty(fixture.Tracked);
        fixture.Reader.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task FullExportDoesNotReuseThePrecedingExplicitDeltaVersion()
    {
        DateTimeOffset time = DateTimeOffset.FromUnixTimeMilliseconds(1800000000000);
        await using var fixture = new Fixture(clock: new FrozenClock(time));

        await fixture.Writer.ExportAsync([], feedVersion: time.ToUnixTimeMilliseconds());
        await fixture.Writer.RebuildAsync();

        var action = Assert.IsType<ContentAdministrativeAction>(Assert.Single(Assert.Single(fixture.Tracked)));
        DataFilter version = action.Filters.Items!.OfType<DataFilter>()
            .Single(filter => filter.Key == "UmbracoVersionId");
        var condition = Assert.IsType<EqualsCondition>(Assert.Single(version.Conditions!.Items!));

        Assert.Equal(time.ToUnixTimeMilliseconds() + 1d, condition.Value.ValueAs<double>());
    }

    [Fact]
    public async Task RebuildRespectsExportAndAdministrativePoliciesWithinMappingScope()
    {
        await using var fixture = new Fixture(options =>
        {
            options.MapContent("article");
            options.MapContent("excluded", mapping => mapping.Export = false);
            options.MapProduct("product", mapping => mapping.AdministrativeActions = AdministrativeActionPolicy.None());
        });

        fixture.Reader.Setup(value => value.QueryAsync(It.IsAny<ProductQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProductDetailsCollectionResponse([new ProductResultDetails("commerce-product")], 1));

        await fixture.Writer.RebuildAsync();

        Trackable[] actions = [.. fixture.Tracked.SelectMany(batch => batch)];
        ProductUpdate update = Assert.Single(actions.OfType<ProductUpdate>());

        Assert.Equal("commerce-product", update.Product.Id);
        Assert.False(update.Product.Data![RelewiseDataKeys.Published]!.ValueAs<bool>());
        Assert.Empty(actions.OfType<ProductAdministrativeAction>());
        Assert.Single(actions.OfType<ContentAdministrativeAction>());

        foreach (IInvocation invocation in fixture.Reader.Invocations)
        {
            string query = JsonConvert.SerializeObject(invocation.Arguments[0]);

            Assert.Contains("rwUmbracoNodeKey", query);
            Assert.Contains("HasValueCondition", query);
            Assert.Contains("contentTypeAlias", query);
            Assert.Contains("UmbracoVersionId", query);
            Assert.DoesNotContain("rwUmbracoExportGeneration", query);
            Assert.DoesNotContain("excluded", query);
            Assert.DoesNotContain("rwUmbracoSite", query);
        }
    }

    [Fact]
    public async Task ConcurrentRebuildsUseTheSharedQueueWithoutDatabaseLeases()
    {
        await using var fixture = new Fixture();
        var writer = new EntityIndexingQueue(
            fixture.Writer,
            Mock.Of<IBackgroundTaskQueue>(),
            Mock.Of<IHostApplicationLifetime>(),
            NullLogger<EntityIndexingQueue>.Instance);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int active = 0, maximum = 0;

        fixture.Strategy.Setup(value => value.RebuildAsync(It.IsAny<ContentIndexInfo>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                maximum = Math.Max(maximum, Interlocked.Increment(ref active));
                entered.TrySetResult();
                await release.Task;
                Interlocked.Decrement(ref active);
            });

        Task first = writer.RebuildAsync();

        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));

        Task second = writer.RebuildAsync();

        Assert.False(second.IsCompleted);
        release.SetResult();
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(1, maximum);
    }

    [Fact]
    public async Task DeletedSourceIsTargetedByNodeKeyRatherThanItsCurrentCustomId()
    {
        await using var fixture = new Fixture();
        var key = Guid.NewGuid();

        await fixture.Writer.ExportAsync([key]);

        var action =
            Assert.IsType<ContentAdministrativeAction>(Assert.Single(Assert.Single(fixture.Tracked)));

        Assert.Equal(ContentAdministrativeAction.UpdateKind.Delete, action.Kind);
        Assert.Contains(key.ToString("D"), JsonConvert.SerializeObject(action.Filters));
    }

    [Fact]
    public async Task PublishedVariantRefreshesItsParentWithoutAnActiveCulture()
    {
        var variantKey = Guid.NewGuid();
        var productKey = Guid.NewGuid();
        Guid? parentKey = productKey;
        var navigation = new Mock<IDocumentNavigationQueryService>();
        navigation.Setup(value => value.TryGetParentKey(variantKey, out parentKey)).Returns(true);
        var variant = new Mock<IPublishedContent>();
        variant.SetupGet(value => value.Key).Returns(variantKey);
        variant.SetupGet(value => value.ContentType.Alias).Returns("variant");
        var product = new Mock<IPublishedContent>();
        product.SetupGet(value => value.Key).Returns(productKey);
        var cache = new Mock<IPublishedContentCache>();
        cache.Setup(value => value.GetById(variantKey)).Returns(variant.Object);
        cache.Setup(value => value.GetById(preview: false, variantKey)).Returns(variant.Object);
        cache.Setup(value => value.GetById(preview: false, productKey)).Returns(product.Object);
        var context = new Mock<IUmbracoContext>();
        context.SetupGet(value => value.Content).Returns(cache.Object);
        var contexts = new Mock<IUmbracoContextFactory>();
        contexts.Setup(value => value.EnsureUmbracoContext()).Returns(() =>
            new UmbracoContextReference(context.Object, isRoot: false, Mock.Of<IUmbracoContextAccessor>()));

        await using var fixture = new Fixture(
            options => options.MapProduct("product", mapping => mapping.VariantsFromChildren("variant")),
            configureServices: services =>
            {
                services.AddSingleton(navigation.Object);
                services.AddSingleton(contexts.Object);
            });

        await fixture.Writer.ExportAsync([variantKey]);

        fixture.Strategy.Verify(value => value.HandleAsync(
            It.IsAny<IEnumerable<ContentIndexInfo>>(),
            It.Is<IEnumerable<ContentChange>>(changes => changes.Single().Id == productKey),
            It.IsAny<CancellationToken>()), Times.Once);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RebuildStreamsUpdatesAndReconcilesOnlyAfterCompleteDiscovery(bool fail)
    {
        var cache = new Mock<IPublishedContentCache>();
        Guid[] keys = [.. Enumerable.Range(0, 205).Select(_ => Guid.NewGuid())];
        foreach (Guid key in keys)
        {
            var type = new Mock<IPublishedContentType>();
            type.SetupGet(value => value.Alias).Returns("article");
            type.SetupGet(value => value.Variations).Returns(ContentVariation.Culture);
            var node = new Mock<IPublishedContent>();
            node.SetupGet(value => value.Key).Returns(key);
            node.SetupGet(value => value.ContentType).Returns(type.Object);
            cache.Setup(value => value.GetById(key)).Returns(node.Object);
        }

        var context = new Mock<IUmbracoContext>();
        context.SetupGet(value => value.Content).Returns(cache.Object);
        var contexts = new Mock<IUmbracoContextFactory>();
        contexts.Setup(value => value.EnsureUmbracoContext()).Returns(() =>
            new UmbracoContextReference(context.Object, isRoot: false, Mock.Of<IUmbracoContextAccessor>()));
        await using var fixture = new Fixture(
            configure: options =>
            {
                options.UseContentKeysAsIds = true;
                options.MapContent("article", mapping =>
                    mapping.AdministrativeActions = AdministrativeActionPolicy.None());
            },
            configureServices: services =>
            {
                services.AddSingleton(contexts.Object);
                services.AddSingleton(Mock.Of<IPublishedContentStatusFilteringService>());
            });
        List<Trackable[]> tracked = fixture.Tracked;
        var failures = new Queue<bool>([fail]);
        fixture.Strategy.Setup(value => value.RebuildAsync(It.IsAny<ContentIndexInfo>(), It.IsAny<CancellationToken>()))
            .Returns(async (ContentIndexInfo index, CancellationToken token) =>
            {
                token.ThrowIfCancellationRequested();
                for (var i = 0; i < keys.Length; i++)
                {
                    await index.Indexer.AddOrUpdateAsync(
                        index.IndexAlias,
                        keys[i],
                        UmbracoObjectTypes.Document,
                        [new Variation("en-US", null)],
                        [],
                        protection: null, default);
                    if (i == 100)
                    {
                        Assert.True(tracked.Count > 0);
                        if (failures.TryDequeue(out bool shouldFail) && shouldFail)
                            throw new InvalidOperationException("Discovery failed after a delivered batch");
                    }
                }
            });

        if (fail)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Writer.RebuildAsync());
            fixture.Reader.VerifyNoOtherCalls();
        }

        int preceding = fixture.Tracked.Count;
        await fixture.Writer.RebuildAsync();
        Assert.Equal(new[] { 100, 100, 5 }, fixture.Tracked.Skip(preceding).Select(batch => batch.Length));
        Assert.All(fixture.Tracked.SelectMany(batch => batch), update => Assert.IsType<ContentUpdate>(update));
        fixture.Reader.Verify(value => value.QueryAsync(
            It.IsAny<ContentQuery>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task DeltaAndRebuildMapPreparedCallbacksAndHonorFieldWithdrawal(bool rebuild, bool direct)
    {
        var key = Guid.NewGuid();
        var type = new Mock<IPublishedContentType>();
        type.SetupGet(value => value.Alias).Returns("article");
        type.SetupGet(value => value.Variations).Returns(ContentVariation.Culture);
        var node = new Mock<IPublishedContent>();
        node.SetupGet(value => value.Key).Returns(key);
        node.SetupGet(value => value.ContentType).Returns(type.Object);
        var cache = new Mock<IPublishedContentCache>();
        cache.Setup(value => value.GetById(key)).Returns(node.Object);
        var context = new Mock<IUmbracoContext>();
        context.SetupGet(value => value.Content).Returns(cache.Object);
        var contexts = new Mock<IUmbracoContextFactory>();
        contexts.Setup(value => value.EnsureUmbracoContext()).Returns(() =>
            new UmbracoContextReference(context.Object, isRoot: false, Mock.Of<IUmbracoContextAccessor>()));
        await using var fixture = new Fixture(options =>
        {
            options.UseContentKeysAsIds = true;
            options.ConfigureSearch();
            options.MapContent("article", mapping =>
            {
                mapping.AdministrativeActions = AdministrativeActionPolicy.None();
                mapping.Map(entity => entity.DisplayName, "computedHeading", field => field.FromIndexField());
                mapping.MapData("computedStock", field => field.FromIndexField());
            });
        }, configureServices: services =>
        {
            services.AddSingleton(contexts.Object);
            services.AddSingleton(Mock.Of<IPublishedContentStatusFilteringService>());
        });
        SearchExportOperations writer = fixture.Writer;
        List<Trackable[]> tracked = fixture.Tracked;
        var currentFields = new List<IndexField>
        {
            new("computedHeading", new IndexValue { Texts = ["Pipeline replacement"] }, "en-US", null),
            new("computedStock", new IndexValue { Integers = [20] }, null, null)
        };
        async Task Callback(ContentIndexInfo index)
        {
            await index.Indexer.AddOrUpdateAsync(index.IndexAlias, key, UmbracoObjectTypes.Document,
                [new Variation("en-US", null)], currentFields, protection: null, default);
        }

        fixture.Strategy.Setup(value => value.RebuildAsync(It.IsAny<ContentIndexInfo>(), It.IsAny<CancellationToken>()))
            .Returns((ContentIndexInfo index, CancellationToken _) => Callback(index));
        fixture.Strategy.Setup(value => value.HandleAsync(It.IsAny<IEnumerable<ContentIndexInfo>>(),
                It.IsAny<IEnumerable<ContentChange>>(), It.IsAny<CancellationToken>()))
            .Returns((IEnumerable<ContentIndexInfo> indexes, IEnumerable<ContentChange> _, CancellationToken _) =>
                Callback(Assert.Single(indexes)));

        async Task<ContentUpdate> ExportAsync()
        {
            tracked.Clear();
            if (direct)
            {
                var batch = new ExportSourceBatch();
                batch.Keys.Add(key);
                batch.Documents[key] = IndexingKeyCollector.CreateDocument(
                    [new Variation("en-US", null)], protection: null, currentFields);
                await writer.ApplyDocumentsAsync(batch, CancellationToken.None);
            }
            else if (rebuild)
            {
                await writer.RebuildAsync();
            }
            else
            {
                await writer.ExportAsync([key]);
            }

            return Assert.Single(tracked.SelectMany(batch => batch).OfType<ContentUpdate>());
        }

        ContentUpdate initial = await ExportAsync();
        Assert.Equal("Pipeline replacement", Assert.Single(initial.Content.DisplayName!.Values!).Text);
        Assert.Equal(20d, initial.Content.Data!["computedStock"]!.ValueAs<double>());
        currentFields.Clear();
        ContentUpdate removed = await ExportAsync();
        Assert.Null(removed.Content.Data!["computedStock"]);
        Assert.True(removed.Content.DisplayName!.Values is null or { Count: 0 });
        node.Verify(value => value.GetProperty(It.IsAny<string>()), Times.Never);
        if (direct)
            fixture.Strategy.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ExplicitNativeDeletionDoesNotRecollectAndReexportTheDocument()
    {
        var key = Guid.NewGuid();
        var contents = new Mock<IContentService>();
        contents.Setup(value => value.GetById(key)).Returns(
            Mock.Of<IContent>(content => content.ContentType ==
                Mock.Of<ISimpleContentType>(type => type.Alias == "article")));
        await using var fixture = new Fixture(configureServices: services => services.AddSingleton(contents.Object));
        var removed = new ExportSourceBatch();
        removed.Keys.Add(key);

        await fixture.Writer.ApplyDocumentsAsync(removed, CancellationToken.None);

        var action = Assert.IsType<ContentAdministrativeAction>(Assert.Single(Assert.Single(fixture.Tracked)));
        Assert.Equal(ContentAdministrativeAction.UpdateKind.Disable, action.Kind);
        fixture.Strategy.VerifyNoOtherCalls();
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public ServiceProvider Services { get; }
        public SearchExportOperations Writer { get; }
        public Mock<IPublishedContentChangeStrategy> Strategy { get; } = new();
        public Mock<IDataAccessor> Reader { get; } = new();
        public List<Trackable[]> Tracked { get; } = [];

        public Fixture(
            Action<RelewiseUmbracoOptionsBuilder>? configure = null,
            TimeProvider? clock = null,
            Action<IServiceCollection>? configureServices = null)
        {
            var tracker = new Mock<ITracker>();

            tracker.Setup(value => value.TrackAsync(It.IsAny<IEnumerable<Trackable>>(), It.IsAny<CancellationToken>()))
                .Callback<IEnumerable<Trackable>, CancellationToken>((items, _) => Tracked.Add([.. items]))
                .Returns(Task.CompletedTask);

            Mock<IDataAccessor> reader = Reader;

            reader.Setup(value => value.QueryAsync(It.IsAny<ContentQuery>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ContentDetailsCollectionResponse([], 0));

            var clients = new Mock<IRelewiseClientFactory>();

            clients.Setup(value => value.GetClient<ITracker>(Constants.ClientNames.Integration))
                .Returns(tracker.Object);
            clients.Setup(value => value.GetClient<IDataAccessor>(It.IsAny<string>())).Returns(reader.Object);

            var contexts = new Mock<IUmbracoContextFactory>();

            contexts.Setup(value => value.EnsureUmbracoContext())
                .Returns(() =>
                    new UmbracoContextReference(Mock.Of<IUmbracoContext>(), false, Mock.Of<IUmbracoContextAccessor>()));

            var languages = new Mock<ILanguageService>();

            languages.Setup(value => value.GetAllAsync()).ReturnsAsync(Array.Empty<ILanguage>());
            Strategy.Setup(value => value.RebuildAsync(It.IsAny<ContentIndexInfo>(), It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
            Strategy.Setup(value => value.HandleAsync(
                    It.IsAny<IEnumerable<ContentIndexInfo>>(),
                    It.IsAny<IEnumerable<ContentChange>>(),
                    It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);

            var services = new ServiceCollection();

            services.AddLogging();
            services.AddSingleton(clock ?? TimeProvider.System);
            services.AddSingleton<RelewiseUmbracoConfiguration.Configure>((options, _) =>
                (configure ?? (builder => builder.MapContent("article", mapping => mapping.AutoMap())))(options));
            services.AddSingleton<RelewiseUmbracoConfiguration>();
            services.AddSingleton(clients.Object);
            services.AddSingleton(contexts.Object);
            services.AddSingleton(languages.Object);
            services.AddSingleton(Strategy.Object);
            services.AddSingleton(Mock.Of<IDocumentNavigationQueryService>());
            services.AddScoped<UmbracoSearchExportSource>();
            services.AddSingleton(Mock.Of<IContentService>());
            services.AddSingleton<IntegrationTransport>();
            services.AddSingleton<SearchExportOperations>();
            configureServices?.Invoke(services);
            Services = services.BuildServiceProvider(
                new ServiceProviderOptions
                { ValidateScopes = true, ValidateOnBuild = true });
            Writer = Services.GetRequiredService<SearchExportOperations>();
        }

        public ValueTask DisposeAsync()
        {
            return Services.DisposeAsync();
        }
    }

    private sealed class FrozenClock(DateTimeOffset time) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow()
        {
            return time;
        }
    }

    private sealed class ScopedPublishedStrategy(bool fail) : IPublishedContentChangeStrategy, IAsyncDisposable
    {
        public bool Disposed { get; private set; }

        public Task HandleAsync(
            IEnumerable<ContentIndexInfo> indexes,
            IEnumerable<ContentChange> changes,
            CancellationToken token) => RebuildAsync(Assert.Single(indexes), token);

        public Task RebuildAsync(ContentIndexInfo index, CancellationToken token)
        {
            Assert.False(Disposed);
            return fail ? Task.FromException(new InvalidOperationException("Source failed")) : Task.CompletedTask;
        }

        public async ValueTask DisposeAsync()
        {
            await Task.Yield();
            Disposed = true;
        }
    }
}
