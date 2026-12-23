using Moq;
using Newtonsoft.Json;
using Relewise.Client;
using Relewise.Client.DataTypes;
using Relewise.Client.Extensions;
using Relewise.Client.Requests;
using Relewise.Client.Requests.Filters;
using Relewise.Client.Requests.Queries;
using Relewise.Client.Responses;
using Relewise.Integrations.Umbraco.Indexing;
using Relewise.Integrations.Umbraco.NotificationHandlers;
using Umbraco.Cms.Core.Sync;
using Content = Relewise.Client.DataTypes.Content;

namespace Relewise.Integrations.Umbraco.Tests.Indexing;

public class EntityExportDeliveryTests
{
    [Theory]
    [InlineData(typeof(Content))]
    [InlineData(typeof(Product))]
    [InlineData(typeof(Brand))]
    [InlineData(typeof(ProductCategory))]
    [InlineData(typeof(ContentCategory))]
    public void DeleteRequiresOriginalNodeAndBusinessId(Type type)
    {
        var deleted = new DeletedEntity(type, "reused-id", Guid.NewGuid(), Synchronize: true);
        string payload = JsonConvert.SerializeObject(EntityExportDelivery.DeleteIdentity(deleted));
        Assert.Contains("reused-id", payload);
        Assert.Contains("rwUmbracoNodeKey", payload);
        Assert.Contains(deleted.NodeKey.ToString("D"), payload);
    }

    [Fact]
    public async Task DemotionDuringAvailabilityQueryPreventsTheFollowingWrite()
    {
        var roles = new Mock<IServerRoleAccessor>();
        roles.SetupGet(value => value.CurrentServerRole).Returns(ServerRole.SchedulingPublisher);
        var ownership = new CacheExportOwnership(new ContentCacheExportPolicy(roles.Object));
        var reader = new Mock<IDataAccessor>();
        reader.Setup(value => value.QueryAsync(It.IsAny<ContentQuery>(), It.IsAny<CancellationToken>()))
            .Callback(() => roles.SetupGet(value => value.CurrentServerRole).Returns(ServerRole.Subscriber))
            .ReturnsAsync(new ContentDetailsCollectionResponse([new ContentResultDetails("entity")], 1));
        var clients = new Mock<IRelewiseClientFactory>();
        clients.Setup(value => value.GetClient<IDataAccessor>(It.IsAny<string>())).Returns(reader.Object);
        var tracker = new Mock<ITracker>();
        var request = new EntityReconciliationRequest(
            typeof(Content), new FilterCollection(new ContentIdFilter("entity")), Synchronize: true, Delete: false);

        await Assert.ThrowsAsync<OperationCanceledException>(() => EntityExportDelivery.ReconcileAsync(
            clients.Object, tracker.Object, [request], ownership, CancellationToken.None));

        reader.Verify(value => value.QueryAsync(It.IsAny<ContentQuery>(), It.IsAny<CancellationToken>()), Times.Once);
        tracker.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task OwnedDeletesRespectTrackerLimitWithoutAvailabilityQueries()
    {
        DeletedEntity[] items = [.. Enumerable.Range(0, 5).Select(index =>
            new DeletedEntity(typeof(Product), $"sku-{index}", Guid.NewGuid(), Synchronize: true))];
        var clients = new Mock<IRelewiseClientFactory>(MockBehavior.Strict);
        var tracker = new Mock<ITracker>();
        tracker.SetupGet(value => value.BatchSize).Returns(2);
        List<int> sizes = [];
        tracker.Setup(value => value.TrackAsync(It.IsAny<IEnumerable<Trackable>>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<Trackable>, CancellationToken>((actions, _) => sizes.Add(actions.Count()))
            .Returns(Task.CompletedTask);

        await EntityExportDelivery.DeleteAsync(clients.Object, tracker.Object, items, CancellationToken.None);

        Assert.Equal([2, 2, 1], sizes);
        clients.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ExternalDeletesSplitAtOneHundredFiltersWithoutRepeatingKeys()
    {
        DeletedEntity[] items = [.. Enumerable.Range(0, 101).Select(index =>
            new DeletedEntity(typeof(Product), $"sku-{index}", Guid.NewGuid(), Synchronize: false))];
        var reader = new Mock<IDataAccessor>();
        reader.Setup(value => value.QueryAsync(It.IsAny<ProductQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProductDetailsCollectionResponse([], 0));
        var clients = new Mock<IRelewiseClientFactory>();
        clients.Setup(value => value.GetClient<IDataAccessor>(Constants.ClientNames.Integration))
            .Returns(reader.Object);
        var tracker = new Mock<ITracker>();
        tracker.SetupGet(value => value.BatchSize).Returns(500);

        await EntityExportDelivery.DeleteAsync(clients.Object, tracker.Object, items, CancellationToken.None);

        Assert.Equal(2, reader.Invocations.Count);
        string first = JsonConvert.SerializeObject(reader.Invocations[0].Arguments[0]);
        string last = JsonConvert.SerializeObject(reader.Invocations[1].Arguments[0]);
        foreach (DeletedEntity item in items[..100])
        {
            Assert.Contains(item.NodeKey.ToString("D"), first);
            Assert.DoesNotContain(item.NodeKey.ToString("D"), last);
        }

        Assert.DoesNotContain(items[^1].NodeKey.ToString("D"), first);
        Assert.Contains(items[^1].NodeKey.ToString("D"), last);
        tracker.Verify(value => value.TrackAsync(
            It.IsAny<IEnumerable<Trackable>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ExternalProductRemovalsShareOneQueryAndOneAvailabilityWrite()
    {
        DeletedEntity[] items = [.. Enumerable.Range(0, 100).Select(index =>
            new DeletedEntity(typeof(Product), $"sku-{index}", Guid.NewGuid(), Synchronize: false))];
        var reader = new Mock<IDataAccessor>();
        reader.Setup(value => value.QueryAsync(It.IsAny<ProductQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProductDetailsCollectionResponse(
                [.. items.Select(item => new ProductResultDetails(item.Id))], 100));
        var clients = new Mock<IRelewiseClientFactory>();
        clients.Setup(value => value.GetClient<IDataAccessor>(Constants.ClientNames.Integration))
            .Returns(reader.Object);
        var tracker = new Mock<ITracker>();

        await EntityExportDelivery.DeleteAsync(clients.Object, tracker.Object, items, CancellationToken.None);

        string query = JsonConvert.SerializeObject(Assert.Single(reader.Invocations).Arguments[0]);
        Assert.All(items, item => Assert.Contains(item.NodeKey.ToString("D"), query));
        tracker.Verify(value => value.TrackAsync(
            It.Is<IEnumerable<Trackable>>(updates => updates.OfType<ProductUpdate>().Count() == 100),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task OnlyPermanentlyDeletedOwnedEntitiesSkipAvailabilityReads(
        bool product,
        bool delete,
        bool synchronize)
    {
        var reader = new Mock<IDataAccessor>(MockBehavior.Strict);
        reader.Setup(value => value.QueryAsync(It.IsAny<ProductQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProductDetailsCollectionResponse([new ProductResultDetails("entity")], 1));
        reader.Setup(value => value.QueryAsync(It.IsAny<ContentQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ContentDetailsCollectionResponse([new ContentResultDetails("entity")], 1));
        var sent = new List<Trackable>();
        var tracker = new Mock<ITracker>();
        tracker.Setup(value => value.TrackAsync(It.IsAny<IEnumerable<Trackable>>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<Trackable>, CancellationToken>((items, _) => sent.AddRange(items))
            .Returns(Task.CompletedTask);
        var clients = new Mock<IRelewiseClientFactory>();
        clients.Setup(value => value.GetClient<IDataAccessor>(It.IsAny<string>())).Returns(reader.Object);
        var request = new EntityReconciliationRequest(
            product ? typeof(Product) : typeof(Content),
            new FilterCollection(product ? new ProductIdFilter("entity") : new ContentIdFilter("entity")),
            Synchronize: synchronize,
            Delete: delete);

        await EntityExportDelivery.ReconcileAsync(
            clients.Object,
            tracker.Object,
            [request],
            CancellationToken.None);

        bool read = !synchronize || !delete;
        Assert.Equal(read ? 1 : 0, reader.Invocations.Count);
        Assert.Equal((read ? 1 : 0) + (synchronize ? 1 : 0), sent.Count);
        tracker.Verify(value => value.TrackAsync(It.IsAny<IEnumerable<Trackable>>(), It.IsAny<CancellationToken>()),
            Times.Once);

        if (read)
        {
            Dictionary<string, DataValue?>? data = product
                ? Assert.IsType<ProductUpdate>(sent[0]).Product.Data
                : Assert.IsType<ContentUpdate>(sent[0]).Content.Data;
            Assert.False(data![RelewiseDataKeys.Published]!.ValueAs<bool>());
        }

        if (synchronize)
        {
            if (product)
            {
                Assert.Equal(
                    delete
                        ? ProductAdministrativeAction.UpdateKind.Delete
                        : ProductAdministrativeAction.UpdateKind.Disable,
                    Assert.IsType<ProductAdministrativeAction>(sent[^1]).ProductUpdateKind);
            }
            else
            {
                Assert.Equal(
                    delete
                        ? ContentAdministrativeAction.UpdateKind.Delete
                        : ContentAdministrativeAction.UpdateKind.Disable,
                    Assert.IsType<ContentAdministrativeAction>(sent[^1]).Kind);
            }
        }
    }
}
