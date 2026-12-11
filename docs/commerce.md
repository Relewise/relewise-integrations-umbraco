# Relewise for Umbraco Commerce 19

Install `Relewise.Integrations.Umbraco.Commerce` in an Umbraco 19 / Umbraco Commerce 19 site. Configure Core with `AddRelewise` and the site's Relewise dataset credentials. Use the catalog mapping, behavioral tracking, or both. Installing the package adds no mappings or handlers. The Search package is optional.

## Catalog mapping

Inside the site's existing `AddRelewise` callback:

```csharp
options.MapProduct("tea", product =>
{
    product.MapCommerceFields();
    product.VariantsFromChildren("packSize");
});

options.MapProduct("cup", product =>
{
    product.MapCommerceFields();
    product.VariantsFromProperty("variants");
    product.MapData("careInstructions");
});
```

`MapCommerceFields` supplies the Commerce display name in each published culture, effective catalog prices as `SalesPrice`, and the Data keys `sku`, `isGiftCard`, `image` (when available), and variant attribute aliases. Commerce determines effective variant prices with its snapshot adapter. The Product keeps its own price by default. Pass `useLowestVariantPrice: true` to use the lowest mapped Variant price per currency. Explicit field mappings take precedence in either registration order. A site's custom mapper runs afterward.

Use Core's relationship and editorial mappings for brand, categories and other fields. Use different Product aliases for different document types. Choose one variant source per Product. Child variants use Core's configured ID rules. Variants Editor items use their element keys in GUID format. Property variants are synchronized only after a successful read and when the Product's administrative-action policy permits it. A correctly configured editor with an empty collection can remove the last exported Variant. A mapping error is reported through the export pipeline.

## Basket, orders and identity

Call `commerce.AddRelewiseTracking()` inside the site's existing `AddUmbracoCommerce` callback. This also works when a PIM supplies the catalog. For external catalog IDs, register an `IRelewiseOrderLineIdResolver`. Use the same service when generating basket recommendation seeds:

```csharp
ProductAndVariantId[] seeds = order.OrderLines.Select(lineIds.Resolve).ToArray();
```

The default resolver uses Core's configured Product IDs. It resolves a child sold as a standalone Commerce product to its parent Product and child Variant IDs. Variants Editor order lines use the parent reference and element key. Unmapped product references pass through for external catalogs.

The package uses the site's `IRelewiseUserLocator`. Return a stable temporary ID for guests who permit tracking and a stable authenticated ID for signed-in shoppers. On login, make the guest's existing temporary ID available to the login handler. Return the same authenticated ID for subsequent views, searches and recommendations. By default, the package uses the Umbraco member key at login and the Commerce `CustomerInfo.CustomerReference` at verified checkout assignment. Register `IRelewiseCustomerIdResolver` when either reference needs translating. Its output must match the locator's authenticated ID.

A billing email alone leaves the shopper on the guest identity path. When the locator returns a user without a temporary or authenticated ID, Commerce tracking skips that visit. The order stores its captured identifiers in server-side properties for use by a payment callback without an HTTP context. Checkout assignment affects the order's identity. Website sign-in remains under the site's control.

The tracking package uses a protected session cookie to remember the customer linked to a temporary ID in the current browser session. Keep the temporary ID through the first login or verified assignment. The site locator must rotate that ID on logout or account switch, and apply the site's consent policy. The package checks both the browser binding and the order's stored binding to avoid relinking a temporary ID to a different customer.

Cart tracking sends the full merchandise basket after commit, including an empty basket after removing the last line. Orders use Commerce's order number, currency and merchandise totals excluding tax. Delivery is best effort with a bounded timeout. Failed events are logged with their event type and internal order ID when available. There is no delivery queue or replay of an ambiguous purchase timeout.

## Migrate from the Commerce demo handlers

Remove the demo's reflection-based Product registration and tracker interception. Register the Product types directly with `MapProduct`, use `VariantsFromProperty` for the Variants Editor, and use the registered order-line resolver for recommendation seeds. Disable the demo's cart and finalized-order handlers before enabling `AddRelewiseTracking` to avoid duplicate events.

- [Umbraco Commerce Variants Editor](https://docs.umbraco.com/umbraco-commerce/key-concepts/product-variants/complex-variants)
- [Relewise behavioral tracking and identity](https://docs.relewise.com/docs/bestpractices/behavioral-tracking.html)
- [Relewise FAQ, including duplicate orders](https://docs.relewise.com/docs/support/faq/index.html)
