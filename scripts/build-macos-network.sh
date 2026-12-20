#!/usr/bin/env bash
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
out="${1:?Specify the native output directory}"
cache="${HAISHINKIT_MACOS_NETWORK_CACHE:-$root/exsample/build/network}"
revision=af4d275e6a61ba3da7ed83dec8d2edb63f51a2bc
source="$cache/libdatachannel-0.25.0"
for program in git cmake pkg-config brew; do
    command -v "$program" >/dev/null || { echo "Install native prerequisites: brew install cmake pkg-config srt openssl@3" >&2; exit 1; }
done
mkdir -p "$out/licenses" "$cache"
if [[ ! -d "$source/.git" ]]; then
    git clone --branch v0.25.0 --depth 1 --recurse-submodules --shallow-submodules \
        https://github.com/paullouisageneau/libdatachannel.git "$source"
fi
[[ "$(git -C "$source" rev-parse HEAD)" == "$revision" ]] || { echo "Unexpected libdatachannel revision in $source" >&2; exit 1; }
git -C "$source" diff --quiet || { echo "libdatachannel source has local changes: $source" >&2; exit 1; }
cmake -S "$source" -B "$cache/build" -DCMAKE_BUILD_TYPE=Release \
    -DBUILD_SHARED_LIBS=ON -DBUILD_SHARED_DEPS_LIBS=OFF -DNO_EXAMPLES=ON -DNO_TESTS=ON \
    -DNO_MEDIA=OFF -DNO_WEBSOCKET=ON -DOPENSSL_ROOT_DIR="$(brew --prefix openssl@3)" \
    -DCMAKE_INSTALL_NAME_DIR=@rpath
cmake --build "$cache/build" --parallel "${JOBS:-4}" --target datachannel
cp -fL "$cache/build/libdatachannel.dylib" "$out/libdatachannel.dylib"
cp -fL "$(brew --prefix srt)/lib/libsrt.dylib" "$out/libsrt.dylib"
cp -f "$source/LICENSE" "$out/licenses/libdatachannel.LICENSE.txt"
cp -f "$(brew --prefix srt)/LICENSE" "$out/licenses/libsrt.LICENSE.txt"
cp -f "$(brew --prefix openssl@3)/LICENSE.txt" "$out/licenses/OpenSSL.LICENSE.txt"
for dependency in libjuice libsrtp usrsctp plog json; do
    notice="$(find "$source/deps/$dependency" -maxdepth 1 -type f \( -iname 'license*' -o -iname 'copying*' \) -print -quit)"
    if [[ -n "$notice" ]]; then cp -f "$notice" "$out/licenses/$dependency.LICENSE.txt"; fi
done
