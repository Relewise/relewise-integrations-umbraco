using System;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using Relewise.Client.DataTypes;
using Relewise.Integrations.Umbraco.Mapping;

namespace Relewise.Integrations.Umbraco.Search.Mapping;

/// <summary>
/// Maps prepared Umbraco Search fields without changing published-property mapping or converter behavior.
/// </summary>
public static class IndexFieldMappingExtensions
{
    /// <summary>
    /// Maps a prepared field to a built-in value property. Missing fields never fall back to published properties.
    /// Requires ConfigureSearch; identity and relationships retain their dedicated mappings.
    /// </summary>
    public static void MapIndexField<TEntity, TValue>(
        this EntityMappingBuilder<TEntity> mapping,
        Expression<Func<TEntity, TValue>> destinationProperty,
        string sourceFieldName,
        Action<IndexFieldMappingOptions<TValue>>? configure = null) where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(mapping);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceFieldName);
        PropertyInfo destination = EntityMappingBuilder<TEntity>.DestinationProperty(destinationProperty);
        var options = new IndexFieldMappingOptions<TValue>();
        configure?.Invoke(options);
        mapping.Definition.AddProperty(destination.Name, new IndexPropertyMapping<TEntity, TValue>(
            sourceFieldName, destination.Name, EntityMappingBuilder<TEntity>.Assignment(destinationProperty), options));
    }

    /// <summary>
    /// Maps a prepared field to Data. The destination key defaults to the field name. Missing fields map to null;
    /// removal of previously exported values follows the mapping's update policy. Requires ConfigureSearch.
    /// </summary>
    public static void MapIndexData<TEntity>(
        this EntityMappingBuilder<TEntity> mapping,
        string sourceFieldName,
        Action<IndexDataMappingOptions>? configure = null) where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(mapping);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceFieldName);
        var options = new IndexDataMappingOptions(sourceFieldName);
        configure?.Invoke(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.DataKey);
        if (mapping.Definition.DataMappings.Any(data => data.Options.DataKey == options.DataKey))
            throw new InvalidOperationException($"Data key '{options.DataKey}' is already mapped.");

        var dataOptions = new DataMappingOptions(sourceFieldName)
        {
            DataKey = options.DataKey,
            ConverterType = options.ConverterType
        };
        mapping.Definition.DataMappings.Add(new DataMapping(sourceFieldName, dataOptions)
        {
            PreparedConversion = async (source, cultures, operation) =>
            {
                IndexFieldMappingContext context = await IndexPropertyMapping<TEntity, DataValue?>.CreateContextAsync(
                    source, sourceFieldName, dataOptions.DataKey, cultures, operation);
                DataValue? result = options.Converter == null
                    ? IndexFieldConversion.Data(context, options.Collection)
                    : await options.Converter(context);
                operation.CancellationToken.ThrowIfCancellationRequested();
                return result;
            }
        });
    }
}
