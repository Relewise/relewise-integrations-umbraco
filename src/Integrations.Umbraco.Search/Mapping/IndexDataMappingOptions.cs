using Relewise.Client.DataTypes;

namespace Relewise.Integrations.Umbraco.Search.Mapping;

/// <summary>
/// Destination Data key and optional conversion of a prepared field.
/// </summary>
public sealed class IndexDataMappingOptions : IndexFieldMappingOptions<DataValue?>
{
    internal IndexDataMappingOptions(string sourceFieldName)
    {
        DataKey = sourceFieldName;
    }

    /// <summary>
    /// The exported Data key; defaults to the prepared field name.
    /// </summary>
    public string DataKey { get; set; }

    /// <summary>
    /// Exports lists even when only one value exists. Defaults to scalar values; multiple values then require
    /// this option or an explicit converter. This keeps the stored Data type stable as cardinality changes.
    /// </summary>
    public bool Collection { get; set; }
}
