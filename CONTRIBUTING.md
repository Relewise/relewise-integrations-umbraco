# Contributing

Follow [AGENTS.md](AGENTS.md) for code style, public API compatibility and delivery checks.
Package-user troubleshooting belongs in the [public guide](docs/validation-and-troubleshooting.md);
repository build, test and packaging instructions belong here.

## Build and test

From the repository root, run the solution's backend tests:

```sh
dotnet test Relewise.Integrations.Umbraco.slnx
```

The default build targets Umbraco 19, including Search and DemoStorefront. Core and Search each share
one source project with separate build profiles for each supported CMS major:

```sh
dotnet test src/Integrations.Umbraco.Tests/Integrations.Umbraco.Tests.csproj -c Release -p:UmbracoMajorVersion=17
dotnet test src/Integrations.Umbraco.Tests/Integrations.Umbraco.Tests.csproj -c Release -p:UmbracoMajorVersion=18
```

These profiles compile against the matching CMS APIs and isolate their outputs. Use the same
`UmbracoMajorVersion` property when packing the Core and Search projects.
DemoStorefront requires the default v19 profile.

## Releases

Core (`Relewise.Integrations.Umbraco`) and Search (`Relewise.Integrations.Umbraco.Search`) share
one package version per Umbraco build profile, declared by `RelewisePackageVersion` in
[`Directory.Build.props`](Directory.Build.props). The major identifies the supported CMS major;
minor increments add compatible features and patch increments contain compatible fixes.
Different profiles have independent minor/patch numbers. Maintain the versions in the implementation
PR, or a separate version-update PR, and merge before releasing. No version-bump script is required.

Use the repository's [publish-release skill](.agents/skills/publish-release/SKILL.md) to assess
changes, recommend versions and perform the following process. The skill compares each profile
against its own last published source; the latest GitHub release may cover a different profile.
Release only affected/requested majors. A v17-only fix normally bumps only the v17 declaration and
publishes its Core/Search pair. A shared fix can bump all three profiles in one PR.

After merging into `main`:

1. Open **Actions → Publish NuGet release → Run workflow**, selecting branch `main`.
2. Set `profiles` explicitly, e.g. `17` or `17,18,19`. Supply one shared tag such as
   `release-2026-12-10`, a descriptive title such as `Umbraco 17: export fixes`, and release notes.
   Use `.2`, `.3`, etc. for additional releases on the same date. The tag identifies the shared
   source commit, not a NuGet version. Notes should explain the changes for each selected profile.
3. Optionally leave `publish` unchecked to validate without publishing, e.g. before the first release or after workflow changes.
   All selected profiles build and run their package tests;
   the v19 profile also tests DemoStorefront. The workflow packs both packages per profile and
   checks NuGet for conflicts. This validation run creates workflow artifacts, but no Git tags, releases
   or NuGet packages. Review the job summary and logs.
4. Run with `publish` checked when ready to publish. The workflow
   reads versions from the source commit's props file; the release tag cannot override them.
   All selected builds and conflict checks must succeed before any package is pushed.
5. Verify the completed run, NuGet package links and the shared GitHub release. It lists the
   selected profile versions and contains their package files and `release-manifest.json` with
   the source commit and checksums. Other profiles are not published or implicitly selected.

The workflow requires GitHub release-write access and the NuGet trusted-publishing policy for
`publish.yml`; it obtains a short-lived NuGet credential through `NuGet/login`. Publication is
explicit, not triggered by ordinary merges or by manually publishing a GitHub release.
If any selected package is a prerelease, the GitHub release is marked as a prerelease.
The workflow leaves GitHub's existing “Latest” designation unchanged.

### Existing versions and recovery

NuGet versions cannot be overwritten. An existing package is skipped only when its ID, version,
source commit and package payload match. The comparison ignores repository signatures and ZIP/OPC
container metadata added during packaging/signing; it includes assemblies, dependencies, dashboard
assets and documentation. A conflicting version stops the whole selection before new pushes begin:
correct the version in a PR or remove an unaffected profile from the release selection.

Publishing multiple packages is not atomic. Before pushing, the workflow stages every package and
the manifest in a draft GitHub release. If a push fails or NuGet indexing takes longer than the
bounded verification period, keep those assets and rerun the same tag and exact profile selection.
The retry uses the original commit and checksum-verified package bytes, even if `main` has advanced;
it skips verified existing packages and publishes only missing ones. Do not bump versions merely
to retry a transport failure. The GitHub release remains a draft until every package is available.

Missing/corrupt staged assets or a missing manifest stop recovery. Inspect the original run and
NuGet state before manual cleanup; the workflow does not repair or overwrite an incomplete draft.
Never replace/delete the manifest or package assets of a partially published release. A completed
release can be rerun safely; conflicts, missing/corrupt assets and service errors fail explicitly.

Run the offline release simulations from the repository root with Python 3.10 or newer:

```sh
python -m unittest discover -s .agents/skills/publish-release/scripts -p 'test_*.py' -v
```

These tests use temporary packages and simulated services; they do not publish anything.

## Installed-package validation

Compile against the minimum supported CMS dependencies and run installed-package smoke tests
against the latest release in each supported major.

The [package test project](src/Integrations.Umbraco.Tests) groups Core and Search tests by mapping,
indexing, search, dashboard, tracking and compatibility, independently of the sample.
The [DemoStorefront test project](src/Integrations.Umbraco.DemoStorefront.Tests) covers sample mapping,
shopping/search rules and Razor encoding. Run it separately with:

```sh
dotnet test src/Integrations.Umbraco.DemoStorefront.Tests/Integrations.Umbraco.DemoStorefront.Tests.csproj
```

Both projects run with the default solution command above. These tests need no running
Umbraco site or Relewise API. They do not replace installed-package and live integration checks.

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
