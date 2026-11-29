using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Search.Indexing;
using static Relewise.Integrations.Umbraco.DemoStorefront.DemoConstants;

namespace Relewise.Integrations.Umbraco.DemoStorefront.Integration.Indexing;

// Contribute a field through Umbraco Search rather than reading the original rich-text property again.
internal sealed class EditorialSearchFields : INotificationHandler<ContentIndexingNotification>
{
    public const string SummaryField = "searchSummary";

    public void Handle(ContentIndexingNotification notification)
    {
        IndexField[] fields = notification.Fields.ToArray();
        IEnumerable<IndexField> summaries = fields
            .Where(field => field.FieldName == PropertyAliases.BodyText)
            .GroupBy(field => (Culture: field.Culture?.ToLowerInvariant(), field.Segment))
            .Select(variation =>
            {
                string text = string.Join(" ", variation.SelectMany(field =>
                        (field.Value.TextsR1 ?? []).Concat(field.Value.TextsR2 ?? [])
                        .Concat(field.Value.TextsR3 ?? []).Concat(field.Value.Texts ?? []))
                    .Select(fragment => fragment.Trim())
                    .Where(fragment => fragment.Length > 0)
                    .Distinct(StringComparer.Ordinal));
                return variation.First() with
                {
                    FieldName = SummaryField,
                    Value = new IndexValue { Texts = [text.Length > 160 ? text[..160] + "…" : text] }
                };
            })
            .Where(field => field.Value.Texts!.Single().Length > 0);
        notification.Fields = fields.Where(field => field.FieldName != SummaryField).Concat(summaries);
    }
}
