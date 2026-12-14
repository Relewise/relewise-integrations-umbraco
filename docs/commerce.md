# Relewise for Umbraco Commerce

Install the major version of `Relewise.Integrations.Umbraco.Commerce` that matches your CMS and Umbraco Commerce versions (17, 18 or 19). Configure Core with `AddRelewise` and the site's Relewise dataset credentials. Use the catalog mapping, behavioral tracking, or both. Installing the package adds no mappings or handlers. The Search package is optional.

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

### Visitor identity and payment callbacks

Use the same request-scoped `IRelewiseUserLocator` as views, searches and recommendations.
Commerce creates no visitor cookies and never derives a Relewise ID from a member key,
Commerce customer reference or billing email.

On each storefront basket save, Commerce stores the locator's authenticated ID or, if absent,
its temporary ID in server-side order properties. If both are present, only the authenticated
ID is used. Returning `User.Anonymous()` (the default) clears earlier IDs on that save and
suppresses cart and purchase tracking. Background saves without an HTTP context preserve
the stored identity. Finalization uses the committed order, even when the payment provider
calls back without a browser session.

Your website owns consent, sign-in and identity linking. If you want to connect guest history
to a verified customer, send `new UserUpdate(User.ByAuthenticatedId(authenticatedId, temporaryId))`
once from your site's identification flow when both IDs are available and consent permits.
Keep the authenticated ID consistent across your site and rotate the temporary ID on logout
or account switch. Commerce sends no `UserUpdate`.

After login, checkout identification, logout or a consent change, make the updated identity
available through the locator and save the basket **before starting payment**. This also applies
when your checkout identifies a customer without signing them in. Assignment alone leaves
the Relewise identity unchanged. An identity-only save updates the order without sending a cart.

Cart tracking sends the full merchandise basket after commit, including an empty basket after removing the last line. Orders use Commerce's order number, currency and merchandise totals excluding tax. Delivery is best effort with a bounded timeout. Failed events are logged with their event type and internal order ID when available. There is no delivery queue or replay of an ambiguous purchase timeout.

## Migrate from the Commerce demo handlers

Remove the demo's reflection-based Product registration and tracker interception. Register the Product types directly with `MapProduct`, use `VariantsFromProperty` for the Variants Editor, and use the registered order-line resolver for recommendation seeds. Disable the demo's cart and finalized-order handlers before enabling `AddRelewiseTracking` to avoid duplicate events.

- [Umbraco Commerce Variants Editor](https://docs.umbraco.com/umbraco-commerce/key-concepts/product-variants/complex-variants)
- [Relewise behavioral tracking and identity](https://docs.relewise.com/docs/bestpractices/behavioral-tracking.html)
- [Relewise FAQ, including duplicate orders](https://docs.relewise.com/docs/support/faq/index.html)
