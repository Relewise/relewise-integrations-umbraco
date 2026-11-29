using System;
using System.Threading.Tasks;
using Relewise.Client.DataTypes;
using Umbraco.Cms.Core.Models.PublishedContent;

namespace Relewise.Integrations.Umbraco.Mapping;

/// <summary>
/// Destination key and optional converter for an explicitly mapped Data field.
/// </summary>
public class DataMappingOptions
{
    private Type? _converterType;
    private Func<Type?>? _mappingConverterType;

    internal DataMappingOptions(string sourceName)
    {
        SourceName = sourceName;
        DataKey = sourceName;
    }

    internal Type? ConverterType => _converterType ?? _mappingConverterType?.Invoke();
    internal string SourceName { get; }
    internal Func<IPublishedContent, string[], MappingOperation, ValueTask<DataValue?>>? Conversion
    {
        get;
        private set;
    }

    internal void SelectMapping(
        Func<IPublishedContent, string[], MappingOperation, ValueTask<DataValue?>> conversion,
        Func<Type?> converterType)
    {
        if (_converterType != null || Conversion != null)
        {
            throw new InvalidOperationException(
                "A source or converter has already been selected for this Data mapping.");
        }

        Conversion = conversion;
        _mappingConverterType = converterType;
    }

    /// <summary>
    /// The destination Data key; defaults to the source name.
    /// </summary>
    public string DataKey { get; set; }

    /// <summary>
    /// Select a single Data converter for this field without adding it to global converter
    /// selection.
    /// </summary>
    public void UseConverter<TConverter>() where TConverter : class, IAsyncRelewisePropertyValueConverter
    {
        if (_converterType != null || Conversion != null)
        {
            throw new InvalidOperationException(
                "A source or converter has already been selected for this Data mapping.");
        }

        _converterType = typeof(TConverter);
    }
}
