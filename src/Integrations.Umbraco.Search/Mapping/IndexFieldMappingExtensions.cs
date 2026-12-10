using System;
using Relewise.Client.DataTypes;
using Relewise.Integrations.Umbraco.Mapping;

namespace Relewise.Integrations.Umbraco.Search.Mapping;

/// <summary>
/// Selects prepared Umbraco Search fields as mapping inputs. Requires ConfigureSearch to activate indexing.
/// </summary>
public static class IndexFieldMappingExtensions
{
    /// <summary>
    /// Read the configured source name from prepared indexing fields instead of a published property.
    /// Returns strongly typed conversion options. Missing fields never fall back to published properties.
    /// </summary>
    public static IndexFieldMappingOptions<TValue> FromIndexField<TValue>(this PropertyMappingOptions<TValue> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var conversion = new IndexFieldMappingOptions<TValue>();
        options.SelectMapping((sourceName, destination, assign) =>
            new IndexPropertyMapping<TValue>(sourceName, destination, assign, conversion));
        return conversion;
    }

    /// <summary>
    /// Read the configured source name from prepared indexing fields instead of a published property.
    /// Returns Data conversion options; the destination key remains on the original mapping options.
    /// Missing fields map to null, with removal of earlier values governed by the mapping's update policy.
    /// </summary>
    public static IndexDataMappingOptions FromIndexField(this DataMappingOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var conversion = new IndexDataMappingOptions();
        options.SelectMapping(async (source, cultures, operation) =>
        {
            var context = await IndexFieldMappingContext.CreateAsync(
                source, options.SourceName, options.DataKey, cultures, operation);
            DataValue? result = conversion.Converter == null
                ? IndexFieldConversion.Data(context, conversion.Collection)
                : await conversion.Converter(context);
            operation.CancellationToken.ThrowIfCancellationRequested();
            return result;
        }, () => conversion.ConverterType);
        return conversion;
    }
}
