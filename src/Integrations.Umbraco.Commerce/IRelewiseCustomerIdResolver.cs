using System.Threading;
using System.Threading.Tasks;

namespace Relewise.Integrations.Umbraco.Commerce;

/// <summary>
/// Translates a verified Commerce customer reference or Umbraco member key to a Relewise authenticated ID.
/// </summary>
public interface IRelewiseCustomerIdResolver
{
    /// <summary>
    /// Resolve the stable ID shared with the site's user locator. Return null to omit this customer identity.
    /// </summary>
    Task<string?> ResolveAsync(string customerReference, CancellationToken token);
}
