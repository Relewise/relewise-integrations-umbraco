using Relewise.Client.DataTypes;
using Relewise.Integrations.Umbraco.Search.Mapping;

namespace Relewise.Integrations.Umbraco.DemoStorefront.Integration.Converters;

// This contract consumes prepared search fields; PriceConverter and media/block converters still read properties.
internal sealed class PreparedHeadingConverter : IIndexFieldConverter<Multilingual?>
{
    public ValueTask<Multilingual?> ConvertAsync(IndexFieldMappingContext context, CancellationToken token)
    {
        var values = new List<Multilingual.Value>();
        foreach (string culture in context.CulturesToPublish)
        {
            token.ThrowIfCancellationRequested();
            string[] texts = context.Fields.Where(field =>
                    field.FieldName == context.SourceFieldName && field.Segment == null &&
                    (field.Culture == null || field.Culture.Equals(culture, StringComparison.OrdinalIgnoreCase)))
                .SelectMany(field => field.Value.Texts ?? [])
                .Select(text => text.Trim())
                .Where(text => text.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            if (texts.Length > 0)
                values.Add(new Multilingual.Value(culture, string.Join(" ", texts)));
        }

        return ValueTask.FromResult<Multilingual?>(new Multilingual(values));
    }
}
