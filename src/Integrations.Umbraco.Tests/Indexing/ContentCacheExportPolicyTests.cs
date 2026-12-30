using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Relewise.Integrations.Umbraco.Indexing;
using Umbraco.Cms.Core.Configuration.Models;
using Umbraco.Cms.Core.Sync;

namespace Relewise.Integrations.Umbraco.Tests.Indexing;

public class ContentCacheExportPolicyTests
{
    [Fact]
    public void EditsExtendTheQuietPeriodWithoutMovingTheDeadline()
    {
        var clock = new TestClock();
        var policy = new ContentCacheExportPolicy(Mock.Of<IServerRoleAccessor>(), clock);
        long start = policy.Timestamp;
        policy.RecordChange();

        for (var index = 0; index < 49; index++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(200));
            Assert.True(policy.RemainingDelay(start) > TimeSpan.Zero);
            policy.RecordChange();
        }

        Assert.Equal(TimeSpan.FromMilliseconds(200), policy.RemainingDelay(start));
        clock.Advance(TimeSpan.FromMilliseconds(200));
        policy.RecordChange();
        Assert.Equal(TimeSpan.Zero, policy.RemainingDelay(start));
    }

    [Fact]
    public void AQuietBurstCanFinishEarly()
    {
        var clock = new TestClock();
        var policy = new ContentCacheExportPolicy(Mock.Of<IServerRoleAccessor>(), clock);
        long start = policy.Timestamp;
        policy.RecordChange();
        clock.Advance(TimeSpan.FromMilliseconds(250));
        policy.RecordChange();
        clock.Advance(TimeSpan.FromMilliseconds(250));
        Assert.Equal(TimeSpan.FromMilliseconds(100), policy.RemainingDelay(start));
        clock.Advance(TimeSpan.FromMilliseconds(100));
        Assert.Equal(TimeSpan.Zero, policy.RemainingDelay(start));
    }

    [Fact]
    public void ExpiryTracksServerRegistrationAndTheMostRecentEditPerKey()
    {
        var clock = new TestClock();
        var settings = new DatabaseServerRegistrarSettings
        {
            StaleServerTimeout = TimeSpan.FromMinutes(4),
            WaitTimeBetweenCalls = TimeSpan.FromMinutes(1)
        };
        IOptions<GlobalSettings> options = Options.Create(new GlobalSettings { DatabaseServerRegistrar = settings });
        var policy = new ContentCacheExportPolicy(Mock.Of<IServerRoleAccessor>(), clock, options);
        var pending = new SubscriberChanges(policy, NullLogger.Instance);
        var stale = new ExportChange(Guid.NewGuid(), ExportChangeImpact.Refresh);
        var recent = new ExportChange(Guid.NewGuid(), ExportChangeImpact.RefreshWithDescendants);
        pending.Remember([stale, recent]);

        clock.Advance(TimeSpan.FromMinutes(4));
        pending.Remember([new ExportChange(recent.Id, ExportChangeImpact.Refresh)]);
        clock.Advance(TimeSpan.FromMinutes(2));

        Assert.Equal(recent, Assert.Single(pending.Take()));
        Assert.Empty(pending.Take());
    }

    [Fact]
    public void CapacityKeepsTheLatestEditsIncludingAnUpdatedBranch()
    {
        var policy = new ContentCacheExportPolicy(Mock.Of<IServerRoleAccessor>());
        var pending = new SubscriberChanges(policy, NullLogger.Instance);
        ExportChange[] items = [.. Enumerable.Range(0, 10_000)
            .Select(_ => new ExportChange(Guid.NewGuid(), ExportChangeImpact.RefreshWithDescendants))];
        pending.Remember(items);
        var latest = new ExportChange(Guid.NewGuid(), ExportChangeImpact.Refresh);
        pending.Remember([new ExportChange(items[0].Id, ExportChangeImpact.Refresh), latest]);

        ExportChange[] retained = pending.Take();
        Assert.Equal(10_000, retained.Length);
        Assert.DoesNotContain(items[1], retained);
        Assert.Equal(items[0], retained[^2]);
        Assert.Equal(latest, retained[^1]);
    }

    private sealed class TestClock : TimeProvider
    {
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _ticks;

        public void Advance(TimeSpan duration) => _ticks += duration.Ticks;
    }
}
