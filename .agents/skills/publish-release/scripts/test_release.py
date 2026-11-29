"""Offline release simulations: no GitHub writes, NuGet uploads or credentials."""

import io
import itertools
import json
import os
import subprocess
import sys
import tempfile
import unittest
import urllib.error
import zipfile
from contextlib import redirect_stdout
from pathlib import Path
from unittest.mock import patch

import release

COMMIT = "a" * 40
VERSIONS = {"17": "17.1.1", "18": "18.4.1", "19": "19.0.1"}
PROPS = (
    "<Project>"
    + "".join(
        f"""<PropertyGroup Condition="'$(UmbracoMajorVersion)' == '{major}'">
<RelewisePackageVersion>{version}</RelewisePackageVersion></PropertyGroup>"""
        for major, version in VERSIONS.items()
    )
    + "</Project>"
)


def make_plan(profiles=("17", "18", "19")):
    return {
        "schema": 1,
        "repository": "example/integration",
        "tag": "release-2026-12-10",
        "commit": COMMIT,
        "versions": {major: VERSIONS[major] for major in profiles},
    }


def package(item, commit=COMMIT, payload=b"assembly", signed=False):
    stream = io.BytesIO()
    with zipfile.ZipFile(stream, "w") as archive:
        archive.writestr(
            "example.nuspec",
            f"""<package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd">
<metadata><id>{item["id"]}</id><version>{item["version"]}</version>
<repository type="git" commit="{commit}" /></metadata></package>""",
        )
        archive.writestr("lib/net10.0/example.dll", payload)
        archive.writestr("[Content_Types].xml", "signed container" if signed else "container")
        archive.writestr("package/services/metadata/core-properties/random.psmdcp", "timestamps")
        if signed:
            archive.writestr(".signature.p7s", b"repository signature")
    return stream.getvalue()


class ReleaseTests(unittest.TestCase):
    def setUp(self):
        output = redirect_stdout(io.StringIO())
        output.__enter__()
        self.addCleanup(output.__exit__, None, None, None)
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.output = Path(self.temp.name)
        self.patch_output = patch.object(release, "OUTPUT", self.output)
        self.patch_output.start()
        self.addCleanup(self.patch_output.stop)

    def seed(self, plan):
        for item in release.package_entries(plan):
            (self.output / item["file"]).write_bytes(package(item))

    def test_release_lookup_finds_a_draft_by_pending_tag(self):
        draft = {"draft": True, "assets": [], "target_commitish": COMMIT}
        with patch.object(
            release,
            "run",
            side_effect=[json.dumps({"data": {"repository": {"release": {"databaseId": 42}}}}), json.dumps(draft)],
        ) as runner:
            self.assertEqual(draft, release.github_release("example/integration", "release-2026-12-10"))
        self.assertEqual(("gh", "api", "graphql"), runner.call_args_list[0].args[:3])
        self.assertEqual(("gh", "api", "repos/example/integration/releases/42"), runner.call_args.args)

    def test_missing_release_is_distinguished_from_a_github_failure(self):
        with patch.object(release, "run", return_value=json.dumps({"data": {"repository": {"release": None}}})):
            self.assertIsNone(release.github_release("example/integration", "release-2026-12-10"))
        with patch.object(release, "run", side_effect=RuntimeError("GitHub authentication failed")):
            with self.assertRaisesRegex(RuntimeError, "authentication"):
                release.github_release("example/integration", "release-2026-12-10")

    def test_cli_build_uses_only_selected_profiles_and_stops_at_first_failure(self):
        for profiles in (("17",), ("17", "19"), ("17", "18", "19")):
            plan = make_plan(profiles)
            (self.output / "plan.json").write_text(json.dumps(plan), encoding="utf-8")
            with patch.object(sys, "argv", ["release.py", "build"]), patch.object(release, "run", return_value=COMMIT):
                with patch.object(release, "build") as builder:
                    release.main()
                    self.assertEqual(list(profiles), [call.args[1] for call in builder.call_args_list])
                with patch.object(release, "build", side_effect=RuntimeError("build failed")) as builder:
                    with self.assertRaisesRegex(RuntimeError, "build failed"):
                        release.main()
                    self.assertEqual(1, builder.call_count)

    def test_all_seven_profile_selections_publish_only_the_selected_pairs(self):
        for count in (1, 2, 3):
            for profiles in itertools.combinations(VERSIONS, count):
                with self.subTest(profiles=profiles), tempfile.TemporaryDirectory() as folder:
                    with (
                        patch.object(release, "OUTPUT", Path(folder)),
                        patch.object(release, "fetch", return_value=None),
                    ):
                        plan = make_plan(profiles)
                        for item in release.package_entries(plan):
                            (release.OUTPUT / item["file"]).write_bytes(package(item))
                        manifest = release.check(plan)
                        self.assertEqual(count * 2, len(manifest["packages"]))
                        self.assertEqual(set(profiles), set(manifest["versions"]))

    def test_profile_input_does_not_silently_expand_or_accept_invalid_values(self):
        self.assertEqual(["17"], release.parse_profiles("17"))
        self.assertEqual(["17", "19"], release.parse_profiles("19, 17"))
        for value in ("", "17,", "17,17", "16", "all", "17; echo secret"):
            with self.subTest(value=value), self.assertRaises(ValueError):
                release.parse_profiles(value)

    def test_versions_are_read_from_each_profile_without_tag_overrides(self):
        self.assertEqual(VERSIONS, release.read_versions(PROPS, ["17", "18", "19"]))
        self.assertEqual({"17": "17.1.1"}, release.read_versions(PROPS, ["17"]))
        for invalid in ("18.1.0", "17.01.0", "17.1.0+build", "17.1.0-rc.01"):
            with self.subTest(version=invalid), self.assertRaises(ValueError):
                release.read_versions(PROPS.replace("17.1.1", invalid), ["17"])

    def test_repository_profile_declarations_can_be_read(self):
        props = Path(__file__).resolve().parents[4] / "Directory.Build.props"
        self.assertEqual({"17", "18", "19"}, set(release.read_versions(props.read_text(), ["17", "18", "19"])))

    def test_shared_tags_accept_same_day_sequences_but_not_package_versions(self):
        for tag in ("release-2026-12-10", "release-2026-12-10.2", "release-2026-12-10.10"):
            release.validate_tag(tag)
        for tag in ("17.1.1", "release-2026-02-30", "release-2026-12-10.1", "release-2026-12-10.02"):
            with self.subTest(tag=tag), self.assertRaises(ValueError):
                release.validate_tag(tag)

    def test_existing_signed_package_is_accepted_only_when_payload_and_source_match(self):
        item = release.package_entries(make_plan(("17",)))[0]
        original = package(item)
        with patch.object(release, "fetch", return_value=package(item, signed=True)):
            self.assertEqual("already published (verified)", release.nuget_status(original, item, COMMIT))
        for conflicting in (package(item, commit="b" * 40), package(item, payload=b"different assembly")):
            with patch.object(release, "fetch", return_value=conflicting), self.assertRaises(ValueError):
                release.nuget_status(original, item, COMMIT)

    def test_changed_dependencies_or_dashboard_are_conflicts_even_with_the_same_assembly(self):
        item = release.package_entries(make_plan(("17",)))[0]
        original = package(item)
        for changed_path in ("example.nuspec", "App_Plugins/Relewise/dashboard.js"):
            stream = io.BytesIO()
            with zipfile.ZipFile(io.BytesIO(original)) as source, zipfile.ZipFile(stream, "w") as target:
                for name in source.namelist():
                    content = source.read(name)
                    if name == changed_path:
                        content = content.replace(b"</metadata>", b"<dependencies><group /></dependencies></metadata>")
                    target.writestr(name, content)
                if changed_path.startswith("App_Plugins"):
                    target.writestr(changed_path, b"changed dashboard")
            with patch.object(release, "fetch", return_value=stream.getvalue()), self.assertRaises(ValueError):
                release.nuget_status(original, item, COMMIT)

    def test_a_conflict_in_the_last_package_prevents_all_release_writes(self):
        plan = make_plan()
        self.seed(plan)
        last = release.package_entries(plan)[-1]

        def existing(url):
            return package(last, commit="b" * 40) if last["file"].lower() in url else None

        with patch.object(release, "fetch", side_effect=existing), patch.object(release, "stage") as stage:
            with self.assertRaises(ValueError):
                release.publish(plan)
            stage.assert_not_called()

    def test_validation_checks_packages_without_mutating_github_or_nuget(self):
        plan = make_plan(("17",))
        self.seed(plan)
        with patch.object(release, "fetch", return_value=None), patch.object(release, "run") as run:
            release.check(plan)
            run.assert_not_called()
        self.assertTrue((self.output / release.MANIFEST).exists())

    def test_unselected_artifacts_are_rejected(self):
        self.seed(make_plan())
        with self.assertRaises(ValueError):
            release.check(make_plan(("17",)))

    def test_transient_and_authentication_http_errors_are_not_treated_as_missing_packages(self):
        for code in (401, 403, 429, 500):
            error = urllib.error.HTTPError("https://example", code, "failure", {}, None)
            with patch.object(release.urllib.request, "urlopen", side_effect=error):
                with self.subTest(code=code), self.assertRaises(urllib.error.HTTPError):
                    release.fetch("https://example")
            error.close()
        missing = urllib.error.HTTPError("https://example", 404, "missing", {}, None)
        with patch.object(
            release.urllib.request,
            "urlopen",
            side_effect=missing,
        ):
            self.assertIsNone(release.fetch("https://example"))
        missing.close()

    def test_resume_downloads_exact_staged_bytes_without_rebuilding(self):
        plan = make_plan(("17",))
        self.seed(plan)
        with patch.object(release, "fetch", return_value=None):
            manifest = release.check(plan)
        assets = {item["file"]: (self.output / item["file"]).read_bytes() for item in manifest["packages"]}
        plan["staged"] = manifest
        with patch.object(release, "download_asset", side_effect=lambda repo, tag, name: assets[name]):
            with patch.object(release, "run") as run:
                release.build(plan, "17")
                run.assert_not_called()
        with patch.object(release, "download_asset", return_value=b"corrupt"):
            with self.assertRaises(ValueError):
                release.build(plan, "17")

    def test_missing_staged_package_stops_recovery_without_rebuilding(self):
        plan = make_plan(("17",))
        self.seed(plan)
        with patch.object(release, "fetch", return_value=None):
            plan["staged"] = release.check(plan)
        with patch.object(release, "download_asset", side_effect=RuntimeError("Asset missing")):
            with patch.object(release, "run") as runner, self.assertRaisesRegex(RuntimeError, "Asset missing"):
                release.build(plan, "17")
        runner.assert_not_called()

    def test_resume_rejects_different_scope_versions_and_source(self):
        plan = make_plan(("17",))
        self.seed(plan)
        with patch.object(release, "fetch", return_value=None):
            manifest = release.check(plan)
        release.validate_manifest(manifest, plan)
        for key, value in (("versions", VERSIONS), ("commit", "b" * 40), ("repository", "other/repo")):
            changed = {**plan, key: value}
            with self.subTest(key=key), self.assertRaises(ValueError):
                release.validate_manifest(manifest, changed)

    def test_partial_publication_is_resumed_and_a_completed_release_is_a_noop(self):
        plan = make_plan(("17",))
        self.seed(plan)
        items = release.package_entries(plan)
        published = {items[0]["file"].lower(): package(items[0], signed=True)}
        calls = []

        def fetch(url):
            return published.get(url.rsplit("/", 1)[-1])

        def run(*args):
            calls.append(args)
            if args[:3] == ("dotnet", "nuget", "push"):
                item = next(item for item in items if item["file"] == Path(args[3]).name)
                published[item["file"].lower()] = package(item, signed=True)
            return ""

        with patch.object(release, "fetch", side_effect=fetch), patch.object(release, "run", side_effect=run):
            with patch.object(release, "stage", return_value={"draft": True}):
                with patch.dict(os.environ, {"NUGET_TOKEN": "offline-test"}):
                    release.publish(plan)
        pushes = [args for args in calls if args[:3] == ("dotnet", "nuget", "push")]
        self.assertEqual([items[1]["file"]], [Path(args[3]).name for args in pushes])
        self.assertEqual(("gh", "release", "edit"), calls[-1][:3])
        with patch.object(release, "fetch", side_effect=fetch), patch.object(release, "run") as run:
            with patch.object(release, "stage", return_value={"draft": False}):
                release.publish(plan)
                run.assert_not_called()

    def test_a_failed_upload_leaves_the_release_draft_and_can_be_retried(self):
        plan = make_plan(("17",))
        self.seed(plan)
        with patch.object(release, "fetch", return_value=None), patch.object(release.time, "sleep"):
            with patch.object(release, "stage", return_value={"draft": True}):
                with patch.object(release, "run", side_effect=RuntimeError("upload unavailable")) as run:
                    with patch.dict(os.environ, {"NUGET_TOKEN": "offline-test"}):
                        with self.assertRaisesRegex(RuntimeError, "retry this release tag"):
                            release.publish(plan)
        self.assertEqual(1, run.call_count)

    def test_lost_push_response_is_accepted_after_verifying_nuget_content(self):
        plan = make_plan(("17",))
        self.seed(plan)
        published = {}

        def fetch(url):
            return published.get(url.rsplit("/", 1)[-1])

        def run(*args):
            if args[:3] == ("dotnet", "nuget", "push"):
                name = Path(args[3]).name
                published[name.lower()] = (self.output / name).read_bytes()
                raise RuntimeError("Response lost after upload")
            return ""

        with (
            patch.object(release, "fetch", side_effect=fetch),
            patch.object(release, "run", side_effect=run) as runner,
            patch.object(release, "stage", return_value={"draft": True}),
            patch.dict(os.environ, {"NUGET_TOKEN": "offline-test"}),
        ):
            release.publish(plan)
        self.assertEqual(2, len(published))
        self.assertEqual(("gh", "release", "edit"), runner.call_args.args[:3])

    def test_preview_release_is_marked_as_prerelease(self):
        plan = make_plan(("19",))
        plan["versions"]["19"] = "19.1.0-rc.1"
        self.seed(plan)
        packages = {
            item["file"].lower(): (self.output / item["file"]).read_bytes() for item in release.package_entries(plan)
        }
        with (
            patch.object(release, "fetch", side_effect=lambda url: packages[url.rsplit("/", 1)[-1]]),
            patch.object(release, "stage", return_value={"draft": True}),
            patch.object(release, "run") as runner,
        ):
            release.publish(plan)
        self.assertIn("--prerelease=true", runner.call_args.args)

    def test_cli_failures_do_not_echo_the_nuget_key(self):
        result = subprocess.CompletedProcess(args=[], returncode=1, stdout="", stderr="invalid sensitive-key")
        with (
            patch.dict(os.environ, {"NUGET_TOKEN": "sensitive-key"}),
            patch.object(release.subprocess, "run", return_value=result),
            self.assertRaises(RuntimeError) as raised,
        ):
            release.run("dotnet", "nuget", "push", "--api-key", "sensitive-key")
        self.assertNotIn("sensitive-key", str(raised.exception))

    def test_manifest_is_uploaded_after_all_packages_and_before_any_push(self):
        plan = make_plan(("17",))
        self.seed(plan)
        with patch.object(release, "fetch", return_value=None):
            manifest = release.check(plan)
        with patch.object(release, "github_release", return_value=None):
            with patch.dict(os.environ, {"RELEASE_TITLE": "Fix exports", "RELEASE_NOTES": "Fix publication."}):
                with patch.object(release, "run") as run:
                    release.stage(plan, manifest)
        self.assertEqual(4, run.call_count)
        self.assertEqual(release.MANIFEST, Path(run.call_args.args[4]).name)

    def test_an_incomplete_existing_release_is_not_repaired_or_overwritten(self):
        plan = make_plan(("17",))
        for draft in (True, False):
            with patch.object(release, "github_release", return_value={"draft": draft, "assets": []}):
                with patch.object(release, "run", return_value=COMMIT) as runner:
                    with self.assertRaisesRegex(ValueError, "no package manifest"):
                        release.plan_release(plan["repository"], plan["tag"], ["17"])
                    with self.assertRaisesRegex(ValueError, "no package manifest"):
                        release.stage(plan, {})
                    self.assertEqual([("git", "rev-parse", "HEAD")], [call.args for call in runner.call_args_list])

    def test_plan_uses_original_commit_on_retry_even_after_main_advances(self):
        # Real Git history exercises tag/source selection, rather than mocking that decision.
        repo = self.output / "repo"
        repo.mkdir()
        git_config = patch.dict(os.environ, {"GIT_CONFIG_COUNT": "0"})
        git_config.start()
        self.addCleanup(git_config.stop)
        props = PROPS.encode()

        def git(*args):
            return subprocess.check_output(("git", "-C", str(repo), *args), text=True).strip()

        git("init", "--initial-branch=main")
        git("config", "user.email", "test@example.com")
        git("config", "user.name", "Release test")
        git("config", "core.autocrlf", "false")
        (repo / "Directory.Build.props").write_bytes(props)
        git("add", ".")
        git("commit", "-m", "Initial release")
        first = git("rev-parse", "HEAD")
        git("commit", "--allow-empty", "-m", "Next change")
        git("update-ref", "refs/remotes/origin/main", "HEAD")
        initial = {**make_plan(("17",)), "commit": first}
        manifest = {**initial, "packages": [{**item, "sha256": "a" * 64} for item in release.package_entries(initial)]}
        draft = {"draft": True, "assets": [{"name": release.MANIFEST}], "target_commitish": first}
        previous = Path.cwd()
        try:
            os.chdir(repo)
            with patch.object(release, "github_release", return_value=draft):
                with patch.object(release, "download_asset", return_value=json.dumps(manifest).encode()):
                    plan = release.plan_release("example/integration", initial["tag"], ["17"])
                    self.assertEqual(first, plan["commit"])
                    git("tag", initial["tag"], "HEAD")
                    with self.assertRaisesRegex(ValueError, "no longer matches"):
                        release.plan_release("example/integration", initial["tag"], ["17"])
        finally:
            os.chdir(previous)


if __name__ == "__main__":
    unittest.main()
