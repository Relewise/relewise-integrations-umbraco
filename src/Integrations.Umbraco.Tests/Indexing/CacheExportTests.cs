using Microsoft.Extensions.DependencyInjection;
using Moq;
using Relewise.Integrations.Umbraco.Indexing;
using Umbraco.Cms.Core.Cache;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Services.Changes;
using Umbraco.Cms.Core.Sync;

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
        content.SetupGet(item => item.Key).Returns(key);
        content.SetupGet(item => item.Published).Returns(true);
        var documents = new Mock<IContentService>();
        documents.Setup(service => service.GetByIds(It.Is<IEnumerable<int>>(ids => ids.SequenceEqual(new[] { 42 }))))
            .Returns([content.Object]);
        services.AddSingleton(exports.Object);
        services.AddSingleton(documents.Object);

        using ServiceProvider provider = services.BuildServiceProvider();
        ContentCacheRefresher.JsonPayload[] payload =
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
}
