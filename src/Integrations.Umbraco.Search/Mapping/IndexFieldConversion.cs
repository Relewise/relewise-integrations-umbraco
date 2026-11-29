using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Relewise.Client.DataTypes;
#if !UMBRACO_SEARCH_ADDON
using Umbraco.Cms.Core.Search.Indexing;
#endif
#if UMBRACO_SEARCH_ADDON
using Umbraco.Cms.Search.Core.Models.Indexing;
#endif

namespace Relewise.Integrations.Umbraco.Search.Mapping;

internal static class IndexFieldConversion
{
    public static async ValueTask<TValue> ConvertAsync<TValue>(IndexFieldMappingContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        if (typeof(TValue) == typeof(Multilingual))
        {
            var translated = new List<Multilingual.Value>();
            foreach (string culture in context.CulturesToPublish)
            {
                object[] values = Values(context, culture);
                if (values.Length == 0)
                    continue;

                if (values is not [string text])
                    throw Unsupported(context, "a single text value per culture");

                translated.Add(new Multilingual.Value(culture, text));
            }

            return (TValue)(object)new Multilingual(translated);
        }

        string selected = await context.DefaultCultureAsync();
        object[] raw = Values(context, selected);
        object? value = raw.Length == 1 ? raw[0] : null;
        if (value is TValue typed)
            return typed;

        if (raw.Length == 0 && default(TValue) == null)
            return default!;

        if (typeof(TValue) == typeof(List<int>) && raw.All(item => item is int))
            return (TValue)(object)raw.Cast<int>().ToList();

        throw Unsupported(context, typeof(TValue).Name);
    }

    public static DataValue? Data(IndexFieldMappingContext context, bool collection = false)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        bool localized = context.Fields.Any(field =>
            field.FieldName == context.SourceFieldName && field.Culture != null);
        if (!localized)
            return ToData(Values(context, culture: null), context, collection);

        var translations = new List<(string Culture, List<string> Values)>();
        foreach (string culture in context.CulturesToPublish)
        {
            object[] raw = Values(context, culture);
            if (raw.Length == 0)
                continue;

            if (raw.Any(value => value is not string))
                throw Unsupported(context, "localized text Data; use a converter for localized numeric Data");

            translations.Add((culture, raw.Cast<string>().ToList()));
        }

        if (translations.Count == 0)
            return null;

        if (!collection && translations.Any(value => value.Values.Count > 1))
            throw Unsupported(context, "a scalar Data value; set Collection to true for lists");

        if (!collection)
        {
            return new Multilingual(translations.Select(value =>
                new Multilingual.Value(value.Culture, value.Values[0])).ToList());
        }

        return new MultilingualCollection(translations.Select(value =>
            new MultilingualCollection.Value(value.Culture, value.Values)).ToArray());
    }

    private static object[] Values(IndexFieldMappingContext context, string? culture)
    {
        var result = new List<object>();
        var kinds = new HashSet<string>();
        foreach (IndexField field in context.Fields)
        {
            if (field.FieldName != context.SourceFieldName)
                continue;

            if (field.Segment != null)
                throw Unsupported(context, "unsegmented fields; use a converter to select segments");

            if (field.Culture != null && !string.Equals(field.Culture, culture, StringComparison.OrdinalIgnoreCase))
                continue;

            IndexValue value = field.Value;
            Add(value.TextsR1, "text");
            Add(value.TextsR2, "text");
            Add(value.TextsR3, "text");
            Add(value.Texts, "text");
            Add(value.Keywords, "text");
            Add(value.Integers, "integer");
            Add(value.Decimals, "decimal");
            Add(value.DateTimeOffsets?.Select(date => date.ToString("O", CultureInfo.InvariantCulture)), "date");
        }

        if (kinds.Count > 1)
            throw Unsupported(context, "one value type; use a converter for mixed field types");

        return result.Distinct().ToArray();

        void Add<T>(IEnumerable<T>? values, string kind)
        {
            if (values == null)
                return;

            foreach (T value in values)
            {
                kinds.Add(kind);
                result.Add(value!);
            }
        }
    }

    private static DataValue? ToData(object[] values, IndexFieldMappingContext context, bool collection)
    {
        if (values.Length == 0)
            return null;

        if (!collection && values.Length > 1)
            throw Unsupported(context, "a scalar Data value; set Collection to true for lists");

        if (values.All(value => value is string))
        {
            return !collection
                ? new DataValue((string)values[0])
                : new DataValue(values.Cast<string>().ToList());
        }

        if (values.All(value => value is int or decimal))
        {
            List<double> numbers = values
                .Select(value => Convert.ToDouble(value, CultureInfo.InvariantCulture))
                .ToList();
            return collection ? new DataValue(numbers) : new DataValue(numbers[0]);
        }

        throw Unsupported(context, "text or numeric Data");
    }

    private static InvalidOperationException Unsupported(IndexFieldMappingContext context, string expected)
    {
        return new InvalidOperationException(
            $"Prepared field '{context.SourceFieldName}' on '{context.PublishedContent.Key}' cannot map to " +
            $"'{context.Destination}' as {expected}. Configure a strongly typed index-field converter.");
    }
}
