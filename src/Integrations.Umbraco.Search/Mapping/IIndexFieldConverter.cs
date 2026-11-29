using System.Threading;
using System.Threading.Tasks;

namespace Relewise.Integrations.Umbraco.Search.Mapping;

/// <summary>
/// Converts prepared Umbraco Search fields to the configured destination type within the export scope.
/// </summary>
/// <typeparam name="TValue">The strongly typed destination value.</typeparam>
public interface IIndexFieldConverter<TValue>
{
    /// <summary>
    /// Converts prepared fields for the selected source name, including when that field was omitted.
    /// </summary>
    ValueTask<TValue> ConvertAsync(IndexFieldMappingContext context, CancellationToken token);
}
