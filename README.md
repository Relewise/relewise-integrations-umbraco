# Relewise.Integrations.Umbraco [![GitHub license](https://img.shields.io/badge/license-MIT-blue.svg)](./LICENSE) [![NuGet version](https://img.shields.io/nuget/v/Relewise.Integrations.Umbraco)](https://www.nuget.org/packages/Relewise.Integrations.Umbraco) [![PRs Welcome](https://img.shields.io/badge/PRs-welcome-brightgreen.svg)](https://github.com/Relewise/relewise-integrations-umbraco/pulls)

Connect Umbraco to Relewise for search, recommendations and personalization. Export
published content, map your catalog entities, and track page views using the same
entity and visitor identifiers throughout your integration.

## Features

- Export published content automatically and run full exports from the backoffice dashboard.
- Map Umbraco Document Types to Content, Products, Variants, Brands and Categories.
- Use automatic property conversion or customize fields with converters and entity mappers, including multilingual and block-based content.
- Track views automatically for mapped entities, with your site's visitor identity.
- Add the optional Search package to use Relewise through Umbraco's search abstraction, or consume exported data directly with a Relewise SDK.

## Installation

Choose the [Core package major that matches your Umbraco CMS major](#compatibility-and-migration).
If your site needs a specific version, add `--version <version>` to the .NET CLI command
or `-Version <version>` in the NuGet Package Manager Console.

```sh
dotnet add package Relewise.Integrations.Umbraco
```

Or use the NuGet Package Manager Console:

```powershell
Install-Package Relewise.Integrations.Umbraco
```

For Umbraco Search indexing and query providers, install the Search package at the same version as Core.

```sh
dotnet add package Relewise.Integrations.Umbraco.Search
```

The integration package provides entity mapping, publication exports, view tracking and the
dashboard. The Search package uses the same mappings and replaces notification-based
exports when `ConfigureSearch()` is called. Installing it alone does not change indexing.

If your store uses Umbraco Commerce, the optional [Commerce package](docs/commerce.md)
can read product prices and variants directly from Commerce and track basket changes
and purchases through Commerce notifications. Enable either feature independently.

```sh
dotnet add package Relewise.Integrations.Umbraco.Commerce
```

If you are starting a new site, create it using the
[Umbraco templates](https://docs.umbraco.com/umbraco-cms/get-started/installation#install-the-template).

## Getting started

Provide your Relewise connection settings through your application's configuration:

```json
{
  "Relewise": {
    "DatasetId": "insert-dataset-id-here",
    "ApiKey": "insert-api-key-here",
    "ServerUrl": "insert-server-url-here"
  }
}
```

Use your application's secret/configuration mechanism for the actual credentials.
See the [Relewise SDK configuration](https://github.com/Relewise/relewise-sdk-csharp-extensions)
for further connection options.

In `Program.cs`, register the SDK connection and choose the Document Types to export.
Merge this into your existing Umbraco builder chain, replacing the aliases with those
used by your site:

```csharp
using Relewise.Client.Extensions.DependencyInjection;
using Relewise.Integrations.Umbraco;

builder.Services.AddRelewise(options => options.ReadFromConfiguration(builder.Configuration));

builder.CreateUmbracoBuilder()
    .AddBackOffice()
    .AddWebsite()
    .AddDeliveryApi()
    .AddComposers()
    .AddRelewise(options => options
        .MapContent("contentPage", mapping => mapping.AutoMap())
        .MapContent("blogEntry", mapping => mapping.AutoMap()))
    .Build();
```

`AutoMap()` converts supported published properties into Relewise Data fields.
Use explicit field mappings, custom converters or an entity mapper when you need
control over the exported values. The [entity mapping guide](docs/entity-mapping.md)
also covers Products, child Variants, Brands, Categories and contributing fields to
an existing commerce catalog.

Publication changes keep mapped entities synchronized. The Relewise backoffice
dashboard provides a full export when you need to ingest existing content or
refresh your mappings. See [validation and troubleshooting](docs/validation-and-troubleshooting.md)
for update semantics and removal behavior.

## Search and recommendations

Exported entities can be used through the Relewise SDKs for search and recommendations,
including from a separate frontend. Mapping a field does not automatically configure
its search relevance; use your Dataset's Relewise search configuration for that.

To use Relewise through Umbraco's search abstraction, add a provider inside the
`.AddRelewise(...)` callback:

```csharp
using Relewise.Integrations.Umbraco.Search;

options.ConfigureSearch(search =>
{
    search.AddContentProvider("site");
    search.DefaultPublishedContentProviderAlias = "site";
});
```

You can register Content and Product search providers with different request settings.
Indexing works independently of these providers, and you can keep your existing
Umbraco search provider while exporting data to Relewise. See the
[Umbraco search guide](docs/search.md) for registration, querying, access
control and supported operations.

## Automatic view tracking

Enable view tracking in your existing Umbraco middleware setup:

```csharp
app.UseUmbraco()
    .WithMiddleware(u =>
    {
        u.UseBackOffice();
        u.UseWebsite();
        u.TrackEntityViews();
    })
    .WithEndpoints(u =>
    {
        u.UseBackOfficeEndpoints();
        u.UseWebsiteEndpoints();
    });
```

The mapped entity type determines the view event. For personalized searches and
recommendations, register your own `IRelewiseUserLocator` before building the application:

```csharp
builder.Services.AddScoped<IRelewiseUserLocator, MyUserLocator>();
```

`MyUserLocator` implements `GetUserAsync()`. Return the same temporary or authenticated
identifiers used by your other Relewise behavioral tracking, according to your site's
consent policy. The default locator returns `User.Anonymous()` and creates no visitor
cookies. Search and automatic views share the request-scoped locator. See
[identity and tracking](docs/search.md#identity-access-and-tracking).

## Umbraco Cloud content transfers

[Umbraco Deploy suppresses publish notifications on the receiving site](https://docs.umbraco.com/umbraco-deploy/extending/handling-cache-refresher-notifications).
If you use Core's notification-based exports, add this setting to the receiving
site's `appsettings.json` and restart the site.

```json
{
    "Relewise": {
        "Umbraco": {
            "UseContentCacheNotifications": true
        }
    }
}
```

You can also configure both flags in the existing `AddRelewise` callback.
On the receiving site, enable cache refreshes as follows.

```csharp
options.UseContentCacheNotifications = true;
```

Both flags default to `false`. Settings in the callback override application
configuration. Leave `DisableContentCacheExports` unset in shared code if you
configure it per instance.

| `UseContentCacheNotifications` | `DisableContentCacheExports` | Automatic Core exports |
| --- | --- | --- |
| `false` | Either value | Ordinary publication notifications |
| `true` | `false` | Cache refreshes for transfers and ordinary edits |
| `true` | `true` | Neither source on this instance |

To suppress cache exports in code on a specific instance, set
`options.DisableContentCacheExports = true` there. This does not turn publication
notifications back on. Neither flag changes `ConfigureSearch()` indexing,
manual exports or local permanent deletions.

On a load-balanced site, set `UseContentCacheNotifications` to `true` on
**all instances**. The integration checks Umbraco's server role. A single
server or scheduling publisher exports refreshes. Subscribers retain recent
refreshes locally without sending them to Relewise.
During startup, refreshes wait in the same bounded replay window as subscriber
changes. If this instance becomes a subscriber, those copies expire normally.
If the window closes before the first election, check the warning log and run
**Export all mapped entities** on the publisher.

If you [load balance the backoffice](https://docs.umbraco.com/umbraco-cms/run-in-production/infrastructure-and-ops/server-setup/load-balancing/load-balancing-backoffice)
and pin several instances to `SchedulingPublisher`, choose one to export
refreshes. Set `Relewise:Umbraco:DisableContentCacheExports` to `true` on the
other publishers. Keep the chosen instance running and receiving refreshes.
This manual selection has no automatic failover. Permanent deletions still
run on the editing server, which receives each deleted page's identity.

[Umbraco Cloud load balancing](https://docs.umbraco.com/umbraco-cloud/optimize-and-maintain-your-site/optimize-performance/load-balancing)
can run several instances of one environment. Check the effective roles and
per-instance logs on a load-balanced staging environment before enabling
automatic cache exports on Live. Several active publishers can send the same
update. If settings apply to every instance, setting `DisableContentCacheExports`
on the environment disables cache exports everywhere. If you cannot select
one exporter, verify the hosting configuration with your provider before
enabling this on Live.

**Automatic role changes.** If Umbraco promotes a subscriber to scheduling
publisher or single server, the integration queues recent page keys from
that instance and reads their current published state. It checks the role
every two seconds while keys are pending. It keeps up to 10,000 distinct
keys in memory, favoring the latest changes. Each key expires after the
configured Umbraco stale server timeout plus one server registration interval
and ten seconds. With the default two-minute timeout and one-minute interval,
this is three minutes and ten seconds.

The integration checks ownership before each automatic cache write and
monitors the role while a batch runs. If ownership is lost or uncertain, it
requests cancellation and queues unconfirmed changes for replay. A newer
edit to the same page can share the replay, preserving any branch refresh.

If interrupted publisher work expires, the integration logs a warning.
Run **Export all mapped entities** from the Relewise dashboard after fixing
the problem. Ordinary subscriber copies expire without a warning.
Explicit exports and local permanent deletions do not depend on the cache
publisher role.

Cancellation cannot undo a write already accepted by Relewise. If the previous
publisher finishes a delayed request after handover, verify the affected pages
and republish any stale content.

A promoted instance cannot know which writes the previous publisher completed.
It can repeat recent writes and increase consumption, especially if a manual
export overlaps the handover. Replay requires a surviving instance that
received the refreshes and whose role changes automatically.

After a restart, a capacity warning or a longer outage, check the Dataset.
Republish affected pages or run **Export all mapped entities** if the affected
set is unknown. Verify permanent deletions separately.

Cache exports wait for 350 ms without a new notification, up to ten seconds
per burst. This lets the integration combine changes for the same key while
Umbraco processes a distributed batch. The limit covers batching only.
Startup, role election and worker availability can add time. Changes arriving
after processing starts can trigger further exports. Branch refreshes and
publication changes also refresh descendants so their URLs and visibility
follow the parent. Other node refreshes update only that page.

In all export modes, the queue can combine consecutive single-page deletions
into groups of up to 100. Only deletions already waiting together can share a
batch. A parent refresh, content change or explicit export starts a new group.

### Integration retries and recovery

By default, the integration tracker retries a request up to twice on connection
errors, HTTP 408, 429 and 5xx. It uses exponential backoff with jitter and
honors `Retry-After` within the tracker timeout. A lost response can result
in duplicate writes and extra consumption. Behavioral tracking, data queries
and custom HTTP clients keep their existing policies.

To allow one retry per request, set `IntegrationMaxRetryAttempts` in `appsettings.json`
and restart the site.

```json
{
  "Relewise": {
    "Umbraco": {
      "IntegrationMaxRetryAttempts": 1
    }
  }
}
```

`IntegrationMaxRetryAttempts` counts additional attempts per HTTP request. It defaults to
`2`. Set it to `0` to disable automatic retries. To override the configuration
in the `AddRelewise` callback, set `options.IntegrationMaxRetryAttempts`.

### After an export fails

If automatic delivery fails after the configured retries, check the application
logs and correct the cause. In the receiving environment, open the Relewise
dashboard and select **Export all mapped entities**. This sends all published
mapped data, so it can repeat successful writes and increase consumption.
The integration does not keep a list of failed requests for later retry.

A mapping error on one page can stop a branch or full export. Look for
`NodeKey` and `DocumentTypeAlias` in the mapping error log to identify the
affected Umbraco document. Correct the mapping or source data and rerun
the export.

A normal export reconciles availability without permanently deleting missing
entities. Verify failed deletions separately. Only use **Maintenance** →
**Export and permanently delete missing entities** when you intend to remove
all missing entities covered by eligible mappings. Check the published data
and eligible document types first.

When using Umbraco Search, upgrade the Search and Core packages together.
An older Search package can still load with the updated Core but uses its
original delivery and deletion logic.

Permanent deletion of an integration-managed entity requires both the
captured entity ID and the original `rwUmbracoNodeKey`. This protects a new
page that reuses a business ID. Run a full export to populate this metadata
on currently mapped pages. Review older records for pages already removed
from Umbraco separately before deleting them. For externally managed content
and products, the integration looks up affected pages in groups and patches
their availability.

If Umbraco rejects a background job, the integration tries to schedule it
twice more. These attempts do not contact Relewise. After a restart or
capacity warning, check the dataset and run a full export if needed.
Rerun failed explicit exports and rebuilds directly.

### Verifying transferred content

1. If earlier transfers were missed, select **Export all mapped entities** once
   in the receiving site's Relewise dashboard.
2. Change a mapped page's title on the source site and transfer it. Confirm
   the receiving site shows the new published title in the expected language.
3. In My Relewise, open the receiving site's Dataset and check the same page
   and language. The title should update without another manual export.
   If it stays stale, check the [troubleshooting guide](docs/validation-and-troubleshooting.md#diagnose-common-symptoms).

Check the receiving site when removing pages. A transfer of the remaining
content does not tell Relewise to remove a page still published on that site.
Unpublish or remove it on the receiving site and verify the corresponding
item in My Relewise.

After restoring a branch from the recycle bin, check the published site as
well as the editor. If children are still missing, republish the affected
pages or force a branch republish after reviewing any pending drafts.
Relewise follows the published cache and does not export draft values.

## Content IDs across environments

Numeric Umbraco node IDs are the default Relewise IDs. Set
`options.UseContentKeysAsIds = true` in the integration callback to use stable Umbraco
content keys instead, or configure `Relewise:Umbraco:UseContentKeysAsIds` through your
application settings. Use `IdFromProperty(...)` when an entity should use an existing
business identifier, such as a Product SKU.

Export, relationships and automatic tracking use the same ID resolution. Changing
an ID strategy on an existing installation requires a migration plan; it does not
merge existing entities or their behavioral history. Matching GUIDs also do not
isolate environments that share a Dataset.

See [content identity and migration](docs/content-identity.md) for configuration,
custom references and guidance on switching an existing installation.

## Documentation and examples

### Try the DemoStorefront

Explore the integration in a running Umbraco site. The demo includes seeded Content,
Products, Variants, Brands and Categories, plus examples of custom mapping,
converters, multilingual search and behavioral tracking. The sample's Vue shopping UI
includes reactive filters, market-specific Offers, Similar Products, Popular Products
and Categories, Recently Viewed recommendations, an asynchronous cart and a demo checkout.

Set **Integrations.Umbraco.DemoStorefront** as the startup project and press **F5**. It runs with
a seeded CMS content preview out of the box. Browse the published pages and inspect
the sample code for search, facets, predictions, recommendations, export and tracking.
To use the connected shopping features, follow the
[Relewise connection setup](samples/Integrations.Umbraco.DemoStorefront/README.md#connect-to-relewise)
with a dedicated test Dataset.

Follow the [DemoStorefront setup guide](samples/Integrations.Umbraco.DemoStorefront/README.md)
for prerequisites, installation, connecting Relewise and exploring the examples.

### Guides

For implementation details, start with the [documentation overview](docs/README.md)
or go directly to:

- [Entity mapping](docs/entity-mapping.md): fields, IDs, Products, Variants, Brands, Categories and converters.
- [Block List, Block Grid and nested blocks](docs/block-editors.md): text extraction, visibility and cultures.
- [Umbraco search](docs/search.md): providers, queries, filtering, facets and access control.
- [Umbraco Commerce](docs/commerce.md): catalog mapping, basket and purchase tracking, and checkout identity.
- [Validation and troubleshooting](docs/validation-and-troubleshooting.md): checking exports and diagnosing missing or stale data.
- [Legacy Content mapping](docs/custom-content-mapping.md): existing `IContentTypeMapping` and converter implementations.

## Compatibility and migration

Choose the integration major matching your Umbraco major: **17.x**, **18.x** or **19.x**.
Versions 17 and 18 use .NET 10; version 19 uses .NET 11. They share the mapping,
export, tracking and dashboard capabilities described here. For the optional Search and Commerce
packages, install the same version as Core.
DemoStorefront uses Umbraco 19.
Review [the migration guide](docs/migration.md) before upgrading an existing site.

Existing `AddContentType(...)`, `TrackContentViews()` and `IContentTypeMapping` remain
supported. Existing synchronous converter registrations using `AddValueConverter<T>()`
continue to work; use `AddAsyncValueConverter<T>()` for new asynchronous implementations.
The legacy mapper/converter
contracts are obsolete with migration guidance; use the entity mapping and asynchronous
converter APIs for new code. Obsolete APIs produce compiler warnings; projects that
treat warnings as errors must address or explicitly suppress them during migration.
Existing `AutoMap()` behavior and numeric ID defaults are preserved. See [entity mapping](docs/entity-mapping.md) for the corresponding APIs.

## Resources

- [Relewise documentation](https://docs.relewise.com)
- [Umbraco Marketplace](https://marketplace.umbraco.com/package/relewise.integrations.umbraco)
- [Book a Relewise demo](https://www.relewise.com/book-a-demo)

Contact [Relewise](https://www.relewise.com) to learn more or get access to the API.

## Contributing

Pull requests are welcome. Fork the repository and open a PR with your changes,
or report a problem in the [issue tracker](https://github.com/Relewise/relewise-integrations-umbraco/issues).

See [Contributing](CONTRIBUTING.md) for repository build profiles, test commands and code-style checks.

## License

Relewise.Integrations.Umbraco is [MIT licensed](./LICENSE).
