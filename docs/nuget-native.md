# Native dependencies for the modular NuGet packages

The [local modular feed](nuget-packages.md) builds 15 packages. The HaishinKit archives contain managed
assemblies, resources, documentation and build metadata. They do not contain
SDK native bridges, transport DLLs, codec binaries or GPU drivers. Applications
supply the native components required by the selected features. NuGet dependencies
can still add native assets to the application, especially for Skottie and browser capture.

Use `net10.0-windows` for Windows, `net10.0` for Linux and macOS, and publish
for the application's runtime identifier (RID). Match the **process**
architecture, including when running under emulation. Build bridges from the
same SDK revision as the managed package or obtain compatible builds from the
application distributor. The bridge build examples below require an SDK source
checkout. The packages alone do not provide the bridge sources.

## Choose a transport and codecs

The tables show common filenames for the default loader. Put application-owned
libraries beside the published application or install them on the host's loader
path. Check each bridge's linked dependencies as well. A versioned Linux runtime
such as `libopus.so.0` may also need its distribution's unversioned loader link.

| Package under HaishinKit | Windows | Linux | macOS |
| --- | --- | --- | --- |
| Streaming.Rtmp | Managed | Managed | Managed |
| Streaming.Srt | `srt.dll` | `libsrt.so` | `libsrt.dylib` |
| Streaming.WebRtc | `datachannel.dll` | `libdatachannel.so` | `libdatachannel.dylib` |
| Codecs.Opus | `libopus.dll` | `libopus.so` | `libopus.dylib` plus `libhkopus.dylib` for encoding |
| Codecs.FdkAac | `libfdk-aac-2.dll` | `libfdk-aac.so.2` | `libfdk-aac.2.dylib` for encoding above 48 kHz |
| Codecs.OpenH264 | Linux only | `libhkopenh264.so` with OpenH264 | Linux only |
| Codecs.Vpx | `hkvpx.dll` and `libvpx.dll` | `libhkvpx.so` with libvpx | `libhkvpx.dylib` with libvpx |
| Codecs.Aom | `hkaom.dll` | `libhkvideo_av1.so` for SDR, `libhkaom.so` for HLG | `libhkvideo_av1.dylib` for SDR, `libhkaom.dylib` for HLG |
| Codecs.De265 | Linux only | `libhkde265.so` with system libde265 for HEVC playback | Linux only |

- `HaishinKit.Streaming` registers all transports when you call
  `StreamingProtocols.RegisterAll()`. `HaishinKit.Codecs` provides
  `SoftwareCodecs.RegisterAll()`. The two packages have independent dependencies.
  See [registration examples](streaming-packages.md) and [codec selection](codec-packages.md).
- RTMP needs no native transport, but mixing or decoding can require native codecs.
  SRT needs an encryption-enabled libsrt build for encrypted sessions. Include any
  crypto libraries used by that build.
- WebRTC, WHIP and WHEP require libdatachannel 0.25.0 built with media
  support. Check for `rtcSetLocalDescriptionEx` and `rtcSetH264Depacketizer`.
  WHEP initializes an Opus decoder. WHIP audio from the mixer requires a 48 kHz
  Opus encoder. Duplex audio selects libopus. Register the matching codecs before
  creating sessions and include a video backend for the negotiated format.
- Linux loads the AV1 and HEVC bridges independently. macOS also accepts
  `libhkvideo.dylib` for AV1 SDR. Check for libaom when linking dynamically.
  See [native bridge probes](native-bridges.md) for library priority and application resolvers.

## Base SDK and visual layers

A base package install does not require every device or codec backend. Check
the [desktop support matrix](desktop-platform-support.md) for route selection.

| Feature | Host setup |
| --- | --- |
| Windows capture and platform codecs | Use the Windows target and check the installed Media Foundation codecs for the requested format. |
| [Linux devices](linux-media.md) | `libhkv4l2.so` for V4L2, `libhkaudio.so` for PipeWire, `libpulse.so.0` for PulseAudio, `libhkscreen.so` for desktop capture and `libhkx11.so` for X11 window capture. Check device permissions and the active desktop session. |
| [macOS media](macos-platform.md) | `libhkvt.dylib` for VideoToolbox, `libhkvtfile.dylib` for the file decoder, `libhkaac.dylib` for AudioConverter and `libhkmp4.dylib` for recording. Capture uses `libhkmaccapture.dylib`, `libhkmacaudio.dylib` or `libhkscreenmac.dylib` depending on the input. |
| GPU acceleration | Vulkan composition requires a compatible loader and driver. The Silk.NET.Vulkan binding does not install either. Windows and Linux Vulkan Video use separate `hkvulkanvideo` and `hkvulkanav1` bridges. Other optional paths include `hkvideo_hw` and Linux `hkvaapi`. Check the hardware and driver on the actual host. |
| Noise suppression | Build [hkrnnoise](../Mixer/Audio/Rnnoise/native/CMakeLists.txt) with the matching RNNoise source and model. |
| [ScreenObjects.Pag](packages/HaishinKit.ScreenObjects.Pag.md) | Supply libpag with its C API enabled. Windows checks `pag.dll` first, then `libpag.dll`. Linux uses `libpag.so`. macOS accepts `libpag.dylib` with the original C symbols or Studio's `hks_pag_*` aliases. |
| [ScreenObjects.Lottie](packages/HaishinKit.ScreenObjects.Lottie.md) | Keep the SkiaSharp native assets from publish. Skottie runs without a browser. |
| [ScreenObjects.All](../Mixer/Screens/All/PACKAGE.md) | Includes both animation packages. Supply libpag only for PAG. Browser layers need WebView2 Runtime on Windows, Playwright driver files and sandbox-capable Chromium on Linux, or `libhkwebkit.dylib` and an AppKit loop on macOS. |

## Build selected bridges

Run from the SDK root. Use separate build directories, and copy the resulting
libraries and their approved dependencies into the matching host deployment.

### Windows

Use a Visual Studio C++ toolchain and CMake. For an x64 AV1 build, set
`AOM_SOURCE_DIR` to a local libaom source tree.

```powershell
cmake -S Codecs/Aom/native -B obj/native/aom -A x64 "-DAOM_SOURCE_DIR=$env:AOM_SOURCE_DIR"
cmake --build obj/native/aom --config Release --target hkaom
```

The [VPX project](../Codecs/Vpx/native/CMakeLists.txt) needs `VPX_SOURCE_DIR`,
`VPX_STATIC_LIBRARY` and `VPX_EXPORTS` from the same upstream build. Deploy both
DLLs.

### Linux

Use CMake, pkg-config and a C++17 compiler. For H.264 install the OpenH264
development files. For AV1 install libaom headers and libraries.

```sh
cmake -S Codecs/OpenH264/native -B obj/native/openh264 -DCMAKE_BUILD_TYPE=Release
cmake --build obj/native/openh264 --parallel
cmake -S Codecs/Portable/native -B obj/native/av1 -DHKVIDEO_AV1_ONLY=ON -DCMAKE_BUILD_TYPE=Release
cmake --build obj/native/av1 --parallel
```

For HEVC playback use a new build directory with `-DHKVIDEO_HEVC_ONLY=ON` and install
the libde265 development files. Deploy `libde265.LICENSE` alongside `libhkde265.so`. For VP8/VP9 or AV1 HLG use
`Codecs/Vpx/native` or `Codecs/Aom/native` with the corresponding pkg-config
module (`vpx` or `aom`). See [Linux setup](linux-media.md) for device bridges.

### macOS

With Xcode command line tools, pkg-config, libopus, libvpx and libaom installed,
run only the scripts needed for your routes. Set a compatible deployment target.

```sh
out="$PWD/obj/native/macos"
bash Codecs/Opus/native/build.sh "$out/libhkopus.dylib" "$(pkg-config --variable=libdir opus)/libopus.dylib"
bash Codecs/Vpx/native/build-macos.sh "$out/libhkvpx.dylib"
bash Codecs/Portable/native/build-macos.sh "$out/libhkvideo_av1.dylib"
bash Codecs/VideoToolbox/native/build.sh "$out/libhkvt.dylib"
bash Codecs/Aac/native/build.sh "$out/libhkaac.dylib"
bash Mixer/Screens/WebView/MacOS/build.sh "$out/libhkwebkit.dylib"
```

The [network helper](../scripts/build-macos-network.sh) builds libdatachannel
and copies the local SRT library and notices. Inspect dependencies before
moving these development builds to a host without Homebrew.

## Verify the published application

1. Publish to a clean directory per RID. Inspect linked dependencies with
   `dumpbin /DEPENDENTS`, `readelf -d` or `otool -L`. Resolve missing symbols,
   architecture mismatches and build-machine paths. Test outside the build tree.
2. Check initialization after registration on a worker thread (MTA on Windows).
   For example, a consumer of `HaishinKit.Codecs.Opus` can run the following.

```csharp
using HaishinKit.Codecs;
using HaishinKit.Streaming;

OpusCodec.Register();
var encoder = CodecCapabilities.ProbeEncoder(AudioStreamCodec.Opus, new AudioEncoderSettings());
var decoder = CodecCapabilities.ProbeDecoder(AudioStreamCodec.Opus);
System.Console.WriteLine($"Opus encode {encoder.Status}, decode {decoder.Status}");
```

3. Inspect the probe's `Error` when unavailable. Exercise an actual encode/decode
   round trip and open the chosen transport with a controlled endpoint on the
   target OS. Session creation alone does not exercise the network or device.
4. Check [redistribution notices](nuget-licenses.md) against the final files
   including transitive dependencies, statically linked code and driver helpers.

## Private feeds

Separate approved local staging from public packages. Use the individual
codec and transport pack scripts with a fresh local version and a separate
feed only after reviewing each native build. Keep provider-specific binaries
and notices in the [staging layout](nuget-licenses.md#what-the-modular-packages-distribute).
Keep the legacy Windows and Linux all-in-one bundles out of the modular feed.
