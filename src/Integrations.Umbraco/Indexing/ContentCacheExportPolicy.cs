using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Configuration.Models;
using Umbraco.Cms.Core.Sync;

namespace Relewise.Integrations.Umbraco.Indexing;

internal sealed class ContentCacheExportPolicy(
    IServerRoleAccessor roles,
    TimeProvider? clock = null,
    IOptions<GlobalSettings>? settings = null,
    ILogger<ContentCacheExportPolicy>? logger = null)
{
    private static readonly TimeSpan QuietPeriod = TimeSpan.FromMilliseconds(350);
    private static readonly TimeSpan MaximumWait = TimeSpan.FromSeconds(10);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private long _lastChange;
    private int _lookupFailed;

    public bool IsOwner => Ownership == true;

    public bool? Ownership
    {
        get
        {
            try
            {
                ServerRole role = roles.CurrentServerRole;
                Volatile.Write(ref _lookupFailed, 0);
                return role switch
                {
                    ServerRole.Single or ServerRole.SchedulingPublisher => true,
                    ServerRole.Subscriber => false,
                    _ => null
                };
            }
            catch (Exception error)
            {
                if (Interlocked.Exchange(ref _lookupFailed, 1) == 0)
                    logger?.LogWarning(error, "Unable to verify the Umbraco server role. Deferring cache exports.");

                return null;
            }
        }
    }

    public TimeSpan Retention
    {
        get
        {
            DatabaseServerRegistrarSettings registrar = settings?.Value.DatabaseServerRegistrar
                ?? new DatabaseServerRegistrarSettings();
            return registrar.StaleServerTimeout + registrar.WaitTimeBetweenCalls + TimeSpan.FromSeconds(10);
        }
    }

    public long Timestamp => _clock.GetTimestamp();

    public TimeSpan Elapsed(long start) => _clock.GetElapsedTime(start);

    public void RecordChange() => Interlocked.Exchange(ref _lastChange, Timestamp);

    public TimeSpan RemainingDelay(long start)
    {
        TimeSpan remaining = MaximumWait - Elapsed(start);
        TimeSpan quiet = QuietPeriod - Elapsed(Interlocked.Read(ref _lastChange));
        return remaining < quiet ? remaining : quiet;
    }

    public async Task WaitForBatchAsync(CancellationToken token)
    {
        long start = Timestamp;
        TimeSpan delay;
        while ((delay = RemainingDelay(start)) > TimeSpan.Zero)
            await Task.Delay(delay, _clock, token).ConfigureAwait(false);
    }
}
