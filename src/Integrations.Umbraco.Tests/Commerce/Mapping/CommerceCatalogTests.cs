#if UMBRACO17
using Examine;
#endif
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Relewise.Client.DataTypes;
using Relewise.Integrations.Umbraco.Commerce;
using Relewise.Integrations.Umbraco.Infrastructure.Extensions;
using Relewise.Integrations.Umbraco.Mapping;
using Relewise.Integrations.Umbraco.PropertyValueConverters;
using Umbraco.Cms.Core.Models.PublishedContent;
#if UMBRACO17
using Umbraco.Cms.Core.PublishedCache;
#endif
using Umbraco.Cms.Core.Routing;
#if UMBRACO17
using Umbraco.Cms.Core.Services;
#endif
using Umbraco.Cms.Core.Services.Navigation;
#if UMBRACO17
using Umbraco.Cms.Core.Web;
#endif
using Umbraco.Commerce.Cms.Models;
using Umbraco.Commerce.Cms.PropertyEditors.VariantsEditor;
using Umbraco.Commerce.Cms.Services;
using Umbraco.Commerce.Core.Models;
using Umbraco.Commerce.Core.Services;
using CommerceConstants = Umbraco.Commerce.Cms.Constants;
using ContentVariation = Umbraco.Cms.Core.Models.ContentVariation;
using ProductVariant = Relewise.Client.DataTypes.ProductVariant;

namespace Relewise.Integrations.Umbraco.Tests.Commerce.Mapping;

public class CommerceCatalogTests
{
    private static readonly string[] Cultures = ["en-GB", "da-DK"];
    private readonly Guid _store = Guid.NewGuid();
    private readonly Guid _gbp = Guid.NewGuid();
    private readonly Guid _dkk = Guid.NewGuid();
    private readonly Mock<IProductService> _products = new();

    [Fact]
    public async Task MapsNodeTitlesUsingTheSnapshotCultureAndRestoresThePreviousContext()
    {
        IPublishedContent tea = Node("tea");
        await using ServiceProvider services =
            Services(options => options.MapProduct("tea", product => product.MapCommerceFields()));
        var variations = services.GetRequiredService<IVariationContextAccessor>();
        var previous = new VariationContext("fr-FR");
        variations.VariationContext = previous;

        _products.Setup(service => service.GetProductAsync(
                _store, tea.Key.ToString("D"), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new ProductSnapshot
            {
                Name = variations.VariationContext?.Culture switch
                {
                    "en-GB" => "Breakfast Tea Set",
                    "da-DK" => "Morgenmadstesæt",
                    _ => string.Empty
                },
                Prices = [],
                Attributes = []
            });

        ProductUpdate update = await MapAsync(services, tea);

        Assert.Equal(["Breakfast Tea Set", "Morgenmadstesæt"],
            update.Product!.DisplayName!.Values!.Select(name => name.Text));
        Assert.Same(previous, variations.VariationContext);
    }

    [Theory]
    [InlineData(false, 20, 180)]
    [InlineData(true, 18, 192)]
    public async Task MapsSnapshotsAndAllowsTheLastEditorVariantToBeRemoved(
        bool lowestVariantPrice,
        int expectedGbp,
        int expectedDkk)
    {
        var variant = Guid.NewGuid();
        Mock<IPublishedProperty> property = Editor();
        property.Setup(value => value.GetValue(It.IsAny<string>(), segment: null)).Returns(Collection(variant));
        IPublishedContent cup = Node("cup", property.Object);
        IPublishedContent tea = Node("tea");
        Snapshots(cup.Key, variant: null, 20m, 180m);
        Snapshots(tea.Key, variant: null, 15m, 100m);
        Snapshots(cup.Key, variant, 18m, 192m);

        await using ServiceProvider services = Services(options =>
        {
            options.MapProduct("tea", product => product.MapCommerceFields());
            options.MapProduct("cup", product =>
            {
                product.MapCommerceFields(useLowestVariantPrice: lowestVariantPrice);
                product.VariantsFromProperty("variants");
            });
        });

        ProductUpdate cups = await MapAsync(services, cup);
        var product = Assert.IsType<Product>(cups.Product);
        Assert.Equal(["en-GB product", "da-DK product"], product.DisplayName!.Values!.Select(name => name.Text));
        Assert.Equal(expectedGbp, product.SalesPrice!["GBP"]);
        Assert.Equal(expectedDkk, product.SalesPrice["DKK"]);
        Assert.True(cups.ReplaceExistingVariants);
        ProductVariant mapped = Assert.Single(cups.Variants!);
        Assert.Equal(variant.ToString("D"), mapped.Id);
        Assert.Equal(18m, mapped.SalesPrice!["GBP"]);
        Assert.Equal(192m, mapped.SalesPrice["DKK"]);
        Assert.Equal(15m, (await MapAsync(services, tea)).Product!.SalesPrice!["GBP"]);

        property.Setup(value => value.GetValue(It.IsAny<string>(), segment: null))
            .Returns(ProductVariantCollection.Empty(_store));
        ProductUpdate empty = await MapAsync(services, cup);
        Assert.True(empty.ReplaceExistingVariants);
        Assert.Empty(empty.Variants!);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MapsEditorElementDataWithCoreConvertersBeforeCommerceDefaults(bool localizedEditor)
    {
        var key = Guid.NewGuid();
        Mock<IPublishedProperty> editor = Editor();
        editor.SetupGet(value => value.PropertyType.Variations)
            .Returns(localizedEditor ? ContentVariation.Culture : ContentVariation.Nothing);

        foreach (string culture in Cultures)
        {
            var material = new Mock<IPublishedProperty>();
            material.SetupGet(value => value.Alias).Returns("material");
            material.SetupGet(value => value.PropertyType.EditorAlias).Returns("Umbraco.TextBox");
            material.SetupGet(value => value.PropertyType.Variations)
                .Returns(localizedEditor ? ContentVariation.Nothing : ContentVariation.Culture);
            material.Setup(value => value.GetValue(localizedEditor ? null : culture, segment: null))
                .Returns(culture == "en-GB" ? "Clay" : "Ler");
            var element = new Mock<IPublishedElement>();
            element.Setup(value => value.GetProperty("material")).Returns(material.Object);
            var item = new ProductVariantItem(key, element.Object, new ProductVariantConfig());
            editor.Setup(value => value.GetValue(culture, segment: null))
                .Returns(new ProductVariantCollection(_store, [item]));
        }

        IPublishedContent cup = Node("cup", editor.Object);
        Snapshots(cup.Key, key, 18m, 192m);
        await using ServiceProvider services = Services(options => options.MapProduct("cup", product =>
            product.VariantsFromProperty("variants", variant =>
            {
                variant.MapData("material", field => field.DataKey = "Material");
                variant.MapData("material", field =>
                {
                    field.DataKey = "sku";
                    field.UseConverter<VariantSkuConverter>();
                });
            })));

        ProductVariant mapped = Assert.Single((await MapAsync(services, cup)).Variants!);
        Assert.Equal(["Clay", "Ler"], mapped.Data!["Material"]!.ValueAs<Multilingual>().Values!.Select(v => v.Text));
        Assert.Equal(["cup-Clay", "cup-Ler"], mapped.Data["sku"]!.ValueAs<Multilingual>().Values!.Select(v => v.Text));
        Assert.Equal("m", mapped.Data["size"]!.Value);
        Assert.Equal(18m, mapped.SalesPrice!["GBP"]);
    }

    [Fact]
    public async Task MissingElementPropertyFailsTheExport()
    {
        var key = Guid.NewGuid();
        Mock<IPublishedProperty> editor = Editor();
        editor.Setup(value => value.GetValue(It.IsAny<string>(), segment: null)).Returns(Collection(key));
        IPublishedContent cup = Node("cup", editor.Object);
        Snapshots(cup.Key, key, 18m, 192m);
        await using ServiceProvider services = Services(options => options.MapProduct("cup", product =>
            product.VariantsFromProperty("variants", variant => variant.MapData("material"))));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => MapAsync(services, cup));
        Assert.Contains("material", error.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExplicitFieldsAndCustomMapperWinOverCommerceDefaults(bool explicitFirst)
    {
        IPublishedContent source = Node("cup");
        Snapshots(source.Key, variant: null, 20m, 180m);

        await using ServiceProvider services = Services(options => options.MapProduct("cup", product =>
        {
            if (explicitFirst)
            {
                product.MapData("sku");
            }

            product.MapCommerceFields();
            if (!explicitFirst)
            {
                product.MapData("sku");
            }

            product.UseMapper<CustomMapper>();
        }));

        Product product = (await MapAsync(services, source)).Product!;
        Assert.Equal("editorial sku", product.Data!["sku"]!.Value);
        Assert.Equal(99m, product.SalesPrice!["GBP"]);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("invalid editor")]
    [InlineData("invalid configuration")]
    [InlineData("conversion failed")]
    [InlineData("duplicate")]
    public async Task InvalidReadsFailInsteadOfRemovingVariants(string failure)
    {
        var variant = Guid.NewGuid();
        Mock<IPublishedProperty> property = Editor(
            compatible: failure != "invalid editor",
            configured: failure != "invalid configuration");
        ProductVariantCollection duplicates = Collection(variant, variant);
        property.Setup<object?>(value => value.GetValue(It.IsAny<string>(), segment: null))
            .Returns(failure == "conversion failed" ? null : duplicates);
        IPublishedContent source = Node("cup", failure == "missing" ? null : property.Object);
        await using ServiceProvider services =
            Services(options => options.MapProduct("cup", product => product.VariantsFromProperty("variants")));

        await Assert.ThrowsAsync<InvalidOperationException>(() => MapAsync(services, source));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RejectsBothVariantSources(bool childFirst)
    {
        var options = new RelewiseUmbracoOptionsBuilder();

        Assert.Throws<InvalidOperationException>(() => options.MapProduct("cup", product =>
        {
            if (childFirst)
            {
                product.VariantsFromChildren("size");
                product.VariantsFromProperty("variants");
            }
            else
            {
                product.VariantsFromProperty("variants");
                product.VariantsFromChildren("size");
            }
        }));
    }

    private ServiceProvider Services(Action<RelewiseUmbracoOptionsBuilder> configure)
    {
        var state = CommerceTestEntities.Create<StoreState>(arguments: [_store, false]);
        var store = CommerceTestEntities.Create<StoreReadOnly>(state);
        var currency = new Mock<ICurrencyService>();
        CurrencyReadOnly gbp = CommerceTestEntities.Currency(_gbp, _store, "GBP");
        CurrencyReadOnly dkk = CommerceTestEntities.Currency(_dkk, _store, "DKK");
        currency.Setup(service => service.GetCurrenciesAsync(It.IsAny<Guid[]>()))
            .ReturnsAsync((Guid[] ids) => new[] { gbp, dkk }.Where(value => ids.Contains(value.Id)));
        var stores = new Mock<IUmbracoStoreService>();
        stores.Setup(service => service.FindStoreByNodeIdAsync(It.IsAny<Guid>())).ReturnsAsync(store);
        var services = new ServiceCollection();
        services.AddSingleton(stores.Object);
        services.AddSingleton(currency.Object);
        services.AddSingleton(_products.Object);
#if UMBRACO17
        // Umbraco 17 resolves these eagerly when FriendlyPublishedContentExtensions initializes.
        services.AddOptions();
        services.AddSingleton(Mock.Of<IDomainCache>());
        services.AddSingleton(Mock.Of<IPublishedContentCache>());
        services.AddSingleton(Mock.Of<IMediaNavigationQueryService>());
        services.AddSingleton(Mock.Of<IPublishedModelFactory>());
        services.AddSingleton(Mock.Of<IUserService>());
        services.AddSingleton(Mock.Of<IUmbracoContextAccessor>());
        services.AddSingleton(Mock.Of<ISiteDomainMapper>());
        services.AddSingleton(Mock.Of<IExamineManager>());
        services.AddSingleton(Mock.Of<IFileService>());
        services.AddSingleton(Mock.Of<IContentTypeService>());
        services.AddSingleton(Mock.Of<IPublishedValueFallback>());
        services.AddSingleton(Mock.Of<IMediaTypeService>());
        services.AddSingleton(Mock.Of<IMemberTypeService>());
#endif
        services.AddSingleton(new Mock<IVariationContextAccessor>().SetupAllProperties().Object);
        var urls = new Mock<IPublishedUrlProvider>();
        urls.Setup(provider => provider.GetUrl(
                It.IsAny<IPublishedContent>(), UrlMode.Absolute, It.IsAny<string>(), It.IsAny<Uri>()))
            .Returns("https://example.test/product");
        services.AddSingleton(urls.Object);
        services.AddSingleton(Mock.Of<IDocumentNavigationQueryService>());
        services.AddSingleton(Mock.Of<IPublishedContentStatusFilteringService>());
#pragma warning disable CS0618 // The built-in text converter is registered through the compatibility interface.
        services.AddSingleton<IRelewisePropertyValueConverter, TextFieldPropertyValueConverter>();
#pragma warning restore CS0618
        services.AddSingleton<RelewiseUmbracoConfiguration.Configure>((builder, _) => configure(builder));
        services.AddSingleton<RelewiseUmbracoConfiguration>();

        return services.BuildServiceProvider();
    }

    private void Snapshots(Guid product, Guid? variant, decimal gbp, decimal dkk)
    {
        foreach (string culture in Cultures)
        {
            var snapshot = new ProductSnapshot
            {
                Sku = "commerce sku",
                Name = $"{culture} product",
                Prices = [new ProductPrice(gbp, _gbp), new ProductPrice(dkk, _dkk)],
                Attributes = [new AttributeCombination(new AttributeName("size", "Size"), new AttributeValue("m", "M"))]
            };

            if (variant is { } key)
            {
                _products.Setup(service => service.GetProductAsync(
                        _store, product.ToString("D"), key.ToString("D"), culture, It.IsAny<CancellationToken>()))
                    .ReturnsAsync(snapshot);
            }
            else
            {
                _products.Setup(service => service.GetProductAsync(
                        _store, product.ToString("D"), culture, It.IsAny<CancellationToken>()))
                    .ReturnsAsync(snapshot);
            }
        }
    }

    private Mock<IPublishedProperty> Editor(bool compatible = true, bool configured = true)
    {
        string alias = compatible ? CommerceConstants.PropertyEditors.Aliases.VariantsEditor : "Umbraco.TextBox";
        var configuration = new VariantsEditorConfiguration
        {
            VariantElementTypeKey = configured ? Guid.NewGuid() : null
        };
        var dataType = new PublishedDataType(1, alias, "variants", new Lazy<object?>(() => configuration));
        var property = new Mock<IPublishedProperty>();
        property.SetupGet(value => value.PropertyType.DataType).Returns(dataType);
        property.SetupGet(value => value.PropertyType.EditorAlias).Returns(alias);

        return property;
    }

    private ProductVariantCollection Collection(params Guid[] keys)
    {
        return new ProductVariantCollection(_store, keys.Select(key =>
            new ProductVariantItem(key, Mock.Of<IPublishedElement>(), new ProductVariantConfig())).ToList());
    }

    private static IPublishedContent Node(string alias, IPublishedProperty? editor = null)
    {
        var node = new Mock<IPublishedContent>();
        var sku = new Mock<IPublishedProperty>();
        sku.SetupGet(value => value.Alias).Returns("sku");
        sku.SetupGet(value => value.PropertyType.EditorAlias).Returns("Umbraco.TextBox");
        sku.Setup(value => value.GetValue(It.IsAny<string>(), segment: null)).Returns("editorial sku");
        node.SetupGet(value => value.Key).Returns(Guid.NewGuid());
        node.SetupGet(value => value.CreateDate).Returns(DateTime.UnixEpoch);
        node.SetupGet(value => value.ItemType).Returns(PublishedItemType.Content);
        node.SetupGet(value => value.Cultures).Returns(Cultures.ToDictionary(
            culture => culture,
            culture => new PublishedCultureInfo(culture, culture, culture, DateTime.UnixEpoch)));
        node.SetupGet(value => value.ContentType.Alias).Returns(alias);
        node.SetupGet(value => value.ContentType.ItemType).Returns(PublishedItemType.Content);
        node.Setup(value => value.GetProperty("variants")).Returns(editor);
        node.Setup(value => value.GetProperty("sku")).Returns(sku.Object);
        node.SetupGet(value => value.Path).Returns("-1,42");

        return node.Object;
    }

    private static async Task<ProductUpdate> MapAsync(IServiceProvider services, IPublishedContent source)
    {
        var configuration = services.GetRequiredService<RelewiseUmbracoConfiguration>();
        await using var operation = new MappingOperation(services, CancellationToken.None);

        IServiceProvider previous = StaticServiceProvider.Instance;
        try
        {
            StaticServiceProvider.Instance = services;
            MappedEntity mapped = await new EntityMapper(configuration).MapAsync(
                source,
                configuration.Mappings[source.ContentType.Alias],
                operation,
                version: 123,
                publishedCultures: Cultures);

            return Assert.IsType<ProductUpdate>(mapped.Update());
        }
        finally
        {
            StaticServiceProvider.Instance = previous;
        }
    }

    private sealed class CustomMapper : IEntityMapper<Product>
    {
        public Task MapAsync(EntityMappingContext<Product> context, CancellationToken token)
        {
            context.Entity.SalesPrice = new MultiCurrency("GBP", 99m);
            return Task.CompletedTask;
        }
    }

    private sealed class VariantSkuConverter : IAsyncRelewisePropertyValueConverter
    {
        public bool CanHandle(RelewisePropertyConverterContext context)
        {
            return context.SourceElement?.GetProperty("material") == context.Property;
        }

        public ValueTask ConvertAsync(RelewisePropertyConverterContext context, CancellationToken token)
        {
            string alias = context.PublishedContent!.ContentType.Alias;
            context.Add(context.Property.Alias, $"{alias}-{context.Property.GetValue<string>(context.Culture)}");
            return default;
        }
    }
}
