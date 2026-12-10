using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Relewise.Integrations.Umbraco.Indexing;
using Umbraco.Cms.Core.Models;
#if !UMBRACO_SEARCH_ADDON
using Umbraco.Cms.Core.Search.Indexing;
#endif
using Umbraco.Cms.Core.Services.Navigation;
#if UMBRACO_SEARCH_ADDON
using Umbraco.Cms.Search.Core.Models.Indexing;
#endif

namespace Relewise.Integrations.Umbraco.Search.Indexing;

internal sealed class RebuildBatchIndexer(
    IDocumentNavigationQueryService navigation,
    Func<ExportSourceBatch, CancellationToken, Task> write,
    bool captureFields,
    CancellationToken exportToken) : SearchIndexer(exportToken)
{
    public RebuildBatchIndexer(
        IDocumentNavigationQueryService navigation,
        Func<ExportSourceBatch, CancellationToken, Task> write,
        CancellationToken token) : this(navigation, write, captureFields: true, token)
    {
    }

    private const int BatchSize = 100;
    private ExportSourceBatch _batch = new();
    private readonly HashSet<Guid> _removed = [];

    public IReadOnlyCollection<Guid> Removed => _removed;

    public override async Task AddOrUpdateAsync(
        string indexAlias,
        Guid id,
        UmbracoObjectTypes objectType,
        IEnumerable<Variation> variations,
        IEnumerable<IndexField> fields,
        ContentProtection? protection,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        _removed.Remove(id);
        _batch.Keys.Add(id);
        _batch.Documents[id] = IndexingKeyCollector.CreateDocument(variations, protection, captureFields ? fields : []);

        if (_batch.Documents.Count >= BatchSize)
        {
            await FlushAsync(token);
        }
    }

    public override Task DeleteAsync(string indexAlias, IEnumerable<Guid> ids, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();

        foreach (Guid id in ids)
        {
            _removed.Add(id);
            _batch.Documents.Remove(id);
            _batch.Keys.Remove(id);

            if (!navigation.TryGetDescendantsKeys(id, out IEnumerable<Guid> descendants))
                continue;

            foreach (Guid descendant in descendants)
            {
                token.ThrowIfCancellationRequested();
                _removed.Add(descendant);
                _batch.Documents.Remove(descendant);
                _batch.Keys.Remove(descendant);
            }
        }

        return Task.CompletedTask;
    }

    public Task FlushAsync() => FlushAsync(ExportToken);

    private async Task FlushAsync(CancellationToken token)
    {
        ExportToken.ThrowIfCancellationRequested();
        token.ThrowIfCancellationRequested();
        if (_batch.Documents.Count == 0)
            return;

        ExportSourceBatch batch = _batch;
        _batch = new ExportSourceBatch();
        // An indexing callback can be cancelled independently of the enclosing rebuild.
        using CancellationTokenSource? linked = token.CanBeCanceled && ExportToken.CanBeCanceled && token != ExportToken
            ? CancellationTokenSource.CreateLinkedTokenSource(token, ExportToken)
            : null;
        await write(batch, linked?.Token ?? (token.CanBeCanceled ? token : ExportToken));
    }
}
