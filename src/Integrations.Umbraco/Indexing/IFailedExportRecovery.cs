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
    /// Completed batches are removed. A failure leaves unfinished work available for another call.
    /// </summary>
    Task RetryAsync(CancellationToken token = default);
}
