using System.Threading;
using System.Threading.Tasks;

namespace Relewise.Integrations.Umbraco.Indexing;

/// <summary>
/// Recovers failed automatic exports retained by this application instance.
/// </summary>
public interface IFailedExportRecovery
{
    /// <summary>
    /// Rechecks the affected Umbraco nodes and sends the current state in queue order.
    /// Independent batches continue after failures. Completed batches are removed and failed work
    /// stays pending. Multiple failures are reported together in an aggregate exception.
    /// </summary>
    Task RetryAsync(CancellationToken token = default);
}
