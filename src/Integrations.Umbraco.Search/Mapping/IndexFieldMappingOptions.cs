using System;
using System.Threading.Tasks;

namespace Relewise.Integrations.Umbraco.Search.Mapping;

/// <summary>
/// Optional strongly typed conversion of prepared Umbraco Search values.
/// </summary>
/// <typeparam name="TValue">The destination value type.</typeparam>
public class IndexFieldMappingOptions<TValue>
{
    internal IndexFieldMappingOptions()
    {
    }

    internal Type? ConverterType { get; private set; }
    internal Func<IndexFieldMappingContext, ValueTask<TValue>>? Converter { get; private set; }

    /// <summary>
    /// Uses a converter resolved or created in the export scope, with operation-owned disposal when needed.
    /// </summary>
    public void UseConverter<TConverter>() where TConverter : class, IIndexFieldConverter<TValue>
    {
        if (Converter != null)
            throw new InvalidOperationException("A converter is already configured for this prepared field.");

        ConverterType = typeof(TConverter);
        Converter = ConvertAsync<TConverter>;
    }

    private static async ValueTask<TValue> ConvertAsync<TConverter>(IndexFieldMappingContext context)
        where TConverter : class, IIndexFieldConverter<TValue>
    {
        try
        {
            return await context.Resolve<TConverter>().ConvertAsync(context, context.CancellationToken);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            throw new InvalidOperationException(
                $"Cannot convert prepared field '{context.SourceFieldName}' on document " +
                $"'{context.PublishedContent.Key}' to '{context.Destination}' for cultures " +
                $"'{string.Join(", ", context.CulturesToPublish)}'.",
                error);
        }
    }
}
