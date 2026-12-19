using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Cms.Core.Services;

namespace Relewise.Integrations.Umbraco.Indexing;

internal sealed class FailedExportRecovery(IExportSystem exports, IServiceScopeFactory scopes) : IFailedExportRecovery
{
    public async Task RetryAsync(CancellationToken token = default)
    {
        await using AsyncServiceScope scope = scopes.CreateAsyncScope();
        await exports.RecoverAsync(scope.ServiceProvider.GetRequiredService<IContentService>(), token);
    }
}
