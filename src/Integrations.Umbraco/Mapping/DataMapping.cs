using System;
using System.Threading.Tasks;
using Relewise.Client.DataTypes;
using Umbraco.Cms.Core.Models.PublishedContent;

namespace Relewise.Integrations.Umbraco.Mapping;

internal sealed record DataMapping(string SourcePropertyAlias, DataMappingOptions Options)
{
    public Func<IPublishedContent, string[], MappingOperation, ValueTask<DataValue?>>? PreparedConversion =>
        Options.Conversion;
}
