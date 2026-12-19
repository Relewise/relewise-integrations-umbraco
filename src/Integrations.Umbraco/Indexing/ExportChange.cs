using System;

namespace Relewise.Integrations.Umbraco.Indexing;

// Cache payloads defer publication state to the published cache when the worker runs.
internal sealed record ExportChange(Guid Id, ExportChangeImpact Impact, bool? Published);
