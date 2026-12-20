# Local Linux x64 NuGet package

Build on an x86-64 glibc Linux host with the .NET 10 SDK. Use the same distribution and native library versions as the deployment host. On Ubuntu 24.04, run the following commands from the repository root.

```sh
sudo apt install build-essential linux-libc-dev cmake pkg-config libopenh264-dev
bash scripts/pack-local-linux.sh
```

The script builds the portable SDK, compiles the native bridges, and restores a test application from a temporary local feed with a clean package cache. It verifies the package layout, loads both bridges and initializes the H.264 encoder without opening a camera or recording audio. The tested package is copied to `obj/p1-pack/feed/`. Nothing is published remotely.

Pass a destination directory and a new version when rebuilding for an existing consumer. NuGet caches installed versions. For example, `bash scripts/pack-local-linux.sh /tmp/hk-feed 0.1.0-local.2` generates a second version.

## Consume

Add a package reference to a .NET 10 application and restore from the local feed. The following example uses the default version.

```sh
dotnet add package HaishinKit.csharp.Linux.Local --version 0.1.0-local.1 --source /absolute/path/to/obj/p1-pack/feed
```

This local package bundles the base SDK, all six software codec providers, all three streaming providers and both registration assemblies for `net10.0`. It ships two native bridges for `linux-x64`, `libhkopenh264.so` and `libhkv4l2.so`. Do not combine it with a package or project providing the same assemblies. ARM64 and musl are outside this package's scope.

Register the providers once before probing codecs or opening sessions. The following example enables H.264 and Opus only.

```csharp
using HaishinKit.Codecs;

OpenH264Codec.Register();
OpusCodec.Register();
```

Use `SoftwareCodecs.RegisterAll()` for all bundled codecs. For network sessions, call `HaishinKit.Streaming.StreamingProtocols.RegisterAll()` before using the shared session factory. Registration does not install native dependencies. For a smaller managed distribution, use the individual codec packages in place of this local bundle.

## Optional modules

Set `HK_LINUX_EXTRA_NATIVE` to the directory containing the [optional native modules](linux-media.md)
to include `libhkaudio.so`, `libhkscreen.so`, `libhkvideo_hw.so`, and the separate
`libhkvideo_av1.so` and `libhkde265.so` bridges as needed. The latter requires system libde265 and includes a notice in `licenses/libde265.LICENSE`.
The validation app loads every selected module. Install the same runtime libraries on
the consumer. Vulkan composition requires the opt-in SDK source build.

## Runtime requirements

- OpenH264 requires the matching system library. The Ubuntu 24.04 build uses `libopenh264-7`. V4L2 needs a compatible camera and permission to access its device node.
- For MJPEG input, install `libjpeg-dev` before packing and `libjpeg-turbo8` on the Ubuntu 24.04 consumer.
- PipeWire audio uses `libhkaudio.so`, `libpipewire-0.3-0t64` and a running PipeWire session. WSLg audio depends on its PulseAudio server and `libpulse0`.
- Install `libopus-dev` for Opus, `libfdk-aac2` for AAC-LC and `libsrt-openssl-dev` for SRT as needed. Other optional SDK features, including WebRTC and VP8/VP9, require their own native libraries.
- System libraries, FFmpeg and audio daemons are not bundled.
