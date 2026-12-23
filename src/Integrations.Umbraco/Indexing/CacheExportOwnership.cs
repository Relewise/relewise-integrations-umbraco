using System;
using System.Threading;
using System.Threading.Tasks;

namespace Relewise.Integrations.Umbraco.Indexing;

// One guard per automatic cache batch. A role regained later must never resume an old mapped payload.
internal sealed class CacheExportOwnership(
    ContentCacheExportPolicy policy,
    Action<ExportChange[]>? defer = null)
{
    private volatile bool _lost;

    public void Check()
    {
        if (policy.IsOwner && !_lost)
            return;

        _lost = true;
        throw new OperationCanceledException("Umbraco cache export ownership changed.");
    }

    public bool TryDefer(ExportChange[] pending)
    {
        if (!_lost || defer == null)
            return false;

        defer(pending);
        return true;
    }

    public async Task ApplyAsync(IEntityIndexingOperations indexing, ExportBatch batch, CancellationToken token)
    {
        Check();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token);
        var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
        Task monitor = MonitorAsync(timer, linked);

        try
        {
            await indexing.ApplyChangesAsync(batch, linked.Token);
        }
        finally
        {
            timer.Dispose();
            await monitor;
        }
    }

    private async Task MonitorAsync(PeriodicTimer timer, CancellationTokenSource linked)
    {
        while (await timer.WaitForNextTickAsync().ConfigureAwait(false))
        {
            if (linked.IsCancellationRequested)
                return;

            if (!policy.IsOwner)
            {
                _lost = true;
                await linked.CancelAsync().ConfigureAwait(false);
                return;
            }
        }
    }
}
