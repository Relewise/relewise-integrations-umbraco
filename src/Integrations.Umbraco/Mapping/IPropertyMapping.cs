#pragma warning disable CS0618 // Compatibility bridge for pre-existing synchronous converters and Content mappers.

using System;
using System.Threading.Tasks;
using Umbraco.Cms.Core.Models.PublishedContent;

namespace Relewise.Integrations.Umbraco.Mapping;

internal interface IPropertyMapping
{
    string SourcePropertyAlias { get; }
    string DestinationProperty { get; }
    Type? ConverterType { get; }
    bool UsesPreparedFields => false;
    ValueTask ApplyAsync(object entity, IPublishedContent source, string[] cultures, MappingOperation operation);
}
