# NuGet licensing and redistribution inventory

HaishinKit for .NET uses [BSD-3-Clause](../LICENSE). Preserve its copyright, conditions and disclaimer in binary distributions and observe the non-endorsement clause. Each modular package carries the SDK license at `LICENSE` and declares `BSD-3-Clause` in its metadata. The [package icon](../exsample/README.md) comes from the HaishinKit.swift macOS sample. Every package includes its [2015 notice](../exsample/Assets/HaishinKit.swift.LICENSE.txt) under `licenses/`. Each dependency, embedded resource, copied library and linked component retains its own terms. Studio needs a separate review for its application and installers.

This is a source and packaging inventory for maintainers. It records the project files and build recipes examined. A release decision still requires the exact archives, resolved versions, binary provenance, modifications and target markets. Upstream links identify the projects. Archive the texts from the actual releases used. This page provides neither a patent clearance nor a license for third-party files.

## What the modular packages distribute

The standard feed targets `net10.0` and `net10.0-windows`. A dependency in the generated `.nuspec` can contribute native code to an application even when the SDK archive contains only managed assemblies and documentation. Inspect both outputs.

| Package | Contents and dependencies | Redistribution review |
| --- | --- | --- |
| `HaishinKit` | SDK, platform bindings and graphics resources. `Silk.NET.Vulkan` 2.22.0 on both targets in the standard release build. | Preserve the [HaishinKit.kt notice](../Mixer/Graphics/Vulkan/Shaders/HaishinKit.kt.LICENSE) for [ported effects](../Mixer/Graphics/Vulkan/Shaders/README.md) embedded in `nv12-compose.spv`. Preserve the [Silk.NET.Vulkan](https://www.nuget.org/packages/Silk.NET.Vulkan/2.22.0) MIT text and its dependencies' notices when shipped. Check the native libraries below if supplied with the app. |
| `HaishinKit.Streaming.Rtmp` | Managed RTMP. The publishing port derives from HaishinKit.swift revision `0e0ce9e4321fbe2e45ad19283936ae81081db711`. | Keep the [original BSD-3-Clause notice](../exsample/Assets/HaishinKit.swift.LICENSE.txt) with the package and in application distributions. |
| `HaishinKit.Streaming.Srt`, `HaishinKit.Streaming.WebRtc` | Managed providers for SRT and libdatachannel respectively. WebRtc also covers WHIP and WHEP. | Check the native transport build, including its security and networking dependencies. |
| `HaishinKit.Codecs.{Aom,Vpx,Opus,OpenH264,De265,FdkAac}` | Six independent managed providers. | Review each selected native bridge and all linked codecs in the table below. |
| `HaishinKit.Streaming`, `HaishinKit.Codecs` | Registration assemblies that reference all three transport or all six software codec packages respectively. | Include the full dependency closure in the consumer audit, even if the app enables only one provider. |
| `HaishinKit.ScreenObjects.Pag` | Managed PAG bindings. The host supplies libpag. | Check the selected libpag build and its dependencies under [Other native dependencies](#other-native-dependencies). |
| `HaishinKit.ScreenObjects.Lottie` | Skottie renderer and SkiaSharp dependencies. | Review SkiaSharp and the native assets for the target platform. |
| `HaishinKit.ScreenObjects.All` | Both animation packages, text and image rendering, browser capture and a Windows embedded player. | Include both packages in the review. See [screen object packages](#screen-object-packages) for the player and browser assets. |

The [standard release script](../scripts/pack.sh) targets the [host-supplied native setup](nuget-native.md) and rejects native staging. Reserve the following staging inputs for separately reviewed **private feeds**. Use a distinct version and feed directory for each such build.

By default, [transport](streaming-packages.md) and [codec](codec-packages.md) packages rely on the host for their native libraries. [Protocol.props](../Streaming/Protocol.props) and [Codec.props](../Codecs/Codec.props) also support staging through `HaishinKitStreamingAssets` and `HaishinKitCodecAssets` (pack scripts use `HK_STREAMING_ASSETS` and `HK_CODEC_ASSETS`). Each root has the following layout.

```text
<package-id>/runtimes/<rid>/native/<library>
<package-id>/licenses/<notice-file>
```

Place notices directly in `licenses/` and use distinct names for different builds. The [provider pack check](../scripts/Pack-ProviderAssets.targets) rejects native files without a notice directory containing at least one file. It does not inspect the notice contents. Staging a binary alone cannot establish redistribution rights. Files under `licenses/` in a NuGet archive may need an explicit copy into the application or installer.

## Native transports and software codecs

The following are potential inputs to a package or app. The modular project files do not pin the external native builds. Record the version and origin for every runtime identifier (RID), including dependencies compiled into a bridge.

| Provider | Native components and primary sources | Before shipping binaries |
| --- | --- | --- |
| Srt | [libsrt](https://github.com/Haivision/srt/blob/master/LICENSE), MPL-2.0 | Preserve notices and license, provide recipients access to the corresponding MPL-covered sources including changes, and explain how to get them. Check the selected TLS or crypto implementation separately. |
| WebRtc | [libdatachannel](https://github.com/paullouisageneau/libdatachannel/blob/master/LICENSE), MPL-2.0 for the 0.25.0 builds | Apply the same [MPL source and notice checks](https://www.mozilla.org/en-US/MPL/2.0/FAQ/). Inspect the chosen build for libjuice, libsrtp, usrsctp, plog, JSON, TLS and other vendored dependencies. Collect their own notices, including static dependencies. |
| Aom | `hkaom` or `hkvideo_av1` with libaom, [BSD-2-Clause](https://aomedia.googlesource.com/aom/+/refs/heads/main/LICENSE) and [PATENTS](https://aomedia.googlesource.com/aom/+/refs/heads/main/PATENTS) | Carry copyright, terms, disclaimer, patent text and applicable `third_party` notices. See [AOM sections 1.2–1.3](https://aomedia.org/license/patent-license/) for reciprocity, reproduction and termination provisions. |
| Vpx | `hkvpx` and libvpx, [BSD-style license](https://chromium.googlesource.com/webm/libvpx/+/refs/heads/main/LICENSE) and [PATENTS](https://chromium.googlesource.com/webm/libvpx/+/refs/heads/main/PATENTS) | Preserve both texts, copyright, disclaimer and relevant vendored notices. Check the additional patent grant against changes to the implementation. |
| Opus | libopus and macOS `hkopus`, [COPYING](https://github.com/xiph/opus/blob/main/COPYING) and [patent disclosures](https://opus-codec.org/license/) | Retain BSD notices and disclaimer. Check included files, optional models, other licenses and applicable patent grants for the selected version. |
| OpenH264 | Linux `hkopenh264` and [OpenH264 source](https://github.com/cisco/openh264/blob/master/LICENSE), BSD-2-Clause | Preserve BSD notices. Distinguish a distribution build, a self-build and a [Cisco binary](https://www.openh264.org/BINARY_LICENSE.txt). Cisco's patent arrangement specifies a separate end-user download, user control, prescribed attribution at that control and full terms in the app. Do not assume a repackaged binary qualifies. Review AVC use in broadcasting separately. |
| De265 | Linux `libhkde265.so` dynamically links the system [libde265](https://github.com/strukturag/libde265/blob/master/COPYING) for playback. | Include `libde265.LICENSE` with the bridge. Preserve user replacement and debugging rights under LGPLv3. Review source and installation information obligations if distributing the library. Check HEVC patents separately. |
| FdkAac | FDK-AAC 2.x, [Fraunhofer NOTICE](https://github.com/mstorsjo/fdk-aac/blob/master/NOTICE) | Include the complete license and make full matching codec source with modifications available to binary recipients free of charge. Observe naming, dated change notices, fee and endorsement restrictions. Its copyright terms grant no patent license. Confirm applicable AAC authorization. |

An app using system codecs can have separate usage or patent questions. Record the intended use, territory and distribution model with the review.

## Other native dependencies

- **PAG**. `HaishinKit.ScreenObjects.Pag` provides the [PAG bindings](../Mixer/Screens/Pag/PagNative.cs). [Tencent's license file](https://github.com/Tencent/libpag/blob/main/LICENSE.txt) covers Apache-2.0 and separately licensed components. Inspect the actual library, decoder configuration, `Licenses` directory and any included ffavc or FFmpeg code. Preserve the applicable licenses and notices, including any source and relinking requirements.
- **Noise suppression**. For `hkrnnoise`, preserve [RNNoise COPYING](https://github.com/xiph/rnnoise/blob/main/COPYING) from the selected release and the [per-file notices](../Mixer/Audio/Rnnoise/native/NOTICE-RNNoise) for the repository's v0.2 snapshot `c9137adac37fe21ede831f8a0aa31c17560c01e7`. Check the origin and terms of any replacement model.
- **Platform bridges**. Keep the [VideoToolbox bridge attribution](../Codecs/VideoToolbox/native/LICENSE.txt). For [Linux VA-API](linux-media.md), inspect the actual libavcodec and libavutil build against [FFmpeg's licensing guidance](https://ffmpeg.org/legal.html), including enabled libraries and build flags. Audit copied GPU loaders, drivers, headers, shaders and capture libraries separately from OS APIs. For bundled SQLite, confirm the [upstream public-domain scope](https://www.sqlite.org/copyright.html) and check extensions independently.
- **Security libraries**. Check the actual OpenSSL or mbed TLS version and configured alternatives used by each transport. Preserve the corresponding licenses, applicable notices and modification statements, including [Apache-2.0](https://www.apache.org/licenses/LICENSE-2.0) requirements for [OpenSSL 3](https://github.com/openssl/openssl/blob/master/LICENSE.txt).

## Screen object packages

The [standalone Lottie package](packages/HaishinKit.ScreenObjects.Lottie.md) uses `SkiaSharp.Skottie` 3.119.4 on both targets. The portable target also uses `SkiaSharp.NativeAssets.Linux` 3.119.4. Preserve the [SkiaSharp MIT license](https://github.com/mono/SkiaSharp/blob/main/LICENSE.md) and review the resolved Skia native build and its own third-party notices.

The [ScreenObjects.All project](../Mixer/Screens/All/HaishinKit.ScreenObjects.All.csproj) adds browser dependencies and ships `lottie-web.LICENSE`. The standalone animation packages omit these assets.

- **Windows** embeds `lottie_light.min.js` 5.13.0. Keep [lottie-web's MIT notice](../Mixer/Screens/Lottie/Assets/lottie-web.LICENSE) in the package and published assets. [Microsoft.Web.WebView2 1.0.4022.49](https://www.nuget.org/packages/Microsoft.Web.WebView2/1.0.4022.49) supplies SDK files. Keep its `LICENSE.txt` and `NOTICE.txt` when redistributing the corresponding bits. Review [WebView2 Runtime deployment](https://learn.microsoft.com/en-us/microsoft-edge/webview2/concepts/distribution) separately for a bootstrapper, installer or fixed runtime.
- **Portable** references `Microsoft.Playwright` 1.66.0. Inspect the publish directory for the [MIT .NET binding](https://github.com/microsoft/playwright-dotnet/blob/main/LICENSE), the [Apache-2.0 Playwright driver](https://github.com/microsoft/playwright/blob/main/LICENSE), Node.js and their third-party notices. The package includes `.playwright/node/LICENSE`, `.playwright/package/{LICENSE,NOTICE,ThirdPartyNotices.txt}` and individual `.LICENSE` files under `.playwright/package/lib/`. Review each browser build separately if delivered with the app.

## Local bundles and Studio

The Windows `HaishinKit.csharp.Local` and [Linux `HaishinKit.csharp.Linux.Local`](linux-package.md) feeds are separate all-in-one development artifacts. The [Windows pack rules](../HaishinKit.csharp.csproj) take native DLLs and notice files from a local directory. The [Linux rules](../scripts/Pack-LocalLinux.targets) include `libhkopenh264.so`, `libhkv4l2.so` and any staged `extra/*.so`. Check external dependencies and notices for every extra file. Exclude these local artifacts from the modular release set.

Studio has its own release inventory. The following versions come from the desktop build recipes and may differ from deployed binaries. They are not SDK version constraints.

| Studio input | What to verify in the finished application |
| --- | --- |
| `desktop/HaishinStudio.csproj` | Include notices for the resolved SDK, Avalonia Desktop and Fluent 12.2.1, Material.Icons.Avalonia 3.0.2 and icon data, SharpGLTF.Core 1.0.7, Silk.NET.Vulkan 2.22.0, transitive packages and bundled .NET or ASP.NET Core runtimes. |
| Windows `desktop/build-codecs.ps1` | Check libaom 3.12.1, SRT 1.5.6, libdatachannel 0.25.0, Opus 1.6.1, external VPX, mbed TLS, RNNoise and optional Vulkan or NVIDIA bridges. Match packaged notices and source access instructions to the files actually installed. |
| macOS `desktop/Packaging/macOS/` | `Build-PortableRuntime.py` selects Opus 1.6.1, SRT 1.5.7, OpenSSL 3.5.9 and libdatachannel 0.25.0 with pinned submodules. `Build-VideoCodecs.py` selects libaom 3.12.1 and libvpx 1.16.0. Verify `PAG-Licenses` copied by `desktop/Platforms/MacOS/build-media.sh` for the static libpag 4.5.106 XCFramework, native notices, the optional Vulkan distribution, and runtime texts collected by `Copy-RuntimeLicenses.rb`. |
| Linux desktop deployment | Separate system-installed packages from shared libraries or bridges shipped with Studio. Capture the linked dependencies and provenance for each supported distro and architecture. |

## Release checklist

1. Pack the standard feed locally from a recorded SDK revision with native staging disabled. For a private staging build, also record the explicit inputs. List each `.nupkg` and examine the `.nuspec`, embedded assets, notices and native directories. Verify package IDs, versions, licensing and dependency groups for both targets.
2. Restore a clean consumer from the local feed for each supported target and RID. Record resolved direct and transitive versions from `project.assets.json` and the published `.deps.json`. Inventory publish and installer contents separately, including extracted or downloaded runtimes.
3. For each distributed binary, record origin, immutable revision, checksum, build options, patches, static inputs, dynamic dependencies and the matching license files. Use `dumpbin /DEPENDENTS`, `readelf -d` or `otool -L` locally as appropriate. Review build manifests for static inputs invisible in those reports.
4. Deliver the required attributions, complete license texts, relevant `NOTICE` and patent files, source access instructions and any required source or relinking materials. Verify recipients can reach them after installation. Track unresolved distribution and patent decisions with the release owner before including affected binaries.

The scripts and source files alone cannot verify a concrete set of staged binaries, the end-user download flow, source availability or commercial agreements. Recheck those items whenever the native build, packaging mode or publisher changes.
