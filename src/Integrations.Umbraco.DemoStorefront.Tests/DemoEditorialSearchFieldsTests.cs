using Relewise.Integrations.Umbraco.DemoStorefront.Integration.Indexing;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Search.Indexing;
using static Relewise.Integrations.Umbraco.DemoStorefront.DemoConstants;

namespace Relewise.Integrations.Umbraco.DemoStorefront.Tests;

public class DemoEditorialSearchFieldsTests
{
    [Fact]
    public void RankedAndRepeatedFieldsProduceOneSummaryPerVariation()
    {
        var activities = new IndexField(PropertyAliases.Activities,
            new IndexValue { Keywords = ["Hiking", "Camping"] }, Culture: null, Segment: null);
        var notification = new ContentIndexingNotification("demo", Guid.NewGuid(), UmbracoObjectTypes.Document, [],
        [
            Body(new IndexValue { TextsR1 = [" Priority "], Texts = ["Body"] }, "en-US"),
            Body(new IndexValue { TextsR2 = ["Second"], TextsR3 = ["Third"], Texts = ["Body"] }, "EN-us"),
            Body(new IndexValue { Texts = ["Dansk"] }, "da-DK"),
            Body(new IndexValue { Texts = ["Member text"] }, "en-US", "member"),
            new IndexField(EditorialSearchFields.SummaryField, new IndexValue { Texts = ["Old summary"] },
                "en-US", Segment: null),
            activities
        ]);

        new EditorialSearchFields().Handle(notification);
        IndexField[] summaries = [.. notification.Fields.Where(field =>
            field.FieldName == EditorialSearchFields.SummaryField)];

        Assert.Equal(3, summaries.Length);
        Assert.Equal("Priority Body Second Third", Assert.Single(summaries[0].Value.Texts!));
        Assert.Equal("Dansk", Assert.Single(summaries[1].Value.Texts!));
        Assert.Equal("Member text", Assert.Single(summaries[2].Value.Texts!));
        Assert.Equal("member", summaries[2].Segment);
        Assert.Contains(activities, notification.Fields);
        Assert.Equal(4, notification.Fields.Count(field => field.FieldName == PropertyAliases.BodyText));
    }

    [Fact]
    public void AnEmptyBodyDoesNotContributeAnEmptySummary()
    {
        var notification = new ContentIndexingNotification("demo", Guid.NewGuid(), UmbracoObjectTypes.Document, [],
        [
            Body(new IndexValue { Texts = [" "] }, "en-US"),
            new IndexField(EditorialSearchFields.SummaryField, new IndexValue { Texts = ["Old"] },
                "en-US", Segment: null)
        ]);

        new EditorialSearchFields().Handle(notification);

        Assert.DoesNotContain(notification.Fields, field => field.FieldName == EditorialSearchFields.SummaryField);
    }

    [Fact]
    public void LongTextIsShortenedToTheDocumentedSummaryLength()
    {
        var notification = new ContentIndexingNotification("demo", Guid.NewGuid(), UmbracoObjectTypes.Document, [],
            [Body(new IndexValue { Texts = [new string('x', 200)] }, "en-US")]);

        new EditorialSearchFields().Handle(notification);

        IndexField summary = Assert.Single(notification.Fields, field =>
            field.FieldName == EditorialSearchFields.SummaryField);
        Assert.Equal(new string('x', 160) + "…", Assert.Single(summary.Value.Texts!));
    }

    private static IndexField Body(IndexValue value, string culture, string? segment = null)
    {
        return new IndexField(PropertyAliases.BodyText, value, culture, segment);
    }
}
