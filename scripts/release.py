"""Checks and publishing for the tagged GitHub Release workflow."""

import argparse
import io
import json
import os
from pathlib import Path
import re
import subprocess
import sys
from urllib.error import HTTPError
from urllib.request import urlopen
from xml.etree import ElementTree
from zipfile import ZipFile

ROOT = Path(__file__).resolve().parents[1]
REPO = "HaishinKit/HaishinKit.net"


def require(condition, reason):
    if not condition:
        raise SystemExit(reason)


def check_event(event, version):
    repo, release = event["repository"], event["release"]
    require(repo["full_name"] == REPO and repo["visibility"] == "public", "Wrong repository or visibility")
    require(event["action"] == "published" and release["draft"] is False, "Expected a published release")
    require(re.fullmatch(r"\d+\.\d+\.\d+(-[A-Za-z0-9-]+(\.[A-Za-z0-9-]+)*)?", version),
            "Invalid package version")
    require(release["tag_name"] == version and os.environ["GITHUB_REF"] == "refs/tags/" + version,
            f"Expected tag {version}")
    require(release["prerelease"] == ("-" in version), "Incorrect pre-release flag")


def check_live(release):
    def api(path):
        return json.loads(subprocess.check_output(["gh", "api", f"repos/{REPO}{path}"]))

    require(api("")["visibility"] == "public", "Repository is no longer public")
    current = api(f'/releases/{release["id"]}')
    require(all(current[k] == release[k] for k in ("draft", "prerelease", "tag_name")),
            "Release changed after publication")
    ref = api('/git/ref/tags/' + release["tag_name"])["object"]
    while ref["type"] == "tag":
        ref = api('/git/tags/' + ref["sha"])["object"]
    require(ref["type"] == "commit" and ref["sha"] == os.environ["GITHUB_SHA"], "Tag moved")
    # Only attempt a post-publication asset upload when GitHub permits it.
    return current.get("immutable") is False


def verify(feed, version):
    # Reconstruct the ordered manifest with the same package checks used during pack.
    path = feed / "release.json"
    original = path.read_bytes()
    subprocess.run([sys.executable, ROOT / "validation/nuget/check.py", feed, version, "--release"], check=True)
    require(path.read_bytes() == original, "Package hashes or manifest changed")
    manifest = json.loads(original)
    require(manifest["revision"] == os.environ["GITHUB_SHA"], "Wrong SDK revision")
    return manifest["packages"]


def already_published(path, package, version):
    # A previous attempt may have published part of the set. NuGet adds a signature
    # to each archive, so compare every original entry instead of the ZIP hash.
    url = f"https://api.nuget.org/v3-flatcontainer/{package}/{version}/{path.name}".lower()
    try:
        with urlopen(url, timeout=30) as response:
            data = response.read()
    except HTTPError as error:
        if error.code == 404:
            return False
        raise
    with ZipFile(path) as expected, ZipFile(io.BytesIO(data)) as actual:
        names = actual.namelist()
        require(len(set(names)) == len(names) and set(names) - {".signature.p7s"} == set(expected.namelist())
                and all(actual.read(name) == expected.read(name) for name in expected.namelist()),
                f"Conflicting package already exists: {path.name}")
    return True


def push(feed, version, packages):
    key = os.environ.pop("NUGET_API_KEY")
    require(key, "NuGet login did not issue a key")
    pending = []
    for package in packages:
        path = feed / package["file"]
        if already_published(path, package["id"], version):
            print(f"Already published with matching contents: {path.name}")
        else:
            pending.append(path)
    for path in pending:
        result = subprocess.run(["dotnet", "nuget", "push", path, "--api-key", key,
                                 "--source", "https://api.nuget.org/v3/index.json", "--no-symbols"])
        require(result.returncode == 0, f"NuGet push failed: {path.name}")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("command", choices=["check-tag", "check-live", "verify", "push"])
    parser.add_argument("feed", type=Path, nargs="?")
    args = parser.parse_args()
    require(os.environ["GITHUB_EVENT_NAME"] == "release", "Expected a release event")
    event = json.loads(Path(os.environ["GITHUB_EVENT_PATH"]).read_text())
    version = ElementTree.parse(ROOT / "Directory.Build.props").findtext(".//HaishinKitPackageVersion")
    check_event(event, version)
    if args.command == "check-live":
        can_attach = check_live(event["release"])
        if "GITHUB_OUTPUT" in os.environ:
            with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf-8") as output:
                print("can_attach=" + str(can_attach).lower(), file=output)
    if args.command in ("verify", "push"):
        require(args.feed, "Missing release feed")
        packages = verify(args.feed, version)
        if args.command == "push":
            push(args.feed, version, packages)


if __name__ == "__main__":
    main()
