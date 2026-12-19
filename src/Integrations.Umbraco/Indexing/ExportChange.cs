using System;

namespace Relewise.Integrations.Umbraco.Indexing;

// Only Search consumes the publication flag. Notification exports always read the live published cache.
internal sealed record ExportChange(Guid Id, ExportChangeImpact Impact, bool Published = false);
