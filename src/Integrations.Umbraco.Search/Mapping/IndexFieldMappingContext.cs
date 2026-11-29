using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Relewise.Integrations.Umbraco.Mapping;
using Relewise.Integrations.Umbraco.Search.Indexing;
using Umbraco.Cms.Core.Models.PublishedContent;
#if !UMBRACO_SEARCH_ADDON
using Umbraco.Cms.Core.Search.Indexing;
#endif
#if UMBRACO_SEARCH_ADDON
using Umbraco.Cms.Search.Core.Models.Indexing;
#endif

namespace Relewise.Integrations.Umbraco.Search.Mapping;

/// <summary>
/// Prepared Umbraco Search fields and the owning published document for one field mapping.
/// </summary>
public sealed class IndexFieldMappingContext
{
    private readonly MappingOperation _operation;

    internal IndexFieldMappingContext(
        IPublishedContent source,
        string sourceFieldName,
        string destination,
        string[] cultures,
        IReadOnlyList<IndexField> fields,
        MappingOperation operation)
    {
        PublishedContent = source;
        SourceFieldName = sourceFieldName;
        Destination = destination;
        CulturesToPublish = Array.AsReadOnly(cultures);
        Fields = fields;
        _operation = operation;
    }

    /// <summary>
    /// The owning document; existing property converters continue to use its published properties separately.
    /// </summary>
    public IPublishedContent PublishedContent { get; }

    /// <summary>
    /// The selected prepared field name, which need not be a property alias.
    /// </summary>
    public string SourceFieldName { get; }

    /// <summary>
    /// The destination built-in property name or Data key.
    /// </summary>
    public string Destination { get; }

    /// <summary>
    /// Published cultures included in this export.
    /// </summary>
    public IReadOnlyList<string> CulturesToPublish { get; }

    /// <summary>
    /// The document's prepared fields for the exported cultures, including culture and segment information.
    /// Select SourceFieldName for this mapping, or inspect other fields when conversion needs surrounding values.
    /// </summary>
    public IReadOnlyList<IndexField> Fields { get; }

    /// <summary>
    /// Services owned by the current export scope.
    /// </summary>
    public IServiceProvider Services => _operation.Services;

    /// <summary>
    /// Cancellation of the current export operation.
    /// </summary>
    public CancellationToken CancellationToken => _operation.CancellationToken;

    internal T Resolve<T>() where T : class => _operation.Resolve<T>();
    internal Task<string> DefaultCultureAsync() => _operation.DefaultCultureAsync([.. CulturesToPublish]);

    internal static async ValueTask<IndexFieldMappingContext> CreateAsync(
        IPublishedContent source,
        string name,
        string destination,
        string[] cultures,
        MappingOperation operation)
    {
        operation.CancellationToken.ThrowIfCancellationRequested();
        if (operation.ResolveMappingInputAsync == null)
            throw new InvalidOperationException("Prepared-field mappings require ConfigureSearch().");

        object? input = await operation.ResolveMappingInputAsync(source.Key);
        operation.CancellationToken.ThrowIfCancellationRequested();
        IReadOnlyList<IndexField> fields = (input as PreparedIndexFields)?.ForCultures(cultures) ?? [];
        return new IndexFieldMappingContext(source, name, destination, cultures, fields, operation);
    }
}
