using Microsoft.Extensions.DependencyInjection;
using Moq;
using Relewise.Integrations.Umbraco.DemoStorefront.Seeding;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Services;
using static Relewise.Integrations.Umbraco.DemoStorefront.DemoConstants;

namespace Relewise.Integrations.Umbraco.DemoStorefront.Tests;

public class DemoProductActivitiesTests
{
    [Fact]
    public async Task ExistingPropertyDoesNotLoadOrRepublishContentWithClearedSelections()
    {
        var product = new Mock<IContentType>();
        product.SetupGet(type => type.PropertyTypes).Returns([
            Mock.Of<IPropertyType>(property => property.Alias == PropertyAliases.Activities)
        ]);
        var types = new Mock<IContentTypeService>();
        types.Setup(service => service.Get(DocumentTypeAliases.Product)).Returns(product.Object);
        using ServiceProvider services = new ServiceCollection().AddSingleton(types.Object).BuildServiceProvider();

        // No editing/data-type services are registered: existing choices, including null, must be left alone.
        await DemoProductActivities.EnsureAsync(services);
    }

    [Theory]
    [InlineData("U19-SMOKE-SHELTER", "Camping", null)]
    [InlineData("U19-SMOKE-FLASK", "Hiking", "Camping")]
    [InlineData("U19-SMOKE-PACK", "Hiking", "Travel")]
    public void DefaultsUseTheSeededCategoryEvenForProductsUnderTheEquipmentRoot(
        string sku,
        string first,
        string? second)
    {
        string[] activities = DemoProductActivities.ForCategory(DemoCatalogue.CategoryForSku(sku)!);
        string[] expected = second == null ? [first] : [first, second];
        Assert.Equal(expected, activities);
    }

    [Fact]
    public void AUserProductWithADemoLikeSkuIsNotPartOfTheSeedCatalogue()
    {
        Assert.Null(DemoCatalogue.CategoryForSku("FIELDWORK-USER-CREATED"));
    }
}
