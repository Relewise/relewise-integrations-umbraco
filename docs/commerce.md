# Relewise for Umbraco Commerce

If your commerce platform runs outside Umbraco, you can use Core and Search with your own
catalog mappings. When you use Umbraco Commerce, this package lets you reuse the product data
and checkout events Commerce already provides.

- **Catalog mapping** reads localized product names, prices and variants from Commerce.
- **Basket and purchase tracking** uses Commerce notifications to send changed baskets and
  finalized orders to Relewise. You can use tracking alone when a PIM supplies your catalog.

## Setup

Install `Relewise.Integrations.Umbraco.Commerce` at the same version as Core. Choose the major
that matches Umbraco CMS and Umbraco Commerce (17, 18 or 19). Configure your dataset credentials
with `AddRelewise` and import `Relewise.Integrations.Umbraco.Commerce` in your configuration code.
Search is optional. Enable either or both features below.

## Map products and variants

In your `AddRelewise` callback, register each product document type by alias. Choose one variant
source per product type. Here, tea uses child nodes and cups use the Commerce Variants Editor.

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

`MapCommerceFields()` sets the display name for each published culture and populates
`SalesPrice` with the effective price in each currency. It also adds `sku`, `isGiftCard`,
available images (`image`) and variant attributes keyed by alias to Relewise Data.

Commerce calculates variant prices. Products keep their own prices by default. To show a
“from” price, use `MapCommerceFields(useLowestVariantPrice: true)` to select the lowest mapped
variant price per currency. Explicit field mappings take precedence regardless of registration
order. Your custom mapper runs last.

Child variants follow Core's ID rules. Variants Editor items use their element keys as GUIDs.
When the product's administrative policy allows synchronization, clearing the editor also
removes the last exported variant. A failed read reports a mapping error and leaves existing
variants intact.

## Track baskets and purchases

Call `commerce.AddRelewiseTracking()` in your `AddUmbracoCommerce` callback. Disable any other
handlers that send the same events to Relewise to avoid duplicates.

- **Basket changes** send the full basket once the transaction commits. Removing the last
  item sends an empty basket. Rollbacks, address-only edits and identity-only saves send no cart.
- **Order finalization** sends a purchase with the Commerce order number, currency, quantities,
  line totals and merchandise subtotal excluding tax.

Delivery is best effort. The integration logs failures and does not queue or retry events.

### Identify the shopper before payment

Use the same request-scoped `IRelewiseUserLocator` as views, searches and recommendations.
**The default `User.Anonymous()` suppresses both events.**

On each storefront basket save, the integration stores the authenticated ID if available,
otherwise the temporary ID, in server-side order properties. An anonymous result clears any
stored ID. Background saves without an HTTP context preserve it. Payment callbacks read the
committed order, so they work without a browser session.

After sign-in, guest identification, sign-out or a consent change, update the locator and
**save the basket before starting payment**. Assigning a Commerce customer or setting a
billing email alone does not change the Relewise identity.

Your site manages consent, cookies and identity linking. To link guest history to a verified
customer when consent permits, send `new UserUpdate(User.ByAuthenticatedId(authenticatedId, temporaryId))`
once from your identification flow. Rotate the temporary ID on logout or account switch.

### Match order lines to the catalog

The default `IRelewiseOrderLineIdResolver` uses Core's product and child variant IDs, even
when Commerce sells a child as a standalone product. Variants Editor lines use the parent
product ID and the variant element key. Unmapped references pass through unchanged.

If your external catalog uses different IDs, register your own `IRelewiseOrderLineIdResolver`.
Inject the same resolver as `lineIds` to build basket recommendation seeds.

```csharp
ProductAndVariantId[] seeds = order.OrderLines.Select(lineIds.Resolve).ToArray();
```

## Further reading

- [Umbraco Commerce Variants Editor](https://docs.umbraco.com/umbraco-commerce/key-concepts/product-variants/complex-variants)
- [Relewise behavioral tracking and identity](https://docs.relewise.com/docs/bestpractices/behavioral-tracking.html)
- [Relewise FAQ, including duplicate orders](https://docs.relewise.com/docs/support/faq/index.html)
