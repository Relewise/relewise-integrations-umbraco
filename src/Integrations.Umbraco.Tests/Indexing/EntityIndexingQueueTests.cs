using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Moq;
using Relewise.Client;
using Relewise.Client.DataTypes;
using Relewise.Client.Extensions;
using Relewise.Client.Requests;
using Relewise.Integrations.Umbraco.Indexing;
using Relewise.Integrations.Umbraco.Mapping;
using Relewise.Integrations.Umbraco.NotificationHandlers;
using Umbraco.Cms.Core.HostedServices;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Sync;
using WorkChannel = System.Threading.Channels.Channel;

namespace Relewise.Integrations.Umbraco.Tests.Indexing;

public class EntityIndexingQueueTests
{
    [Fact]
    public async Task FailedEnumerationCannotLeaveAnUnscheduledPartialBatch()
    {
        var fixture = new Fixture();

        static IEnumerable<ExportChange> BrokenChanges()
        {
            for (var i = 0; i < 101; i++)
            {
                yield return Refresh(Guid.NewGuid());
            }

            throw new InvalidOperationException("Failed enumeration");
        }

        Assert.Throws<InvalidOperationException>(() => fixture.Writer.EnqueueChanges(BrokenChanges()));
        Assert.Empty(fixture.Scheduled);
        fixture.Writer.EnqueueChanges([Refresh(Guid.NewGuid())]);
        await fixture.DrainAsync();
        Assert.Single(Assert.Single(fixture.Batches));
    }

    [Fact]
    public async Task AnAlreadyStoppedHostRejectsNewExplicitWorkBeforeItIsQueued()
    {
        using var stopping = new CancellationTokenSource();

        stopping.Cancel();

        var fixture = new Fixture(token: stopping.Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Writer.RebuildAsync());
        Assert.Empty(fixture.Scheduled);
        fixture.Operations.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task CompletedExecutionDoesNotRejectADeferredFollowUpThroughAnInheritedContext()
    {
        var fixture = new Fixture();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? followUp = null;

        fixture.Operations.Setup(value => value.RebuildAsync(false, It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                followUp = Task.Run(async () =>
                {
                    await release.Task;
                    await fixture.Writer.ExportAsync([Guid.NewGuid()]);
                });

                return Task.CompletedTask;
            });
        await fixture.Writer.RebuildAsync();
        release.SetResult();
        await followUp!.WaitAsync(TimeSpan.FromSeconds(3));
        fixture.Operations.Verify(
            value => value.ExportAsync(It.IsAny<IEnumerable<Guid>>(), null, null, It.IsAny<CancellationToken>()),
            Times.Once);
        await fixture.DrainAsync();
    }

    [Fact]
    public async Task RecursiveExportFromMappingFailsInsteadOfWaitingForItself()
    {
        var fixture = new Fixture();

        fixture.Operations.Setup(value => value.RebuildAsync(false, It.IsAny<CancellationToken>()))
            .Returns(() => fixture.Writer.ExportAsync([Guid.NewGuid()]));

        InvalidOperationException error = await Assert
            .ThrowsAsync<InvalidOperationException>(() => fixture.Writer.RebuildAsync())
            .WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Contains("mapper", error.Message);
        fixture.Operations.Setup(value => value.RebuildAsync(false, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        await fixture.Writer.RebuildAsync().WaitAsync(TimeSpan.FromSeconds(3));
        await fixture.DrainAsync();
    }

    [Fact]
    public async Task CancelledInlineCallerFinishesItsCurrentScopeButDoesNotDrainRemainingBatches()
    {
        var fixture = new Fixture();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scopeDisposed = false;

        fixture.Operations.SetupSequence(value =>
                value.ApplyChangesAsync(It.IsAny<ExportBatch>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                try
                {
                    await release.Task;
                }
                finally { scopeDisposed = true; }
            })
            .Returns(Task.CompletedTask);
        fixture.Writer.EnqueueChanges(
            Enumerable.Range(0, 200)
                .Select(_ => Refresh(Guid.NewGuid())));

        using var cancellation = new CancellationTokenSource();
        Task export = fixture.Writer.ExportAsync([Guid.NewGuid()], token: cancellation.Token);

        cancellation.Cancel();
        Assert.False(export.IsCompleted); // Earlier work still owns its scope.
        release.SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => export).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(scopeDisposed);
        fixture.Operations.Verify(
            value => value.ApplyChangesAsync(It.IsAny<ExportBatch>(), It.IsAny<CancellationToken>()),
            Times.Once);
        await fixture.DrainAsync();
        fixture.Operations.Verify(
            value => value.ApplyChangesAsync(It.IsAny<ExportBatch>(), It.IsAny<CancellationToken>()),
            Times.Exactly(2));
        fixture.Operations.Verify(
            value => value.ExportAsync(It.IsAny<IEnumerable<Guid>>(), null, null, It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ShutdownCancelsAnExplicitWaitWithoutCancellingEarlierWorkThroughItsCaller()
    {
        using var stopping = new CancellationTokenSource();
        var fixture = new Fixture(token: stopping.Token);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        fixture.Operations.Setup(value =>
                value.ApplyChangesAsync(It.IsAny<ExportBatch>(), It.IsAny<CancellationToken>()))
            .Returns(release.Task);
        fixture.Writer.EnqueueChanges([Refresh(Guid.NewGuid())]);

        Task earlier = fixture.Scheduled.Dequeue()(default);
        Task rebuild = fixture.Writer.RebuildAsync();

        stopping.Cancel();

        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rebuild).WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(earlier.IsCompleted);
        }
        finally
        {
            release.SetResult();
            await earlier;
        }

        fixture.Operations.Verify(
            value => value.RebuildAsync(It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ExplicitDeliveryDoesNotDependOnSchedulingAnUnusedBackgroundFlush()
    {
        var fixture = new Fixture();

        fixture.Queue.Setup(value => value.QueueBackgroundWorkItem(It.IsAny<Func<CancellationToken, Task>>()))
            .Throws(new InvalidOperationException("Queue unavailable"));
        await fixture.Writer.ExportAsync([Guid.NewGuid()]);
        fixture.Operations.Verify(
            value => value.ExportAsync(It.IsAny<IEnumerable<Guid>>(), null, null, It.IsAny<CancellationToken>()),
            Times.Once);
        fixture.Queue.Verify(
            value => value.QueueBackgroundWorkItem(It.IsAny<Func<CancellationToken, Task>>()),
            Times.Never);
        fixture.Queue.Setup(value => value.QueueBackgroundWorkItem(It.IsAny<Func<CancellationToken, Task>>()))
            .Callback<Func<CancellationToken, Task>>(fixture.Scheduled.Enqueue);
        fixture.Writer.EnqueueChanges([Refresh(Guid.NewGuid())]);
        await fixture.DrainAsync();
        fixture.Operations.Verify(
            value => value.ExportAsync(It.IsAny<IEnumerable<Guid>>(), null, null, It.IsAny<CancellationToken>()),
            Times.Once);
        Assert.Single(fixture.Batches);
    }

    [Fact]
    public async Task ConsecutiveBranchDeletionsAreBatchedWithoutCrossingAParentRefresh()
    {
        var roles = Mock.Of<IServerRoleAccessor>(value => value.CurrentServerRole == ServerRole.Single);
        using var stopping = new CancellationTokenSource();
        var fixture = new Fixture(new ContentCacheExportPolicy(roles), stopping.Token);
        var sizes = new List<int>();
        fixture.Operations.Setup(value =>
                value.DeleteAsync(It.IsAny<DeletionBatch>(), It.IsAny<CancellationToken>()))
            .Callback<DeletionBatch, CancellationToken>((items, _) =>
            {
                sizes.Add(items.Entities.Length);
                fixture.Calls.Add("delete");
            })
            .Returns(Task.CompletedTask);

        for (var i = 0; i < 503; i++)
        {
            var entity = new DeletedEntity(typeof(Product), $"page-{i}", Guid.NewGuid(), Synchronize: true);
            fixture.Writer.EnqueueDeletion([entity], []);
        }

        fixture.Writer.EnqueueDeletion([], [Guid.NewGuid()]);
        var last = new DeletedEntity(typeof(Product), "last", Guid.NewGuid(), Synchronize: true);
        fixture.Writer.EnqueueDeletion([last], []);
        await fixture.Writer.RebuildAsync(permanentlyDelete: false);
        await stopping.CancelAsync();

        Assert.Equal([100, 100, 100, 100, 100, 3, 1], sizes);
        Assert.Equal(["delete", "export", "delete", "rebuild"], fixture.Calls.TakeLast(4));
    }

    [Fact]
    public async Task DeletionRetainsItsOwnIdentityAndParentSnapshots()
    {
        var fixture = new Fixture();
        var parent = Guid.NewGuid();
        DeletedEntity[] entities = [new(typeof(Product), "original", Guid.NewGuid(), true)];
        Guid[] parents = [parent];

        fixture.Operations.Setup(value =>
                value.DeleteAsync(It.IsAny<DeletionBatch>(), It.IsAny<CancellationToken>()))
            .Callback<DeletionBatch, CancellationToken>((items, _) =>
                Assert.Equal("original", Assert.Single(items.Entities).Id))
            .Returns(Task.CompletedTask);
        fixture.Operations.Setup(value =>
                value.ExportAsync(It.IsAny<IEnumerable<Guid>>(), null, null, It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<Guid>, ContentUpdate.UpdateKind?, long?, CancellationToken>((items, _, _, _) =>
                Assert.Equal(parent, Assert.Single(items)))
            .Returns(Task.CompletedTask);
        fixture.Writer.EnqueueDeletion(entities, parents);
        entities[0] = new DeletedEntity(typeof(Product), "changed", Guid.NewGuid(), true);
        parents[0] = Guid.NewGuid();
        await fixture.DrainAsync();
        fixture.Operations.Verify(
            value => value.DeleteAsync(It.IsAny<DeletionBatch>(), It.IsAny<CancellationToken>()),
            Times.Once);
        fixture.Operations.Verify(
            value => value.ExportAsync(It.IsAny<IEnumerable<Guid>>(), null, null, It.IsAny<CancellationToken>()),
            Times.Once);
        Assert.DoesNotContain(
            fixture.Logger.Invocations,
            invocation => invocation.Method.Name == "Log" && Equals(invocation.Arguments[0], LogLevel.Error));
    }

    [Fact]
    public async Task AnImmediatelyExecutingUmbracoTestQueueDoesNotHoldTheBufferLock()
    {
        var operations = new Mock<IEntityIndexingOperations>();

        operations.Setup(value => value.ApplyChangesAsync(It.IsAny<ExportBatch>(), It.IsAny<CancellationToken>()))
            .Returns(async () => await Task.Delay(1));

        var queue = new Mock<IBackgroundTaskQueue>();

        queue.Setup(value => value.QueueBackgroundWorkItem(It.IsAny<Func<CancellationToken, Task>>()))
            .Callback<Func<CancellationToken, Task>>(work => work(default)
                .GetAwaiter()
                .GetResult());

        var writer = new EntityIndexingQueue(
            operations.Object,
            queue.Object,
            Mock.Of<IHostApplicationLifetime>(),
            Mock.Of<ILogger<EntityIndexingQueue>>());

        await Task.Run(() => writer.EnqueueChanges([Refresh(Guid.NewGuid())]))
            .WaitAsync(TimeSpan.FromSeconds(3));
        operations.Verify(
            value => value.ApplyChangesAsync(It.IsAny<ExportBatch>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task CancellationReachesAnExecutingExplicitExportAndReleasesTheWriter()
    {
        var fixture = new Fixture();

        fixture.Operations.Setup(value =>
                value.ExportAsync(It.IsAny<IEnumerable<Guid>>(), null, null, It.IsAny<CancellationToken>()))
            .Returns(async (
                IEnumerable<Guid> _,
                ContentUpdate.UpdateKind? _,
                long? _,
                CancellationToken token) => await Task.Delay(Timeout.Infinite, token));

        using var cancellation = new CancellationTokenSource();
        Task export = fixture.Writer.ExportAsync([Guid.NewGuid()], token: cancellation.Token);

        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => export);
        await fixture.Writer.RebuildAsync().WaitAsync(TimeSpan.FromSeconds(3));
        await fixture.DrainAsync();
    }

    [Fact]
    public async Task ConsecutiveCallbacksBecomeOneExportWithoutAnAdditionalWorker()
    {
        var fixture = new Fixture();

        for (var i = 0; i < 100; i++)
        {
            fixture.Writer.EnqueueChanges([Refresh(Guid.NewGuid())]);
        }

        Assert.Empty(fixture.Batches);
        Assert.Single(fixture.Scheduled);
        await fixture.DrainAsync();
        Assert.Equal(100, Assert.Single(fixture.Batches).Length);
    }

    [Fact]
    public async Task PendingChangesPreserveBranchImpactAndLatestStateAcrossBatches()
    {
        var fixture = new Fixture();
        var key = Guid.NewGuid();
        fixture.Writer.EnqueueChanges([Refresh(key)]);
        fixture.Writer.EnqueueChanges(Enumerable.Range(0, 100).Select(_ => Refresh(Guid.NewGuid())));
        fixture.Writer.EnqueueChanges(
            [new ExportChange(key, ExportChangeImpact.RefreshWithDescendants, Published: true)]);
        fixture.Writer.EnqueueChanges([Refresh(key) with { Published = false }]);

        await fixture.DrainAsync();

        Assert.Equal([100, 1], fixture.Batches.Select(batch => batch.Length));
        ExportChange change = Assert.Single(fixture.Batches.SelectMany(batch => batch), item => item.Id == key);
        Assert.Equal(ExportChangeImpact.RefreshWithDescendants, change.Impact);
        Assert.False(change.Published);
    }

    [Fact]
    public async Task LaterChangesToTheSameKeyAreNotLostAfterProcessingStarts()
    {
        var fixture = new Fixture();
        var key = Guid.NewGuid();
        fixture.Writer.EnqueueChanges([Refresh(key), Refresh(key)]);
        fixture.Scheduled.Enqueue(_ =>
        {
            fixture.Writer.EnqueueChanges([Refresh(key)]);
            return Task.CompletedTask;
        });

        await fixture.DrainAsync();

        Assert.Equal([1, 1], fixture.Batches.Select(batch => batch.Length));
    }

    [Fact]
    public async Task BoundedBatchesYieldToOtherUmbracoWork()
    {
        var fixture = new Fixture();

        fixture.Writer.EnqueueChanges(
            Enumerable.Range(0, 250)
                .Select(_ => Refresh(Guid.NewGuid())));
        fixture.Scheduled.Enqueue(_ =>
        {
            fixture.Calls.Add("other Umbraco work");
            return Task.CompletedTask;
        });
        await fixture.DrainAsync();
        Assert.Equal([100, 100, 50], fixture.Batches.Select(batch => batch.Length));
        Assert.Equal("other Umbraco work", fixture.Calls[1]);
    }

    [Fact]
    public async Task DeletionsSeparateBatchesAndRefreshTheirParentsInOrder()
    {
        var fixture = new Fixture();
        var key = Guid.NewGuid();

        fixture.Writer.EnqueueChanges([Refresh(key)]);
        fixture.Writer.EnqueueDeletion([new DeletedEntity(typeof(Product), "old-id", key, true)], [Guid.NewGuid()]);
        fixture.Writer.EnqueueChanges([Refresh(key)]);
        await fixture.DrainAsync();
        Assert.Equal(["changes", "delete", "export", "changes"], fixture.Calls);
        Assert.Equal(2, fixture.Batches.Count);
    }

    [Fact]
    public async Task RebuildInsideUmbracosWorkerFlushesEarlierChangesWithoutDeadlocking()
    {
        var fixture = new Fixture();

        fixture.Scheduled.Enqueue(token => fixture.Writer.RebuildAsync(token: token));
        fixture.Writer.EnqueueChanges([Refresh(Guid.NewGuid())]);
        await fixture.DrainAsync().WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(["changes", "rebuild"], fixture.Calls);
    }

    [Fact]
    public async Task ChangesArrivingAfterARebuildRequestCannotOvertakeIt()
    {
        var fixture = new Fixture();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        fixture.Operations.Setup(value =>
                value.ApplyChangesAsync(It.IsAny<ExportBatch>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                fixture.Calls.Add("first");
                entered.SetResult();
                await release.Task;
            });
        fixture.Writer.EnqueueChanges([Refresh(Guid.NewGuid())]);

        Task first = fixture.Scheduled.Dequeue()(default);

        await entered.Task;

        Task rebuild = fixture.Writer.RebuildAsync();

        fixture.Writer.EnqueueChanges([Refresh(Guid.NewGuid())]);
        release.SetResult();
        await Task.WhenAll(first, rebuild).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(["first", "rebuild"], fixture.Calls);
        fixture.Operations.Setup(value =>
                value.ApplyChangesAsync(It.IsAny<ExportBatch>(), It.IsAny<CancellationToken>()))
            .Callback(() => fixture.Calls.Add("later"))
            .Returns(Task.CompletedTask);
        await fixture.DrainAsync();
        Assert.Equal(["first", "rebuild", "later"], fixture.Calls);
    }

    [Fact]
    public async Task ExplicitExportWaitsForDeliveryAndPreservesItsOptions()
    {
        var fixture = new Fixture();
        var delivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var identities = new List<Guid> { Guid.NewGuid() };
        Guid expected = identities[0];

        fixture.Operations.Setup(value => value.ExportAsync(
                It.IsAny<IEnumerable<Guid>>(),
                ContentUpdate.UpdateKind.ClearAndReplace,
                42,
                It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<Guid>, ContentUpdate.UpdateKind?, long?, CancellationToken>((keys, _, _, _) =>
                Assert.Equal(expected, Assert.Single(keys)))
            .Returns(delivered.Task);

        Task export = fixture.Writer.ExportAsync(
            identities,
            ContentUpdate.UpdateKind.ClearAndReplace,
            42);

        identities.Clear();
        Assert.False(export.IsCompleted);
        delivered.SetResult();
        await export.WaitAsync(TimeSpan.FromSeconds(3));
        await fixture.DrainAsync();
    }

    [Fact]
    public async Task CancelledWaitingExportDoesNotCancelEarlierWorkOrBlockLaterChanges()
    {
        var fixture = new Fixture();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        fixture.Operations.SetupSequence(value =>
                value.ApplyChangesAsync(It.IsAny<ExportBatch>(), It.IsAny<CancellationToken>()))
            .Returns(release.Task)
            .Returns(Task.CompletedTask);
        fixture.Writer.EnqueueChanges([Refresh(Guid.NewGuid())]);

        Task first = fixture.Scheduled.Dequeue()(default);
        using var cancellation = new CancellationTokenSource();
        Task export = fixture.Writer.ExportAsync([Guid.NewGuid()], token: cancellation.Token);

        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => export);
        fixture.Writer.EnqueueChanges([Refresh(Guid.NewGuid())]);
        release.SetResult();
        await first;
        await fixture.DrainAsync().WaitAsync(TimeSpan.FromSeconds(3));
        fixture.Operations.Verify(
            value => value.ApplyChangesAsync(It.IsAny<ExportBatch>(), It.IsAny<CancellationToken>()),
            Times.Exactly(2));
        fixture.Operations.Verify(
            value => value.ExportAsync(It.IsAny<IEnumerable<Guid>>(), null, null, It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedBackgroundBatchIsLoggedAndDoesNotDiscardFollowingDeletion(bool timeout)
    {
        var fixture = new Fixture();

        fixture.Operations.Setup(value =>
                value.ApplyChangesAsync(It.IsAny<ExportBatch>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(
                timeout
                    ? new OperationCanceledException("Transport timeout")
                    : new InvalidOperationException("Failed export"));
        fixture.Writer.EnqueueChanges([Refresh(Guid.NewGuid())]);
        fixture.Writer.EnqueueDeletion([new DeletedEntity(typeof(Product), "product", Guid.NewGuid(), true)], []);
        await fixture.DrainAsync();
        Assert.Equal("delete", Assert.Single(fixture.Calls));
        Assert.Contains(
            fixture.Logger.Invocations,
            invocation => invocation.Method.Name == "Log" && Equals(invocation.Arguments[0], LogLevel.Error));
    }

    [Fact]
    public async Task TransportTimeoutIsLoggedAndPropagated()
    {
        var fixture = new Fixture();

        fixture.Operations.Setup(value => value.RebuildAsync(false, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException("Transport timeout"));

        Task rebuild = fixture.Writer.RebuildAsync();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rebuild);

        Assert.Equal("Transport timeout", error.Message);
        Assert.Contains(
            fixture.Logger.Invocations,
            invocation => invocation.Method.Name == "Log" && Equals(invocation.Arguments[0], LogLevel.Error));
        await fixture.DrainAsync();
    }

    [Fact]
    public async Task ExplicitFailureIsReturnedToTheCallerAndReleasesTheQueue()
    {
        var fixture = new Fixture();

        fixture.Operations.SetupSequence(value => value.RebuildAsync(false, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Failed rebuild"))
            .Returns(Task.CompletedTask);
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Writer.RebuildAsync());
        await fixture.Writer.RebuildAsync().WaitAsync(TimeSpan.FromSeconds(3));
        await fixture.DrainAsync();
    }

    [Fact]
    public async Task FrameworkBatchesAreBoundedAndDoNotScheduleAnotherWorker()
    {
        var fixture = new Fixture();
        ExportChange[] changes = [.. Enumerable.Range(0, 205).Select(_ => Refresh(Guid.NewGuid()))];
        await fixture.Writer.ApplyChangesAsync(changes, CancellationToken.None);
        Assert.Equal(new[] { 100, 100, 5 }, fixture.Batches.Select(batch => batch.Length));
        Assert.Equal(changes, fixture.Batches.SelectMany(batch => batch));
        Assert.Empty(fixture.Scheduled);
    }

    [Fact]
    public async Task FrameworkFailureStopsLaterBatchesAndAllowsRecovery()
    {
        var fixture = new Fixture();
        fixture.Operations.SetupSequence(value => value.ApplyChangesAsync(
                It.IsAny<ExportBatch>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Failed batch"))
            .Returns(Task.CompletedTask);
        ExportChange[] changes = [.. Enumerable.Range(0, 205).Select(_ => Refresh(Guid.NewGuid()))];
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Writer.ApplyChangesAsync(changes, CancellationToken.None));
        fixture.Operations.Verify(value => value.ApplyChangesAsync(
            It.IsAny<ExportBatch>(), It.IsAny<CancellationToken>()), Times.Once);
        await fixture.Writer.ApplyChangesAsync([Refresh(Guid.NewGuid())], CancellationToken.None);
        Assert.Empty(fixture.Scheduled);
    }

    [Theory]
    [InlineData(ServerRole.Single, true)]
    [InlineData(ServerRole.SchedulingPublisher, true)]
    [InlineData(ServerRole.Subscriber, false)]
    public async Task StartupRefreshesUseTheElectedRoleAndPreserveBranchScope(ServerRole role, bool owner)
    {
        var roles = new Mock<IServerRoleAccessor>();
        roles.SetupGet(value => value.CurrentServerRole).Returns(ServerRole.Unknown);
        using var stopping = new CancellationTokenSource();
        var fixture = new Fixture(new ContentCacheExportPolicy(roles.Object), stopping.Token);
        var scheduled = new TaskCompletionSource<Func<CancellationToken, Task>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Queue.Setup(value => value.QueueBackgroundWorkItem(It.IsAny<Func<CancellationToken, Task>>()))
            .Callback<Func<CancellationToken, Task>>(scheduled.SetResult);

        var key = Guid.NewGuid();
        var branch = new ExportChange(key, ExportChangeImpact.RefreshWithDescendants);
        fixture.Writer.EnqueueChanges([branch]);
        fixture.Writer.EnqueueChanges([new ExportChange(key, ExportChangeImpact.Refresh)]);
        Assert.False(scheduled.Task.IsCompleted);

        roles.SetupGet(value => value.CurrentServerRole).Returns(role);
        if (owner)
        {
            Func<CancellationToken, Task> flush = await scheduled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await flush(CancellationToken.None);
            Assert.Equal(branch, Assert.Single(Assert.Single(fixture.Batches)));
        }
        else
        {
            await fixture.Writer.ExecuteAsync(_ => Task.CompletedTask, CancellationToken.None);
            Assert.False(scheduled.Task.IsCompleted);
            Assert.Empty(fixture.Batches);
        }

        await stopping.CancelAsync();
    }

    [Fact]
    public async Task ManualRecoveryOnlyRechecksFailedKeysAfterFollowingBatchesComplete()
    {
        var fixture = new Fixture();
        var content = new Mock<IContentService>();
        ExportChange[] changes = [.. Enumerable.Range(0, 101).Select(_ => Refresh(Guid.NewGuid()))];
        fixture.Operations.SetupSequence(value =>
                value.ApplyChangesAsync(It.IsAny<ExportBatch>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException())
            .Returns(Task.CompletedTask)
            .Returns(Task.CompletedTask);

        fixture.Writer.EnqueueChanges(changes);
        await fixture.DrainAsync();
        fixture.Operations.Verify(value => value.ApplyChangesAsync(
            It.IsAny<ExportBatch>(), It.IsAny<CancellationToken>()), Times.Exactly(2));

        await fixture.Writer.RecoverAsync(content.Object, CancellationToken.None);
        await fixture.Writer.RecoverAsync(content.Object, CancellationToken.None);

        fixture.Operations.Verify(value => value.ApplyChangesAsync(
            It.Is<ExportBatch>(batch => batch.Changes.Length == 100 &&
                batch.Changes.All(change => change.Impact == ExportChangeImpact.Remove && change.Published == false)),
            It.IsAny<CancellationToken>()), Times.Once);
        content.Verify(value => value.GetByIds(
            It.Is<IEnumerable<Guid>>(keys => keys.Contains(changes.Last().Id))), Times.Never);
    }

    [Fact]
    public async Task RecoveryRechecksRecreatedNodesAndResumesAfterSuccessfulDeletion()
    {
        var fixture = new Fixture();
        var content = new Mock<IContentService>();
        var missing = new DeletedEntity(typeof(Product), "missing", Guid.NewGuid(), Synchronize: true);
        var restored = new DeletedEntity(typeof(Product), "restored", Guid.NewGuid(), Synchronize: true);
        content.Setup(value => value.GetByIds(It.IsAny<IEnumerable<Guid>>()))
            .Returns([Mock.Of<IContent>(node => node.Key == restored.NodeKey)]);
        fixture.Operations.SetupSequence(value =>
                value.DeleteAsync(It.IsAny<DeletionBatch>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException())
            .Returns(Task.CompletedTask);
        fixture.Operations.SetupSequence(value => value.ExportAsync(
                It.IsAny<IEnumerable<Guid>>(), null, null, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException())
            .Returns(Task.CompletedTask);

        fixture.Writer.EnqueueDeletion([missing, restored], []);
        await fixture.DrainAsync();
        await Assert.ThrowsAsync<TimeoutException>(() =>
            fixture.Writer.RecoverAsync(content.Object, CancellationToken.None));
        await fixture.Writer.RecoverAsync(content.Object, CancellationToken.None);

        fixture.Operations.Verify(value => value.DeleteAsync(
            It.Is<DeletionBatch>(items => items.Entities.SequenceEqual(new[] { missing })),
            It.IsAny<CancellationToken>()), Times.Once);
        fixture.Operations.Verify(value => value.ExportAsync(
            It.Is<IEnumerable<Guid>>(keys => keys.Single() == restored.NodeKey),
            null, null, It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task InterruptedFrameworkExportRetainsFailedAndUnstartedBatchesOnly()
    {
        var fixture = new Fixture();
        var content = new Mock<IContentService>();
        ExportChange[] changes = [.. Enumerable.Range(0, 205).Select(_ => Refresh(Guid.NewGuid()))];
        fixture.Operations.SetupSequence(value =>
                value.ApplyChangesAsync(It.IsAny<ExportBatch>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask)
            .ThrowsAsync(new TimeoutException())
            .Returns(Task.CompletedTask)
            .ThrowsAsync(new TimeoutException())
            .Returns(Task.CompletedTask);

        await Assert.ThrowsAsync<TimeoutException>(() =>
            fixture.Writer.ApplyChangesAsync(changes, CancellationToken.None));
        await Assert.ThrowsAsync<TimeoutException>(() =>
            fixture.Writer.RecoverAsync(content.Object, CancellationToken.None));
        await fixture.Writer.RecoverAsync(content.Object, CancellationToken.None);

        content.Verify(value => value.GetByIds(
            It.Is<IEnumerable<Guid>>(keys => keys.Contains(changes[0].Id))), Times.Never);
        content.Verify(value => value.GetByIds(
            It.Is<IEnumerable<Guid>>(keys => keys.Contains(changes[100].Id))), Times.Once);
        content.Verify(value => value.GetByIds(
            It.Is<IEnumerable<Guid>>(keys => keys.Contains(changes[204].Id))), Times.Exactly(2));
    }

    [Fact]
    public async Task RecoveryReplacesAnOldRemovalWithTheCurrentPublishedBranch()
    {
        var fixture = new Fixture();
        var key = Guid.NewGuid();
        var content = new Mock<IContentService>();
        content.Setup(value => value.GetById(key))
            .Returns(Mock.Of<IContent>(node => node.Published && node.Key == key));
        fixture.Operations.SetupSequence(value =>
                value.ApplyChangesAsync(It.IsAny<ExportBatch>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException())
            .Returns(Task.CompletedTask);
        fixture.Writer.EnqueueChanges([new ExportChange(key, ExportChangeImpact.Remove, Published: false)]);
        await fixture.DrainAsync();
        await fixture.Writer.RecoverAsync(content.Object, CancellationToken.None);

        var expected = new ExportChange(key, ExportChangeImpact.RefreshWithDescendants, Published: true);
        fixture.Operations.Verify(value => value.ApplyChangesAsync(
            It.Is<ExportBatch>(batch => batch.Changes.Single() == expected),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task NewerSuccessClearsOnlyTheScopeItCovered(bool failedBranch, bool newerBranch)
    {
        var fixture = new Fixture();
        var key = Guid.NewGuid();
        var branch = new ExportChange(key, ExportChangeImpact.RefreshWithDescendants, Published: true);
        fixture.Operations.SetupSequence(value =>
                value.ApplyChangesAsync(It.IsAny<ExportBatch>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException())
            .Returns(Task.CompletedTask)
            .Returns(Task.CompletedTask);

        fixture.Writer.EnqueueChanges([failedBranch ? branch : Refresh(key)]);
        await fixture.DrainAsync();
        fixture.Writer.EnqueueChanges([newerBranch ? branch : Refresh(key)]);
        await fixture.DrainAsync();
        await fixture.Writer.RecoverAsync(Mock.Of<IContentService>(), CancellationToken.None);

        fixture.Operations.Verify(value => value.ApplyChangesAsync(
            It.IsAny<ExportBatch>(), It.IsAny<CancellationToken>()),
            Times.Exactly(failedBranch && !newerBranch ? 3 : 2));
    }

    [Fact]
    public async Task TwoInvalidRecoveryBatchesDoNotBlockTheLastValidBatch()
    {
        var fixture = new Fixture();
        ExportChange[] items = [.. Enumerable.Range(0, 201).Select(_ => Refresh(Guid.NewGuid()))];
        var content = new Mock<IContentService>();
        var attempts = 0;
        fixture.Operations.Setup(value =>
                value.ApplyChangesAsync(It.IsAny<ExportBatch>(), It.IsAny<CancellationToken>()))
            .Returns<ExportBatch, CancellationToken>((batch, _) =>
                ++attempts <= 3 || batch.Changes.Length == 100
                    ? Task.FromException(new InvalidOperationException())
                    : Task.CompletedTask);

        fixture.Writer.EnqueueChanges(items);
        await fixture.DrainAsync();
        for (var index = 0; index < 2; index++)
        {
            var error = await Assert.ThrowsAsync<AggregateException>(() =>
                fixture.Writer.RecoverAsync(content.Object, CancellationToken.None));
            Assert.Equal(2, error.InnerExceptions.Count);
        }

        content.Verify(value => value.GetById(items[200].Id), Times.Once);
        content.Verify(value => value.GetByIds(
            It.Is<IEnumerable<Guid>>(keys => keys.Contains(items[0].Id))), Times.Exactly(2));
    }

    [Fact]
    public async Task WorkerCancellationRetainsCurrentChangesAndSchedulesFollowingDeletion()
    {
        var fixture = new Fixture();
        using var worker = new CancellationTokenSource();
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var key = Guid.NewGuid();
        var content = new Mock<IContentService>();
        fixture.Operations.SetupSequence(value =>
                value.ApplyChangesAsync(It.IsAny<ExportBatch>(), It.IsAny<CancellationToken>()))
            .Returns(pending.Task)
            .Returns(Task.CompletedTask);

        fixture.Writer.EnqueueChanges([Refresh(key)]);
        var deletion = new DeletedEntity(typeof(Product), "next", Guid.NewGuid(), Synchronize: true);
        fixture.Writer.EnqueueDeletion([deletion], []);
        Task flush = fixture.Scheduled.Dequeue()(worker.Token);
        await worker.CancelAsync();
        pending.SetCanceled(worker.Token);
        await flush;
        await fixture.DrainAsync();
        Assert.Equal("delete", Assert.Single(fixture.Calls));
        await fixture.Writer.RecoverAsync(content.Object, CancellationToken.None);
        content.Verify(value => value.GetById(key), Times.Once);
    }

    [Fact]
    public async Task SchedulingRecoversWithoutAnotherNotification()
    {
        var fixture = new Fixture();
        var scheduled = new TaskCompletionSource<Func<CancellationToken, Task>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        fixture.Queue.Setup(value => value.QueueBackgroundWorkItem(It.IsAny<Func<CancellationToken, Task>>()))
            .Callback<Func<CancellationToken, Task>>(action =>
            {
                if (++attempts < 3)
                    throw new InvalidOperationException("Queue unavailable");

                scheduled.SetResult(action);
            });

        fixture.Writer.EnqueueChanges([Refresh(Guid.NewGuid())]);
        fixture.Writer.EnqueueChanges([Refresh(Guid.NewGuid())]);
        Func<CancellationToken, Task> flush = await scheduled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await flush(CancellationToken.None);
        Assert.Equal(3, attempts);
        Assert.Equal(2, Assert.Single(fixture.Batches).Length);
    }

    [Fact]
    public async Task LargeDeletionResumesAfterTheLastConfirmedSdkRequest()
    {
        var fixture = new Fixture();
        var clients = Mock.Of<IRelewiseClientFactory>();
        var tracker = new Mock<ITracker>();
        tracker.SetupGet(value => value.BatchSize).Returns(1000);
        var sizes = new List<int>();
        tracker.Setup(value => value.TrackAsync(It.IsAny<IEnumerable<Trackable>>(), It.IsAny<CancellationToken>()))
            .Returns<IEnumerable<Trackable>, CancellationToken>((items, _) =>
            {
                sizes.Add(items.Count());
                return sizes.Count == 2 ? Task.FromException(new TimeoutException()) : Task.CompletedTask;
            });
        fixture.Operations.Setup(value => value.DeleteAsync(It.IsAny<DeletionBatch>(), It.IsAny<CancellationToken>()))
            .Returns<DeletionBatch, CancellationToken>((batch, token) =>
                batch.SendAsync(clients, tracker.Object, token));
        DeletedEntity[] items = [.. Enumerable.Range(0, 1001).Select(index =>
            new DeletedEntity(typeof(Product), $"sku-{index}", Guid.NewGuid(), Synchronize: true))];

        fixture.Writer.EnqueueDeletion(items, []);
        await fixture.DrainAsync();
        await fixture.Writer.RecoverAsync(Mock.Of<IContentService>(), CancellationToken.None);
        await fixture.Writer.RecoverAsync(Mock.Of<IContentService>(), CancellationToken.None);

        Assert.Equal([1000, 1, 1], sizes);
    }

    [Fact]
    public async Task PartialBranchRecoveryRechecksOnlyUnconfirmedChildrenAndPendingRemovals()
    {
        var tracker = new Mock<ITracker>();
        tracker.SetupGet(value => value.BatchSize).Returns(4);
        tracker.SetupSequence(value =>
                value.TrackAsync(It.IsAny<IEnumerable<Trackable>>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask)
            .ThrowsAsync(new TimeoutException());
        MappedEntity[] entities = [.. Enumerable.Range(0, 3).Select(index =>
            new MappedEntity(Guid.NewGuid(), "article", $"id-{index}", new Product($"id-{index}"), synchronize: true))];
        var removed = Guid.NewGuid();
        var fixture = new Fixture();
        fixture.Operations.Setup(value =>
                value.ApplyChangesAsync(It.IsAny<ExportBatch>(), It.IsAny<CancellationToken>()))
            .Returns<ExportBatch, CancellationToken>((batch, token) => batch.Recovering
                ? Task.CompletedTask
                : ExportBatch.SendAsync(tracker.Object, entities, [removed], batch, token));
        var content = new Mock<IContentService>();
        var parent = new ExportChange(entities[0].NodeKey, ExportChangeImpact.RefreshWithDescendants, Published: true);

        fixture.Writer.EnqueueChanges([parent]);
        await fixture.DrainAsync();
        await fixture.Writer.RecoverAsync(content.Object, CancellationToken.None);

        content.Verify(value => value.GetByIds(
            It.Is<IEnumerable<Guid>>(keys => keys.SequenceEqual(new[] { entities[2].NodeKey, removed }))), Times.Once);
        content.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancelledWaitingSearchChangeIsRecoverableUntilSuperseded(bool replaced)
    {
        var fixture = new Fixture();
        var blocker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task earlier = fixture.Writer.ExecuteAsync(_ => blocker.Task, CancellationToken.None);
        using var cancellation = new CancellationTokenSource();
        ExportChange change = Refresh(Guid.NewGuid());

        Task pending = fixture.Writer.ApplyChangesAsync([change], cancellation.Token);
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        blocker.SetResult();
        await earlier;

        if (replaced)
            await fixture.Writer.ApplyChangesAsync([change], CancellationToken.None);

        await fixture.Writer.RecoverAsync(Mock.Of<IContentService>(), CancellationToken.None);
        await fixture.DrainAsync();
        ExportChange delivered = Assert.Single(Assert.Single(fixture.Batches));
        Assert.Equal(change.Id, delivered.Id);
        Assert.Equal(replaced, delivered.Published);
    }

    [Fact]
    public async Task FailedPreparedSearchSubmissionRecoversFromCurrentContentOnlyOnce()
    {
        var fixture = new Fixture();
        var key = Guid.NewGuid();
        var documents = new ExportSourceBatch();
        documents.Keys.Add(key);
        documents.Documents.Add(key, new ExportSourceDocument([], [], AccessIds: null));
        fixture.Operations.Setup(value => value.ApplyChangesAsync(
                It.Is<ExportBatch>(batch => batch.Prepared == documents), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException());

        await Assert.ThrowsAsync<TimeoutException>(() =>
            fixture.Writer.ApplyDocumentsAsync(documents, CancellationToken.None));
        documents.Keys.Clear();
        documents.Documents.Clear();
        var content = Mock.Of<IContentService>();
        await fixture.Writer.RecoverAsync(content, CancellationToken.None);
        await fixture.Writer.RecoverAsync(content, CancellationToken.None);

        Assert.Equal(new ExportChange(key, ExportChangeImpact.Remove), Assert.Single(Assert.Single(fixture.Batches)));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task RebuildClearsOnlyConfirmedWork(bool permanentlyDelete, bool succeeds)
    {
        var fixture = new Fixture();
        fixture.Operations.SetupSequence(value =>
                value.ApplyChangesAsync(It.IsAny<ExportBatch>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException())
            .Returns(Task.CompletedTask);
        fixture.Operations.SetupSequence(value =>
                value.DeleteAsync(It.IsAny<DeletionBatch>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException())
            .Returns(Task.CompletedTask);
        fixture.Writer.EnqueueChanges([Refresh(Guid.NewGuid())]);
        var deleted = new DeletedEntity(typeof(Product), "sku", Guid.NewGuid(), Synchronize: true);
        fixture.Writer.EnqueueDeletion([deleted], []);
        await fixture.DrainAsync();

        if (succeeds)
        {
            await fixture.Writer.RebuildAsync(permanentlyDelete);
        }
        else
        {
            fixture.Operations.Setup(value => value.RebuildAsync(permanentlyDelete, It.IsAny<CancellationToken>()))
                .ThrowsAsync(new TimeoutException());
            await Assert.ThrowsAsync<TimeoutException>(() => fixture.Writer.RebuildAsync(permanentlyDelete));
        }

        await fixture.Writer.RecoverAsync(Mock.Of<IContentService>(), CancellationToken.None);
        fixture.Operations.Verify(value => value.ApplyChangesAsync(
            It.IsAny<ExportBatch>(), It.IsAny<CancellationToken>()), Times.Exactly(succeeds ? 1 : 2));
        fixture.Operations.Verify(value => value.DeleteAsync(
            It.IsAny<DeletionBatch>(), It.IsAny<CancellationToken>()),
            Times.Exactly(succeeds && permanentlyDelete ? 1 : 2));
    }

    [Theory]
    [InlineData(ServerRole.Single)]
    [InlineData(ServerRole.SchedulingPublisher)]
    public async Task PromotionReplaysRecentBranchesWithoutAnotherNotification(ServerRole owner)
    {
        using var stopping = new CancellationTokenSource();
        var roles = new Mock<IServerRoleAccessor>();
        roles.SetupGet(value => value.CurrentServerRole).Returns(ServerRole.Subscriber);
        var fixture = new Fixture(new ContentCacheExportPolicy(roles.Object), stopping.Token);
        var scheduled = new TaskCompletionSource<Func<CancellationToken, Task>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Queue.Setup(value => value.QueueBackgroundWorkItem(It.IsAny<Func<CancellationToken, Task>>()))
            .Callback<Func<CancellationToken, Task>>(scheduled.SetResult);

        var key = Guid.NewGuid();
        var branch = new ExportChange(key, ExportChangeImpact.RefreshWithDescendants);
        fixture.Writer.EnqueueChanges([branch]);
        fixture.Writer.EnqueueChanges([new ExportChange(key, ExportChangeImpact.Refresh)]);
        Assert.False(scheduled.Task.IsCompleted);

        roles.SetupGet(value => value.CurrentServerRole).Returns(owner);
        Func<CancellationToken, Task> flush = await scheduled.Task.WaitAsync(TimeSpan.FromSeconds(8));
        await flush(CancellationToken.None);
        await fixture.Writer.RecoverAsync(Mock.Of<IContentService>(), CancellationToken.None);
        await stopping.CancelAsync();

        Assert.Equal(branch, Assert.Single(Assert.Single(fixture.Batches)));
        fixture.Queue.Verify(value => value.QueueBackgroundWorkItem(It.IsAny<Func<CancellationToken, Task>>()),
            Times.Once);
    }

    [Fact]
    public async Task PromotionMergesNewEditsAndSkipsKeysAlreadyDeletedLocally()
    {
        using var stopping = new CancellationTokenSource();
        var roles = new Mock<IServerRoleAccessor>();
        roles.SetupGet(value => value.CurrentServerRole).Returns(ServerRole.Subscriber);
        var fixture = new Fixture(new ContentCacheExportPolicy(roles.Object), stopping.Token);
        var branch = new ExportChange(Guid.NewGuid(), ExportChangeImpact.RefreshWithDescendants);
        var deleted = new DeletedEntity(typeof(Product), "sku", Guid.NewGuid(), Synchronize: true);
        fixture.Writer.EnqueueChanges([branch, Refresh(deleted.NodeKey)]);
        fixture.Writer.EnqueueDeletion([deleted], []);

        roles.SetupGet(value => value.CurrentServerRole).Returns(ServerRole.SchedulingPublisher);
        fixture.Writer.EnqueueChanges([new ExportChange(branch.Id, ExportChangeImpact.Refresh)]);
        await fixture.Writer.ExecuteAsync(_ => Task.CompletedTask, CancellationToken.None);
        await stopping.CancelAsync();

        Assert.Equal(["delete", "changes"], fixture.Calls);
        Assert.Equal(branch, Assert.Single(Assert.Single(fixture.Batches)));
    }

    [Fact]
    public async Task DemotedWriterRetainsQueuedWorkAndFailedPromotionCanBeRetried()
    {
        using var stopping = new CancellationTokenSource();
        var roles = new Mock<IServerRoleAccessor>();
        roles.SetupGet(value => value.CurrentServerRole).Returns(ServerRole.SchedulingPublisher);
        var fixture = new Fixture(new ContentCacheExportPolicy(roles.Object), stopping.Token);
        var key = Guid.NewGuid();
        fixture.Writer.EnqueueChanges([Refresh(key)]);
        roles.SetupGet(value => value.CurrentServerRole).Returns(ServerRole.Subscriber);
        var content = Mock.Of<IContentService>();

        await fixture.Writer.RecoverAsync(content, CancellationToken.None);
        Assert.Empty(fixture.Batches);

        fixture.Operations.SetupSequence(value =>
                value.ApplyChangesAsync(It.IsAny<ExportBatch>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException())
            .Returns(Task.CompletedTask);
        roles.SetupGet(value => value.CurrentServerRole).Returns(ServerRole.Single);
        await fixture.Writer.ExecuteAsync(_ => Task.CompletedTask, CancellationToken.None);
        await fixture.Writer.RecoverAsync(content, CancellationToken.None);
        await fixture.Writer.RecoverAsync(content, CancellationToken.None);
        await stopping.CancelAsync();

        fixture.Operations.Verify(value => value.ApplyChangesAsync(
            It.Is<ExportBatch>(batch => batch.Changes.Single().Id == key),
            It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RoleReadFailuresKeepTheBranchUntilTheNextSuccessfulPoll(bool failOnArrival)
    {
        using var stopping = new CancellationTokenSource();
        var roles = new Mock<IServerRoleAccessor>();
        var reads = 0;
        roles.SetupGet(value => value.CurrentServerRole).Returns(() => Interlocked.Increment(ref reads) switch
        {
            1 when !failOnArrival => ServerRole.Subscriber,
            1 or 2 => throw new InvalidOperationException("Role lookup failed"),
            _ => ServerRole.Single
        });
        var fixture = new Fixture(new ContentCacheExportPolicy(roles.Object), stopping.Token);
        var branch = new ExportChange(Guid.NewGuid(), ExportChangeImpact.RefreshWithDescendants);
        var scheduled = new TaskCompletionSource<Func<CancellationToken, Task>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Queue.Setup(value => value.QueueBackgroundWorkItem(It.IsAny<Func<CancellationToken, Task>>()))
            .Callback<Func<CancellationToken, Task>>(scheduled.SetResult);

        fixture.Writer.EnqueueChanges([branch]);
        Func<CancellationToken, Task> flush = await scheduled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await flush(CancellationToken.None);
        await stopping.CancelAsync();

        Assert.Equal(branch, Assert.Single(Assert.Single(fixture.Batches)));
        fixture.Queue.Verify(value => value.QueueBackgroundWorkItem(It.IsAny<Func<CancellationToken, Task>>()),
            Times.Once);
    }

    [Fact]
    public async Task UnknownAtFlushReplaysTheBranchWithoutAnotherEditOrManualRetry()
    {
        using var stopping = new CancellationTokenSource();
        var roles = new Mock<IServerRoleAccessor>();
        roles.SetupGet(value => value.CurrentServerRole).Returns(ServerRole.Single);
        var fixture = new Fixture(new ContentCacheExportPolicy(roles.Object), stopping.Token);
        var branch = new ExportChange(Guid.NewGuid(), ExportChangeImpact.RefreshWithDescendants);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var scheduled = WorkChannel.CreateUnbounded<Func<CancellationToken, Task>>();
        fixture.Queue.Setup(value => value.QueueBackgroundWorkItem(It.IsAny<Func<CancellationToken, Task>>()))
            .Callback<Func<CancellationToken, Task>>(work => scheduled.Writer.TryWrite(work));

        fixture.Writer.EnqueueChanges([branch]);
        Func<CancellationToken, Task> first = await scheduled.Reader.ReadAsync(timeout.Token);
        roles.SetupGet(value => value.CurrentServerRole).Returns(ServerRole.Unknown);
        await first(CancellationToken.None);
        Assert.Empty(fixture.Batches);

        roles.SetupGet(value => value.CurrentServerRole).Returns(ServerRole.Single);
        Func<CancellationToken, Task> replay = await scheduled.Reader.ReadAsync(timeout.Token);
        await replay(CancellationToken.None);
        await fixture.Writer.RecoverAsync(Mock.Of<IContentService>(), CancellationToken.None);
        await stopping.CancelAsync();

        Assert.Equal(branch, Assert.Single(Assert.Single(fixture.Batches)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExpiredReplayKeepsUnconfirmedPublisherWorkButDropsSubscriberCopies(bool failOnArrival)
    {
        using var stopping = new CancellationTokenSource();
        var roles = new Mock<IServerRoleAccessor>();
        var clock = new ReplayClock();
        var policy = new ContentCacheExportPolicy(roles.Object, clock);
        var fixture = new Fixture(policy, stopping.Token);
        var key = Guid.NewGuid();
        var content = Mock.Of<IContentService>();

        roles.SetupGet(value => value.CurrentServerRole).Returns(ServerRole.Single);
        // Establish this instance as an active publisher before the role lookup outage.
        fixture.Writer.EnqueueChanges([Refresh(key)]);
        await fixture.Writer.ExecuteAsync(_ => Task.CompletedTask, CancellationToken.None);
        Assert.Single(fixture.Batches);
        fixture.Batches.Clear();

        if (failOnArrival)
            roles.SetupGet(value => value.CurrentServerRole).Throws(new InvalidOperationException());

        fixture.Writer.EnqueueChanges([Refresh(key)]);
        roles.SetupGet(value => value.CurrentServerRole).Throws(new InvalidOperationException());
        await fixture.Writer.ExecuteAsync(_ => Task.CompletedTask, CancellationToken.None);
        Assert.Empty(fixture.Batches);

        roles.SetupGet(value => value.CurrentServerRole).Returns(ServerRole.Subscriber);
        fixture.Writer.EnqueueChanges([Refresh(Guid.NewGuid())]);
        clock.Advance(policy.Retention);
        roles.SetupGet(value => value.CurrentServerRole).Returns(ServerRole.Single);
        await fixture.Writer.RecoverAsync(content, CancellationToken.None);
        await fixture.Writer.RecoverAsync(content, CancellationToken.None);
        await stopping.CancelAsync();

        Assert.Single(fixture.Logger.Invocations, call =>
            call.Arguments.Any(argument => argument?.ToString()?.Contains("IFailedExportRecovery.RetryAsync") == true));
        Assert.Equal(key, Assert.Single(Assert.Single(fixture.Batches)).Id);
    }

    [Fact]
    public async Task SeparateExpirationsInOneOutageWarnOnceAndRecoverTogether()
    {
        using var stopping = new CancellationTokenSource();
        var roles = new Mock<IServerRoleAccessor>();
        roles.SetupGet(value => value.CurrentServerRole).Returns(ServerRole.Single);
        var clock = new ReplayClock();
        var policy = new ContentCacheExportPolicy(roles.Object, clock);
        var fixture = new Fixture(policy, stopping.Token);
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();

        fixture.Writer.EnqueueChanges([Refresh(first)]);
        roles.SetupGet(value => value.CurrentServerRole).Returns(ServerRole.Unknown);
        await fixture.Writer.ExecuteAsync(_ => Task.CompletedTask, CancellationToken.None);
        clock.Advance(policy.Retention);
        fixture.Writer.EnqueueChanges([Refresh(second)]);
        clock.Advance(policy.Retention);

        roles.SetupGet(value => value.CurrentServerRole).Returns(ServerRole.Single);
        await fixture.Writer.RecoverAsync(Mock.Of<IContentService>(), CancellationToken.None);
        await stopping.CancelAsync();

        Assert.Equal([first, second], Assert.Single(fixture.Batches).Select(change => change.Id));
        Assert.Single(fixture.Logger.Invocations, call =>
            call.Arguments.Any(argument => argument?.ToString()?.Contains("IFailedExportRecovery.RetryAsync") == true));
    }

    [Fact]
    public async Task StartupExpiryWarnsOnceAndLeavesManualRecoveryEmpty()
    {
        using var stopping = new CancellationTokenSource();
        var roles = new Mock<IServerRoleAccessor>();
        roles.SetupGet(value => value.CurrentServerRole).Returns(ServerRole.Unknown);
        var clock = new ReplayClock();
        var policy = new ContentCacheExportPolicy(roles.Object, clock);
        var fixture = new Fixture(policy, stopping.Token);

        fixture.Writer.EnqueueChanges([Refresh(Guid.NewGuid()), Refresh(Guid.NewGuid())]);
        clock.Advance(policy.Retention);
        roles.SetupGet(value => value.CurrentServerRole).Returns(ServerRole.Single);
        await fixture.Writer.RecoverAsync(Mock.Of<IContentService>(), CancellationToken.None);
        await stopping.CancelAsync();

        Assert.Empty(fixture.Batches);
        Assert.Single(fixture.Logger.Invocations, call =>
            call.Arguments.Any(argument => argument?.ToString()?.Contains("Run an export") == true));
    }

    [Fact]
    public async Task StartupCopiesCannotCrowdOutTheFirstPublisherFailure()
    {
        using var stopping = new CancellationTokenSource();
        var roles = new Mock<IServerRoleAccessor>();
        roles.SetupGet(value => value.CurrentServerRole).Returns(ServerRole.Unknown);
        var clock = new ReplayClock();
        var policy = new ContentCacheExportPolicy(roles.Object, clock);
        var fixture = new Fixture(policy, stopping.Token);
        fixture.Writer.EnqueueChanges(Enumerable.Range(0, 10_000).Select(_ => Refresh(Guid.NewGuid())));
        roles.SetupGet(value => value.CurrentServerRole).Returns(ServerRole.Subscriber);
        await fixture.Writer.ExecuteAsync(_ => Task.CompletedTask, CancellationToken.None);
        clock.Advance(policy.Retention);

        roles.SetupGet(value => value.CurrentServerRole).Returns(ServerRole.Single);
        var key = Guid.NewGuid();
        List<Guid> attempts = [];
        fixture.Operations.Setup(value =>
                value.ApplyChangesAsync(It.IsAny<ExportBatch>(), It.IsAny<CancellationToken>()))
            .Returns<ExportBatch, CancellationToken>((batch, _) =>
            {
                attempts.AddRange(batch.Changes.Select(change => change.Id));
                return attempts.Count == 1 ? Task.FromException(new TimeoutException()) : Task.CompletedTask;
            });
        fixture.Writer.EnqueueChanges([Refresh(key)]);
        await fixture.Writer.ExecuteAsync(_ => Task.CompletedTask, CancellationToken.None);
        var content = Mock.Of<IContentService>();
        await fixture.Writer.RecoverAsync(content, CancellationToken.None);
        await fixture.Writer.RecoverAsync(content, CancellationToken.None);
        await stopping.CancelAsync();

        Assert.Equal([key, key], attempts);
        Assert.DoesNotContain(fixture.Logger.Invocations, call =>
            call.Arguments.Any(argument => argument?.ToString()?.Contains("expired") == true));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InterruptedBranchIsSentOnceWhenRoleResolvesDuringRetryOrEdit(bool retry)
    {
        using var stopping = new CancellationTokenSource();
        var roles = new Mock<IServerRoleAccessor>();
        roles.SetupGet(value => value.CurrentServerRole).Returns(ServerRole.Single);
        var fixture = new Fixture(new ContentCacheExportPolicy(roles.Object), stopping.Token);
        var branch = new ExportChange(Guid.NewGuid(), ExportChangeImpact.RefreshWithDescendants);
        fixture.Writer.EnqueueChanges([branch]);
        roles.SetupGet(value => value.CurrentServerRole).Returns(ServerRole.Subscriber);
        await fixture.Writer.ExecuteAsync(_ => Task.CompletedTask, CancellationToken.None);

        var reads = 0;
        roles.SetupGet(value => value.CurrentServerRole).Returns(() =>
            Interlocked.Increment(ref reads) == 1 ? ServerRole.Unknown : ServerRole.Single);
        var content = Mock.Of<IContentService>();
        if (retry)
        {
            await fixture.Writer.RecoverAsync(content, CancellationToken.None);
        }
        else
        {
            fixture.Writer.EnqueueChanges([Refresh(branch.Id)]);
            await fixture.DrainAsync();
        }

        await fixture.Writer.ExecuteAsync(_ => Task.CompletedTask, CancellationToken.None);
        await fixture.Writer.RecoverAsync(content, CancellationToken.None);
        await stopping.CancelAsync();

        ExportChange delivered = Assert.Single(Assert.Single(fixture.Batches));
        Assert.Equal(branch.Id, delivered.Id);
        Assert.Equal(branch.Impact, delivered.Impact);
    }

    [Fact]
    public async Task DemotionCancelsAnInFlightAutomaticWriteAndRequeuesItsKey()
    {
        using var stopping = new CancellationTokenSource();
        var roles = new Mock<IServerRoleAccessor>();
        roles.SetupGet(value => value.CurrentServerRole).Returns(ServerRole.SchedulingPublisher);
        var fixture = new Fixture(new ContentCacheExportPolicy(roles.Object), stopping.Token);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var key = Guid.NewGuid();
        var attempts = 0;
        var completed = 0;
        fixture.Operations.Setup(value =>
                value.ApplyChangesAsync(It.IsAny<ExportBatch>(), It.IsAny<CancellationToken>()))
            .Returns<ExportBatch, CancellationToken>(async (batch, token) =>
            {
                Assert.Equal(key, Assert.Single(batch.Changes).Id);
                if (++attempts == 1)
                {
                    started.SetResult();
                    await Task.Delay(TimeSpan.FromSeconds(15), token);
                }

                completed++;
            });

        fixture.Writer.EnqueueChanges([Refresh(key)]);
        Task first = fixture.Writer.ExecuteAsync(_ => Task.CompletedTask, CancellationToken.None);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        roles.SetupGet(value => value.CurrentServerRole).Returns(ServerRole.Subscriber);
        await first.WaitAsync(TimeSpan.FromSeconds(4));
        Assert.Equal(0, completed);

        roles.SetupGet(value => value.CurrentServerRole).Returns(ServerRole.Single);
        await fixture.Writer.RecoverAsync(Mock.Of<IContentService>(), CancellationToken.None);
        await stopping.CancelAsync();
        Assert.Equal(2, attempts);
        Assert.Equal(1, completed);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(0, true)]
    [InlineData(1, true)]
    public async Task DemotionBeforeDeliveryPreservesOnlyUnconfirmedPages(int successfulRequests, bool expired)
    {
        using var stopping = new CancellationTokenSource();
        var roles = new Mock<IServerRoleAccessor>();
        roles.SetupGet(value => value.CurrentServerRole).Returns(ServerRole.Single);
        var clock = new ReplayClock();
        var policy = new ContentCacheExportPolicy(roles.Object, clock);
        var fixture = new Fixture(policy, stopping.Token);
        MappedEntity[] entities = [.. Enumerable.Range(0, 3).Select(index =>
            new MappedEntity(Guid.NewGuid(), "article", $"id-{index}", new Product($"id-{index}"), synchronize: true))];
        var tracker = new Mock<ITracker>();
        tracker.SetupGet(value => value.BatchSize).Returns(2);
        tracker.Setup(value => value.TrackAsync(It.IsAny<IEnumerable<Trackable>>(), It.IsAny<CancellationToken>()))
            .Callback(() => roles.SetupGet(value => value.CurrentServerRole).Returns(ServerRole.Subscriber))
            .Returns(Task.CompletedTask);
        List<Guid> resumed = [];
        var first = true;
        fixture.Operations.Setup(value =>
                value.ApplyChangesAsync(It.IsAny<ExportBatch>(), It.IsAny<CancellationToken>()))
            .Returns<ExportBatch, CancellationToken>((batch, token) =>
            {
                if (!first)
                {
                    resumed.AddRange(batch.Changes.Select(item => item.Id));
                    return Task.CompletedTask;
                }

                first = false;
                if (successfulRequests == 0)
                    roles.SetupGet(value => value.CurrentServerRole).Returns(ServerRole.Subscriber);

                return ExportBatch.SendAsync(tracker.Object, entities, [], batch, token);
            });

        fixture.Writer.EnqueueChanges(entities.Select(entity => Refresh(entity.NodeKey)));
        await fixture.Writer.ExecuteAsync(_ => Task.CompletedTask, CancellationToken.None);
        tracker.Verify(value => value.TrackAsync(It.IsAny<IEnumerable<Trackable>>(), It.IsAny<CancellationToken>()),
            Times.Exactly(successfulRequests));

        if (expired)
            clock.Advance(policy.Retention);

        roles.SetupGet(value => value.CurrentServerRole).Returns(ServerRole.SchedulingPublisher);
        await fixture.Writer.RecoverAsync(Mock.Of<IContentService>(), CancellationToken.None);
        await fixture.Writer.RecoverAsync(Mock.Of<IContentService>(), CancellationToken.None);
        await stopping.CancelAsync();
        Assert.Equal(entities.Skip(successfulRequests).Select(entity => entity.NodeKey), resumed);
    }

    [Fact]
    public async Task InterruptedManualRecoveryKeepsTheFailedPageUntilConfirmed()
    {
        using var stopping = new CancellationTokenSource();
        var roles = new Mock<IServerRoleAccessor>();
        roles.SetupGet(value => value.CurrentServerRole).Returns(ServerRole.Single);
        var fixture = new Fixture(new ContentCacheExportPolicy(roles.Object), stopping.Token);
        var key = Guid.NewGuid();
        var attempts = 0;
        var content = Mock.Of<IContentService>();
        var tracker = new Mock<ITracker>();
        var entity = new MappedEntity(key, "article", "sku", new Product("sku"), synchronize: true);
        fixture.Operations.Setup(value =>
                value.ApplyChangesAsync(It.IsAny<ExportBatch>(), It.IsAny<CancellationToken>()))
            .Returns<ExportBatch, CancellationToken>((batch, token) =>
            {
                if (++attempts == 1)
                    return Task.FromException(new TimeoutException());

                if (attempts == 2)
                    roles.SetupGet(value => value.CurrentServerRole).Returns(ServerRole.Subscriber);

                return ExportBatch.SendAsync(tracker.Object, [entity], [], batch, token);
            });

        fixture.Writer.EnqueueChanges([Refresh(key)]);
        await fixture.Writer.ExecuteAsync(_ => Task.CompletedTask, CancellationToken.None);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            fixture.Writer.RecoverAsync(content, CancellationToken.None));
        tracker.Verify(value => value.TrackAsync(It.IsAny<IEnumerable<Trackable>>(), It.IsAny<CancellationToken>()),
            Times.Never);

        roles.SetupGet(value => value.CurrentServerRole).Returns(ServerRole.Single);
        await fixture.Writer.RecoverAsync(content, CancellationToken.None);
        await fixture.Writer.RecoverAsync(content, CancellationToken.None);
        await stopping.CancelAsync();
        Assert.Equal(3, attempts);
        tracker.Verify(value => value.TrackAsync(It.IsAny<IEnumerable<Trackable>>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    private static ExportChange Refresh(Guid key)
    {
        return new ExportChange(key, ExportChangeImpact.Refresh, true);
    }

    private sealed class ReplayClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _ticks);
        public void Advance(TimeSpan duration) => Interlocked.Add(ref _ticks, duration.Ticks);
    }

    private sealed class Fixture
    {
        public Mock<IEntityIndexingOperations> Operations { get; } = new();
        public Mock<IBackgroundTaskQueue> Queue { get; } = new();
        public Mock<ILogger<EntityIndexingQueue>> Logger { get; } = new();
        public Queue<Func<CancellationToken, Task>> Scheduled { get; } = new();
        public List<string> Calls { get; } = [];
        public List<ExportChange[]> Batches { get; } = [];
        public EntityIndexingQueue Writer { get; }

        public Fixture(ContentCacheExportPolicy? policy = null, CancellationToken token = default)
        {
            Mock<IBackgroundTaskQueue> queue = Queue;

            queue.Setup(value => value.QueueBackgroundWorkItem(It.IsAny<Func<CancellationToken, Task>>()))
                .Callback<Func<CancellationToken, Task>>(Scheduled.Enqueue);
            Operations.Setup(value =>
                    value.ApplyChangesAsync(It.IsAny<ExportBatch>(), It.IsAny<CancellationToken>()))
                .Callback<ExportBatch, CancellationToken>((changes, _) =>
                {
                    Calls.Add("changes");
                    Batches.Add(changes.Changes);
                })
                .Returns(Task.CompletedTask);
            Operations.Setup(value =>
                    value.DeleteAsync(It.IsAny<DeletionBatch>(), It.IsAny<CancellationToken>()))
                .Callback(() => Calls.Add("delete"))
                .Returns(Task.CompletedTask);
            Operations.Setup(value => value.ExportAsync(
                    It.IsAny<IEnumerable<Guid>>(),
                    It.IsAny<ContentUpdate.UpdateKind?>(),
                    It.IsAny<long?>(),
                    It.IsAny<CancellationToken>()))
                .Callback(() => Calls.Add("export"))
                .Returns(Task.CompletedTask);
            Operations.Setup(value => value.RebuildAsync(It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                .Callback(() => Calls.Add("rebuild"))
                .Returns(Task.CompletedTask);

            var lifetime = new Mock<IHostApplicationLifetime>();

            lifetime.SetupGet(value => value.ApplicationStopping).Returns(token);
            Writer = new EntityIndexingQueue(Operations.Object, queue.Object, lifetime.Object, Logger.Object, policy);
        }

        public async Task DrainAsync()
        {
            var count = 0;

            while (Scheduled.TryDequeue(out Func<CancellationToken, Task>? work))
            {
                Assert.True(++count < 100, "The queue did not become idle.");
                await work(CancellationToken.None);
            }
        }
    }
}
