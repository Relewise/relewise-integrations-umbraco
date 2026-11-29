using System;
using System.Collections.Generic;
using System.Linq;
#if !UMBRACO_SEARCH_ADDON
using Umbraco.Cms.Core.Search.Indexing;
#endif
#if UMBRACO_SEARCH_ADDON
using Umbraco.Cms.Search.Core.Models.Indexing;
#endif

namespace Relewise.Integrations.Umbraco.Search.Indexing;

internal sealed class PreparedIndexFields
{
    private readonly IndexField[] _fields;

    public PreparedIndexFields(IEnumerable<IndexField> fields)
    {
        // Materialize lazy handler results before the framework callback and its scope return.
        _fields = fields.Select(field => field with
        {
            Value = field.Value with
            {
                TextsR1 = field.Value.TextsR1?.ToArray(),
                TextsR2 = field.Value.TextsR2?.ToArray(),
                TextsR3 = field.Value.TextsR3?.ToArray(),
                Texts = field.Value.Texts?.ToArray(),
                Keywords = field.Value.Keywords?.ToArray(),
                Integers = field.Value.Integers?.ToArray(),
                Decimals = field.Value.Decimals?.ToArray(),
                DateTimeOffsets = field.Value.DateTimeOffsets?.ToArray()
            }
        }).ToArray();
    }

    public IReadOnlyList<IndexField> ForCultures(string[] cultures)
    {
        return Array.AsReadOnly(_fields.Where(field => field.Culture == null ||
            cultures.Contains(field.Culture, StringComparer.OrdinalIgnoreCase)).ToArray());
    }

}
