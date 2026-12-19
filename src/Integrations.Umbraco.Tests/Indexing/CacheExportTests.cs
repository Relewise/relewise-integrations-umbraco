using Microsoft.Extensions.DependencyInjection;
using Moq;
using Relewise.Integrations.Umbraco.Indexing;
using Relewise.Integrations.Umbraco.NotificationHandlers;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Services.Changes;
using Umbraco.Cms.Core.Sync;
using Payload = Umbraco.Cms.Core.Cache.ContentCacheRefresher.JsonPayload;

namespace Relewise.Integrations.Umbraco.Tests.Indexing;

public class CacheExportTests
{
    [Theory]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public void TransferWithoutPublishExportsOnceOnlyWhenEnabled(bool enabled, bool notifications, bool disabled)
    {
        var services = new ServiceCollection();
        var builder = new UmbracoSearchTestBuilder(services);
        if (enabled)
            builder.Config["Relewise:Umbraco:UseContentCacheNotifications"] = "true";

        if (disabled)
            builder.Config["Relewise:Umbraco:DisableContentCacheExports"] = "true";

        builder.AddRelewise(options => options.MapContent("article"));

        var exports = new Mock<IExportSystem>();
        exports.SetupGet(system => system.UsesContentNotifications).Returns(notifications);
        var content = new Mock<IContent>();
        var key = Guid.NewGuid();
        content.SetupGet(item => item.Id).Returns(42);
        content.SetupGet(item => item.Key).Returns(key);
        var documents = new Mock<IContentService>();
        documents.Setup(service => service.GetByIds(It.Is<IEnumerable<int>>(ids => ids.SequenceEqual(new[] { 42 }))))
            .Returns([content.Object]);
        services.AddSingleton(exports.Object);
        services.AddSingleton(documents.Object);
        services.AddSingleton(Mock.Of<IServerRoleAccessor>(roles => roles.CurrentServerRole == ServerRole.Single));

        using ServiceProvider provider = services.BuildServiceProvider();
        Payload[] payload =
        [
            new() { Id = 42, ChangeTypes = TreeChangeTypes.RefreshNode },
            new() { Id = 42, ChangeTypes = TreeChangeTypes.RefreshBranch },
            new() { Id = 43, ChangeTypes = TreeChangeTypes.RefreshNode, Blueprint = true }
        ];
        var notification = new ContentCacheRefresherNotification(payload, MessageType.RefreshByPayload);
        foreach (INotificationHandler<ContentCacheRefresherNotification> handler in
                 provider.GetServices<INotificationHandler<ContentCacheRefresherNotification>>())
        {
            handler.Handle(notification);
        }

        if (enabled)
        {
            Assert.DoesNotContain(services,
                entry => entry.ServiceType == typeof(INotificationHandler<ContentPublishedNotification>));
        }

        Times times = enabled && notifications && !disabled ? Times.Once() : Times.Never();
        var expected = new ExportChange(key, ExportChangeImpact.RefreshWithDescendants, Published: null);
        exports.Verify(system => system.EnqueueChanges(It.Is<IEnumerable<ExportChange>>(items =>
            items.SequenceEqual(new[] { expected }))), times);
        exports.Verify(system => system.EnqueueChanges(It.IsAny<IEnumerable<ExportChange>>()),
            times);
    }

    [Theory]
    [InlineData(ServerRole.Single, true)]
    [InlineData(ServerRole.SchedulingPublisher, true)]
    [InlineData(ServerRole.Subscriber, false)]
    [InlineData(ServerRole.Unknown, true)]
    public void OnlySubscribersDiscardRefreshesBeforeQueuing(ServerRole role, bool enqueue)
    {
        var documents = new Mock<IContentService>(MockBehavior.Strict);
        var key = Guid.NewGuid();
        Payload[] payload =
        [
            new() { Id = 42, Key = key, ChangeTypes = TreeChangeTypes.RefreshNode },
            new() { Id = 42, ChangeTypes = TreeChangeTypes.RefreshBranch }
        ];

        List<ExportChange> changes = Dispatch(documents.Object, payload, role);

        if (enqueue)
        {
            var expected = new ExportChange(key, ExportChangeImpact.RefreshWithDescendants, Published: null);
            Assert.Equal(expected, Assert.Single(changes));
        }
        else
        {
            Assert.Empty(changes);
        }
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
                new ExportChange(key, ExportChangeImpact.RefreshWithDescendants, Published: null),
                new ExportChange(other, ExportChangeImpact.Refresh, Published: null)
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

        Assert.Equal(new ExportChange(key, ExportChangeImpact.Refresh, Published: null), change);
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

    [Theory]
    [InlineData(ServerRole.Single)]
    [InlineData(ServerRole.SchedulingPublisher)]
    [InlineData(ServerRole.Subscriber)]
    [InlineData(ServerRole.Unknown)]
    public void LocalRemovalIsHandledByTheDeletionNotificationOnly(ServerRole role)
    {
        var documents = new Mock<IContentService>(MockBehavior.Strict);
        var removal = new Payload { Id = 42, Key = Guid.NewGuid(), ChangeTypes = TreeChangeTypes.Remove };

        Assert.Empty(Dispatch(documents.Object, [removal], role));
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

        Assert.Equal(new ExportChange(key, ExportChangeImpact.RefreshWithDescendants, Published: null), change);
    }

    private static List<ExportChange> Dispatch(
        IContentService documents,
        Payload[] payload,
        ServerRole role = ServerRole.Single)
    {
        var received = new List<ExportChange>();
        var exports = new Mock<IExportSystem>();
        exports.SetupGet(system => system.UsesContentNotifications).Returns(true);
        exports.Setup(system => system.EnqueueChanges(It.IsAny<IEnumerable<ExportChange>>()))
            .Callback<IEnumerable<ExportChange>>(received.AddRange);
        var roles = Mock.Of<IServerRoleAccessor>(accessor => accessor.CurrentServerRole == role);
        var handler = new ContentCacheExportHandler(exports.Object, documents, new ContentCacheExportPolicy(roles));

        handler.Handle(new ContentCacheRefresherNotification(payload, MessageType.RefreshByPayload));
        return received;
    }
}
