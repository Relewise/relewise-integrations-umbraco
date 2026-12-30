using Moq;
using Relewise.Integrations.Umbraco.Indexing;
using Relewise.Integrations.Umbraco.NotificationHandlers;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Services.Changes;
using Umbraco.Cms.Core.Sync;
using Payload = Umbraco.Cms.Core.Cache.ContentCacheRefresher.JsonPayload;

namespace Relewise.Integrations.Umbraco.Tests.Indexing;

public class CacheExportTests
{
    [Fact]
    public void InactiveCacheHandlerSkipsContentLookupAndQueue()
    {
        var documents = new Mock<IContentService>(MockBehavior.Strict);
        var exports = new Mock<IExportSystem>(MockBehavior.Strict);
        exports.SetupGet(system => system.UsesContentCacheNotifications).Returns(false);
        var handler = new ContentCacheExportHandler(exports.Object, documents.Object);
        Payload[] payload = [new() { Id = 42, ChangeTypes = TreeChangeTypes.RefreshNode }];

        handler.Handle(new ContentCacheRefresherNotification(payload, MessageType.RefreshByPayload));

        documents.VerifyNoOtherCalls();
        exports.Verify(system => system.EnqueueChanges(It.IsAny<IEnumerable<ExportChange>>()), Times.Never);
    }

    [Fact]
    public void DuplicatePayloadsKeepBranchScopeAndUseTheSuppliedKey()
    {
        var documents = new Mock<IContentService>(MockBehavior.Strict);
        var key = Guid.NewGuid();
        Payload[] payload =
        [
            new() { Id = 42, Key = key, ChangeTypes = TreeChangeTypes.RefreshNode },
            new() { Id = 42, ChangeTypes = TreeChangeTypes.RefreshBranch }
        ];

        ExportChange change = Assert.Single(Dispatch(documents.Object, payload));
        Assert.Equal(new ExportChange(key, ExportChangeImpact.RefreshWithDescendants), change);
    }

    [Fact]
    public void LargeKeyedTransferNeedsNoEditableContentLookups()
    {
        var documents = new Mock<IContentService>(MockBehavior.Strict);
        Payload[] payload = Enumerable.Range(1, 1001)
            .Select(id => new Payload { Id = id, Key = Guid.NewGuid(), ChangeTypes = TreeChangeTypes.RefreshNode })
            .ToArray();

        List<ExportChange> changes = Dispatch(documents.Object, payload);

        Assert.Equal(payload.Select(item => item.Key), changes.Select(change => (Guid?)change.Id));
    }

    [Fact]
    public void MixedPayloadLooksUpOnlyMissingKeys()
    {
        var documents = new Mock<IContentService>(MockBehavior.Strict);
        var key = Guid.NewGuid();
        var other = Guid.NewGuid();
        documents.Setup(service => service.GetByIds(It.Is<IEnumerable<int>>(ids => ids.SequenceEqual(new[] { 43 }))))
            .Returns([Mock.Of<IContent>(c => c.Id == 43 && c.Key == other)]);

        List<ExportChange> changes = Dispatch(documents.Object,
        [
            new Payload { Id = 42, ChangeTypes = TreeChangeTypes.RefreshBranch },
            new Payload { Id = 42, Key = key, ChangeTypes = TreeChangeTypes.RefreshNode },
            new Payload { Id = 43, Key = Guid.Empty, ChangeTypes = TreeChangeTypes.RefreshNode }
        ]);

        Assert.Equal(
            [
                new ExportChange(key, ExportChangeImpact.RefreshWithDescendants),
                new ExportChange(other, ExportChangeImpact.Refresh)
            ],
            changes);
    }

    [Fact]
    public void RepeatedNodeRefreshesDoNotExpandToTheWholeBranch()
    {
        var key = Guid.NewGuid();
        var documents = new Mock<IContentService>();
        var item = Mock.Of<IContent>(c => c.Id == 42 && c.Key == key);
        documents.Setup(service => service.GetByIds(It.IsAny<IEnumerable<int>>())).Returns([item]);

        ExportChange change = Assert.Single(Dispatch(documents.Object,
        [
            new Payload { Id = 42, ChangeTypes = TreeChangeTypes.RefreshNode },
            new Payload { Id = 42, ChangeTypes = TreeChangeTypes.RefreshNode },
            new Payload { Id = 0, ChangeTypes = TreeChangeTypes.RefreshAll }
        ]));

        Assert.Equal(new ExportChange(key, ExportChangeImpact.Refresh), change);
        documents.Verify(service => service.GetByIds(It.Is<IEnumerable<int>>(ids => ids.SequenceEqual(new[] { 42 }))),
            Times.Once);
    }

    [Fact]
    public void LargeTransfersLimitContentLookupsAndSkipMissingItems()
    {
        var documents = new Mock<IContentService>();
        var sizes = new List<int>();
        documents.Setup(service => service.GetByIds(It.IsAny<IEnumerable<int>>()))
            .Returns((IEnumerable<int> ids) =>
            {
                sizes.Add(ids.Count());
                return Array.Empty<IContent>();
            });
        Payload[] payload = Enumerable.Range(1, 1001)
            .Select(id => new Payload { Id = id, ChangeTypes = TreeChangeTypes.RefreshNode })
            .ToArray();

        Assert.Empty(Dispatch(documents.Object, payload));
        Assert.Equal([500, 500, 1], sizes);
    }

    [Fact]
    public void LocalRemovalIsHandledByTheDeletionNotificationOnly()
    {
        var documents = new Mock<IContentService>(MockBehavior.Strict);
        var removal = new Payload { Id = 42, Key = Guid.NewGuid(), ChangeTypes = TreeChangeTypes.Remove };

        Assert.Empty(Dispatch(documents.Object, [removal]));
    }

    [Theory]
    [InlineData("*", true)]
    [InlineData("da-DK", true)]
    [InlineData("da-DK", false)]
    public void PublicationChangesRefreshDescendantPaths(string culture, bool publish)
    {
        var key = Guid.NewGuid();
        var documents = new Mock<IContentService>();
        var item = Mock.Of<IContent>(c => c.Id == 42 && c.Key == key);
        documents.Setup(service => service.GetByIds(It.IsAny<IEnumerable<int>>())).Returns([item]);

        ExportChange change = Assert.Single(Dispatch(documents.Object,
        [
            new Payload
            {
                Id = 42,
                ChangeTypes = TreeChangeTypes.RefreshNode,
                PublishedCultures = publish ? [culture] : [],
                UnpublishedCultures = publish ? [] : [culture]
            },
            new Payload { Id = 42, ChangeTypes = TreeChangeTypes.RefreshNode }
        ]));

        Assert.Equal(new ExportChange(key, ExportChangeImpact.RefreshWithDescendants), change);
    }

    private static List<ExportChange> Dispatch(
        IContentService documents,
        Payload[] payload)
    {
        var received = new List<ExportChange>();
        var exports = new Mock<IExportSystem>();
        exports.SetupGet(system => system.UsesContentCacheNotifications).Returns(true);
        exports.Setup(system => system.EnqueueChanges(It.IsAny<IEnumerable<ExportChange>>()))
            .Callback<IEnumerable<ExportChange>>(received.AddRange);
        var handler = new ContentCacheExportHandler(exports.Object, documents);

        handler.Handle(new ContentCacheRefresherNotification(payload, MessageType.RefreshByPayload));
        return received;
    }
}
