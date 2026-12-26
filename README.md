# 📡 [HaishinKit](https://haishinkit.com/) for .NET

[![NuGet](https://img.shields.io/nuget/vpre/HaishinKit)](https://www.nuget.org/packages/HaishinKit/)
[![.NET 10](https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet)](docs/desktop-platform-support.md)
[![BSD-3-Clause](https://img.shields.io/badge/License-BSD--3--Clause-blue.svg)](LICENSE)
[![Sponsor](https://img.shields.io/badge/Sponsor-%E2%9D%A4-ff69b4?logo=github)](https://github.com/sponsors/shogo4405)

A C# SDK for capturing, mixing, recording and streaming live audio and video
on **Windows, Linux and macOS**.

[Sample app](exsample/README.md) · [SDK guide](docs/sdk-guide.md) · [API reference](https://docs.haishinkit.com/net/latest/) · [Releases](https://github.com/HaishinKit/HaishinKit.net/releases)

## 🎨 Features

- Mix camera feeds, microphone audio and screen captures with `MediaMixer`.
- Add text, images, video and animated overlays to a scene.
- Publish and play streams over RTMP/RTMPS, SRT and WHIP/WHEP with `StreamSession`.
- Record locally and stream to multiple destinations at the same time.

## 📦 Installation

Use .NET 10. Target `net10.0-windows` on Windows and `net10.0` on Linux or macOS.

For RTMP and RTMPS, install the following package in your project. NuGet
also installs the base `HaishinKit` SDK.

```sh
dotnet add package HaishinKit.Streaming.Rtmp --version 0.1.0
```

Register the transport once at startup, before creating sessions.

```csharp
using HaishinKit.Streaming;

StreamSessionRegistry.Default.UseRtmp();
```

See the RTMP examples for [publishing](docs/rtmp-client.md#publish-from-a-mixer) and [playback](docs/rtmp-client.md#playback-and-events).
Keep all HaishinKit packages on the same version.

| To use | Install |
| --- | --- |
| Mixing and recording | [HaishinKit](docs/packages/HaishinKit.md) |
| RTMP and RTMPS | [HaishinKit.Streaming.Rtmp](docs/packages/HaishinKit.Streaming.Rtmp.md) |
| SRT | [HaishinKit.Streaming.Srt](docs/packages/HaishinKit.Streaming.Srt.md) |
| WebRTC, WHIP and WHEP | [HaishinKit.Streaming.WebRtc](docs/packages/HaishinKit.Streaming.WebRtc.md) |
| All streaming protocols | [HaishinKit.Streaming](docs/streaming-packages.md) |
| Software codecs | [HaishinKit.Codecs or individual codecs](docs/codec-packages.md) |
| PAG animations | [HaishinKit.ScreenObjects.Pag](docs/packages/HaishinKit.ScreenObjects.Pag.md) |
| Lottie animations | [HaishinKit.ScreenObjects.Lottie](docs/packages/HaishinKit.ScreenObjects.Lottie.md) |
| Both animations, text, images and browser capture | [HaishinKit.ScreenObjects.All](Mixer/Screens/All/PACKAGE.md) |

**Upgrading from preview.2** — Replace `HaishinKit.VisualSources` with
`HaishinKit.ScreenObjects.All`. If you used PAG or Lottie from the base SDK,
add the corresponding package and rebuild. Type names and namespaces are unchanged.

SRT, WebRTC and software codecs require [native libraries](docs/nuget-native.md)
for your platform.

## 🐾 Example app

Try the [Avalonia sample](exsample/README.md) without a streaming server.
After setup, run the command for your OS from the repository root.

| Platform | Run |
| --- | --- |
| Windows | `dotnet run -c Release --project exsample` |
| macOS | `bash exsample/run-macos.sh` |
| Linux | `bash exsample/run.sh` |

Select **配信 → ローカルで送受信** to publish the test pattern over RTMP and
watch it on the same computer. Select **送受信を停止** to stop.

## 📚 Documentation

- [Platform and codec support](docs/desktop-platform-support.md)
- [Streaming protocols](docs/streaming-packages.md) and [multitrack streaming](docs/multitrack.md)
- [SDK guide](docs/sdk-guide.md) and [API reference setup](docs/sdk-guide.md#generate-the-api-reference-locally)

## 🌏 Related projects

[Swift for Apple platforms](https://github.com/HaishinKit/HaishinKit.swift) ·
[Kotlin for Android](https://github.com/HaishinKit/HaishinKit.kt) ·
[Dart for Flutter](https://github.com/HaishinKit/HaishinKit.dart)

## 📜 License

[BSD 3-Clause](LICENSE) · [Third-party notices](docs/nuget-licenses.md)
