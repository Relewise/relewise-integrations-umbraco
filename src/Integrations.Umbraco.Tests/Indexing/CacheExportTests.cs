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
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void TransferWithoutPublishExportsOnceOnlyWhenEnabled(bool enabled, bool notifications)
    {
        var services = new ServiceCollection();
        var builder = new UmbracoSearchTestBuilder(services);
        if (enabled)
            builder.Config["Relewise:Umbraco:UseContentCacheNotifications"] = "true";

        builder.AddRelewise(options => options.MapContent("article"));

        var exports = new Mock<IExportSystem>();
        exports.SetupGet(system => system.UsesContentNotifications).Returns(notifications);
        var content = new Mock<IContent>();
        var key = Guid.NewGuid();
        content.SetupGet(item => item.Id).Returns(42);
        content.SetupGet(item => item.Key).Returns(key);
        content.SetupGet(item => item.Published).Returns(true);
        var documents = new Mock<IContentService>();
        documents.Setup(service => service.GetByIds(It.Is<IEnumerable<int>>(ids => ids.SequenceEqual(new[] { 42 }))))
            .Returns([content.Object]);
        services.AddSingleton(exports.Object);
        services.AddSingleton(documents.Object);
        services.AddSingleton(Mock.Of<IServerRoleAccessor>());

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

        var expected = new ExportChange(key, ExportChangeImpact.RefreshWithDescendants, Published: true);
        exports.Verify(system => system.EnqueueChanges(It.Is<IEnumerable<ExportChange>>(items =>
            items.SequenceEqual(new[] { expected }))), enabled && notifications ? Times.Once() : Times.Never());
        exports.Verify(system => system.EnqueueChanges(It.IsAny<IEnumerable<ExportChange>>()),
            enabled && notifications ? Times.Once() : Times.Never());
    }

    [Theory]
    [InlineData(TreeChangeTypes.RefreshNode, true, false)]
    [InlineData(TreeChangeTypes.RefreshNode, false, false)]
    [InlineData(TreeChangeTypes.RefreshBranch, false, true)]
    [InlineData(TreeChangeTypes.RefreshBranch, true, true)]
    public void RefreshUsesCurrentPublicationStateAndTreeScope(TreeChangeTypes types, bool published, bool branch)
    {
        var key = Guid.NewGuid();
        var documents = new Mock<IContentService>();
        var item = Mock.Of<IContent>(c => c.Id == 42 && c.Key == key && c.Published == published);
        documents.Setup(service => service.GetByIds(It.IsAny<IEnumerable<int>>())).Returns([item]);

        ExportChange change = Assert.Single(Dispatch(documents.Object,
            [new Payload { Id = 42, ChangeTypes = types }]));

        Assert.Equal(key, change.Id);
        Assert.Equal(published, change.Published);
        Assert.Equal(branch ? ExportChangeImpact.RefreshWithDescendants : ExportChangeImpact.Refresh, change.Impact);
    }

    [Fact]
    public void SubscriberUsesPayloadKeyAfterDeletion()
    {
        var key = Guid.NewGuid();
        var documents = new Mock<IContentService>(MockBehavior.Strict);

        ExportChange change = Assert.Single(Dispatch(documents.Object,
            [new Payload { Id = 42, Key = key, ChangeTypes = TreeChangeTypes.Remove }], ServerRole.Subscriber));

        Assert.Equal(new ExportChange(key, ExportChangeImpact.Remove, Published: false), change);
    }

    [Fact]
    public void RepeatedNodeRefreshesDoNotExpandToTheWholeBranch()
    {
        var key = Guid.NewGuid();
        var documents = new Mock<IContentService>();
        var item = Mock.Of<IContent>(c => c.Id == 42 && c.Key == key && c.Published);
        documents.Setup(service => service.GetByIds(It.IsAny<IEnumerable<int>>())).Returns([item]);

        ExportChange change = Assert.Single(Dispatch(documents.Object,
        [
            new Payload { Id = 42, ChangeTypes = TreeChangeTypes.RefreshNode },
            new Payload { Id = 42, ChangeTypes = TreeChangeTypes.RefreshNode },
            new Payload { Id = 0, ChangeTypes = TreeChangeTypes.RefreshAll }
        ]));

        Assert.Equal(new ExportChange(key, ExportChangeImpact.Refresh, Published: true), change);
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
        var item = Mock.Of<IContent>(c => c.Id == 42 && c.Key == key && c.Published);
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

        Assert.Equal(new ExportChange(key, ExportChangeImpact.RefreshWithDescendants, Published: true), change);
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
        var handler = new ContentCacheExportHandler(exports.Object, documents,
            Mock.Of<IServerRoleAccessor>(accessor => accessor.CurrentServerRole == role));

        handler.Handle(new ContentCacheRefresherNotification(payload, MessageType.RefreshByPayload));
        return received;
    }
}
