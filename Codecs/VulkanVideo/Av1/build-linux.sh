#!/usr/bin/env bash
set -euo pipefail
src=$(cd "$(dirname "$0")" && pwd)
mkdir -p "${1:?usage: build-linux.sh BUILD_ROOT}"
cd "$1"
revision=3483eee6cc6824e687ba77f152261f4d95e5e23d
if [[ ! -d pixelforge/.git ]]; then
    git init -q pixelforge
fi
if [[ $(git -C pixelforge rev-parse --verify --quiet HEAD) != "$revision" ]]; then
    git -C pixelforge fetch --depth 1 https://github.com/hgaiser/pixelforge.git "$revision"
    git -C pixelforge checkout -q --detach "$revision"
fi
if ! grep -q '^mod haishin_av1_color;' pixelforge/src/lib.rs; then
    printf '\nmod haishin_av1_color;\npub use haishin_av1_color::haishin_av1_color;\n' >> pixelforge/src/lib.rs
fi
cp "$src/pixelforge_color.rs" pixelforge/src/haishin_av1_color.rs
if ! git -C pixelforge apply --reverse --check "$src/pixelforge_adapter.patch" 2>/dev/null; then
    git -C pixelforge apply "$src/pixelforge_adapter.patch"
fi
if ! git -C pixelforge apply --reverse --check "$src/pixelforge_input.patch" 2>/dev/null; then
    git -C pixelforge apply "$src/pixelforge_input.patch"
fi
mkdir -p wrapper/src
cp "$src"/Cargo.{toml,lock} wrapper/
cp "$src/lib.rs" wrapper/src/
host=$(rustc -vV | sed -n 's/^host: //p')
cargo build --manifest-path wrapper/Cargo.toml --target-dir target --target "$host" --locked --release
cargo metadata --manifest-path wrapper/Cargo.toml --format-version 1 --locked --filter-platform "$host" |
    python3 -c '
import json, pathlib, re, sys
for pkg in sorted(json.load(sys.stdin)["packages"], key=lambda p: (p["name"], p["version"])):
    if pkg["name"] == "hkvulkanav1":
        continue
    print("===== {name} {version} [{license}] =====".format(**pkg))
    for path in sorted(pathlib.Path(pkg["manifest_path"]).parent.iterdir()):
        if path.is_file() and re.match("^(LICENSE|COPYING|NOTICE)", path.name):
            print(path.read_text(encoding="utf-8"))
' > Vulkan-AV1.LICENSE
cp "target/$host/release/libhkvulkanav1.so" .
