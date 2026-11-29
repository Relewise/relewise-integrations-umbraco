using Relewise.Client.DataTypes;

namespace Relewise.Integrations.Umbraco.Search.Mapping;

/// <summary>
/// Optional conversion of a prepared field to Data.
/// </summary>
public sealed class IndexDataMappingOptions : IndexFieldMappingOptions<DataValue?>
{
    internal IndexDataMappingOptions()
    {
    }

    /// <summary>
    /// Exports lists even when only one value exists. Defaults to scalar values; multiple values then require
    /// this option or an explicit converter. This keeps the stored Data type stable as cardinality changes.
    /// </summary>
    public bool Collection { get; set; }
}
