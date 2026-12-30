using System;

namespace Relewise.Integrations.Umbraco.Indexing;

// Only Search consumes the publication flag. Notification exports always read the live published cache.
internal sealed record ExportChange(Guid Id, ExportChangeImpact Impact, bool Published = false)
{
    public ExportChange PreserveScope(ExportChange previous) =>
        Impact == ExportChangeImpact.Refresh && previous.Impact != ExportChangeImpact.Refresh
            ? this with { Impact = ExportChangeImpact.RefreshWithDescendants }
            : this;
}
