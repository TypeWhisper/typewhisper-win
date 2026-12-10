"""Publish tested packages, then update the existing WinUI catalog using gh.

Default mode validates and previews only. --publish is the explicit write boundary.
Publication is restartable: release assets are immutable and feed writes use a CAS.
"""

import argparse
import base64
import hashlib
import importlib.util
import json
import pathlib
import re
import subprocess
import tempfile
import time
import urllib.error
import urllib.request
import zipfile

SPEC = importlib.util.spec_from_file_location("catalog_builder", pathlib.Path(__file__).with_name("Build-PortablePluginCatalog.py"))
builder = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(builder)
REPO = "TypeWhisper/typewhisper-win"
FEED_PATH = builder.FEED_PATH  # Read by hosts from 1.3.
LEGACY_FEED_PATH = builder.LEGACY_FEED_PATH  # Frozen for 1.1 and 1.2 hosts: read once to seed FEED_PATH, never written.
FEED_URL = f"https://typewhisper.github.io/typewhisper-win/{FEED_PATH}"


def gh(*args: str, payload: dict | None = None) -> str:
    command = ["gh", *args]
    if payload is not None:
        command += ["--input", "-"]
    result = subprocess.run(command, input=json.dumps(payload) if payload is not None else None,
                            capture_output=True, text=True, encoding="utf-8")
    if result.returncode:
        raise RuntimeError(f"gh {args[0]} failed: {result.stderr.strip()}")
    return result.stdout


def api(path: str, payload: dict | None = None, method: str | None = None):
    args = ["api", f"repos/{REPO}/{path}"]
    if method:
        args += ["--method", method]
    return json.loads(gh(*args, payload=payload))


def read_pages_file(path):
    data = api(f"contents/{path}?ref=gh-pages")
    return data["sha"], json.loads(base64.b64decode(data["content"]))


def snapshot():
    """Returns the current feed and its Git blob SHA.

    Before the first publication to FEED_PATH the SHA is None and the feed is seeded from the frozen legacy feed.
    Existence comes from the gh-pages listing, so an authentication or network failure is never taken for a
    missing feed.
    """
    names = {item["name"] for item in api("contents?ref=gh-pages")}
    if FEED_PATH in names:
        return read_pages_file(FEED_PATH)
    if LEGACY_FEED_PATH not in names:
        raise RuntimeError(f"Neither {FEED_PATH} nor {LEGACY_FEED_PATH} exists on gh-pages")
    _, legacy = read_pages_file(LEGACY_FEED_PATH)
    return None, seed_feed(legacy)


def seed_feed(legacy):
    """The legacy entries that a host reading FEED_PATH accepts, in the legacy document's shape.

    Packages published for .NET 10 hosts keep loading in .NET 11 hosts, so in practice every entry carries over.
    """
    minimum = builder.host_version(builder.FEED_MIN_HOST_VERSION)
    entries = sorted((entry for entry in builder.catalog_entries(legacy).values()
                      if builder.host_version(entry.get("minHostVersion", "1.1.0")) <= minimum),
                     key=lambda e: (e["name"].casefold(), e["id"]))
    return {**legacy, "plugins": entries} if isinstance(legacy, dict) else entries


def validate_catalog(document):
    """Use the application's schema, rather than a second incomplete validator."""
    with tempfile.TemporaryDirectory() as directory:
        path = pathlib.Path(directory) / "catalog.json"
        path.write_text(json.dumps(document), encoding="utf-8")
        project = pathlib.Path(__file__).with_name("PluginCatalogVerifier") / "PluginCatalogVerifier.csproj"
        try:
            result = subprocess.run(["dotnet", "run", "--project", str(project), "-c", "Release", "--", str(path)],
                                    capture_output=True, text=True, timeout=300)
        except subprocess.TimeoutExpired as error:
            raise ValueError("Host catalog validation timed out after 300 seconds") from error
        if result.returncode:
            raise ValueError("Host rejected plugin catalog: " + result.stdout + result.stderr)


def merge_feed(document, changes):
    entries = builder.catalog_entries(document)
    premium = builder.premium_ids(document)
    for entry in changes:
        if entry["id"] in premium:
            raise ValueError(f"{entry['id']} is a plugin only Premium can download; this source cannot publish it")
        old = entries.get(entry["id"])
        if old:
            before, after = builder.numeric_version(old["version"]), builder.numeric_version(entry["version"])
            if after < before:
                raise ValueError(f"Refusing catalog downgrade: {entry['id']}")
            if after == before:
                if old != entry:
                    raise ValueError(f"Published version is immutable: {entry['id']} {entry['version']}")
                continue
        entries[entry["id"]] = entry
    values = sorted(entries.values(), key=lambda e: (e["name"].casefold(), e["id"]))
    return {**document, "plugins": values} if isinstance(document, dict) else values


# Catalog fields a refresh may change for an entry whose package stays as published.
REFRESHABLE_FIELDS = ("locality",)


def refresh_feed(document, refreshed):
    """Applies metadata-only refreshes to entries whose published package is unchanged.

    An entry that is not live at the staged version is skipped; a refresh that would change the package itself
    (version, archive, hash or size) is rejected, since published versions are immutable.
    """
    entries = builder.catalog_entries(document)
    for entry in refreshed:
        old = entries.get(entry["id"])
        if not old or old["version"] != entry["version"]:
            continue
        for key in ("downloadUrl", "sha256", "size"):
            if old.get(key) != entry.get(key):
                raise ValueError(f"A metadata refresh must not change the package: {entry['id']}")
        entries[entry["id"]] = {**old, **{key: entry[key] for key in REFRESHABLE_FIELDS if key in entry}}
    values = sorted(entries.values(), key=lambda e: (e["name"].casefold(), e["id"]))
    return {**document, "plugins": values} if isinstance(document, dict) else values


def validate_stage(stage):
    summary = json.loads((stage / "summary.json").read_text(encoding="utf-8"))
    if not summary.get("testsRequired") or summary.get("excludedIds"):
        raise ValueError("Publication requires package tests and must not remove catalog entries")
    if not re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9._-]*", summary["tag"]):
        raise ValueError("Invalid release tag")
    if not re.fullmatch(r"[0-9a-f]{40}", summary["sourceCommit"]):
        raise ValueError("Expected a full source commit")
    changes = summary["changedPlugins"]
    builder.catalog_entries(changes)
    refreshed = summary.get("refreshedPlugins", [])
    builder.catalog_entries(refreshed)
    if {entry["id"] for entry in refreshed} & {entry["id"] for entry in changes}:
        raise ValueError("A plugin is either rebuilt or refreshed, not both")
    # One plugin version per release, under its canonical tag, whichever entry
    # point staged the output.
    if len(changes) > 1:
        raise ValueError("A release publishes exactly one plugin version")
    for entry in changes:
        prefix = "com.typewhisper."
        expected_tag = f"plugin-{entry['id'].removeprefix(prefix)}-v{entry['version']}"
        if not entry["id"].startswith(prefix) or summary["tag"] != expected_tag:
            raise ValueError(f"Release tag must be {expected_tag} for {entry['id']} {entry['version']}")
    validate_catalog(changes)
    if len(changes) != summary["archiveCount"]:
        raise ValueError("Archive count differs from changed plugins")
    expected = set()
    for entry in changes:
        if not re.fullmatch(r"[a-z0-9]+(?:[.-][a-z0-9]+)+", entry["id"]):
            raise ValueError("Invalid package ID")
        name = f"{entry['id']}-{entry['version']}-win-x64.zip"
        expected.add(name)
        url = f"https://github.com/{REPO}/releases/download/{summary['tag']}/{name}"
        if entry["downloadUrl"] != url:
            raise ValueError("Archive URL does not match this release")
        archive = stage / "archives" / name
        if archive.stat().st_size != entry["size"] or builder.sha256(archive) != entry["sha256"]:
            raise ValueError(f"Archive hash/size mismatch: {name}")
        with zipfile.ZipFile(archive) as package:
            if package.testzip() is not None:
                raise ValueError(f"Corrupt archive: {name}")
            for item in package.namelist():
                parts = pathlib.PurePosixPath(item.replace('\\', '/'))
                if parts.is_absolute() or '..' in parts.parts or ':' in item:
                    raise ValueError(f"Unsafe archive path: {item}")
            manifest = json.loads(package.read("manifest.json"))
            manifest.setdefault("minHostVersion", "1.1.0")
            for key in ("id", "version", "minHostVersion"):
                if manifest.get(key) != entry.get(key):
                    raise ValueError(f"Package/catalog {key} mismatch: {name}")
            if manifest["assemblyName"] not in package.namelist():
                raise ValueError(f"Missing plugin assembly: {name}")
    if {p.name for p in (stage / "archives").glob("*")} != expected:
        raise ValueError("Unexpected files in archive directory")
    return summary


def public_json(url):
    with urllib.request.urlopen(url, timeout=30) as response:
        return json.load(response)


def verify_download(entry):
    digest, size = hashlib.sha256(), 0
    with urllib.request.urlopen(entry["downloadUrl"], timeout=60) as response:
        while chunk := response.read(1024 * 1024):
            digest.update(chunk)
            size += len(chunk)
    if size != entry["size"] or digest.hexdigest() != entry["sha256"]:
        raise ValueError(f"Public asset differs from tested package: {entry['id']}")


def find_release(tag):
    # Query by listing first: authentication/server failures must not mean "not found".
    releases = json.loads(gh("api", f"repos/{REPO}/releases", "--paginate", "--slurp"))
    return next((r for page in releases for r in page if r["tag_name"] == tag), None)


def check_existing_tag(tag, source_commit):
    # The matching-refs endpoint returns an empty array for an absent ref without
    # treating authentication or network errors as a missing tag.
    refs = api(f"git/matching-refs/tags/{tag}")
    if any(ref["ref"] == f"refs/tags/{tag}" for ref in refs):
        if api(f"commits/{tag}")["sha"] != source_commit:
            raise ValueError("Existing release tag points to a different source commit")


def ensure_release(stage, summary):
    tag = summary["tag"]
    release = find_release(tag)
    marker = f"Source commit: {summary['sourceCommit']}"
    # One plugin version per release, named like the macOS plugin releases.
    title = ", ".join(f"{e['name']} Plugin v{e['version']}" for e in summary["changedPlugins"])
    if release is None:
        # The notes stay minimal so the change description can be written by hand
        # afterwards; keep the source commit line, publication reruns rely on it.
        notes = stage / "release-notes.md"
        notes.write_text(marker + "\n", encoding="utf-8")
        gh("release", "create", tag, "--repo", REPO, "--target", summary["sourceCommit"],
           "--title", title, "--notes-file", str(notes), "--draft", "--latest=false")
        # Draft releases do not yet have a resolvable tag endpoint, and the release list
        # can lag behind creation for a few seconds.
        for delay in (0, 2, 4, 8, 16):
            time.sleep(delay)
            if (release := find_release(tag)) is not None:
                break
        else:
            raise RuntimeError("Created draft release could not be read back")
    if marker not in (release.get("body") or ""):
        raise ValueError("Existing release has different provenance")
    if not release["draft"]:
        if api(f"commits/{tag}")["sha"] != summary["sourceCommit"]:
            raise ValueError("Release tag points to a different source commit")
    assets = {a["name"]: a for a in release["assets"]}
    for entry in summary["changedPlugins"]:
        name = entry["downloadUrl"].rsplit('/', 1)[1]
        if name in assets:
            with tempfile.TemporaryDirectory() as directory:
                gh("release", "download", tag, "--repo", REPO, "--pattern", name, "--dir", directory)
                downloaded = pathlib.Path(directory) / name
                if downloaded.stat().st_size != entry["size"] or builder.sha256(downloaded) != entry["sha256"]:
                    raise ValueError(f"Refusing to replace existing release asset: {name}")
        else:
            if not release["draft"]:
                raise ValueError(f"Published release is missing an expected asset: {name}")
            gh("release", "upload", tag, str(stage / "archives" / name), "--repo", REPO)
    if release["draft"]:
        check_existing_tag(tag, summary["sourceCommit"])
        # A draft left behind by an earlier run may still carry the old title or
        # prerelease flag; publishing normalizes it so every plugin release ends up
        # as a plain, canonically titled, non-latest release.
        gh("release", "edit", tag, "--repo", REPO, "--draft=false", "--prerelease=false", "--latest=false",
           "--title", title)
    else:
        # An earlier run may have published the release but failed before the catalog
        # update. Clear a leftover prerelease flag, replace only the old generated
        # title, and make sure the plugin never shadows the application's latest
        # release; a hand-written title and the notes stay.
        arguments = []
        if release.get("prerelease"):
            arguments.append("--prerelease=false")
            if release.get("name") == f"TypeWhisper Plugins · {tag}":
                arguments += ["--title", title]
        if arguments or api("releases/latest")["tag_name"] == tag:
            gh("release", "edit", tag, "--repo", REPO, "--latest=false", *arguments)
    if api(f"commits/{tag}")["sha"] != summary["sourceCommit"]:
        raise ValueError("Published tag does not match the tested source commit")
    for entry in summary["changedPlugins"]:
        verify_download(entry)


def update_feed(changes, refreshed=()):
    """Commits the merged feed; returns whether the live feed changed."""
    for attempt in range(4):
        sha, current = snapshot()
        updated = refresh_feed(merge_feed(current, changes), refreshed)
        # A seeded feed does not exist yet, so it is written even without changes.
        if updated == current and sha is not None:
            return False
        validate_catalog(updated)
        payload = {"message": "Publish tested portable plugin packages", "branch": "gh-pages",
                   "content": base64.b64encode((json.dumps(updated, ensure_ascii=False, indent=2) + '\n').encode()).decode()}
        if sha is None:
            # Creating without a SHA fails with 422 once a concurrent run created the file; the retry then reads it.
            payload["message"] += f"; seed {FEED_PATH} from {LEGACY_FEED_PATH}"
        else:
            payload["sha"] = sha
        try:
            api(f"contents/{FEED_PATH}", payload, "PUT")
            return True
        except RuntimeError as error:
            if attempt == 3 or not any(code in str(error) for code in ("409", "422")):
                raise
            time.sleep(2)
    raise RuntimeError("Catalog changed concurrently; rerun publication")


def verify_live(changes):
    entries = builder.catalog_entries(public_json(FEED_URL))
    if any(entries.get(e["id"]) != e for e in changes):
        raise ValueError("Public catalog has not reached the expected versions")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--stage", type=pathlib.Path, required=True)
    parser.add_argument("--publish", action="store_true")
    parser.add_argument("--verify-live", action="store_true")
    args = parser.parse_args()
    stage = args.stage.resolve(strict=True)
    summary = validate_stage(stage)
    changes = summary["changedPlugins"]
    refreshed = summary.get("refreshedPlugins", [])
    if args.verify_live:
        expected = changes
        if not expected:
            staged = builder.catalog_entries(json.loads((stage / FEED_PATH).read_text(encoding="utf-8")))
            expected = [staged[plugin_id] for plugin_id in summary.get("selectedIds", [])]
            if not expected:
                raise ValueError("No selected entries to verify")
        verify_live(expected)
        print("Public catalog verified.")
        return
    sha, current = snapshot()
    validate_catalog(refresh_feed(merge_feed(current, changes), refreshed))  # Fail before creating a release on known conflicts.
    print(f"Validated {len(changes)} changed package(s) from {summary['sourceCommit']}", flush=True)
    if not args.publish:
        print("No remote changes made.")
        return
    # A release or a metadata-only publication may use an older reviewed main commit, but never unmerged branch code.
    comparison = api(f"compare/{summary['sourceCommit']}...main")
    if comparison["status"] not in ("ahead", "identical"):
        raise ValueError("Release source is not on main")
    if not changes:
        selected = set(summary.get("selectedIds", []))
        verification = [entry for key, entry in builder.catalog_entries(current).items() if key in selected]
        if not verification:
            print("No packages selected for publication.")
            return
        try:
            verify_live(verification)
            # Metadata refreshes need no package: they are committed on their own and verified on Pages.
            if refreshed and update_feed([], refreshed):
                api("pages/builds", method="POST")
                # Verified against the feed as committed, not the snapshot read before the commit.
                _, committed_feed = snapshot()
                committed = builder.catalog_entries(committed_feed)
                wait_for_live([committed[entry["id"]] for entry in refreshed if entry["id"] in committed])
                print("Selected versions are already public; refreshed catalog metadata committed.")
                return
            print("Selected versions are already public. No remote changes made.")
            return
        except (ValueError, urllib.error.URLError):
            # A previous run may have committed the feed before Pages failed.
            # Recover deployment even when no package needs rebuilding; refreshes ride along.
            # A feed that does not exist yet is created from its seed.
            if refreshed or sha is None:
                update_feed([], refreshed)
                # Verified against the feed as committed, not the snapshot read before the commit.
                _, committed_feed = snapshot()
                committed = builder.catalog_entries(committed_feed)
                verification = [committed.get(entry["id"], entry) for entry in verification]
                verified = {entry["id"] for entry in verification}
                verification += [committed[entry["id"]] for entry in refreshed if entry["id"] in committed and entry["id"] not in verified]
            changes = verification
            api("pages/builds", method="POST")
            wait_for_live(changes)
            return
    ensure_release(stage, summary)
    update_feed(changes, refreshed)
    # GITHUB_TOKEN commits do not start a Pages build automatically.
    api("pages/builds", method="POST")
    print("Release assets verified; catalog committed and Pages build requested.", flush=True)
    wait_for_live(changes)


def wait_for_live(changes):
    for attempt in range(30):
        try:
            verify_live(changes)
            print("Public catalog verified.", flush=True)
            return
        except (ValueError, urllib.error.URLError):
            if attempt == 29:
                raise
            time.sleep(10)


if __name__ == "__main__":
    main()
