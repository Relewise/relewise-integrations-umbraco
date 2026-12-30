using System;
using System.Threading;

namespace Relewise.Integrations.Umbraco.Mapping;

// Carry source context to the queue without changing the exception returned to export callers.
internal sealed class EntityMappingException(Guid nodeKey, string documentTypeAlias, Exception cause)
    : Exception($"Failed to map Umbraco node {nodeKey} ({documentTypeAlias}).", cause)
{
    public Guid NodeKey { get; } = nodeKey;
    public string DocumentTypeAlias { get; } = documentTypeAlias;

    // A mapper dependency can time out while the export itself is still active.
    public static bool ShouldWrap(Exception error, CancellationToken token) =>
        error is not EntityMappingException &&
        (error is not OperationCanceledException || !token.IsCancellationRequested);
}
