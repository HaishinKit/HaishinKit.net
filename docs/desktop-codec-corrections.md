# Desktop codec corrections promoted from Studio

The SDK now owns codec behavior previously registered as Studio-only factories.
The application's UI still chooses a codec/backend and decides whether a GPU is
required; those are product policies rather than codec workarounds.

## Windows AAC

`AudioCodecRegistry` includes the Windows `media-foundation-aac` encoder, selected
for 44.1 or 48 kHz mono or stereo AAC-LC with 96/128/160/192 kbit/s.
The Kotlin mono preset requests 64 kbit/s and can fail on transforms that reject it. The synchronous MFT is primed
with silence until its first packet (at most eight blocks). `Lookahead` reports
the retained priming delay, and the mixer keeps the media timeline compensated.
Each subsequent encode accepts exactly 1024 PCM frames with the configured channels and returns one
owned packet. Initialization failure cleans up both the transform and MF runtime;
repeated disposal is safe. Studio no longer registers a private AAC factory.

## Windows AVC display geometry

The SDK's Media Foundation H.264 decoder now applies the SPS display crop when
MF reports the coded macroblock extent, for example 640x368 for a 640x360 stream.
Luma and chroma use their own coded-plane offsets. Frames already at the display
extent are not cropped again. Reset discards the previous crop and the next
accepted parameter sets restore it. The managed parser keeps the original
bounded subset: 8-bit 4:2:0 profiles without scaling matrices; unsupported or
malformed SPS leaves the decoder's frame unchanged. HEVC behavior is unchanged.
This correction applies both to registry-created decoders and live SDK playback,
instead of needing an application-side decoder wrapper.

## Linux OpenH264 profiles and frame rates

The `openh264` encoder accepts integer rates from 1 through 60 fps. Use
`VideoEncoderSettings.H264Profile` to request Baseline (66, also the default),
Main (77) or High (100). Leave `H264Level` unset for automatic selection.
To require an AVC level, use its numeric ID, for example 32 for level 3.2.
This option requires the rebuilt bridge with `hk_openh264_encoder_create_v3`.
If OpenH264 negotiates a different level, encoder creation fails.
Main and High enable CABAC. The bridge passes the actual frame rate, bitrate
and timestamps to OpenH264 and checks the negotiated profile and rate. The
default GOP is two seconds. A custom GOP is measured in frames.

Rebuild `libhkopenh264.so` from `Codecs/OpenH264/native` for the new
`hk_openh264_encoder_create_v2` entry point. The original entry point remains
available. With an older bridge, Baseline at 1–30 fps continues to work and
Baseline at 60 fps keeps its half-speed codec clock and half target bitrate.
The legacy path retains the original 60 fps PTS/DTS and GOP in output samples.
Requesting Main, High or 31–59 fps with an older bridge fails explicitly.

## Windows GPU factories

`MediaFoundationNvencEncoderFactory` exposes the existing SDK NVENC implementation
as an explicit registry factory (`media-foundation-nvenc`). SDR H.264 and HEVC
without B-frames own their MF runtime. Registering this factory leaves AV1 selection unchanged.
Request `CodecCapabilities.CreateHardwareRegistry("nvenc", VideoStreamCodec.Av1)`
to use the [Windows x64 NVIDIA bridge](../README.md#nvidia-on-windows-x64)
shared with `NvdecVideoDecoderFactory` for H.264, HEVC and AV1 playback. The encoder
propagates its generation, forwards GOP size and dynamic controls, and
fails if NVENC cannot open. With `MaxBFrames = 0`, H.264 passes profile and
level overrides to the hardware MFT. To request one to four B-frames for SDR
H.264 or HEVC, select `CodecCapabilities.GetBFrameEncoder(codec, "nvenc")`
and pass its factory identifier to the corresponding hardware registry.
This route uses the native NVIDIA bridge and preserves presentation timestamps
through drain. An unavailable bridge or unsupported device fails the request
without falling back to the MFT or software. Studio's required-backend wrapper remains a
UI/publishing policy. The former Studio Vulkan wrapper is removed in favor of
the SDK's existing `VulkanVideoEncoderFactory(inputBt601: true)`, including its
existing bitrate/GOP handling and lifecycle checks.

The old application `LayerPcm` helper was a leftover of source-linking the SDK's
AAC decoder. It is removed; it is not another public SDK API. Studio monitors the selected speaker through the SDK.

## Validation

```sh
dotnet run --project validation/codec-corrections/CodecCorrectionsValidation.csproj
dotnet run --project validation/mf-aac-priming/MfAacPrimingValidation.csproj
dotnet build HaishinKit.csharp.csproj -p:TargetFrameworks=net10.0-windows
```

The first runs the SDK crop and legacy doubled-clock implementations with SPS,
owned NV12 images and a deterministic encoder: display extent, Y/UV planes,
no double crop, reset/malformed SPS and all 120 60 fps timestamps/bitrate/keyframe
controls. The second compiles the actual AAC factory against a fake deterministic
MFT to test priming/lookahead/input shape/timing/disposal and failure cleanup.
On Linux, run `dotnet run --project validation/linux-openh264 -c Release`
with the rebuilt bridge available to the loader. This checks the SPS profile,
keyframes, bitrate updates, decoded pixels and PTS/DTS at selected rates
including 31, 50 and 59 fps. With a legacy bridge, append `-- --legacy` to
exercise Baseline compatibility and rejection of unsupported combinations.

Those checks are not real Windows MFT or GPU verification. SDK and Studio were
also built on macOS and cross-built for Windows without warnings or errors.
Actual Windows AAC/MF/NVENC/Vulkan and Linux OpenH264 native playback/encoding
must be verified on the corresponding hosts; no physical input is opened by
these deterministic checks.
