using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Relewise.Integrations.Umbraco.Mapping;
using Umbraco.Cms.Core.Models.PublishedContent;
#if !UMBRACO_SEARCH_ADDON
using Umbraco.Cms.Core.Search.Indexing;
#endif
#if UMBRACO_SEARCH_ADDON
using Umbraco.Cms.Search.Core.Models.Indexing;
#endif

using Relewise.Integrations.Umbraco.Search.Indexing;

namespace Relewise.Integrations.Umbraco.Search.Mapping;

internal sealed class IndexPropertyMapping<TEntity, TValue>(
    string sourceFieldName,
    string destinationProperty,
    Action<TEntity, TValue> assign,
    IndexFieldMappingOptions<TValue> options) : IPropertyMapping where TEntity : class
{
    public string SourcePropertyAlias => sourceFieldName;
    public string DestinationProperty => destinationProperty;
    public Type? ConverterType => options.ConverterType;
    public bool UsesPreparedFields => true;

    public async ValueTask ApplyAsync(
        object entity,
        IPublishedContent source,
        string[] cultures,
        MappingOperation operation)
    {
        IndexFieldMappingContext context = await CreateContextAsync(
            source, sourceFieldName, destinationProperty, cultures, operation);
        TValue value = options.Converter == null
            ? await IndexFieldConversion.ConvertAsync<TValue>(context)
            : await options.Converter(context);
        operation.CancellationToken.ThrowIfCancellationRequested();
        assign((TEntity)entity, value);
    }

    public static async ValueTask<IndexFieldMappingContext> CreateContextAsync(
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
