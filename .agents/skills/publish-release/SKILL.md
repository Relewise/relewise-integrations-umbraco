---
name: publish-release
description: Assess and publish coordinated Core/Search/Commerce NuGet releases for selected Umbraco majors. Compare each profile with its last published source, recommend version changes, deliver missing version bumps through a PR, validate without publishing, and publish or retry approved releases. Do not use for ordinary dependency upgrades or publish merely because this skill is loaded.
---

# Publish a release

Read [CONTRIBUTING.md](../../../CONTRIBUTING.md#releases) and the current
[publishing workflow](../../../.github/workflows/publish.yml). Paths in those links are relative to this skill folder.
Use the repository's GitHub remote; preserve unrelated local changes. Release only commits merged into `main`.
The helpers in `scripts` implement workflow mechanics, not version-bump recommendations.

The skill is the normal entry point for the complete release, including publication of the GitHub release.
For example: `Publish the new Core feature across all supported Umbraco majors` or `Publish a patch release for Umbraco 17`.
Every publication request includes the assessment and props-version checks below; the user need not request those separately
or supply workflow inputs. Choose the tag and write release notes based on the assessed changes.

## Assess

1. Determine whether the user wants a release assessment, validation without publishing, publication or a retry.
   A release assessment recommends scope and versions without editing files or publishing anything.
   Resolve the requested majors; distinguish an explicit v17-only request from a request to release all affected majors.
   Inspect `Directory.Build.props` and the selected package projects. Each profile shares one version across
   its packages. All profiles include Core, Search and Commerce.
2. For each candidate major, find the latest relevant NuGet versions of all its package IDs, including unlisted versions
   and partially published releases. Read the published nuspec's repository commit and the corresponding GitHub release
   manifest when available. Older releases use numeric tags; verify their source against Git history if the nuspec lacks
   provenance. First releases have no baseline. Never use only the most recent GitHub release for every major.
3. Compare that profile's published source with the proposed `main` commit. Examine shared code, conditional compilation,
   profile dependencies, transitive package changes and dashboard assets. Sample/test/docs-only changes normally do not
   warrant a package release, but packaged README/license/assets can change package contents. Do not infer impact solely
   from changed paths or assume a common commit means all profiles are affected. If a baseline cannot be established,
   report the uncertainty and resolve it before claiming a profile is unaffected.
4. Present a compact table: major, published Core/Search/Commerce versions, proposed version, change impact and release/skip reason.
   Recommend a patch for compatible fixes or a minor for compatible features. Check public API compatibility; flag breaking
   changes rather than disguising them as a minor. Versions need not have matching minor/patch numbers across majors.
   Respect explicit scope: do not add other majors to a v17-only publication; flag any shared changes still awaiting release.
5. Read the declared versions from the release commit on `main`, not from an open PR or the local working tree.
   Reuse appropriate, available versions already bumped in an implementation PR; do not increment them again.
   If the required implementation or version bump is still unmerged, stop before publication and report the prerequisite.
   An existing version is not permission to overwrite it: identical source **and payload** may be retried; different content
   requires a new version. NuGet versions are immutable. Avoid reusing a version even if its public index visibility lags.

## Prepare changes when needed

Edit only the selected `RelewisePackageVersion` declarations; no version-bump script is needed. Leave unrelated majors alone.
Include necessary user-facing docs/dependency adjustments. Deliver these changes through a normal PR and the existing
Trello delivery workflow. Stop before publication until the PR is reviewed and merged; a release request does not authorize
merging it. After merge, reassess `main` and continue within the user's authorized release scope. Do not treat an open PR
as an alternative release source. A successful validation run does not publish anything.

## Validate and publish

Use a single shared tag such as `release-2026-12-10` (then `.2`, `.3` for additional releases that day).
The workflow generates the title from the selected package versions, highest major first.
For example, a single-profile release might be `v17.1.1` and a three-profile release `v19.0.0 / v18.4.0 / v17.1.0`.
Choose an unused tag for a new release and reuse the original tag for a retry.
Release notes must identify the selected profiles and explain changes since
their respective baselines; do not use GitHub's previous-release comparison as the sole source for selective release notes.
Stable v19 publication requires stable CMS dependencies; do not silently turn an RC into a stable release.

Before dispatching a validation, publication or retry, run the release regression tests locally from the
repository root using Python 3.11 or later. Use `python3` if that is the Python executable on your system.

```sh
python -B -m unittest discover -s .agents/skills/publish-release/scripts -b
```

Confirm that the tests ran and passed. If discovery finds no tests or any test fails, resolve the issue
and rerun the suite before dispatching the workflow.

Dispatch the workflow from `main`. Use `publish=false` to validate without publishing, for example after workflow changes
or before the first release. This builds, tests, packs and checks for NuGet conflicts without creating a release or
publishing packages. Publication runs the same checks before pushing, so a separate validation run is optional. Dispatch through
`gh workflow run publish.yml --ref main --json`, supplying a JSON file on stdin with `profiles`, `tag`, `notes`
and `publish`. Use structured JSON, not shell interpolation of notes. Each new release validates the main commit selected
by that run. Validation creates workflow artifacts, but no Git tags, GitHub releases or NuGet publications.

Only dispatch with `publish=true` when publication of that concrete scope is authorized. Creating this skill or asking for
a simulation does not authorize an actual release. Wait for completion, inspect the job summary and the shared release
manifest, and verify every selected package ID/version on NuGet. Complete the GitHub release through the workflow; do not stop at a
draft or ask the user to fill in the Actions form. A draft is temporary staging for recovery, not an additional approval
step. Do not request publication approval again when the existing authorization covers the assessed scope.
Report the published package versions, GitHub release URL and exact source commit.

## Recovery

If publication partly succeeds, retain the draft release, tag, manifest and package assets. Retry the same tag and exact
profile selection. The workflow recovers the original commit and packages, even if main has advanced, verifies their
checksums, skips already-published matching packages and pushes only missing ones. It publishes the GitHub release only
after all selected packages are observable on NuGet. Do not bump versions to recover a transport failure.

For a conflict, stop and inspect identity, repository commit and payload differences; do not use `--skip-duplicate` to hide
it. For NuGet/GitHub errors, fix the connection or permissions and retry the preserved release. Do not delete staged assets
or endlessly rerun a persistent error. Missing/corrupt staged assets or a missing manifest stop recovery: inspect the
original run and NuGet state before any manual cleanup; do not automatically rebuild or overwrite the draft.
Keep NuGet trusted publishing configured for `publish.yml`; the workflow uses
a short-lived credential, not a checked-in key.
