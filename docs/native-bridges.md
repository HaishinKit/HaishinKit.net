# Native bridge probes

The SDK checks [native dependencies](nuget-native.md) before advertising some
codecs or creating a WebRTC peer. A successful probe describes what the loader
found at that moment. Actual session creation can still fail.

| Route | What the probe checks |
| --- | --- |
| VideoToolbox | The live decoder, file decoder and AV1 paths check separate exports. AV1 also calls the native hardware query. |
| Vulkan Video | The encoder and AV1 decoder check whether their respective libraries load with the assembly directory search flag. Driver and profile checks happen separately. |
| Software codecs | Opus, VPX, AOM and De265 check exports in the provider's own load context. AV1 HLG checks the complete decoder entry point set independently of SDR. |
| WebRTC | The required libdatachannel media exports gate use of the v0.25.0 configuration layout. REMB, RTP statistics and PLI support are detected independently. |

`NativeBridgeProbe.Inspect` holds one temporary load reference for the duration
of the synchronous check, including any native query. It releases that reference
on return and on exceptions. The importing assembly and search flags come
from the provider. Each provider decides how to report a missing library,
missing symbol or native error.

## Application resolvers

`NativeLibrary.TryLoad` checks the loader's search paths independently of a
host's `DllImportResolver`. Keep the library discoverable there even if the
application sets a custom resolver for P/Invoke. An application resolver can
still reject a native call after a successful export check.

On macOS, register any custom resolver for `typeof(AomCodec).Assembly` before
calling `AomCodec.Register()` or `SoftwareCodecs.RegisterAll()`. The application
then owns the mapping for `hkvideo_av1`. With the SDK's default resolver,
`libhkvideo_av1.dylib` takes precedence. The old `libhkvideo.dylib` name is
tried only when the preferred library fails to load. A missing symbol in a
loaded library does not trigger a second lookup.

## Local validation

From the repository root, run the portable checks with .NET 10 on Windows,
macOS or glibc Linux.

```sh
dotnet run --project validation/native-bridges -c Release
```

For load and unload counts on macOS or glibc Linux, use a fresh trace path on
each run. The small C fixture records each acquisition and release, including
the missing export and exception paths.

```sh
out="$(mktemp -d)"
case "$(uname -s)" in
  Darwin) cc -dynamiclib validation/native-bridges/probe.c -o "$out/probe.dylib" ;;
  Linux) cc -shared -fPIC validation/native-bridges/probe.c -o "$out/probe.so" ;;
esac
HK_BRIDGE_TRACE="$out/trace" dotnet run --project validation/native-bridges -c Release -- "$out"/probe.*
```

On macOS, run each availability case in a separate process so the cached AV1
probe sees the intended bridge. Run from a clean build without installed
HaishinKit native libraries. The fixtures never open a camera or decoder.

```sh
out="$(mktemp -d)"
mkdir "$out/missing" "$out/partial" "$out/no-free" "$out/unsupported"
cc -dynamiclib validation/native-bridges/mac-diagnostics.c -o "$out/partial/libhkvt.dylib"
cp "$out/partial/libhkvt.dylib" "$out/partial/libhkmaccapture.dylib"
cp "$out/partial/libhkvt.dylib" "$out/no-free/libhkvt.dylib"
cc -dynamiclib -DMISSING_FREE validation/native-bridges/mac-diagnostics.c -o "$out/no-free/libhkmaccapture.dylib"
cc -dynamiclib -DCOMPLETE_AV1_PROBE validation/native-bridges/mac-diagnostics.c -o "$out/unsupported/libhkvt.dylib"
for mode in missing partial no-free unsupported; do
  DYLD_LIBRARY_PATH="$out/$mode" dotnet run --project validation/native-bridges -c Release -- --mac-diagnostics "$mode"
done
DYLD_LIBRARY_PATH="$out/unsupported" dotnet run --project validation/hlg-registry -c Release -- --av1-negotiation
```

On macOS, verify H.264 and HEVC registration order, GPU selection and RTMP
advertisements with isolated bridges. The `no-next` case decodes a host picture
when Metal is available but the decoder cannot export a surface. The fixtures
also check VA-API and NVDEC host exports without a Linux driver.

```sh
out="$(mktemp -d)"
mkdir "$out/missing"
for mode in partial legacy no-surface no-next hardware; do
  mkdir "$out/$mode"
  flag=$(echo "$mode" | tr 'a-z-' 'A-Z_')
  cc -dynamiclib -D"$flag" validation/hlg-registry/gpu-playback.c -o "$out/$mode/libhkvt.dylib"
  cp "$out/$mode/libhkvt.dylib" "$out/$mode/libhkvaapi.dylib"
  cp "$out/$mode/libhkvt.dylib" "$out/$mode/libhkvideo_hw.dylib"
done
dotnet build validation/hlg-registry -c Release
for mode in missing partial legacy no-surface no-next hardware; do
  DYLD_LIBRARY_PATH="$out/$mode" dotnet validation/hlg-registry/bin/Release/net10.0/HlgRegistry.dll --gpu-negotiation "$mode"
done
# Requires hardware H.264 and HEVC decoding and a working Metal device.
bash Codecs/VideoToolbox/native/build.sh "$out/real/libhkvt.dylib"
DYLD_LIBRARY_PATH="$out/real" dotnet validation/hlg-registry/bin/Release/net10.0/HlgRegistry.dll --gpu-negotiation real
```

On Linux, use an isolated build without installed HaishinKit codec bridges.
These fixtures isolate AVC and HEVC from automatic AV1 probing. Missing or
incomplete decoder bridges must leave GPU selection open after negotiation.

```sh
out="$(mktemp -d)"
mkdir "$out/missing" "$out/partial"
cc -shared -fPIC -DPARTIAL validation/hlg-registry/gpu-playback.c -o "$out/partial/libhkvaapi.so"
cp "$out/partial/libhkvaapi.so" "$out/partial/libhkvideo_hw.so"
dotnet build validation/hlg-registry -c Release
for mode in missing partial; do
  LD_LIBRARY_PATH="$out/$mode" dotnet validation/hlg-registry/bin/Release/net10.0/HlgRegistry.dll --gpu-negotiation "$mode"
done
```

On an Apple silicon Mac with pkg-config and libaom, check both library names
and a preinstalled application resolver in separate Native AOT processes.

```sh
out="$(mktemp -d)"
bash Codecs/Portable/native/build-macos.sh "$out/current/libhkvideo_av1.dylib"
mkdir "$out/legacy"
cp "$out/current/libhkvideo_av1.dylib" "$out/legacy/libhkvideo.dylib"
dotnet publish validation/native-bridges -c Release -r osx-arm64 -p:PublishAot=true -o "$out/app"
for name in current legacy; do
  DYLD_LIBRARY_PATH="$out/$name" "$out/app/NativeBridgeValidation" --av1
done
DYLD_LIBRARY_PATH="$out/current" "$out/app/NativeBridgeValidation" --av1-resolver
```
