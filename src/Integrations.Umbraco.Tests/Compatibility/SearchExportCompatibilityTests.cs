using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Relewise.Client.DataTypes;
using Relewise.Integrations.Umbraco.Indexing;
using Relewise.Integrations.Umbraco.NotificationHandlers;
using Umbraco.Cms.Core.HostedServices;

namespace Relewise.Integrations.Umbraco.Tests.Compatibility;

public class SearchExportCompatibilityTests
{
    [Fact]
    public async Task ReleasedSearchWriterReceivesChangesAndDeletionsThroughThePreviousContract()
    {
        var legacy = new ReleasedWriter();
        var queue = new EntityIndexingQueue(
            legacy,
            Mock.Of<IBackgroundTaskQueue>(),
            Mock.Of<IHostApplicationLifetime>(),
            NullLogger<EntityIndexingQueue>.Instance);
        var change = new ExportChange(Guid.NewGuid(), ExportChangeImpact.Refresh, Published: true);
        var deleted = new DeletedEntity(typeof(Product), "sku", Guid.NewGuid(), Synchronize: true);

        await queue.ApplyChangesAsync([change], CancellationToken.None);
        queue.EnqueueDeletion([deleted], []);
        await queue.RebuildAsync();

        Assert.Equal(change, Assert.Single(legacy.Changes));
        Assert.Equal(deleted, Assert.Single(legacy.Deleted));
        Assert.NotNull(typeof(ExportChange).GetConstructor([typeof(Guid), typeof(ExportChangeImpact), typeof(bool)]));
        Assert.Equal(typeof(bool), typeof(ExportChange).GetProperty(nameof(ExportChange.Published))?.PropertyType);
    }

    // Matches the members implemented by the separately compiled Search package.
    private sealed class ReleasedWriter : IEntityIndexingOperations
    {
        public ExportChange[] Changes { get; private set; } = [];
        public DeletedEntity[] Deleted { get; private set; } = [];

        public Task ApplyChangesAsync(ExportChange[] changes, CancellationToken token)
        {
            Changes = changes;
            return Task.CompletedTask;
        }

        public Task DeleteAsync(IEnumerable<DeletedEntity> deleted, CancellationToken token)
        {
            Deleted = [.. deleted];
            return Task.CompletedTask;
        }

        public Task ExportAsync(
            IEnumerable<Guid> keys,
            ContentUpdate.UpdateKind? contentUpdateKind,
            long? feedVersion,
            CancellationToken token) => throw new NotSupportedException();

        public Task RebuildAsync(bool permanentlyDelete, CancellationToken token) => Task.CompletedTask;
    }
}
