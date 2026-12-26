# Choosing HaishinKit software codecs

The `HaishinKit` package provides MediaMixer, the codec interfaces, platform backends and shared session contracts. For network sessions, add the matching `HaishinKit.Streaming.Rtmp`, `HaishinKit.Streaming.Srt` or `HaishinKit.Streaming.WebRtc` package and register it before connecting. Installing a provider also installs the matching base SDK as a dependency. Use the same release of each package.

For example, install `HaishinKit.Codecs.Opus` from your local feed and register it before starting a mixer, WebRTC duplex session or playback.

```csharp
using HaishinKit.Codecs;
using HaishinKit.Streaming;

OpusCodec.Register();
using var encoder = AudioCodec.CreateEncoder(AudioStreamCodec.Opus, new());
```

Registration is process-wide, thread-safe and idempotent. It affects future lookups on existing and new registries. It does not replace a running encoder. Application factories still take precedence for ordinary registry lookups. WebRTC duplex audio explicitly selects libopus because its capture and playback operations can switch threads. Automatic publishing can still prefer hardware. Selecting a specific factory identifier requires that provider. Use `CodecCapabilities` probes to verify that the native runtime is usable.

| Package | Registration | Native requirements |
|---|---|---|
| HaishinKit.Codecs.OpenH264 | `OpenH264Codec.Register()` | Linux H.264 with hkopenh264 and OpenH264 |
| HaishinKit.Codecs.Vpx | `VpxCodec.Register()` | VP8 and VP9 with hkvpx and libvpx |
| HaishinKit.Codecs.Aom | `AomCodec.Register()` | AV1 with hkaom for Windows and HLG, hkvideo_av1 for Linux and macOS SDR |
| HaishinKit.Codecs.De265 | `De265Codec.Register()` | Linux HEVC SDR and Main10 HLG playback via libhkde265.so and system libde265 |
| HaishinKit.Codecs.Opus | `OpusCodec.Register()` | libopus and, on macOS, hkopus |
| HaishinKit.Codecs.FdkAac | `FdkAacCodec.Register()` | FDK-AAC 2.x for Linux AAC and additional platform-specific sample rates |
| HaishinKit.Codecs | `SoftwareCodecs.RegisterAll()` | All six managed providers. Native requirements depend on the selected routes |

## Finishing software video encoding

Call `IVideoEncoder.Drain()` after the last picture and forward any returned packets.
For VP8, VP9, AV1 (SDR or HLG) and OpenH264, repeated calls return an empty list.
After the first drain, encoding another picture, requesting a keyframe or changing
the bitrate throws `InvalidOperationException`. Dispose the encoder and create a
new one to resume. Read any required sequence header before draining.

The desktop check registers the providers and exercises them directly through
`VideoCodecRegistry`, including the AV1 HLG registry from `HlgVideoOutput`.
Put `hkvpx` and an HLG-capable `hkaom` on the native library search path.
Linux and macOS also need `hkvideo_av1` for SDR. Linux additionally checks
`hkopenh264`. Use `net10.0-windows` on Windows.

```sh
dotnet run --project validation/desktop-codecs -c Release -f net10.0 -- --software-drain
```

## Migrating source references

Rebuild applications that previously referenced only `HaishinKit.csharp.csproj`. Add a project reference such as `Codecs/Opus/HaishinKit.Codecs.Opus.csproj` for each required provider. For the complete set, reference `Codecs/All/HaishinKit.Codecs.csproj` and register all providers. Update audio and video Media Foundation imports to `HaishinKit.Codecs.MediaFoundation`. A native import resolver is scoped to its assembly. The Aom assembly installs a bridge resolver on macOS.

## Building a local NuGet feed

From the SDK checkout, run the following with the .NET 10 SDK and Bash. Use a new version when changing a local package to avoid stale NuGet caches.

```sh
bash scripts/pack-codecs.sh ./obj/codecs/feed 0.1.0-local.1
bash validation/codec-packages/run.sh ./obj/codecs/feed 0.1.0-local.1
```

The modular feed includes Vulkan support on both targets. Consumer validation restores external dependencies from the build cache and HaishinKit packages only from the specified feed.

The [standard release](nuget-packages.md) contains managed binaries. For a private feed, follow the [native setup guide](nuget-native.md). Supply native dependencies on the host or stage the libraries and notices authorized for redistribution under an absolute `HK_CODEC_ASSETS` directory before packing. For example, use `$HK_CODEC_ASSETS/HaishinKit.Codecs.Opus/runtimes/osx-arm64/native/` and `$HK_CODEC_ASSETS/HaishinKit.Codecs.Opus/licenses/`. Include transitive libraries with portable load paths. Append `--native` to the validation command to exercise an Opus round trip.

For independent bridges, configure `Codecs/Portable/native` in separate CMake build directories with `-DHKVIDEO_AV1_ONLY=ON` for AV1, `-DHKVIDEO_HEVC_ONLY=ON` for Linux HEVC playback. The default build produces both libraries separately. The Windows and Linux local bundle scripts produce separate, all-in-one packages. Do not mix those bundles with the modular packages.
