using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Relewise.Client.DataTypes;
using Relewise.Integrations.Umbraco.Mapping;
using Umbraco.Cms.Core.Models.PublishedContent;
using Umbraco.Commerce.Cms.Models;
using Umbraco.Commerce.Cms.PropertyEditors.VariantsEditor;
using Umbraco.Commerce.Cms.Services;
using Umbraco.Commerce.Core.Models;
using Umbraco.Commerce.Core.Services;
using Umbraco.Extensions;
using CommerceConstants = Umbraco.Commerce.Cms.Constants;
using ProductVariant = Relewise.Client.DataTypes.ProductVariant;

namespace Relewise.Integrations.Umbraco.Commerce.Mapping;

internal sealed class CommerceCatalog(
    IUmbracoStoreService stores,
    IProductService products,
    ICurrencyService currencies,
    IVariationContextAccessor variations)
{
    public async Task ApplyAsync(
        MappedEntity mapped,
        MappingDefinition definition,
        IPublishedContent source,
        string[] cultures,
        bool useLowestVariantPrice,
        CancellationToken token)
    {
        Guid store = await StoreIdAsync(source);
        List<(string Culture, IProductSnapshot Snapshot)> snapshots =
            await ReadAsync(store, source.Key, variant: null, cultures, token);

        MultiCurrency? prices = await PricesAsync(snapshots[0].Snapshot.Prices);

        if (mapped.Entity is Product product)
        {
            if (!definition.Properties.Any(mapping => mapping.DestinationProperty == nameof(Product.DisplayName)))
            {
                product.DisplayName = Names(snapshots);
            }

            if (!definition.Properties.Any(mapping => mapping.DestinationProperty == nameof(Product.SalesPrice)))
            {
                product.SalesPrice = useLowestVariantPrice ? LowestPrices(mapped, prices) : prices;
            }

            AddData(EntityMapper.Data(product), snapshots);
        }
        else if (mapped.Entity is ProductVariant variant)
        {
            if (!definition.Properties.Any(
                    mapping => mapping.DestinationProperty == nameof(ProductVariant.DisplayName)))
            {
                variant.DisplayName = Names(snapshots);
            }

            if (!definition.Properties.Any(mapping => mapping.DestinationProperty == nameof(ProductVariant.SalesPrice)))
            {
                variant.SalesPrice = prices;
            }

            AddData(EntityMapper.Data(variant), snapshots);
        }
    }

    public async Task<IReadOnlyList<ProductVariant>> ReadVariantsAsync(
        IPublishedContent source,
        string alias,
        string[] cultures,
        IReadOnlyList<DataMapping> mappings,
        MappingOperation operation)
    {
        IPublishedProperty property = source.GetProperty(alias)
            ?? throw new InvalidOperationException($"Variants property '{alias}' is missing on '{source.Key}'.");

        if (property.PropertyType.EditorAlias != CommerceConstants.PropertyEditors.Aliases.VariantsEditor)
        {
            throw new InvalidOperationException(
                $"Property '{alias}' on '{source.Key}' is not a Commerce Variants Editor.");
        }

        var editor =
            property.PropertyType.DataType.ConfigurationAs<VariantsEditorConfiguration>();
        if (editor?.VariantElementTypeKey is not { } elementType || elementType == Guid.Empty)
        {
            throw new InvalidOperationException(
                $"Variants Editor '{alias}' on '{source.Key}' has no Variant Element Type.");
        }

        Guid store = await StoreIdAsync(source);
        var publishedByKey = new Dictionary<Guid, Dictionary<string, IPublishedElement>>();

        foreach (string culture in cultures)
        {
            if (property.GetValue(culture) is not ProductVariantCollection collection || collection.StoreId != store)
            {
                throw new InvalidOperationException(
                    $"Cannot read Variants Editor '{alias}' on '{source.Key}' for '{culture}' in store '{store}'.");
            }

            foreach (ProductVariantItem item in collection)
            {
                if (!publishedByKey.TryGetValue(item.ContentKey, out Dictionary<string, IPublishedElement>? elements))
                {
                    elements = [];
                    publishedByKey.Add(item.ContentKey, elements);
                }

                if (item.ContentKey == Guid.Empty || !elements.TryAdd(culture, item.Content))
                {
                    throw new InvalidOperationException(
                        $"Product '{source.Key}' has an invalid or repeated variant key '{item.ContentKey}'.");
                }
            }
        }

        var variants = new List<ProductVariant>(publishedByKey.Count);
        foreach ((Guid key, Dictionary<string, IPublishedElement> elements) in publishedByKey)
        {
            string[] variantCultures = [.. elements.Keys];
            List<(string Culture, IProductSnapshot Snapshot)> snapshots =
                await ReadAsync(store, source.Key, key, variantCultures, operation.CancellationToken);
            var variant = new ProductVariant(key.ToString("D"))
            {
                DisplayName = Names(snapshots),
                SalesPrice = await PricesAsync(snapshots[0].Snapshot.Prices),
                Data = new Dictionary<string, DataValue?>()
            };

            Dictionary<string, DataValue?> data = EntityMapper.Data(variant);
            if (mappings.Count > 0)
            {
                await EntityMapper.MapDataAsync(
                    data,
                    mappings,
                    source,
                    variantCultures,
                    operation,
                    culture => elements[culture],
                    property.PropertyType.VariesByCulture());
            }

            AddData(data, snapshots);
            variants.Add(variant);
        }

        return variants;
    }

    private static MultiCurrency? LowestPrices(MappedEntity mapped, MultiCurrency? parentPrices)
    {
        Dictionary<string, Money> prices = mapped.Variants
            .SelectMany(variant => ((ProductVariant)variant.Entity).SalesPrice?.Values ?? [])
            .GroupBy(amount => amount.Currency.Value, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                group => group.Key,
                group => group.MinBy(amount => amount.Amount)!,
                StringComparer.OrdinalIgnoreCase);

        foreach (Money parentPrice in parentPrices?.Values ?? [])
        {
            prices.TryAdd(parentPrice.Currency.Value, parentPrice);
        }

        return prices.Count == 0 ? null : new MultiCurrency(prices.Values.ToList());
    }

    private async Task<Guid> StoreIdAsync(IPublishedContent source)
    {
        StoreReadOnly? store = await stores.FindStoreByNodeIdAsync(source.Key);

        return store?.Id ?? throw new InvalidOperationException($"No Commerce store found for '{source.Key}'.");
    }

    private async Task<List<(string Culture, IProductSnapshot Snapshot)>> ReadAsync(
        Guid store,
        Guid product,
        Guid? variant,
        IReadOnlyList<string> cultures,
        CancellationToken token)
    {
        var snapshots = new List<(string, IProductSnapshot)>(cultures.Count);

        VariationContext? previous = variations.VariationContext;

        try
        {
            foreach (string culture in cultures)
            {
                // Commerce falls back to the ambient node name when productName is empty.
                variations.VariationContext = new VariationContext(culture);
                IProductSnapshot? snapshot = variant is { } key
                    ? await products.GetProductAsync(store, product.ToString("D"), key.ToString("D"), culture, token)
                    : await products.GetProductAsync(store, product.ToString("D"), culture, token);

                snapshots.Add((culture, snapshot ?? throw new InvalidOperationException(
                    $"Cannot read Commerce snapshot '{product}/{variant}' for '{culture}' in store '{store}'.")));
            }
        }
        finally
        {
            variations.VariationContext = previous;
        }

        return snapshots;
    }

    private async Task<MultiCurrency?> PricesAsync(IEnumerable<ProductPrice> prices)
    {
        Dictionary<Guid, decimal> amounts = prices.ToDictionary(price => price.CurrencyId, price => price.Value);
        if (amounts.Count == 0)
        {
            return null;
        }

        IEnumerable<CurrencyReadOnly> found = await currencies.GetCurrenciesAsync([.. amounts.Keys]);
        List<Money> values = [.. found.Select(currency => new Money(currency.Code, amounts[currency.Id]))];

        return values.Count == 0 ? null : new MultiCurrency(values);
    }

    private static Multilingual Names(List<(string Culture, IProductSnapshot Snapshot)> snapshots)
    {
        return new Multilingual(
            snapshots.Select(value => new Multilingual.Value(value.Culture, value.Snapshot.Name)).ToList());
    }

    private static void AddData(
        Dictionary<string, DataValue?> data,
        List<(string Culture, IProductSnapshot Snapshot)> snapshots)
    {
        IProductSnapshot snapshot = snapshots[0].Snapshot;
        data.TryAdd("sku", snapshot.Sku);
        data.TryAdd("isGiftCard", snapshot.IsGiftCard);

        List<Multilingual.Value> images = [];
        foreach ((string culture, IProductSnapshot localized) in snapshots)
        {
            string? image = (localized as ProductSnapshotBase)?.ImageUrl;
            if (!string.IsNullOrWhiteSpace(image))
            {
                images.Add(new Multilingual.Value(culture, image));
            }
        }

        if (images.Count > 0)
        {
            data.TryAdd("image", new Multilingual(images));
        }

        foreach (AttributeCombination attribute in snapshot.Attributes ?? [])
        {
            data.TryAdd(attribute.Name.Alias, attribute.Value.Alias);
        }
    }
}
