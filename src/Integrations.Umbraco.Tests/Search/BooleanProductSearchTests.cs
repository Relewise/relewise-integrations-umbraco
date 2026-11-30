using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Newtonsoft.Json;
using Relewise.Client.DataTypes;
using Relewise.Client.DataTypes.Search.Facets.Enums;
using Relewise.Client.DataTypes.Search.Facets.Queries;
using Relewise.Client.DataTypes.Search.Facets.Result;
using Relewise.Client.Extensions;
using Relewise.Client.Requests.Search;
using Relewise.Client.Responses.Search;
using Relewise.Integrations.Umbraco.Search;
using Relewise.Integrations.Umbraco.Search.Searching;
#if !UMBRACO_SEARCH_ADDON
using Umbraco.Cms.Core.Search.Querying;
using Umbraco.Cms.Core.Search.Querying.Faceting;
using Umbraco.Cms.Core.Search.Querying.Filtering;
#endif
#if UMBRACO_SEARCH_ADDON
using Umbraco.Cms.Search.Core.Models.Searching;
using Umbraco.Cms.Search.Core.Models.Searching.Faceting;
using Umbraco.Cms.Search.Core.Models.Searching.Filtering;
#endif
#if !UMBRACO_SEARCH_ADDON
using UmbracoFacetResult = Umbraco.Cms.Core.Search.Querying.Faceting.FacetResult;
#endif
#if UMBRACO_SEARCH_ADDON
using UmbracoFacetResult = Umbraco.Cms.Search.Core.Models.Searching.Faceting.FacetResult;
#endif

namespace Relewise.Integrations.Umbraco.Tests.Search;

public class BooleanProductSearchTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BindingUsesNativeBooleanFiltersAndFacetsWithoutAProjectionAndRetainsMandatoryConstraints(
        bool omittedSelection)
    {
        var sent = new List<ProductSearchRequest>();
        var client = new Mock<Relewise.Client.Search.ISearcher>();

        client.Setup(value => value.SearchAsync(It.IsAny<ProductSearchRequest>(), It.IsAny<CancellationToken>()))
            .Callback<ProductSearchRequest, CancellationToken>((request, _) => sent.Add(request))
            .ReturnsAsync(
                new ProductSearchResponse
                {
                    Hits = 3,
                    Results = [],
                    Facets = new ProductFacetResult
                    {
                        Items =
                        [
                            new ProductDataBooleanValueFacetResult(
                                DataSelectionStrategy.Product,
                                "onSale_EUR",
                                omittedSelection ? null! : [],
                                null,
                                [
                                    new AvailableFacetValue<bool>(true, false, 3),
                                    new AvailableFacetValue<bool>(false, false, 7)
                                ])
                        ]
                    }
                });

        var factory = new Mock<IRelewiseClientFactory>();

        factory.Setup(value => value.GetClient<Relewise.Client.Search.ISearcher>(It.IsAny<string>()))
            .Returns(client.Object);

        var services = new ServiceCollection();

        services.AddSingleton(factory.Object);
        services.AddSingleton<IHttpContextAccessor, HttpContextAccessor>();
        services.AddScoped<IRelewiseUserLocator, Visitor>();
        services.AddSingleton<RelewiseUmbracoConfiguration.Configure>((options, _) =>
        {
            options.MapProduct("product");
            options.ConfigureSearch(search =>
            {
                search.AddProductProvider(
                    "products",
                    provider => provider.MapData<bool>("sale", field => field.DataKey = "onSale_EUR"));
            });
        });
        services.AddSingleton<RelewiseUmbracoConfiguration>();
        services.AddTransient<MappedEntitySearcher>();

        await using ServiceProvider root = services.BuildServiceProvider(
            new ServiceProviderOptions
            { ValidateScopes = true, ValidateOnBuild = true });
        SearchResult result = await root.GetRequiredService<MappedEntitySearcher>()
            .SearchAsync(
                "products",
                filters: [new KeywordFilter("sale", ["true"], false)],
                facets: [new KeywordFacet("sale")],
                culture: "en-US",
                take: 0);

        Assert.Single(sent);

        string main = JsonConvert.SerializeObject(sent[0].Filters);

        Assert.DoesNotContain("onSale_EUR", main);
        Assert.DoesNotContain("rwUmbracoField_sale", main);
        Assert.DoesNotContain("onSale_EUR", JsonConvert.SerializeObject(sent[0].Filters));
        var selected = Assert.IsType<ProductDataBooleanValueFacet>(
            Assert.Single(sent[0].Facets!.Items));
        Assert.Equal(new[] { true }, selected.Selected);
        Assert.All(
            sent,
            request =>
            {
                string json = JsonConvert.SerializeObject(request.Filters);

                Assert.DoesNotContain("rwUmbracoSite", json);
                Assert.Contains("rwUmbracoPublished", json);
                Assert.Contains("rwUmbracoSearchProtected", json);
            });

        UmbracoFacetResult facet = Assert.Single(result.Facets);

        Assert.Equal("sale", facet.FieldName);
        Assert.Equal(3, Assert.Single(facet.Values.OfType<KeywordFacetValue>(), value => value.Key == "true").Count);
        Assert.Equal(7, Assert.Single(facet.Values.OfType<KeywordFacetValue>(), value => value.Key == "false").Count);
    }

    [Theory]
    [InlineData("true", false)]
    [InlineData("false", false)]
    [InlineData("true", true)]
    public void BooleanValuesAndNegationAreTyped(
        string value,
        bool negate)
    {
        Client.Requests.Filters.Filter filter = CoreSearchTranslation.MapFilter(
            new KeywordFilter("sale", [value], negate),
            new SearchFieldDefinition(SearchFieldKind.Data, "onSale_EUR", typeof(bool)),
            false,
            null);
        string json = JsonConvert.SerializeObject(filter);

        Assert.Contains("onSale_EUR", json);
        Assert.Contains("\"Value\":" + value, json);
        Assert.DoesNotContain("rwUmbracoField_", json);

        if (negate)
        {
            Assert.True(Assert.IsType<Client.Requests.Filters.AndFilter>(filter).Negated);
        }
    }

    [Fact]
    public void InvalidBindingsAndValuesFailExplicitly()
    {
        var options = new ProductSearchProviderOptions();

        Assert.Throws<ArgumentException>(() => options.MapData<bool>(" "));
        Assert.Throws<ArgumentException>(() => options.MapData<bool>("sale", field => field.DataKey = " "));
        options.MapData<bool>("sale");
        Assert.Throws<InvalidOperationException>(() => options.MapData<bool>("sale"));
        Assert.Throws<ArgumentException>(() =>
            CoreSearchTranslation.MapFilter(
                new KeywordFilter("sale", ["yes"], false),
                options.Fields["sale"],
                false,
                null));
        Assert.Throws<NotSupportedException>(() =>
            CoreSearchTranslation.MapFilter(
                new DecimalRangeFilter("sale", [], false),
                options.Fields["sale"],
                false,
                null));
    }

    private sealed class Visitor : IRelewiseUserLocator
    {
        public Task<User> GetUser()
        {
            return Task.FromResult(User.Anonymous());
        }
    }
}
