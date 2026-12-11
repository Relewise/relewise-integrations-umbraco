using System;
using Relewise.Integrations.Umbraco.Commerce.Mapping;
using Relewise.Integrations.Umbraco.Mapping;

namespace Relewise.Integrations.Umbraco.Commerce;

/// <summary>
/// Maps Umbraco Commerce catalog data through Core's entity exporter.
/// </summary>
public static class CommerceMappingExtensions
{
    /// <summary>
    /// Supply catalog defaults for the Product and its mapped Variants.
    /// </summary>
    /// <param name="product">The Product mapping.</param>
    /// <param name="useLowestVariantPrice">Use each currency's lowest variant price for the Product listing.</param>
    public static void MapCommerceFields(this ProductMappingBuilder product, bool useLowestVariantPrice = false)
    {
        ArgumentNullException.ThrowIfNull(product);

        if (product.Definition.ApplyDefaults != null)
        {
            throw new InvalidOperationException("Commerce fields are already mapped.");
        }

        product.Definition.ApplyDefaults = (entity, definition, source, cultures, operation) =>
            operation.Resolve<CommerceCatalog>().ApplyAsync(
                entity, definition, source, cultures, useLowestVariantPrice, operation.CancellationToken);
    }

    /// <summary>
    /// Export the variants of a standard Umbraco Commerce Variants Editor property using their element keys.
    /// </summary>
    public static void VariantsFromProperty(this ProductMappingBuilder product, string alias)
    {
        ArgumentNullException.ThrowIfNull(product);
        ArgumentException.ThrowIfNullOrWhiteSpace(alias);

        if (product.Definition.Variant != null || product.Definition.VariantSource != null)
        {
            throw new InvalidOperationException("A Variant mapping is already configured.");
        }

        product.Definition.VariantSource = (source, cultures, operation) =>
            operation.Resolve<CommerceCatalog>()
                .ReadVariantsAsync(source, alias, cultures, operation.CancellationToken);
    }
}
