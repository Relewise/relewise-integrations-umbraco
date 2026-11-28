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
        notification.Fields = fields.Where(field => field.FieldName != SummaryField)
            .Concat(fields.Where(field => field.FieldName == PropertyAliases.BodyText).Select(field =>
            {
                string text = string.Join(" ", field.Value.Texts ?? []);
                return field with
                {
                    FieldName = SummaryField,
                    Value = new IndexValue { Texts = [text.Length > 160 ? text[..160] + "…" : text] }
                };
            }));
    }
}
