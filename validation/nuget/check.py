"""Inspect a complete modular feed without publishing or restoring anything."""

import argparse
import hashlib
import json
from pathlib import Path
from xml.etree import ElementTree as ET
from zipfile import ZipFile

ROOT = Path(__file__).resolve().parents[2]
SDK = "HaishinKit"
CODECS = {f"{SDK}.Codecs.{name}" for name in ("Aom", "FdkAac", "OpenH264", "Opus", "Vpx", "De265")}
TRANSPORTS = {f"{SDK}.Streaming.{name}" for name in ("Rtmp", "Srt", "WebRtc")}
PAG = f"{SDK}.ScreenObjects.Pag"
LOTTIE = f"{SDK}.ScreenObjects.Lottie"
SCREENS = f"{SDK}.ScreenObjects.All"
EXPECTED = {
    SDK: set(),
    f"{SDK}.Streaming": {SDK} | TRANSPORTS,
    f"{SDK}.Codecs": CODECS,
    SCREENS: {SDK, PAG, LOTTIE},
    **{package: {SDK} for package in CODECS | TRANSPORTS | {PAG, LOTTIE}},
}
TARGETS = {"net10.0", "net10.0-windows7.0"}


def check(package, version, archive, release=False):
    def require(condition, message):
        if not condition:
            raise SystemExit(f"{package}: {message}")

    meta = ET.fromstring(archive.read(package + ".nuspec")).find("{*}metadata")
    for key, value in {
        "id": package, "version": version, "authors": SDK,
        "license": "BSD-3-Clause", "projectUrl": "https://haishinkit.com/",
        "icon": "icon.png", "readme": "README.md",
    }.items():
        require(meta.findtext("{*}" + key) == value, f"expected {key} = {value}")
    require(meta.find("{*}license").get("type") == "expression", "missing SPDX expression")
    repo = meta.find("{*}repository")
    require(repo is not None and repo.get("url") == "https://github.com/HaishinKit/HaishinKit.net",
            "unexpected source repository")
    for key in ("tags", "description", "copyright"):
        require(meta.findtext("{*}" + key, "").strip(), f"missing {key}")
    require(archive.read("README.md").splitlines()[0] == f"# {package}".encode(), "wrong README")
    require(archive.read("icon.png") == (ROOT / "exsample/Assets/HaishinKit.png").read_bytes(), "wrong icon")
    require(archive.read("LICENSE") == (ROOT / "LICENSE").read_bytes(), "wrong SDK license")
    notice = "HaishinKit.swift.LICENSE.txt"
    require(archive.read("licenses/" + notice) == (ROOT / "exsample/Assets" / notice).read_bytes(), "wrong Swift notice")
    if package == SDK:
        shader_notice = ROOT / "Mixer/Graphics/Vulkan/Shaders/HaishinKit.kt.LICENSE"
        require(archive.read("licenses/HaishinKit.kt.LICENSE") == shader_notice.read_bytes(), "wrong Kotlin notice")
    if package == SCREENS:
        notice = (ROOT / "Mixer/Screens/Lottie/Assets/lottie-web.LICENSE").read_bytes()
        for path in ("licenses/", "contentFiles/any/any/"):
            require(archive.read(path + "lottie-web.LICENSE") == notice, "wrong Lottie notice")

    assembly = "HaishinKit.csharp" if package == SDK else package
    if release:
        # No native staging, extra assemblies, symbols or unexpected build hooks.
        allowed = {"_rels/.rels", "[Content_Types].xml", package + ".nuspec",
                   "README.md", "icon.png", "LICENSE", "licenses/HaishinKit.swift.LICENSE.txt",
                   "package/services/metadata/core-properties/nuget.psmdcp"}
        allowed.update(f"lib/{tfm}/{assembly}.{ext}" for tfm in TARGETS for ext in ("xml", "dll"))
        if package == SDK:
            allowed.add("licenses/HaishinKit.kt.LICENSE")
        if package == SCREENS:
            allowed.update({f"buildTransitive/net10.0-windows7.0/{SCREENS}.targets",
                            "contentFiles/any/any/lottie-web.LICENSE", "licenses/lottie-web.LICENSE"})
        names = archive.namelist()
        require(len(names) == len(allowed) and set(names) == allowed,
                f"unexpected or missing release assets {set(names) ^ allowed}")
        require(archive.testzip() is None, "damaged package")
    groups = meta.findall("{*}dependencies/{*}group")
    require({g.get("targetFramework") for g in groups} == TARGETS, "unexpected framework groups")
    for group in groups:
        tfm = group.get("targetFramework")
        deps = {d.get("id"): d.get("version") for d in group if d.get("id").startswith(SDK)}
        require(deps == dict.fromkeys(EXPECTED[package], version), f"unexpected {tfm} dependencies {deps}")
        if package in (PAG, LOTTIE):
            external = {d.get("id") for d in group} - {SDK}
            expected = set()
            if package == LOTTIE:
                expected.add("SkiaSharp.Skottie")
                if tfm == "net10.0":
                    expected.add("SkiaSharp.NativeAssets.Linux")
            require(external == expected, f"unexpected {tfm} animation dependencies {external}")
        if release and package == SDK:
            require(any(d.get("id") == "Silk.NET.Vulkan" for d in group), f"missing Vulkan on {tfm}")
        path = f"lib/{tfm}/{assembly}"
        require(archive.getinfo(path + ".dll").file_size, f"empty {tfm} assembly")
        docs = ET.fromstring(archive.read(path + ".xml"))
        require(docs.findtext("assembly/name") == assembly and docs.find("members/member") is not None,
                f"missing {tfm} IntelliSense documentation")

    return repo.get("commit")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("feed", type=Path)
    parser.add_argument("version", nargs="?", default=ET.parse(ROOT / "Directory.Build.props").findtext(".//HaishinKitPackageVersion"))
    parser.add_argument("--release", action="store_true",
                        help="Require a managed-only release and write a checksum manifest in dependency order")
    args = parser.parse_args()
    if args.release:
        expected = {f"{name}.{args.version}.nupkg" for name in EXPECTED}
        entries = list(args.feed.iterdir())
        actual = {p.name for p in entries if p.name != "release.json"}
        if any(p.is_symlink() or not p.is_file() for p in entries):
            parser.error("expected regular files in the release feed")
        if actual != expected:
            parser.error(f"unexpected or missing packages: {actual ^ expected}")
    packages = []
    revisions = set()
    for name in sorted(EXPECTED, key=lambda n: (len(EXPECTED[n]), n)):
        path = args.feed / f"{name}.{args.version}.nupkg"
        with ZipFile(path) as archive:
            revisions.add(check(name, args.version, archive, args.release))
        if args.release:
            packages.append({"id": name, "file": path.name, "sha256": hashlib.sha256(path.read_bytes()).hexdigest()})
    if args.release:
        if len(revisions) != 1:
            parser.error("packages reference different SDK revisions")
        manifest = {"version": args.version, "revision": revisions.pop(), "packages": packages}
        (args.feed / "release.json").write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")
    print(f"PASS {len(EXPECTED)} modular packages at {args.version} for both target frameworks")
