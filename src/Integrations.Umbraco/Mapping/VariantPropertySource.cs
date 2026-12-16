using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Relewise.Client.DataTypes;
using Umbraco.Cms.Core.Models.PublishedContent;

namespace Relewise.Integrations.Umbraco.Mapping;

internal sealed record VariantPropertySource(
    string Alias,
    IReadOnlyList<DataMapping> DataMappings,
    Func<IPublishedContent, string[], MappingOperation, Task<IReadOnlyList<ProductVariant>>> ReadAsync);
