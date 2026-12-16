using Relewise.Client.DataTypes;
using Umbraco.Commerce.Core.Models;

namespace Relewise.Integrations.Umbraco.Commerce;

/// <summary>
/// Resolves canonical Relewise IDs for a Commerce line. Use this same service for basket recommendation seeds.
/// </summary>
public interface IRelewiseOrderLineIdResolver
{
    /// <summary>
    /// Resolve the Product and optional Variant ID represented by the line.
    /// </summary>
    ProductAndVariantId Resolve(OrderLineReadOnly line);
}
