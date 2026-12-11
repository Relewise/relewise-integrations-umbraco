using System.Threading;
using System.Threading.Tasks;

namespace Relewise.Integrations.Umbraco.Commerce.Tracking;

internal sealed class CustomerIdResolver : IRelewiseCustomerIdResolver
{
    public Task<string?> ResolveAsync(string customerReference, CancellationToken token)
    {
        return Task.FromResult<string?>(customerReference);
    }
}
