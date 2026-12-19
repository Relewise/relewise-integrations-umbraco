using System;
using System.Threading;
using System.Threading.Tasks;
using Umbraco.Cms.Core.Sync;

namespace Relewise.Integrations.Umbraco.Indexing;

internal sealed class ContentCacheExportPolicy(IServerRoleAccessor roles)
{
    public ServerRole Role => roles.CurrentServerRole;

    public async Task WaitForBatchAsync(CancellationToken token)
    {
        // A save and its publish can arrive separately. Start one fixed window per idle burst.
        await Task.Delay(TimeSpan.FromMilliseconds(150), token).ConfigureAwait(false);

        // A server can receive notifications before Umbraco finishes electing its role.
        for (var attempt = 0; attempt < 120 && Role == ServerRole.Unknown; attempt++)
            await Task.Delay(TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
    }
}
