using System.Globalization;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Relewise.Client.DataTypes;
using Relewise.Integrations.Umbraco.Mapping;
using Relewise.Integrations.Umbraco.Search;
using Relewise.Integrations.Umbraco.Search.Indexing;
using Relewise.Integrations.Umbraco.Search.Mapping;
using Umbraco.Cms.Core.Models.PublishedContent;
#if !UMBRACO_SEARCH_ADDON
using Umbraco.Cms.Core.Search.Indexing;
#endif
using Umbraco.Cms.Core.Services;
#if UMBRACO_SEARCH_ADDON
using Umbraco.Cms.Search.Core.Models.Indexing;
#endif

namespace Relewise.Integrations.Umbraco.Tests.Mapping;

public class PreparedFieldMappingTests
{
    [Fact]
    public void PreparedMappingsRequireSearchAtConfigurationTime()
    {
        Assert.Throws<InvalidOperationException>(() => MappingTestServices.Create(options =>
            options.MapContent("article", mapping => mapping.MapData("computed", field => field.FromIndexField()))));
    }

    [Fact]
    public async Task PreparedBuiltInMappingUsesContributedValuesWithoutReadingPublishedProperty()
    {
        await using ServiceProvider services = Services();
        await using MappingOperation operation = Operation(services,
            Field("heading", new IndexValue { Texts = ["Prepared heading"] }, "en-US"),
            Field("heading", new IndexValue { Texts = ["Forberedt titel"] }, "da-DK"));
        var mapping = new EntityMappingBuilder<Content>();
        mapping.Map(entity => entity.DisplayName, "heading", field => field.FromIndexField());
        var source = new Mock<IPublishedContent>(MockBehavior.Strict);
        source.SetupGet(value => value.Key).Returns(Guid.NewGuid());
        var entity = new Content("article");

        await Assert.Single(mapping.Definition.Properties).ApplyAsync(
            entity, source.Object, ["en-US", "da-DK"], operation);

        Assert.Equal(new[] { "Prepared heading", "Forberedt titel" }, entity.DisplayName!.Values!.Select(v => v.Text));
        source.Verify(value => value.GetProperty(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task MissingAndRemovedFieldsNeverFallBackToPublishedProperties()
    {
        await using ServiceProvider services = Services();
        await using MappingOperation operation = Operation(services);
        var source = Mock.Of<IPublishedContent>();
        var mapping = new EntityMappingBuilder<Content>();
        mapping.MapData("computed", field => field.FromIndexField());
        mapping.Map(entity => entity.DisplayName, "heading", field => field.FromIndexField());
        var entity = new Content("article");

        Assert.Null(await Assert.Single(mapping.Definition.DataMappings).PreparedConversion!.Invoke(
            source, ["en-US"], operation));
        await Assert.Single(mapping.Definition.Properties).ApplyAsync(entity, source, ["en-US"], operation);
        Assert.True(entity.DisplayName!.Values is null or { Count: 0 });
        Mock.Get(source).Verify(value => value.GetProperty(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task DefaultDataPreservesNumericTypeAndInvariantValueWithoutCultureCopies()
    {
        await using ServiceProvider services = Services();
        await using MappingOperation operation =
            Operation(services, Field("stock", new IndexValue { Integers = [20] }));
        var mapping = new EntityMappingBuilder<Content>();
        mapping.MapData("stock", options =>
        {
            options.DataKey = "inventory";
            options.FromIndexField();
        });
        DataMapping data = Assert.Single(mapping.Definition.DataMappings);

        DataValue? value = await data.PreparedConversion!.Invoke(
            Mock.Of<IPublishedContent>(), ["en-US", "da-DK"], operation);

        Assert.Equal("inventory", data.Options.DataKey);
        Assert.Equal(20d, value!.ValueAs<double>());
    }

    [Fact]
    public async Task LocalizedTextCollectionsExcludeUnpublishedCulturesAndRetainAllValues()
    {
        await using ServiceProvider services = Services();
        await using MappingOperation operation = Operation(services,
            Field("tags", new IndexValue { Keywords = ["camp", "trail"] }, "en-US"),
            Field("tags", new IndexValue { Keywords = ["private"] }, "fr-FR"));
        var mapping = new EntityMappingBuilder<Content>();
        mapping.MapData("tags", options =>
        {
            IndexDataMappingOptions indexField = options.FromIndexField();
            indexField.Collection = true;
        });
        DataValue? value = await Assert.Single(mapping.Definition.DataMappings).PreparedConversion!.Invoke(
            Mock.Of<IPublishedContent>(), ["en-US"], operation);

        var translated = value!.ValueAs<MultilingualCollection>();
        Assert.Single(translated!.Values!);
        Assert.DoesNotContain("private", JsonSerializer.Serialize(translated));
    }

    [Theory]
    [InlineData("segments")]
    [InlineData("mixed")]
    [InlineData("localizedNumber")]
    [InlineData("multiple")]
    public async Task AmbiguousPreparedValuesRequireAnExplicitConverter(string scenario)
    {
        IndexField field = scenario switch
        {
            "segments" => new IndexField("field", new IndexValue { Texts = ["vip"] }, "en-US", "vip"),
            "multiple" => Field("field", new IndexValue { Keywords = ["one", "two"] }),
            "mixed" => Field("field", new IndexValue { Texts = ["text"], Integers = [4] }),
            _ => Field("field", new IndexValue { Integers = [4] }, "en-US")
        };
        await using ServiceProvider services = Services();
        await using MappingOperation operation = Operation(services, field);
        var mapping = new EntityMappingBuilder<Content>();
        mapping.MapData("field", options => options.FromIndexField());

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await Assert.Single(mapping.Definition.DataMappings).PreparedConversion!.Invoke(
                Mock.Of<IPublishedContent>(), ["en-US"], operation));
    }

    [Fact]
    public async Task SurroundingFieldsRemainAvailableWithoutAffectingDefaultConversion()
    {
        await using ServiceProvider services = Services();
        await using MappingOperation operation = Operation(services,
            Field("stock", new IndexValue { Integers = [20] }),
            Field("currency", new IndexValue { Keywords = ["EUR"] }),
            Field("heading", new IndexValue { Texts = ["A heading"] }, "en-US"));
        var source = Mock.Of<IPublishedContent>();
        var context = await IndexFieldMappingContext.CreateAsync(
            source, "stock", "stock", ["en-US"], operation);

        Assert.Equal(3, context.Fields.Count);
        IndexField currency = Assert.Single(context.Fields, field => field.FieldName == "currency");
        Assert.Equal("EUR", Assert.Single(currency.Value.Keywords!));
        Assert.Equal(20d, IndexFieldConversion.Data(context)!.ValueAs<double>());
    }

    [Fact]
    public void SnapshotMaterializesLazyValuesBeforeTheFrameworkScopeEnds()
    {
        var values = new List<string> { "original" };
        var prepared = new PreparedIndexFields([Field("field", new IndexValue { Texts = values })]);
        values.Clear();

        Assert.Equal(new[] { "original" }, Assert.Single(prepared.ForCultures(["en-US"])).Value.Texts);
    }

    [Fact]
    public void PreparedMappingsShareDestinationGuardsWithPublishedMappings()
    {
        var mapping = new EntityMappingBuilder<Content>();
        mapping.Map(entity => entity.DisplayName, "heading");
        Assert.Throws<InvalidOperationException>(() => mapping.Map(
            entity => entity.DisplayName, "computed", field => field.FromIndexField()));
        mapping.MapData("body");
        Assert.Throws<InvalidOperationException>(() => mapping.MapData("body", field => field.FromIndexField()));
        Assert.Throws<ArgumentException>(() => mapping.Map(entity => entity.Id, "id", field => field.FromIndexField()));
        Assert.Throws<InvalidOperationException>(() => MappingTestServices.Create(options =>
        {
            options.ConfigureSearch();
            options.MapContent("article", content =>
                content.MapData("rwUmbracoPrivate", field => field.FromIndexField()));
        }));
    }

    [Fact]
    public async Task TypedConverterReceivesNativeFieldsScopeOwnerAndTokenAndIsDisposed()
    {
        var observed = new List<ProbeConverter>();
        await using ServiceProvider services = Services();
        using var cancellation = new CancellationTokenSource();
        var source = Mock.Of<IPublishedContent>();
        var mapping = new EntityMappingBuilder<Content>();
        mapping.Map(entity => entity.DisplayName, "computed",
            options =>
            {
                IndexFieldMappingOptions<Multilingual?> indexField = options.FromIndexField();
                indexField.UseConverter<ProbeConverter>();
            });
        var entity = new Content("article");
        await using (var operation = new MappingOperation(services, cancellation.Token))
        {
            operation.ResolveMappingInputAsync = _ => Task.FromResult<object?>(new PreparedIndexFields([]));
            var converter = operation.Resolve<ProbeConverter>();
            observed.Add(converter);
            await Assert.Single(mapping.Definition.Properties).ApplyAsync(entity, source, ["en-US"], operation);
            Assert.Same(source, converter.Context!.PublishedContent);
            Assert.Same(services, converter.Context.Services);
            Assert.Equal(cancellation.Token, converter.Token);
            Assert.Empty(converter.Context.Fields);
            Assert.False(converter.Disposed);
        }

        Assert.True(Assert.Single(observed).Disposed);
        Assert.Equal("converted", Assert.Single(entity.DisplayName!.Values!).Text);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ExplicitCollectionKeepsItsStoredTypeAsCardinalityChanges(int count)
    {
        await using ServiceProvider services = Services();
        await using MappingOperation operation = Operation(services,
            Field("numbers", new IndexValue { Integers = Enumerable.Range(1, count) }));
        var mapping = new EntityMappingBuilder<Content>();
        mapping.MapData("numbers", options =>
        {
            IndexDataMappingOptions indexField = options.FromIndexField();
            indexField.Collection = true;
        });

        DataValue? value = await Assert.Single(mapping.Definition.DataMappings).PreparedConversion!.Invoke(
            Mock.Of<IPublishedContent>(), ["en-US"], operation);

        Assert.Equal(count, value!.ValueAs<List<double>>()!.Count);
    }

    [Fact]
    public async Task DatesUseAnExplicitRoundTripTextRepresentation()
    {
        DateTimeOffset date = DateTimeOffset.Parse("2026-11-28T12:00:00+02:00", CultureInfo.InvariantCulture);
        await using ServiceProvider services = Services();
        await using MappingOperation operation = Operation(services,
            Field("date", new IndexValue { DateTimeOffsets = [date] }));
        var mapping = new EntityMappingBuilder<Content>();
        mapping.MapData("date", field => field.FromIndexField());

        DataValue? value = await Assert.Single(mapping.Definition.DataMappings).PreparedConversion!.Invoke(
            Mock.Of<IPublishedContent>(), ["en-US"], operation);

        Assert.Equal(date.ToString("O", CultureInfo.InvariantCulture), value!.ValueAs<string>());
    }

    [Fact]
    public async Task RegisteredConverterBelongsToItsScopeRatherThanTheMappingOperation()
    {
        await using ServiceProvider services = new ServiceCollection().AddScoped<ProbeConverter>()
            .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        var mapping = new EntityMappingBuilder<Content>();
        mapping.Map(entity => entity.DisplayName, "computed",
            options =>
            {
                IndexFieldMappingOptions<Multilingual?> indexField = options.FromIndexField();
                indexField.UseConverter<ProbeConverter>();
            });
        ProbeConverter converter;

        await using (AsyncServiceScope scope = services.CreateAsyncScope())
        {
            converter = scope.ServiceProvider.GetRequiredService<ProbeConverter>();
            await using (MappingOperation operation = Operation(scope.ServiceProvider))
            {
                await Assert.Single(mapping.Definition.Properties).ApplyAsync(
                    new Content("article"), Mock.Of<IPublishedContent>(), ["en-US"], operation);
            }

            Assert.False(converter.Disposed);
        }

        Assert.True(converter.Disposed);
    }

    [Fact]
    public async Task CancelledOperationDoesNotResolvePreparedValues()
    {
        await using ServiceProvider services = Services();
        await using var operation = new MappingOperation(services, new CancellationToken(canceled: true));
        operation.ResolveMappingInputAsync = _ => throw new InvalidOperationException("Must not execute");
        var mapping = new EntityMappingBuilder<Content>();
        mapping.MapData("field", options => options.FromIndexField());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await Assert.Single(mapping.Definition.DataMappings).PreparedConversion!.Invoke(
                Mock.Of<IPublishedContent>(), ["en-US"], operation));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BuiltInSourceAndPublishedConverterCannotBeCombined(bool preparedFirst)
    {
        var mapping = new EntityMappingBuilder<Content>();
        Assert.Throws<InvalidOperationException>(() => mapping.Map(entity => entity.DisplayName, "heading", options =>
        {
            if (preparedFirst)
            {
                options.FromIndexField();
                options.UseConverter<PublishedConverter>();
            }
            else
            {
                options.UseConverter<PublishedConverter>();
                options.FromIndexField();
            }
        }));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DataSourceAndPublishedConverterCannotBeCombined(bool preparedFirst)
    {
        var mapping = new EntityMappingBuilder<Content>();
        Assert.Throws<InvalidOperationException>(() => mapping.MapData("stock", options =>
        {
            if (preparedFirst)
            {
                options.FromIndexField();
                options.UseConverter<PublishedConverter>();
            }
            else
            {
                options.UseConverter<PublishedConverter>();
                options.FromIndexField();
            }
        }));
    }

    [Fact]
    public void SourceSelectionCannotBeRepeated()
    {
        var mapping = new EntityMappingBuilder<Content>();
        Assert.Throws<InvalidOperationException>(() => mapping.Map(entity => entity.DisplayName, "heading", options =>
        {
            options.FromIndexField();
            options.FromIndexField();
        }));
        Assert.Throws<InvalidOperationException>(() => mapping.MapData("stock", options =>
        {
            options.FromIndexField();
            options.FromIndexField();
        }));
    }

    [Fact]
    public async Task PreparedDataConverterSeesDestinationChangesAndSurroundingFields()
    {
        await using ServiceProvider services = Services();
        await using MappingOperation operation = Operation(services,
            Field("stock", new IndexValue { Integers = [20] }),
            Field("currency", new IndexValue { Keywords = ["EUR"] }));
        var mapping = new EntityMappingBuilder<Content>();
        mapping.MapData(sourceName: "stock", options =>
        {
            IndexDataMappingOptions indexField = options.FromIndexField();
            indexField.UseConverter<PreparedDataConverter>();
            options.DataKey = "inventory";
        });
        DataMapping data = Assert.Single(mapping.Definition.DataMappings);
        Assert.Equal(typeof(PreparedDataConverter), data.Options.ConverterType);

        DataValue? value = await data.PreparedConversion!.Invoke(
            Mock.Of<IPublishedContent>(), ["en-US"], operation);

        Assert.Equal("inventory:stock:2", value!.ValueAs<string>());
    }

    [Fact]
    public void CoreDoesNotReferenceUmbracoSearchOrItsPackage()
    {
        string?[] references = typeof(EntityMappingBuilder<>).Assembly.GetReferencedAssemblies()
            .Select(assembly => assembly.Name).ToArray();
        Assert.DoesNotContain(references, name => name != null &&
            (name.StartsWith("Umbraco.Cms.Search", StringComparison.Ordinal) ||
             name == "Relewise.Integrations.Umbraco.Search"));
    }

    [Fact]
    public void PreparedConverterContractRejectsWrongValueAndPublishedPropertyConverters()
    {
        MethodInfo registration = typeof(IndexFieldMappingOptions<Multilingual?>)
            .GetMethod(nameof(IndexFieldMappingOptions<Multilingual?>.UseConverter))!;

        Assert.Throws<ArgumentException>(() => registration.MakeGenericMethod(typeof(PreparedDataConverter)));
        Assert.Throws<ArgumentException>(() => registration.MakeGenericMethod(typeof(PublishedConverter)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConverterFailureIdentifiesTheDocumentSourceAndDestination(bool data)
    {
        await using ServiceProvider services = Services();
        await using MappingOperation operation = Operation(services);
        var source = Mock.Of<IPublishedContent>(content => content.Key == Guid.NewGuid());
        var mapping = new EntityMappingBuilder<Content>();
        if (data)
        {
            mapping.MapData("computed", options =>
            {
                options.DataKey = "summary";
                IndexDataMappingOptions indexField = options.FromIndexField();
                indexField.UseConverter<FailingConverter<DataValue?>>();
            });
        }
        else
        {
            mapping.Map(entity => entity.DisplayName, "computed", options =>
            {
                IndexFieldMappingOptions<Multilingual?> indexField = options.FromIndexField();
                indexField.UseConverter<FailingConverter<Multilingual?>>();
            });
        }

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            if (data)
            {
                await Assert.Single(mapping.Definition.DataMappings).PreparedConversion!(
                    source, ["en-US"], operation);
            }
            else
            {
                await Assert.Single(mapping.Definition.Properties).ApplyAsync(
                    new Content("article"), source, ["en-US"], operation);
            }
        });

        Assert.IsType<FormatException>(failure.InnerException);
        Assert.Contains(source.Key.ToString(), failure.Message);
        Assert.Contains("computed", failure.Message);
        Assert.Contains(data ? "summary" : "DisplayName", failure.Message);
        Assert.Contains("en-US", failure.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConverterCancellationIsNotWrappedAsMappingFailure(bool data)
    {
        await using ServiceProvider services = Services();
        await using MappingOperation operation = Operation(services);
        var mapping = new EntityMappingBuilder<Content>();
        if (data)
        {
            mapping.MapData("computed", options =>
            {
                IndexDataMappingOptions indexField = options.FromIndexField();
                indexField.UseConverter<CancellingConverter<DataValue?>>();
            });
        }
        else
        {
            mapping.Map(entity => entity.DisplayName, "computed", options =>
            {
                IndexFieldMappingOptions<Multilingual?> indexField = options.FromIndexField();
                indexField.UseConverter<CancellingConverter<Multilingual?>>();
            });
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            var source = Mock.Of<IPublishedContent>();
            if (data)
            {
                await Assert.Single(mapping.Definition.DataMappings).PreparedConversion!(
                    source, ["en-US"], operation);
            }
            else
            {
                await Assert.Single(mapping.Definition.Properties).ApplyAsync(
                    new Content("article"), source, ["en-US"], operation);
            }
        });
    }

    [Fact]
    public async Task LocalizedScalarDataKeepsOneTextPerLanguage()
    {
        await using ServiceProvider services = Services();
        await using MappingOperation operation = Operation(services,
            Field("summary", new IndexValue { Texts = ["Trail summary"] }, "en-US"),
            Field("summary", new IndexValue { Texts = ["Dansk resume"] }, "da-DK"));
        var mapping = new EntityMappingBuilder<Content>();
        mapping.MapData("summary", options => options.FromIndexField());

        DataValue? result = await Assert.Single(mapping.Definition.DataMappings).PreparedConversion!(
            Mock.Of<IPublishedContent>(), ["en-US", "da-DK"], operation);

        var translated = result!.ValueAs<Multilingual>();
        Assert.Equal(new[] { "Trail summary", "Dansk resume" }, translated!.Values!.Select(value => value.Text));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task SelectedActivitiesKeepAStringListEvenWithOneValue(int count)
    {
        string[] selected = [.. new[] { "Hiking", "Camping" }.Take(count)];
        await using ServiceProvider services = Services();
        await using MappingOperation operation = Operation(services,
            Field("activities", new IndexValue { Keywords = selected }));
        var mapping = new EntityMappingBuilder<Content>();
        mapping.MapData("activities", options =>
        {
            IndexDataMappingOptions indexField = options.FromIndexField();
            indexField.Collection = true;
        });

        DataValue? result = await Assert.Single(mapping.Definition.DataMappings).PreparedConversion!(
            Mock.Of<IPublishedContent>(), ["en-US", "da-DK"], operation);

        Assert.Equal(selected, result!.ValueAs<List<string>>());
    }

    private static ServiceProvider Services()
    {
        var languages = new Mock<ILanguageService>();
        languages.Setup(value => value.GetDefaultIsoCodeAsync()).ReturnsAsync("en-US");
        return new ServiceCollection().AddSingleton(languages.Object).BuildServiceProvider();
    }

    private static MappingOperation Operation(IServiceProvider services, params IndexField[] fields)
    {
        return new MappingOperation(services, CancellationToken.None)
        {
            ResolveMappingInputAsync = _ => Task.FromResult<object?>(new PreparedIndexFields(fields))
        };
    }

    private static IndexField Field(string name, IndexValue value, string? culture = null)
    {
        return new IndexField(name, value, culture, Segment: null);
    }

    private sealed class FailingConverter<TValue> : IIndexFieldConverter<TValue>
    {
        public async ValueTask<TValue> ConvertAsync(IndexFieldMappingContext context, CancellationToken token)
        {
            await Task.Yield();
            throw new FormatException("Invalid contributed value.");
        }
    }

    private sealed class CancellingConverter<TValue> : IIndexFieldConverter<TValue>
    {
        public ValueTask<TValue> ConvertAsync(IndexFieldMappingContext context, CancellationToken token)
        {
            return ValueTask.FromCanceled<TValue>(new CancellationToken(canceled: true));
        }
    }

    private sealed class PublishedConverter : IPropertyMappingConverter<Multilingual?>,
        IAsyncRelewisePropertyValueConverter
    {
        public ValueTask<Multilingual?> ConvertAsync(PropertyMappingContext context, CancellationToken token)
        {
            throw new InvalidOperationException("Configuration validation must not invoke converters.");
        }

        public bool CanHandle(RelewisePropertyConverterContext context) => true;

        public ValueTask ConvertAsync(RelewisePropertyConverterContext context, CancellationToken token)
        {
            throw new InvalidOperationException("Configuration validation must not invoke converters.");
        }
    }

    private sealed class PreparedDataConverter : IIndexFieldConverter<DataValue?>
    {
        public ValueTask<DataValue?> ConvertAsync(IndexFieldMappingContext context, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return ValueTask.FromResult<DataValue?>(
                new DataValue($"{context.Destination}:{context.SourceFieldName}:{context.Fields.Count}"));
        }
    }

    private sealed class ProbeConverter : IIndexFieldConverter<Multilingual?>, IAsyncDisposable
    {
        public IndexFieldMappingContext? Context { get; private set; }
        public CancellationToken Token { get; private set; }
        public bool Disposed { get; private set; }

        public async ValueTask<Multilingual?> ConvertAsync(IndexFieldMappingContext context, CancellationToken token)
        {
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            Context = context;
            Token = token;
            return new Multilingual(new Multilingual.Value("en-US", "converted"));
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
