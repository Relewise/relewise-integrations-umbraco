using System.Text.Json;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.Serialization;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Strings;
using Umbraco.Cms.Infrastructure.Scoping;
using static Relewise.Integrations.Umbraco.DemoStorefront.DemoConstants;

namespace Relewise.Integrations.Umbraco.DemoStorefront.Seeding;

// A native multi-select property demonstrates prepared collection mapping with real editable values.
internal static class DemoProductActivities
{
    private const string DataTypeName = "Demo product activities";
    private const string Hiking = "Hiking";
    private const string Camping = "Camping";
    private const string Travel = "Travel";

    public static async Task EnsureAsync(IServiceProvider services)
    {
        var types = services.GetRequiredService<IContentTypeService>();
        IContentType productType = types.Get(DocumentTypeAliases.Product)!;
        if (!productType.PropertyTypes.Any(property => property.Alias == PropertyAliases.Activities))
        {
            var dataTypes = services.GetRequiredService<IDataTypeService>();
            IDataType[] available = [.. await dataTypes.GetAllAsync()];
            IDataType? activities = available.FirstOrDefault(type => type.Name == DataTypeName);
            if (activities == null)
            {
                IDataType multiple = available.Single(type =>
                    type.Key == Constants.DataTypes.Guids.DropdownMultipleGuid);
                activities = new DataType(
                    services.GetRequiredService<PropertyEditorCollection>().Single(editor =>
                        editor.Alias == multiple.EditorAlias),
                    services.GetRequiredService<IConfigurationEditorJsonSerializer>())
                {
                    Name = DataTypeName,
                    EditorUiAlias = multiple.EditorUiAlias,
                    ConfigurationData = new Dictionary<string, object>
                    {
                        ["items"] = new[] { Hiking, Camping, Travel }
                    }
                };
                await dataTypes.CreateAsync(activities, Constants.Security.SuperUserKey);
            }

            productType.AddPropertyType(new PropertyType(
                services.GetRequiredService<IShortStringHelper>(), activities, PropertyAliases.Activities)
            {
                Name = "Activities"
            });
            await types.UpdateAsync(productType, Constants.Security.SuperUserKey);
        }

        using IScope scope = services.GetRequiredService<IScopeProvider>().CreateScope();
        scope.EagerWriteLock(Constants.Locks.ContentTree);

        var content = services.GetRequiredService<IContentService>();
        IContent[] nodes = [.. content.GetRootContent().SelectMany(root =>
            new[] { root }.Concat(content.GetPagedDescendants(root.Id, 0, 1000, out _)))];
        Dictionary<int, string?> categories = nodes
            .Where(node => node.ContentType.Alias == DocumentTypeAliases.ProductCategory)
            .ToDictionary(node => node.Id, node => node.GetValue<string>(PropertyAliases.CategoryId));

        foreach (IContent product in nodes.Where(node => node.ContentType.Alias == DocumentTypeAliases.Product))
        {
            string sku = product.GetValue<string>(PropertyAliases.Sku) ?? "";
            if (!product.Published || product.Edited ||
                !product.AvailableCultures.All(culture => product.PublishedCultures.Contains(culture)) ||
                product.GetValue(PropertyAliases.Activities) != null ||
                !(sku.StartsWith("FIELDWORK-", StringComparison.Ordinal) ||
                  sku.StartsWith("U19-SMOKE-", StringComparison.Ordinal)))
            {
                continue;
            }

            string[] activities = categories.GetValueOrDefault(product.ParentId) switch
            {
                "FIELDWORK-CAMPING" => [Camping],
                "FIELDWORK-DRINKWARE" => [Hiking, Camping],
                _ => [Hiking, Travel]
            };
            product.SetValue(PropertyAliases.Activities, JsonSerializer.Serialize(activities));
            content.Save(product);
            if (!content.Publish(product, [.. product.PublishedCultures]).Success)
            {
                throw new InvalidOperationException($"Failed publishing activities for '{product.Name}'.");
            }
        }

        scope.Complete();
    }
}
