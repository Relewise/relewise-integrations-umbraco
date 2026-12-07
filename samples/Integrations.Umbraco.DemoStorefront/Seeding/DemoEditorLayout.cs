using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Services.OperationStatus;
using static Relewise.Integrations.Umbraco.DemoStorefront.DemoConstants;

namespace Relewise.Integrations.Umbraco.DemoStorefront.Seeding;

internal static class DemoEditorLayout
{
    private static readonly Field Sku = new(PropertyAliases.Sku, "SKU", "The stable identifier used in Relewise.");
    private static readonly Field BrandId =
        new(PropertyAliases.BrandId, "Brand ID", "The brand identifier in Relewise.");
    private static readonly Field CategoryId =
        new(PropertyAliases.CategoryId, "Category ID", "The category identifier in Relewise.");
    private static readonly Field Color = new(PropertyAliases.Color, "Colour");
    private static readonly Field Capacity =
        new(PropertyAliases.Capacity, "Capacity", "Include the unit, for example 750 ml.");

    private static readonly Tab Page = new("page", "Page",
        new Field(PropertyAliases.Heading, "Page heading", "The title shown on the storefront."),
        new Field(PropertyAliases.BodyText, "Introduction", "A short description for this language."),
        new Field(PropertyAliases.HeroImage, "Image path", "Use a path such as /images/daypack.svg."));

    private static readonly Tab Story = new("story", "Story",
        new Field(PropertyAliases.ContentRows, "Story blocks", "Arrange text and nested sections in reading order."),
        new Field(PropertyAliases.PageGrid, "Page layout", "Arrange editorial blocks in a grid."));

    private static readonly Layout[] Layouts =
    [
        new(DocumentTypeAliases.Home, "Storefront home", "icon-home", "The welcome page for the shop.", Page),
        new(DocumentTypeAliases.Folder, "Folder", "icon-folder", "Organises related pages in the content tree.", Page),
        new(DocumentTypeAliases.Article, "Journal article", "icon-newspaper", "A journal story.", Page, Story),
        new(DocumentTypeAliases.LocalizedArticle, "Multilingual article", "icon-globe",
            "A story with translated blocks.", Page, Story, new Tab("editorial", "Editorial",
                new Field(PropertyAliases.Score, "Editorial score", "A number for this language used in search."))),
        new(DocumentTypeAliases.Guide, "Field guide", "icon-book", "Practical advice for a trip outdoors.", Page),
        new(DocumentTypeAliases.Brand, "Brand", "icon-tag", "A brand landing page.",
            Page, new Tab("catalogue", "Catalog", BrandId)),
        new(DocumentTypeAliases.ProductCategory, "Product category", "icon-folder", "A collection of products.",
            Page, new Tab("catalogue", "Catalog", CategoryId)),
        new(DocumentTypeAliases.Product, "Product", "icon-box", "A product with prices, availability and options.",
            Page,
            new Tab("catalogue", "Catalog",
                Sku, new Field(PropertyAliases.Brand, "Brand", "Select the brand that makes this product."),
                new Field(PropertyAliases.ExtraCategories, "Additional categories", "The parent is already included."),
                new Field(PropertyAliases.ProductType, "Product type"),
                new Field(PropertyAliases.Activities, "Activities", "Choose activities this product is suited to."),
                new Field(PropertyAliases.WeightGrams, "Weight (g)"), Capacity),
            new Tab("pricing", "Pricing and stock",
                new Field(PropertyAliases.ListPrice, "List prices", "Enter the regular price for each currency."),
                new Field(PropertyAliases.SalesPrice, "Selling prices",
                    "Enter the current price for each currency. A price below list price marks an offer."),
                new Field(PropertyAliases.Stock, "Stock quantity", "Number of units available.")),
            new Tab("variants", "Variant options",
                new Field("optionType", "Option type", "The attribute customers choose, such as colour or size."),
                new Field(PropertyAliases.SizeGuide, "Size guide"))),
        new(DocumentTypeAliases.ProductVariant, "Product variant", "icon-tag", "A choice for its parent product.",
            Page, new Tab("variant", "Variant details",
                Sku, new Field(PropertyAliases.OptionLabel, "Option label", "The choice shown in this language."),
                Color, new Field(PropertyAliases.Size, "Size"), Capacity))
    ];

    public static async Task ApplyAsync(IContentTypeService types)
    {
        foreach (Layout layout in Layouts)
        {
            IContentType type = types.Get(layout.Alias)!;
            type.Name = layout.Name;
            type.Icon = layout.Icon;
            type.Description = layout.Description;
            type.AllowedAsRoot = layout.Alias == DocumentTypeAliases.Home;

            for (var index = 0; index < layout.Tabs.Length; index++)
            {
                SetTab(type, layout.Tabs[index], index);
            }

            // Older installs put catalog fields on every page. Keep their values off the main editing tab.
            Field[] unused = [.. new[] { Sku, BrandId, CategoryId, Color }
                .Where(field => type.NoGroupPropertyTypes.Any(property => property.Alias == field.Alias))];
            SetTab(type, new Tab("additional", "Additional fields", unused), layout.Tabs.Length);

            if (type.IsDirty())
            {
                Attempt<ContentTypeOperationStatus> result =
                    await types.UpdateAsync(type, Constants.Security.SuperUserKey);
                if (!result.Success)
                {
                    throw new InvalidOperationException(
                        $"Could not configure the editor for '{layout.Alias}': {result.Result}.");
                }
            }
        }
    }

    private static void SetTab(IContentType type, Tab layout, int order)
    {
        for (var index = 0; index < layout.Fields.Length; index++)
        {
            Field field = layout.Fields[index];
            IPropertyType? property = type.PropertyTypes.FirstOrDefault(item => item.Alias == field.Alias);
            if (property == null)
                continue;

            PropertyGroup? tab = type.PropertyGroups.FirstOrDefault(group => group.Alias == layout.Alias);
            if (tab == null)
            {
                type.AddPropertyGroup(layout.Alias, layout.Name);
                tab = type.PropertyGroups.First(group => group.Alias == layout.Alias);
                tab.Type = PropertyGroupType.Tab;
                tab.SortOrder = order;
            }

            tab.Name = layout.Name;
            if (tab.PropertyTypes?.Contains(property) != true)
            {
                type.MovePropertyType(property.Alias, layout.Alias);
            }

            property.Name = field.Label;
            property.Description = field.Hint;
            property.SortOrder = index;
        }
    }

    private sealed record Layout(string Alias, string Name, string Icon, string Description, params Tab[] Tabs);

    private sealed record Tab(string Alias, string Name, params Field[] Fields);

    private sealed record Field(string Alias, string Label, string? Hint = null);
}
