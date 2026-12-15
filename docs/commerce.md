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

A store can model tea and cups as different Umbraco document types while selling both as
products. Core supports a separate `MapProduct` registration for each distinct alias, so each
type can have its own fields, ID rules and variant source.

In this `AddRelewise` callback, tea has a child node for each pack size. Cups store their
variants on the cup itself and also export care instructions.

```csharp
options.MapProduct("tea", product =>
{
    product.MapCommerceFields();
    product.VariantsFromChildren("packSize");
});

options.MapProduct("cup", product =>
{
    product.MapCommerceFields();
    product.VariantsFromProperty("variants", variant =>
    {
        variant.MapData("material");
        variant.MapData("ean", field => field.DataKey = "EAN");
    });
    product.MapData("careInstructions");
});
```

### Choose a variant source

Choose one source per product mapping. You can use both approaches in the same catalog.

- **Child nodes** — `VariantsFromChildren("packSize")` selects direct children by document
  type alias. Core uses the configured child ID rules for each variant.
- **Umbraco Commerce Variants Editor** — `VariantsFromProperty("variants")` reads the
  property by alias. Each editor item becomes a variant with its element key as the GUID
  identifier. No child nodes are required.

When the product's administrative policy allows synchronization, publishing an empty
Variants Editor collection removes the last exported variant. A missing property, incompatible
editor, invalid configuration or failed read raises a mapping error and preserves existing variants.

### Map custom variant element properties

In the cup example, each variant gets its own `material` and `EAN` Data values. The aliases
`material` and `ean` belong to the variant element type configured on the Variants Editor.
The parent cup supplies `careInstructions`. Omit the callback to export only Commerce defaults.

`variant.MapData` uses Core's [Data mapping and converters](entity-mapping.md). It selects a
converter automatically unless you specify one. For example, if your site provides an
`EanConverter` implementing `IAsyncRelewisePropertyValueConverter`, replace the `ean` line with
the following mapping.

```csharp
variant.MapData("ean", field =>
{
    field.DataKey = "EAN";
    field.UseConverter<EanConverter>();
});
```

Converters receive the variant element as `SourceElement` and the parent product as
`PublishedContent`. Localized values use the cultures in which that variant appears.
Explicit Data keys override Commerce defaults, including attribute aliases. A missing
mapped property fails the export. The callback supports element Data only. Variant IDs,
names and prices still come from the element key and Commerce snapshot.

### Map Commerce fields and prices

`MapCommerceFields()` reads the Commerce product snapshot for the store and each published
culture. It sets the localized display name and populates
`SalesPrice` with the effective price in each currency. It also adds `sku`, `isGiftCard`,
available images (`image`) and variant attributes keyed by alias to Relewise Data.

Commerce resolves fixed, inherited and adjusted variant prices. Products keep their own prices by default. To show a
“from” price, use `MapCommerceFields(useLowestVariantPrice: true)` to select the lowest mapped
variant price per currency. Explicit field mappings take precedence regardless of registration
order. Your custom mapper runs last.

Use Core mappings for brands, categories and editorial fields. The same mappings apply to
publication exports, dashboard exports and indexing through the optional Search package.

## Track baskets and purchases

Call `commerce.AddRelewiseTracking()` in your `AddUmbracoCommerce` callback. Disable any other
handlers that send the same events to Relewise to avoid duplicates.

### When events are sent

- **Basket changes** — On `OrderSavingNotification`, the integration captures the previous
  basket. If Commerce saves the order several times in one transaction, the integration
  compares the original basket with the final committed basket. A change to products,
  variants, quantities, line totals, currency or merchandise subtotal sends one full cart.
  Removing the last line sends an empty cart.
- **Purchases** — On `OrderFinalizedNotification`, the integration reads the committed order
  and sends its order number, currency, quantities, line totals and merchandise subtotal.
  Monetary amounts exclude tax. Finalization sends no additional cart.

Rollbacks, address-only edits and identity-only saves send no cart. Delivery is best effort.
Once Commerce dispatches a committed basket or finalized order, the integration attempts delivery
even if the originating request or Commerce notification token has been cancelled. A disconnect
cannot undo the committed change.

Basket changes, purchases and page views use the named SDK client
`Relewise_UmbracoBehavioralTracking`. Its default two-second timeout applies to each outgoing
Relewise request. Slow shopper, order or currency lookups can still delay checkout.
Catalog exports use `Relewise_UmbracoClientName` with a two-minute default. Both inherit
the SDK defaults independently. If you override the catalog dataset, explicitly configure
the behavioral client to match when both should target the same dataset.

Failures are logged with the event type and internal order ID.
The integration does not automatically retry a timed-out purchase because it may already
have reached Relewise.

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
