"""Release workflow mechanics. Version assessment and edits belong to the release skill."""

import argparse
import datetime
import hashlib
import io
import json
import os
import re
import subprocess
import time
import urllib.error
import urllib.request
import xml.etree.ElementTree as ET
import zipfile
from pathlib import Path

PACKAGES = ("Integrations.Umbraco", "Integrations.Umbraco.Search", "Integrations.Umbraco.Commerce")
SUPPORTED_MAJORS = ("17", "18", "19")
OUTPUT = Path(os.environ.get("RELEASE_OUTPUT", "artifacts/release"))
MANIFEST = "release-manifest.json"
NUGET = "https://api.nuget.org/v3-flatcontainer"
NUGET_INDEX_TIMEOUT_SECONDS = 20 * 60
NUGET_POLL_SECONDS = 30


def run(*args):
    result = subprocess.run(args, capture_output=True, text=True, check=False)
    if result.returncode:
        # Do not include arguments: publishing passes a short-lived credential to dotnet.
        message = f"{args[0]} failed:\n{result.stdout}\n{result.stderr}"
        secret = os.environ.get("NUGET_TOKEN")
        raise RuntimeError(message.replace(secret, "***") if secret else message)
    return result.stdout.strip()


def fetch(url):
    try:
        request = urllib.request.Request(url, headers={"User-Agent": "relewise-umbraco-release"})
        with urllib.request.urlopen(request, timeout=60) as response:
            return response.read()
    except urllib.error.HTTPError as error:
        if error.code == 404:
            return None
        raise


def github_release(repository, tag):
    owner, name = repository.split("/")
    # REST's tag endpoint omits drafts. GraphQL also resolves their pending tag names.
    query = """query($owner: String!, $name: String!, $tag: String!) {
      repository(owner: $owner, name: $name) { release(tagName: $tag) { databaseId } }
    }"""
    response = json.loads(
        run(
            "gh",
            "api",
            "graphql",
            "-f",
            f"query={query}",
            "-f",
            f"owner={owner}",
            "-f",
            f"name={name}",
            "-f",
            f"tag={tag}",
        )
    )
    found = response["data"]["repository"]["release"]
    if found is None:
        return None
    return json.loads(run("gh", "api", f"repos/{repository}/releases/{found['databaseId']}"))


def download_asset(repository, tag, name):
    # gh handles authenticated asset downloads, including draft releases.
    result = subprocess.run(
        ("gh", "release", "download", tag, "--repo", repository, "--pattern", name, "--output", "-"),
        capture_output=True,
        check=False,
    )
    if result.returncode:
        raise RuntimeError(f"Cannot download staged asset {name}: {result.stderr.decode()}")
    return result.stdout


def parse_profiles(value):
    profiles = [part.strip() for part in value.split(",")]
    if len(set(profiles)) != len(profiles) or any(p not in SUPPORTED_MAJORS for p in profiles):
        raise ValueError(f"Select unique Umbraco majors from {','.join(SUPPORTED_MAJORS)}.")
    return sorted(profiles, key=int)


def validate_tag(tag):
    match = re.fullmatch(r"release-(\d{4}-\d{2}-\d{2})(?:\.([2-9]|[1-9]\d+))?", tag)
    if not match:
        raise ValueError("Use release-YYYY-MM-DD, optionally followed by .2, .3, etc.")
    datetime.date.fromisoformat(match[1])


def read_versions(xml, profiles):
    root = ET.fromstring(xml)
    versions = {}
    for major in profiles:
        matches = [
            group.findtext("RelewisePackageVersion")
            for group in root.findall("PropertyGroup")
            if re.fullmatch(rf"'\$\(UmbracoMajorVersion\)'\s*==\s*'{major}'", group.get("Condition", ""))
        ]
        if len(matches) != 1:
            raise ValueError(f"Expected exactly one package version for Umbraco {major}.")
        version = matches[0] or ""
        # Canonical versions avoid NuGet aliases such as 17.01.0, 17.1 or build metadata.
        if not re.fullmatch(rf"{major}\.(0|[1-9]\d*)\.(0|[1-9]\d*)(-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?", version):
            raise ValueError(f"Invalid package version for Umbraco {major}: {version}")
        if "-" in version and any(
            p.isdigit() and len(p) > 1 and p.startswith("0") for p in version.split("-", 1)[1].split(".")
        ):
            raise ValueError(f"Noncanonical prerelease version: {version}")
        versions[major] = version
    return versions


def package_entries(plan):
    entries = []
    for version in plan["versions"].values():
        for folder in PACKAGES:
            package = f"Relewise.{folder}"
            entries.append({"id": package, "version": version, "file": f"{package}.{version}.nupkg"})
    return entries


def validate_manifest(manifest, plan):
    for key in ("schema", "repository", "tag", "commit", "versions"):
        if manifest.get(key) != plan[key]:
            raise ValueError(f"Staged release differs in {key}; retry with its original tag and profiles.")
    expected = package_entries(plan)
    actual = manifest.get("packages", [])
    if [{key: item.get(key) for key in ("id", "version", "file")} for item in actual] != expected:
        raise ValueError("Staged package inventory does not match the selected profiles.")
    if any(not re.fullmatch(r"[0-9a-f]{64}", item.get("sha256", "")) for item in actual):
        raise ValueError("Staged package checksums are missing or invalid.")


def plan_release(repository, tag, profiles):
    validate_tag(tag)
    source = run("git", "rev-parse", "HEAD")
    release = github_release(repository, tag)
    manifest = None
    if release:
        if not any(asset["name"] == MANIFEST for asset in release["assets"]):
            raise ValueError("Existing release has no package manifest; inspect it before retrying.")
        manifest = json.loads(download_asset(repository, tag, MANIFEST))
        source = manifest["commit"]
    if not re.fullmatch(r"[0-9a-f]{40}", source):
        raise ValueError("A staged release must identify an exact source commit.")
    tag_exists = (
        subprocess.run(("git", "show-ref", "--verify", f"refs/tags/{tag}"), capture_output=True, check=False).returncode
        == 0
    )
    if tag_exists:
        tagged = run("git", "rev-parse", f"refs/tags/{tag}^{{commit}}")
        if release and tagged != source:
            raise ValueError("Release tag no longer matches the staged source commit.")
        source = tagged
    run("git", "merge-base", "--is-ancestor", source, "origin/main")
    versions = read_versions(run("git", "show", f"{source}:Directory.Build.props"), profiles)
    plan = {"schema": 1, "repository": repository, "tag": tag, "commit": source, "versions": versions}
    if manifest is not None:
        validate_manifest(manifest, plan)
        plan["staged"] = manifest
    return plan


def build(plan, major):
    version = plan["versions"][major]
    if "staged" in plan:
        for item in plan["staged"]["packages"]:
            if item["version"] != version:
                continue
            content = download_asset(plan["repository"], plan["tag"], item["file"])
            if hashlib.sha256(content).hexdigest() != item["sha256"]:
                raise ValueError(f"Staged asset checksum mismatch: {item['file']}")
            (OUTPUT / item["file"]).write_bytes(content)
        return

    properties = (
        f"-p:UmbracoMajorVersion={major}",
        "-p:ContinuousIntegrationBuild=true",
        f"-p:RepositoryCommit={plan['commit']}",
        "-p:RepositoryType=git",
    )
    project = "src/Integrations.Umbraco.Tests/Integrations.Umbraco.Tests.csproj"
    print(run("dotnet", "build", project, "-c", "Release", *properties), flush=True)
    print(run("dotnet", "test", project, "-c", "Release", "--no-build", *properties), flush=True)
    if major == "19":
        print(
            run(
                "dotnet",
                "test",
                "src/Integrations.Umbraco.DemoStorefront.Tests/Integrations.Umbraco.DemoStorefront.Tests.csproj",
                "-c",
                "Release",
                *properties,
            ),
            flush=True,
        )
    for folder in PACKAGES:
        print(
            run(
                "dotnet",
                "pack",
                f"src/{folder}/{folder}.csproj",
                "-c",
                "Release",
                "--no-build",
                "--output",
                str(OUTPUT),
                *properties,
            ),
            flush=True,
        )


def package_payload(content, item, commit):
    with zipfile.ZipFile(io.BytesIO(content)) as archive:
        files = archive.namelist()
        if len(set(files)) != len(files):
            raise ValueError("Package contains duplicate archive entries.")
        nuspecs = [name for name in files if name.endswith(".nuspec") and "/" not in name]
        if len(nuspecs) != 1:
            raise ValueError("Expected one package manifest.")
        metadata = ET.fromstring(archive.read(nuspecs[0]))
        # NuGet manifests may use a schema namespace; compare the actual metadata below.
        for element in metadata.iter():
            element.tag = element.tag.rsplit("}", 1)[-1]
        metadata = metadata.find("metadata")
        repository = metadata.find("repository") if metadata is not None else None
        if (
            metadata is None
            or metadata.findtext("id") != item["id"]
            or metadata.findtext("version") != item["version"]
            or repository is None
            or repository.get("commit") != commit
        ):
            raise ValueError(f"Package identity or source commit differs: {item['file']}")
        # NuGet adds a repository signature and rewrites OPC container metadata. All package
        # payloads, including the nuspec/dependencies, assemblies and dashboard, must still match.
        return {
            name: hashlib.sha256(archive.read(name)).hexdigest()
            for name in files
            if not name.endswith("/")
            and name not in (".signature.p7s", "[Content_Types].xml", "_rels/.rels")
            and not name.startswith("package/services/metadata/core-properties/")
        }


def nuget_status(content, item, commit):
    expected = package_payload(content, item, commit)
    package_id, version = item["id"].lower(), item["version"].lower()
    existing = fetch(f"{NUGET}/{package_id}/{version}/{package_id}.{version}.nupkg")
    if existing is None:
        return "new"
    try:
        matches = package_payload(existing, item, commit) == expected
    except ValueError as error:
        raise ValueError(f"NuGet version conflict for {item['file']}; bump the profile version.") from error
    if not matches:
        raise ValueError(f"NuGet already contains different content for {item['file']}; bump the profile version.")
    return "already published (verified)"


def check(plan):
    items = package_entries(plan)
    if sorted(path.name for path in OUTPUT.glob("*.nupkg")) != sorted(item["file"] for item in items):
        raise ValueError("Package artifacts do not match the explicit release selection.")
    manifest = {key: plan[key] for key in ("schema", "repository", "tag", "commit", "versions")}
    manifest["packages"] = []
    statuses = []
    pending = False
    for item in items:
        content = (OUTPUT / item["file"]).read_bytes()
        status = nuget_status(content, item, plan["commit"])
        pending = pending or status == "new"
        print(f"{item['id']} {item['version']}: {status}", flush=True)
        statuses.append(f"| {item['id']} | {item['version']} | {status} |")
        manifest["packages"].append({**item, "sha256": hashlib.sha256(content).hexdigest()})
    if "staged" in plan and manifest != plan["staged"]:
        raise ValueError("Artifacts differ from the immutable staged release.")
    (OUTPUT / MANIFEST).write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")
    if os.environ.get("GITHUB_OUTPUT"):
        with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf-8") as outputs:
            outputs.write(f"pending={str(pending).lower()}\n")
    if os.environ.get("GITHUB_STEP_SUMMARY"):
        with open(os.environ["GITHUB_STEP_SUMMARY"], "a", encoding="utf-8") as summary:
            summary.write(
                f"## {plan['tag']}\n\nSource: `{plan['commit']}`\n\n"
                "| Package | Version | NuGet status |\n| --- | --- | --- |\n" + "\n".join(statuses) + "\n"
            )
    return manifest


def stage(plan, manifest):
    release = github_release(plan["repository"], plan["tag"])
    if release:
        if not any(asset["name"] == MANIFEST for asset in release["assets"]):
            raise ValueError("Existing release has no package manifest; inspect it before retrying.")
        existing = json.loads(download_asset(plan["repository"], plan["tag"], MANIFEST))
        if existing != manifest:
            raise ValueError("Cannot replace the staged package inventory.")
        return release

    notes = os.environ["RELEASE_NOTES"].strip()
    if not notes:
        raise ValueError("Provide release notes.")
    versions = plan["versions"]
    title = " / ".join(f"v{versions[major]}" for major in sorted(versions, key=int, reverse=True))
    rows = "\n".join(f"| {major} | `{version}` |" for major, version in versions.items())
    body = f"{notes}\n\nCore, Search and Commerce are released for these profiles:\n\n| Umbraco | Package version |\n| --- | --- |\n{rows}\n"
    body_file = OUTPUT / "notes.md"
    body_file.write_text(body, encoding="utf-8")
    run(
        "gh",
        "release",
        "create",
        plan["tag"],
        "--repo",
        plan["repository"],
        "--target",
        plan["commit"],
        "--title",
        title,
        "--notes-file",
        str(body_file),
        "--draft",
    )

    # Upload the manifest last so every later retry must reuse these exact package bytes.
    for item in manifest["packages"]:
        run(
            "gh",
            "release",
            "upload",
            plan["tag"],
            str(OUTPUT / item["file"]),
            "--repo",
            plan["repository"],
        )
    run("gh", "release", "upload", plan["tag"], str(OUTPUT / MANIFEST), "--repo", plan["repository"])
    return {"draft": True}


def wait_for_nuget(packages, commit):
    deadline = time.monotonic() + NUGET_INDEX_TIMEOUT_SECONDS
    pending = packages
    while pending:
        pending = [(item, content) for item, content in pending if nuget_status(content, item, commit) == "new"]
        if not pending:
            return

        names = ", ".join(item["file"] for item, _ in pending)
        remaining = deadline - time.monotonic()
        if remaining <= 0:
            raise RuntimeError(f"Still waiting for NuGet indexing of {names}. Retry this release tag.")
        print(f"Waiting for NuGet indexing of {names}", flush=True)
        time.sleep(min(NUGET_POLL_SECONDS, remaining))


def publish(plan):
    manifest = check(plan)
    release = stage(plan, manifest)
    # Submit the remaining packages while the short-lived publishing key is valid.
    uploaded = []
    for item in manifest["packages"]:
        content = (OUTPUT / item["file"]).read_bytes()
        if nuget_status(content, item, plan["commit"]) != "new":
            continue
        try:
            run(
                "dotnet",
                "nuget",
                "push",
                str(OUTPUT / item["file"]),
                "--source",
                "https://api.nuget.org/v3/index.json",
                "--api-key",
                os.environ["NUGET_TOKEN"],
            )
        except RuntimeError:
            # A lost response can hide a successful upload. Verify it before pushing anything else.
            wait_for_nuget([(item, content)], plan["commit"])
        else:
            uploaded.append((item, content))

    wait_for_nuget(uploaded, plan["commit"])
    if release["draft"]:
        versions = plan["versions"]
        preview = any("-" in version for version in versions.values())
        latest = not preview and max(SUPPORTED_MAJORS, key=int) in versions
        run(
            "gh",
            "release",
            "edit",
            plan["tag"],
            "--repo",
            plan["repository"],
            "--draft=false",
            f"--prerelease={'true' if preview else 'false'}",
            f"--latest={'true' if latest else 'false'}",
        )


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("command", choices=("plan", "build", "check", "publish"))
    args = parser.parse_args()
    OUTPUT.mkdir(parents=True, exist_ok=True)
    if args.command == "plan":
        plan = plan_release(
            os.environ["GITHUB_REPOSITORY"], os.environ["RELEASE_TAG"], parse_profiles(os.environ["RELEASE_PROFILES"])
        )
        (OUTPUT / "plan.json").write_text(json.dumps(plan, indent=2) + "\n", encoding="utf-8")
        with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf-8") as outputs:
            outputs.write(f"commit={plan['commit']}\n")
        print(json.dumps(plan, indent=2))
        return

    plan = json.loads((OUTPUT / "plan.json").read_text(encoding="utf-8"))
    if run("git", "rev-parse", "HEAD") != plan["commit"]:
        raise ValueError("Checkout does not match the release commit.")
    if args.command == "build":
        for major in plan["versions"]:
            build(plan, major)
    elif args.command == "check":
        check(plan)
    else:
        publish(plan)


if __name__ == "__main__":
    main()
