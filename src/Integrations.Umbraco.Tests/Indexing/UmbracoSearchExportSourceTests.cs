using Moq;
using Relewise.Integrations.Umbraco.Indexing;
using Relewise.Integrations.Umbraco.Search.Indexing;
using Umbraco.Cms.Core.Models;
#if !UMBRACO_SEARCH_ADDON
using Umbraco.Cms.Core.Search.Indexing;
#endif
using Umbraco.Cms.Core.Services.Navigation;
#if UMBRACO_SEARCH_ADDON
using Umbraco.Cms.Search.Core.Models.Indexing;
using Umbraco.Cms.Search.Core.Services.ContentIndexing;
#endif

namespace Relewise.Integrations.Umbraco.Tests.Indexing;

public class UmbracoSearchExportSourceTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BranchRemovalIncludesDescendantsAndAllowsLaterReindexing(bool rebuild)
    {
        Guid parent = Guid.NewGuid(), child = Guid.NewGuid(), grandchild = Guid.NewGuid();
        IEnumerable<Guid> descendants = [child, grandchild];
        var navigation = new Mock<IDocumentNavigationQueryService>();
        navigation.Setup(value => value.TryGetDescendantsKeys(parent, out descendants)).Returns(true);
        var strategy = new Mock<IPublishedContentChangeStrategy>();

        async Task Collect(ContentIndexInfo index)
        {
            await index.Indexer.AddOrUpdateAsync(
                index.IndexAlias, child, UmbracoObjectTypes.Document, [new Variation("da-DK", null)], [], null, default);
            await index.Indexer.AddOrUpdateAsync(
                index.IndexAlias, grandchild, UmbracoObjectTypes.Document, [new Variation("da-DK", null)], [], null, default);
            await index.Indexer.DeleteAsync(index.IndexAlias, [parent], default);
            await index.Indexer.AddOrUpdateAsync(
                index.IndexAlias, child, UmbracoObjectTypes.Document, [new Variation("en-US", null)], [], null, default);
        }

        strategy.Setup(value => value.HandleAsync(
                It.IsAny<IEnumerable<ContentIndexInfo>>(),
                It.IsAny<IEnumerable<ContentChange>>(),
                It.IsAny<CancellationToken>()))
            .Returns((IEnumerable<ContentIndexInfo> indexes, IEnumerable<ContentChange> _, CancellationToken _) =>
                Collect(Assert.Single(indexes)));
        strategy.Setup(value => value.RebuildAsync(It.IsAny<ContentIndexInfo>(), It.IsAny<CancellationToken>()))
            .Returns((ContentIndexInfo index, CancellationToken _) => Collect(index));
        var source = new UmbracoSearchExportSource(strategy.Object, navigation.Object);

        ExportSourceBatch batch = rebuild
            ? await CollectRebuildAsync(source, CancellationToken.None)
            : await source.CollectAsync(
                [new ExportChange(parent, ExportChangeImpact.Remove, Published: true)],
                CancellationToken.None);

        Assert.Equal(new[] { parent, child, grandchild }.Order(), batch.Keys.Order());
        KeyValuePair<Guid, ExportSourceDocument> remaining = Assert.Single(batch.Documents);
        Assert.Equal(child, remaining.Key);
        Assert.Equal(new[] { "en-US" }, remaining.Value.Cultures);
        navigation.Verify(value => value.TryGetDescendantsKeys(parent, out descendants), Times.Once);
    }

    [Theory]
    [InlineData(ChangeImpact.Refresh, ContentState.Draft)]
    [InlineData(ChangeImpact.Refresh, ContentState.Published)]
    [InlineData(ChangeImpact.RefreshWithDescendants, ContentState.Draft)]
    [InlineData(ChangeImpact.RefreshWithDescendants, ContentState.Published)]
    [InlineData(ChangeImpact.Remove, ContentState.Draft)]
    [InlineData(ChangeImpact.Remove, ContentState.Published)]
    public async Task DiscoveryPreservesImpactStateAndCancellation(ChangeImpact impact, ContentState state)
    {
        var key = Guid.NewGuid();
        ContentChange native = ContentChange.Document(key, impact, state);
        using var cancellation = new CancellationTokenSource();
        CancellationToken expectedToken = cancellation.Token;
        var strategy = new Mock<IPublishedContentChangeStrategy>(MockBehavior.Strict);
        strategy.Setup(value => value.HandleAsync(
                It.IsAny<IEnumerable<ContentIndexInfo>>(),
                It.IsAny<IEnumerable<ContentChange>>(),
                expectedToken))
            .Returns((
                IEnumerable<ContentIndexInfo> indexes,
                IEnumerable<ContentChange> changes,
                CancellationToken token) =>
            {
                Assert.Equal(expectedToken, token);
                ContentIndexInfo index = Assert.Single(indexes);
                Assert.Equal(SearchExportOperations.IndexAlias, index.IndexAlias);
                Assert.Equal(new[] { UmbracoObjectTypes.Document }, index.ContainedObjectTypes);
                ContentChange actual = Assert.Single(changes);
                Assert.Equal(native.Id, actual.Id);
                Assert.Equal(native.ObjectType, actual.ObjectType);
                Assert.Equal(native.ChangeImpact, actual.ChangeImpact);
                Assert.Equal(native.ContentState, actual.ContentState);
                return Task.Delay(0, token);
            });

        var source = new UmbracoSearchExportSource(strategy.Object, Mock.Of<IDocumentNavigationQueryService>());
        ExportSourceBatch batch = await source.CollectAsync(
            [UmbracoSearchExportSource.FromChange(native)],
            expectedToken);

        // Even an ignored draft removal must reach lifecycle reconciliation.
        Assert.Equal(impact == ChangeImpact.Remove, batch.Keys.Contains(key));
        Assert.Empty(batch.Documents);
        strategy.VerifyAll();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CollectionPreservesCallbackOrderAndSeparatesExportAndSearchCultures(bool rebuild)
    {
        Guid key = Guid.NewGuid(), removed = Guid.NewGuid(), group = Guid.NewGuid();
        var strategy = new Mock<IPublishedContentChangeStrategy>(MockBehavior.Strict);

        async Task Collect(ContentIndexInfo index)
        {
            await index.Indexer.AddOrUpdateAsync(
                index.IndexAlias,
                removed,
                UmbracoObjectTypes.Document,
                [new Variation("en-US", null)],
                [],
                null, default);
            await index.Indexer.DeleteAsync(index.IndexAlias, [removed], default);
            await index.Indexer.AddOrUpdateAsync(
                index.IndexAlias,
                key,
                UmbracoObjectTypes.Document,
                [new Variation(null, null), new Variation("da-DK", null), new Variation("en-US", "vip")],
                [],
                new ContentProtection([group]), default);
        }

        if (rebuild)
        {
            strategy.Setup(value => value.RebuildAsync(It.IsAny<ContentIndexInfo>(), It.IsAny<CancellationToken>()))
                .Returns((ContentIndexInfo index, CancellationToken token) =>
                {
                    token.ThrowIfCancellationRequested();
                    return Collect(index);
                });
        }
        else
        {
            strategy.Setup(value => value.HandleAsync(
                    It.IsAny<IEnumerable<ContentIndexInfo>>(),
                    It.IsAny<IEnumerable<ContentChange>>(),
                    It.IsAny<CancellationToken>()))
                .Returns((
                    IEnumerable<ContentIndexInfo> indexes,
                    IEnumerable<ContentChange> _,
                    CancellationToken token) =>
                {
                    token.ThrowIfCancellationRequested();
                    return Collect(Assert.Single(indexes));
                });
        }

        var source = new UmbracoSearchExportSource(strategy.Object, Mock.Of<IDocumentNavigationQueryService>());
        ExportSourceBatch batch = rebuild
            ? await CollectRebuildAsync(source, CancellationToken.None)
            : await source.CollectAsync(
                [new ExportChange(key, ExportChangeImpact.Refresh, true)],
                CancellationToken.None);

        Assert.Equal(new[] { key, removed }.Order(), batch.Keys.Order());
        KeyValuePair<Guid, ExportSourceDocument> entry = Assert.Single(batch.Documents);
        Assert.Equal(key, entry.Key);
        Assert.Equal(new[] { null, "da-DK", "en-US" }, entry.Value.Cultures);
        Assert.Equal(new[] { "", "da-dk" }, entry.Value.SearchCultures);
        Assert.Equal(new[] { group }, entry.Value.AccessIds);
        strategy.VerifyAll();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancelledCollectionDoesNotInvokeTheFramework(bool rebuild)
    {
        var strategy = new Mock<IPublishedContentChangeStrategy>(MockBehavior.Strict);
        var source = new UmbracoSearchExportSource(strategy.Object, Mock.Of<IDocumentNavigationQueryService>());
        var token = new CancellationToken(true);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rebuild
            ? CollectRebuildAsync(source, token)
            : source.CollectAsync([], token));
        strategy.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task FailedCollectionIsNotReusedByTheNextOperation()
    {
        var key = Guid.NewGuid();
        var attempt = 0;
        var strategy = new Mock<IPublishedContentChangeStrategy>();
        strategy.Setup(value => value.RebuildAsync(It.IsAny<ContentIndexInfo>(), It.IsAny<CancellationToken>()))
            .Returns(async (ContentIndexInfo index, CancellationToken token) =>
            {
                token.ThrowIfCancellationRequested();
                if (attempt++ == 0)
                {
                    await index.Indexer.DeleteAsync(index.IndexAlias, [key], default);
                    throw new InvalidOperationException("Discovery failed");
                }
            });
        var source = new UmbracoSearchExportSource(strategy.Object, Mock.Of<IDocumentNavigationQueryService>());

        await Assert.ThrowsAsync<InvalidOperationException>(() => CollectRebuildAsync(source, CancellationToken.None));
        ExportSourceBatch batch = await CollectRebuildAsync(source, CancellationToken.None);
        Assert.Empty(batch.Keys);
        Assert.Empty(batch.Documents);
    }

    [Fact]
    public async Task FrameworkReturningAfterCancellationDoesNotFlushTheFinalBatch()
    {
        using var cancellation = new CancellationTokenSource();
        var collected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var strategy = new Mock<IPublishedContentChangeStrategy>();
        strategy.Setup(value => value.RebuildAsync(It.IsAny<ContentIndexInfo>(), It.IsAny<CancellationToken>()))
            .Returns(async (ContentIndexInfo index, CancellationToken token) =>
            {
                await index.Indexer.AddOrUpdateAsync(
                    index.IndexAlias,
                    Guid.NewGuid(),
                    UmbracoObjectTypes.Document,
                    [new Variation("en-US", null)],
                    [],
                    protection: null, default);
                token.ThrowIfCancellationRequested();
                collected.SetResult();
                await release.Task;
            });
        var source = new UmbracoSearchExportSource(strategy.Object, Mock.Of<IDocumentNavigationQueryService>());
        var writes = 0;

        Task<Guid[]> rebuild = source.RebuildAsync((_, token) =>
        {
            writes++;
            token.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }, cancellation.Token);
        await collected.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        release.SetResult();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rebuild);

        Assert.Equal(0, writes);
        strategy.VerifyAll();
    }

    [Fact]
    public async Task FailedBatchDeliveryStopsRebuildBeforeLaterDocumentsAreCollected()
    {
        var collected = 0;
        var strategy = new Mock<IPublishedContentChangeStrategy>();
        strategy.Setup(value => value.RebuildAsync(It.IsAny<ContentIndexInfo>(), It.IsAny<CancellationToken>()))
            .Returns(async (ContentIndexInfo index, CancellationToken token) =>
            {
                for (var i = 0; i < 101; i++)
                {
                    token.ThrowIfCancellationRequested();
                    collected++;
                    await index.Indexer.AddOrUpdateAsync(
                        index.IndexAlias,
                        Guid.NewGuid(),
                        UmbracoObjectTypes.Document,
                        [new Variation("en-US", null)],
                        [],
                        protection: null, default);
                }
            });
        var source = new UmbracoSearchExportSource(strategy.Object, Mock.Of<IDocumentNavigationQueryService>());
        var failure = new InvalidOperationException("Delivery failed");
        var writes = 0;

        var actual = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            source.RebuildAsync((_, token) =>
            {
                writes++;
                token.ThrowIfCancellationRequested();
                return Task.FromException(failure);
            }, CancellationToken.None));

        Assert.Same(failure, actual);
        Assert.Equal(100, collected);
        Assert.Equal(1, writes);
        strategy.VerifyAll();
    }

    private static async Task<ExportSourceBatch> CollectRebuildAsync(
        UmbracoSearchExportSource source,
        CancellationToken token)
    {
        var batch = new ExportSourceBatch();
        Guid[] removed = await source.RebuildAsync((next, _) =>
        {
            batch.Include(next);
            return Task.CompletedTask;
        }, token);
        batch.Keys.UnionWith(removed);
        foreach (Guid key in removed)
        {
            batch.Documents.Remove(key);
        }

        return batch;
    }

}
