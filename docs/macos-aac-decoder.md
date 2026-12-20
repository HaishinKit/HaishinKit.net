# 🍎 macOS AAC-LC decoding

`AudioCodec.CreateAacDecoder(audioSpecificConfig)` uses AVAudioConverter on macOS and the existing
FDK decoder on Linux. Windows uses Media Foundation through 48 kHz and FDK-AAC 2.x
(`libfdk-aac-2.dll` with the default 16-bit PCM ABI) for 64, 88.2 and 96 kHz.
Missing optional support on Windows is reported as `NotSupportedException`.
Create, use and dispose the Windows decoder on one MTA thread. The macOS decoder is included in `libhkaac.dylib` alongside the encoder;
rebuild the library after updating. Existing encoder exports are unchanged.

Input is one complete raw AAC-LC access unit per call, configured by a standard indexed
AudioSpecificConfig. Supported rates are 8, 11.025, 12, 16, 22.05, 24, 32, 44.1, 48, 64, 88.2 and
96 kHz, with one or two channels and 1024 frames per packet. SBR, explicit-frequency ASC, PCE
channel configuration and 960-frame AAC are rejected. An optional sync extension explicitly
disabling SBR and zero padding are accepted, matching the Linux decoder's ASC policy.

`Decode` returns independently owned, interleaved PCM16 stereo for playback. Its coded PCM span
preserves the configured mono/stereo channel layout and sample rate; mono playback duplicates
each sample into left and right channels. Packet timing, encoder priming and trimming remain the
transport caller's responsibility. The converter uses no additional priming, emits a complete
1024-frame block per accepted packet, and has no delayed-output API. Empty packets return null;
failed conversions return null and reset native converter history. `Reset` creates a fresh decoder
and discards history. Create, decode, reset and dispose on the same processing thread.

## 🔧 Build and validate

From the repository root, with .NET 10 SDK, Xcode/Swift and FFmpeg installed:

```sh
dotnet build validation/macos-aac-decoder -c Release -p:TargetFrameworks=net10.0
out=validation/macos-aac-decoder/bin/Release/net10.0
bash Codecs/Aac/native/build.sh "$out/libhkaac.dylib"
dotnet "$out/MacOSAacDecoderValidation.dll"
bash validation/macos-aac-decoder/external-fixtures.sh
```

Set `DEVELOPER_DIR` when the desired Xcode is not selected. FFmpeg is only a validation dependency.
The existing sample launcher already runs the AAC native build script and therefore includes
the decoder without an additional native dependency.

Pass `--fdk` to the validation executable to require all 12 encoder and decoder
rates, or `--without-fdk` to check that an absent optional library is reported.
For example, on macOS with the [optional FDK-AAC encoder](macos-aac.md#selecting-an-aac-rate)
available, run
`DYLD_LIBRARY_PATH="$(brew --prefix fdk-aac)/lib" dotnet "$out/MacOSAacDecoderValidation.dll" --fdk`.
On Windows, use `dotnet run --project validation/windows-aac-decoder -c Release -- --fdk`.
The default invocation checks the native rates without requiring FDK-AAC.

## 🧪 Development checks

2026-12-14, macOS 27.2 ARM64, Xcode 27.2, .NET SDK 10.0.405, changes based on `93aeba4`:

- AVAudioConverter encode/decode: 44.1/48 kHz, mono/stereo, 48 packets each; PCM shape,
  non-silent RMS, mono duplication, empty input, reset, malformed-input recovery and disposal passed.
- Independent FFmpeg AAC-LC inputs: all 12 rates and both channel counts passed. Checks decoded
  packet/sample counts, non-silent RMS and 440/880 Hz channel identity.
- Invalid ASC checks reject truncated, non-LC, unsupported channel counts and 960-frame layouts.

These checks cover the codec boundary. RTMP/SRT integration and speaker playback are tested
separately by the sample's macOS feature work. HE-AAC and multichannel decoding are outside scope.
