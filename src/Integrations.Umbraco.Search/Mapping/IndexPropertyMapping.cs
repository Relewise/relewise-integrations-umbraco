using System;
using System.Threading.Tasks;
using Relewise.Integrations.Umbraco.Mapping;
using Umbraco.Cms.Core.Models.PublishedContent;

namespace Relewise.Integrations.Umbraco.Search.Mapping;

internal sealed class IndexPropertyMapping<TValue>(
    string sourceFieldName,
    string destinationProperty,
    Action<object, TValue> assign,
    IndexFieldMappingOptions<TValue> options) : IPropertyMapping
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
        var context = await IndexFieldMappingContext.CreateAsync(
            source, sourceFieldName, destinationProperty, cultures, operation);
        TValue value = options.Converter == null
            ? await IndexFieldConversion.ConvertAsync<TValue>(context)
            : await options.Converter(context);
        operation.CancellationToken.ThrowIfCancellationRequested();
        assign(entity, value);
    }
}
