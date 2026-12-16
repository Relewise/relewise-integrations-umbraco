using System;
using Relewise.Client.DataTypes;
using Relewise.Integrations.Umbraco.Mapping;

namespace Relewise.Integrations.Umbraco.Commerce;

/// <summary>
/// Maps properties of an Umbraco Commerce variant element to Relewise variant Data.
/// </summary>
public sealed class VariantElementMappingBuilder
{
    private readonly EntityMappingBuilder<ProductVariant> _builder = new();

    internal VariantElementMappingBuilder()
    {
    }

    internal MappingDefinition Definition => _builder.Definition;

    /// <summary>
    /// Map an element property using Core's Data key and value converter options.
    /// </summary>
    public void MapData(string sourceName, Action<DataMappingOptions>? configure = null)
    {
        _builder.MapData(sourceName, configure);
    }
}
