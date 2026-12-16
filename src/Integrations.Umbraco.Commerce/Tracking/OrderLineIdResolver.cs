using System;
using Relewise.Client.DataTypes;
using Relewise.Integrations.Umbraco.Mapping;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Services;
using Umbraco.Commerce.Core.Models;
using ProductVariant = Relewise.Client.DataTypes.ProductVariant;

namespace Relewise.Integrations.Umbraco.Commerce.Tracking;

internal sealed class OrderLineIdResolver(
    IContentService content,
    RelewiseUmbracoConfiguration configuration) : IRelewiseOrderLineIdResolver
{
    public ProductAndVariantId Resolve(OrderLineReadOnly line)
    {
        ArgumentNullException.ThrowIfNull(line);

        string productId = line.ProductReference;
        string? variantId = string.IsNullOrWhiteSpace(line.ProductVariantReference)
            ? null
            : line.ProductVariantReference;

        if (FindContent(productId) is not { } source ||
            !configuration.Mappings.TryGetMapping(source.ContentType.Alias, out MappingDefinition? mapping))
        {
            return new ProductAndVariantId(productId, variantId);
        }

        if (mapping.EntityType == typeof(ProductVariant) && content.GetById(source.ParentId) is { } parent &&
            configuration.Mappings.TryGetMapping(parent.ContentType.Alias, out MappingDefinition? parentMapping) &&
            ReferenceEquals(parentMapping.Variant, mapping))
        {
            return new ProductAndVariantId(configuration.GetContentId(parent), configuration.GetContentId(source));
        }

        if (mapping.EntityType == typeof(Product))
        {
            productId = configuration.GetContentId(source);

            if (mapping.VariantSource != null && Guid.TryParse(variantId, out Guid elementKey))
            {
                variantId = elementKey.ToString("D");
            }
            else if (mapping.Variant != null && FindContent(variantId) is { } child && child.ParentId == source.Id &&
                     child.ContentType.Alias.Equals(
                         mapping.Variant.DocumentTypeAlias, StringComparison.OrdinalIgnoreCase))
            {
                variantId = configuration.GetContentId(child);
            }
        }

        return new ProductAndVariantId(productId, variantId);
    }

    private IContent? FindContent(string? reference)
    {
        return Guid.TryParse(reference, out Guid key) ? content.GetById(key) : null;
    }
}
