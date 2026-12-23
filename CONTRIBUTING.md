# Contributing

Follow [AGENTS.md](AGENTS.md) for code style, public API compatibility and delivery checks.
Package-user troubleshooting belongs in the [public guide](docs/validation-and-troubleshooting.md);
repository build, test and packaging instructions belong here.

## Build and test

From the repository root, run the solution's backend tests:

```sh
dotnet test Relewise.Integrations.Umbraco.slnx
```

The default build targets Umbraco 19, including DemoStorefront. Core, Search and Commerce each use
one source project with separate build profiles for each supported CMS major:

```sh
dotnet test src/Integrations.Umbraco.Tests/Integrations.Umbraco.Tests.csproj -c Release -p:UmbracoMajorVersion=17
dotnet test src/Integrations.Umbraco.Tests/Integrations.Umbraco.Tests.csproj -c Release -p:UmbracoMajorVersion=18
```

These profiles compile against the matching CMS APIs and isolate their outputs. Use the same
`UmbracoMajorVersion` property when packing Core, Search and Commerce. DemoStorefront requires the default v19 profile.

## Releases

Core (`Relewise.Integrations.Umbraco`), Search (`Relewise.Integrations.Umbraco.Search`) and
Commerce (`Relewise.Integrations.Umbraco.Commerce`) ship for all supported profiles. Each profile
shares one package version, declared by `RelewisePackageVersion` in
[`Directory.Build.props`](Directory.Build.props). The major identifies the supported CMS major;
minor increments add compatible features and patch increments contain compatible fixes.
Different profiles have independent minor/patch numbers. Maintain the versions in the implementation
PR, or a separate version-update PR, and merge before releasing. No version-bump script is required.

Use the repository's [publish-release skill](.agents/skills/publish-release/SKILL.md) as the normal
entry point. For example:

- `Publish the new Core feature across all supported Umbraco majors.`
- `Publish a patch release for Umbraco 17.`
- `Assess what needs releasing, without changing or publishing anything.`

For a publication request, the skill handles the complete process:

1. Compare each candidate profile with its own last published source, recommend the affected
   majors and patch/minor versions, and explain the release selection. The most recent GitHub
   release may cover a different profile. A v17-only release publishes all three v17 packages.
2. Check the versions declared on `main`. Reuse correct, available bumps already merged with the
   implementation. If a bump is missing or incorrect, deliver a version-update PR. If required
   implementation/version changes are unmerged, stop before publication; open PRs are not release
   sources. After merge, reassess `main` before continuing the authorized release.
3. Choose a shared tag, write the release notes and dispatch the publishing workflow from `main`.
   Tags such as `release-2026-12-10` (then `.2`, `.3`) identify the source commit.
   The workflow generates the GitHub release title from the selected package versions, highest major first,
   for example `v17.1.1` or `v19.0.0 / v18.4.0 / v17.1.0`.
   The workflow reads package versions from the props file, builds/tests every selected profile
   and checks all packages for conflicts before pushing. The v19 profile also tests DemoStorefront.
4. Complete publication and verify both the NuGet packages and the published GitHub release.
   Report versions, the release URL and the source commit. The release contains package files and
   `release-manifest.json` with their source commit and checksums. The temporary draft used for
   staging does not require a separate approval or manual publication step.

You do not need to supply versions or fill in the Actions form. For manual operation, the same
process is available through **Actions → Publish NuGet release → Run workflow** on `main`, with
`profiles`, `tag` and `notes` supplied explicitly. Set `publish=true` to publish, or leave
it false to build, test, pack and check conflicts without publishing. This optional validation run
creates workflow artifacts, but no Git tags, GitHub releases or NuGet publications.

The workflow requires GitHub release-write access and the NuGet trusted-publishing policy for
`publish.yml`; it obtains a short-lived NuGet credential through `NuGet/login`. Publication is
explicit, not triggered by ordinary merges or by manually publishing a GitHub release.
If any selected package is a prerelease, the GitHub release is marked as a prerelease.
GitHub marks a stable release as **Latest** when it includes the newest supported Umbraco major.
Prereleases and releases for older majors alone leave the badge on the existing release.

### Existing versions and recovery

NuGet versions cannot be overwritten. An existing package is skipped only when its ID, version,
source commit and package payload match. The comparison ignores repository signatures and ZIP/OPC
container metadata added during packaging/signing; it includes assemblies, dependencies, dashboard
assets and documentation. A conflicting version stops the whole selection before new pushes begin:
correct the version in a PR or remove an unaffected profile from the release selection.

Publishing multiple packages is not atomic. Before pushing, the workflow stages every package and
the manifest in a draft GitHub release. The workflow pushes packages one at a time, then checks
pending packages every 30 seconds for up to 20 minutes. If a push reports an error, the workflow
checks that package before continuing in case NuGet accepted the upload but the response was lost.

If verification times out, keep the staged assets and rerun the same tag and exact profile selection.
The retry uses the original commit and checksum-verified package bytes, even if `main` has advanced;
it skips verified existing packages and publishes only missing ones. Do not bump versions merely
to retry a transport failure. The GitHub release remains a draft until every package is available.

Missing/corrupt staged assets or a missing manifest stop recovery. Inspect the original run and
NuGet state before manual cleanup; the workflow does not repair or overwrite an incomplete draft.
Never replace/delete the manifest or package assets of a partially published release. A completed
release can be rerun safely; conflicts, missing/corrupt assets and service errors fail explicitly.

When changing release tooling, lint the workflow and use validation without publishing to check
the affected release scenarios. Keep the runtime version-conflict and staged-package integrity
checks in place; they run during validation and publication.

## Installed-package validation

Compile against the minimum supported CMS dependencies and run installed-package smoke tests
against the latest release in each supported major.

The [package test project](src/Integrations.Umbraco.Tests) groups Core, Search and Commerce tests by mapping,
indexing, search, dashboard, tracking and compatibility, independently of the sample.
The [DemoStorefront test project](src/Integrations.Umbraco.DemoStorefront.Tests) covers sample mapping,
shopping/search rules and Razor encoding. Run it separately with:

```sh
dotnet test src/Integrations.Umbraco.DemoStorefront.Tests/Integrations.Umbraco.DemoStorefront.Tests.csproj
```

Both projects run with the default solution command above. These tests need no running
Umbraco site or Relewise API. They do not replace installed-package and live integration checks.

## Testing distributed cache exports

Follow [Umbraco's load balancing guidance](https://docs.umbraco.com/umbraco-cms/run-in-production/infrastructure-and-ops/server-setup/load-balancing).
Use an isolated dataset and a staging topology matching Live. Keep the two tests separate.

1. For a Deploy transfer, use two environments with separate databases and datasets. Enable
   `UseContentCacheNotifications` on the receiver. Transfer a page and an edit, then verify the
   received title and node key in the receiving dataset without a manual export.
2. Within the receiver, run at least two CMS instances with the same SQL Server database and
   dataset, separate local caches and distinct instance identities. Enable cache notifications
   on each. Check the effective `IServerRoleAccessor.CurrentServerRole` on each instance and
   wait for a test edit to reach both published caches before measuring traffic.
3. Record per-instance cache notifications and outbound tracking requests. Correlate by node
   key and verify the final title in the dataset. With one publisher, only that instance should
   send the refresh. Count retries, availability queries and verification reads separately.
4. For several pinned publishers, enable exports on exactly one. Edit on another instance.
   Verify that the chosen publisher sends the update and the editing instance sends no refresh.
   Also check permanent deletion on the editor, which uses a separate notification.
5. On a disposable setup with automatic election, stop the publisher. If the remaining node
   accepts changes while still a subscriber, publish a uniquely titled edit during that window.
   Check the role, published cache, outbound requests and destination after election. Without
   publishing again, verify that the promoted node exports the latest title. Count any repeated
   updates for other recent keys. Check a new edit after election. Avoid assuming a fixed delay.
6. Send a burst of 101 saves and publishes from the other node. Repeat with edits and compare
   each final title with the CMS. Count tracking requests and occurrences of each key in the
   update payloads. A short uninterrupted burst should fit in two batches. Slower bursts may
   cross the quiet period or maximum wait and produce additional requests.
7. Simulate a role lookup failure while the subscriber is waiting for promotion. Verify that
   polling resumes without another edit. On the publisher, change roles during mapping and
   while a tracking request is pending. Count canceled attempts separately from accepted
   writes and verify that the new owner delivers current content. Repeat with a partial batch
   and check that the interrupted writer resumes only unconfirmed pages.
8. Return an unknown role at flush time and verify automatic replay without a new edit.
   Keep the role unreadable beyond the replay window. After ownership returns, verify that
   manual recovery sends only unconfirmed pages, skips expired subscriber copies and sends
   no further requests on a second retry.
9. Start with an unknown role, receive a full replay window of distinct keys and become a
   subscriber. Once those copies expire, confirm that a new publisher failure remains
   recoverable. Interrupt a branch refresh and change roles during a retry or a new edit.
   Verify that the local writer sends the branch once and that the next poll sends nothing.

On hosted Cloud, inspect each instance's logs and repeat the transfer after a restart.
A local shared-database test cannot verify the platform's routing, Redis or restart behavior.

## Mapping regression coverage

Exercise extraction helpers with representative published models. Block List/Block Grid tests
can use fake `IPublishedElement` and `IPublishedProperty` values. Exercise mapper/export services
in an Umbraco test host for real context creation, culture selection and metadata behavior;
do not construct mapping contexts through reflection.

Cover these cases when changing mapping or converters:

- Ordinary fields, empty/missing values, unknown editors and stable output types/order.
- Block List single/list values, Block Grid areas, and nested lists/grids.
- Hidden blocks and hidden parents with otherwise visible children.
- Published cultures, missing translations and ancestor publication changes.
- Rich-text spacing/entities and exclusion of script/style text, settings and raw object values.
- Removal of the last source value, delta/full update policies and cancellation.

Inspect exported IDs, metadata, languages, field types and values in a dedicated test Dataset.
Verify installation, delta/full exports, search and tracking against the built package.
Use the maintained [DemoStorefront](samples/Integrations.Umbraco.DemoStorefront/README.md) for UI examples
and browser checks; do not add a separate frontend test suite.

## Prepared-field mapping internals

Core owns the mapping collection; Search supplies implementations that consume Umbraco
Search fields through the internal bridge.
[`DataMapping.PreparedConversion`](src/Integrations.Umbraco/Mapping/DataMapping.cs) is an executable
callback installed by `FromIndexField()`: during export it obtains prepared inputs and
returns a `DataValue?` using default or custom conversion. It is neither stored Data nor a
cached conversion result.

[`SearchFieldCatalog`](src/Integrations.Umbraco.Search/SearchFieldCatalog.cs) checks for this callback
to reject schema-based type inference for prepared Data. It does not execute the callback while resolving query fields; callers
must supply the stored type/key through `provider.MapData<T>()`. See the
[query-binding guide](docs/search.md#querying-the-exported-data).

## Code style and documentation

C# namespaces must match their folders, and using directives must follow the shared
[EditorConfig](.editorconfig) ordering. CI verifies both. Before submitting, run:

```sh
dotnet format Relewise.Integrations.Umbraco.slnx --verify-no-changes --diagnostics IDE0005 IDE0065 IDE0130 --severity info
```

Keep documentation changes alongside their implementation. Use relative Markdown links,
keep examples consistent with the implementation, and build the sample when changing
mapping examples. GitHub renders the guides directly; no documentation deployment is required.
