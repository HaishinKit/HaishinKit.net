# Audio for externally scheduled file layers

`FileMediaAudioBuffer` and `FileMediaAudioDecoder` are public SDK APIs shared by
Windows, Linux and macOS. They replace Studio's local playback buffer and linked
AAC decoder sources. Live playback keeps its own scheduler. SRT and MPEG-TS
file playback share ADTS AAC and Opus parsing, timing and decoder reset logic.

The file owner schedules video, feeds source timestamps to `Present`, and mixes
48 kHz stereo PCM into its output buffer. A decoder belongs to one processing
thread. The buffer synchronizes the decoder and mixer threads.

```csharp
using HaishinKit.Playback;

var audio = new FileMediaAudioBuffer(retainedSamples: 48000 * 2 * 8);
using var decoder = new FileMediaAudioDecoder(audio, () => ReportUnsupportedAudio());
decoder.Aac(audioSpecificConfig, accessUnit, sourcePts);
audio.Present(displayedVideoPts);
audio.Mix(outputStereoPcm, gain: 100);
```

For MPEG-TS payloads use `Transport(streamType, payload, pts)`: 0x0f is ADTS
AAC-LC, 0x06 is the existing MPEG-TS Opus framing. AAC uses Media Foundation on
Windows, AVAudioConverter on macOS, and the existing FDK-AAC path on Linux.
Native codec dependencies must still be packaged by the host.

## AAC-LC playback

For rates below 48 kHz, the built-in AVAudioConverter and FDK-AAC playback
paths resample directly from a borrowed mono or stereo block. The decoder
observer still receives the original rate and channels. The playback queue
owns the resulting 48 kHz stereo array. At 48 kHz the decoded stereo array
goes directly to the queue. Public `Decode` results keep their existing
ownership, and older providers can still supply owned stereo blocks.

For portable playback use mono or stereo AAC-LC with 1,024 samples per
frame and an indexed rate from 8 to 48 kHz. Windows also accepts the
7,350 Hz index (12) in playback configuration. Media Foundation receives
a new two-byte AudioSpecificConfig built from the rate and channel count.
Trailing bytes and extension flags do not enable additional profiles.
RTMP still checks the frame length and ADTS requires one block per frame.

Linux and macOS playback use the raw decoder's stricter configuration
checks. The raw API's `AudioCodec.AacSampleRates` lists indexed rates from
8 to 96 kHz. Actual decoding depends on the installed provider.

For ADTS, pass payloads in order. A PES timestamp applies to the next
frame that starts at or after the beginning of that payload. Pass `null`
on continuations without a timestamp. Headers and frames may span calls.
When joining partway through a frame, the parser looks for a second
header to confirm alignment. It plays a single complete first frame with
a timestamp immediately. If stray bytes exactly match that frame's header
and declared length, the decoder can receive them before the next header
arrives. The parser advances the clock by 1024 source samples per AAC-LC
frame, carrying fractional ticks between frames.
SRT and `FileMediaPlayer` discard incomplete ADTS data and reset decoder
timing on transport discontinuities. Hosts calling `Transport` directly
should recreate the decoder at such a boundary.

## MPEG-TS Opus

Call `Transport(0x06, payload, pts)` once per Opus PES. Each payload carries
one or more complete access units with MPEG-TS Opus control headers.
The first PTS anchors the clock. Pass `null` to continue from the previous
packet. Until the first PTS, packets update decoder history without producing
scheduled audio. Each new PTS anchors the first unit in its payload.

The clock advances by the full decoded duration, including samples trimmed
from either end. Playback starts at the first retained sample. A fully
trimmed unit advances the clock without queuing PCM. An SRT observer receives
the original decoder PCM at the untrimmed timestamp and the retained stereo
PCM at its playback timestamp.

The built-in Opus decoder decodes each packet once for file playback and
for WHEP sessions that cannot attach a decoder observer. SRT and WHEP
sessions that allow observers maintain both mono and stereo decoder history
from the first packet, even if the first observer joins later.

File and live playback require a decoder that produces 48 kHz stereo PCM. Register a
compatible decoder with `AudioCodecRegistry.Shared` or call
`OpusCodec.Register()` from `HaishinKit.Codecs.Opus` with libopus installed.
Malformed headers, lengths or trims and incompatible decoders fail live
decoding. The file decoder instead calls `onUnavailable` once and ignores
further input, so playable video can continue.

After a transport gap or audio track replacement, SRT and `FileMediaPlayer`
discard decoder history and wait for a new PTS before scheduling Opus again.
A timeline reset also clears old queued Opus audio. The [file player](file-media-player.md)
first presents pending pictures with the old audio, even if the selected track
has since changed to AAC. A continuity gap alone keeps queued PCM.
Hosts calling `Transport` directly should recreate the decoder on discontinuities and call
`FileMediaAudioBuffer.Reset()` when starting a new timeline.

## Presentation and buffering

The buffer compensates for 40 ms of video/audio presentation latency. Its default
cursor advances monotonically when a video callback is late, while skipping
forward after a gap larger than 100 ms. Call `Reset()` and recreate the decoder
on a loop or seek; decreasing `Present()` alone does not seek audio. Muting with
zero gain still consumes PCM. A temporarily empty decode queue does not advance
the cursor beyond decoded audio, so late-arriving file PCM can resume without
replaying old samples. The buffer adds into output PCM with saturation.
`AddAudio` takes ownership of an interleaved stereo array; do not mutate it after
queuing it.

A positive sample budget is also limited to 4096 blocks. Zero retains the legacy
32-block policy for standalone buffers. The SDK file player and Studio layers
use an eight-second budget and a monotonic cursor on all three desktop targets.
Extreme decode-ahead beyond the configured budget drops
oldest blocks. Unsupported audio invokes the decoder callback once and disables
subsequent input on that decoder instance.

For file video use `VideoCodecRegistry.Shared.CreateDecoder` with
`factoryIdentifier: "video-toolbox-file"` on macOS, or instantiate
`VideoToolboxFileDecoderFactory`. Build its bridge with:

```sh
MACOSX_DEPLOYMENT_TARGET=15.5 bash Codecs/VideoToolbox/native/build-file.sh /absolute/output/libhkvtfile.dylib
```

This opt-in H.264 SDR factory migrates Studio's conservative DPB window, bounded
BGRA queue (32 frames / 256 MiB), 4096-pixel dimension limit and Drain/Reset.
Managed output is an independently owned `ScreenFrame`; duration is zero and
the file owner supplies presentation scheduling. The low-latency
`video-toolbox` live decoder stays separate: simply using it for interleaved
MPEG-TS file layers can starve audio while video presentation blocks the demuxer.
Studio's original native sources and old dylib are removed; the bridge now
belongs to the SDK. This does not expand Studio's formats to HEVC or HDR.

## Validation

```sh
dotnet run --project validation/file-media-audio/FileMediaAudioValidation.csproj
dotnet run --project validation/srt-playback -c Release -- --opus
dotnet run --project validation/rtmp-playback -c Release -- --opus-playback
dotnet run --project validation/linux-aac-playback -c Release -- --adts-only
dotnet run --project validation/windows-aac-decoder -c Release -- --managed
dotnet build HaishinKit.csharp.csproj -p:TargetFrameworks=net10.0-windows
```

The file audio checks exercise Opus length fields, malformed packets,
decoder format validation, disposal and one-shot error reporting. The
`--opus` check feeds the same TS to both playback paths and verifies observer
timestamps, trimmed PCM, untimed continuations, packet loss, track removal
and timeline resets. These checks use managed test decoders.
The separate `--opus-playback` check requires libopus. It verifies file
trimming, WHEP playback and the PCM and timestamps seen by a late observer
without connecting to a server.

The ADTS parser checks use a synthetic decoder. The Windows `--managed`
check verifies configuration without starting Media Foundation.
To compare complete and fragmented payloads with the native AAC decoder
on macOS, run these commands from the repository root with FFmpeg installed.

```sh
out=$(mktemp -d)
bash Codecs/Aac/native/build.sh "$out/libhkaac.dylib"
dotnet build validation/file-media-audio -c Release
for spec in 48000-2 44100-1; do
  ffmpeg -v error -f lavfi -i "sine=frequency=440:sample_rate=${spec%-*}:duration=1" \
    -ac "${spec#*-}" -c:a aac -profile:a aac_low -f adts "$out/$spec.aac"
  DYLD_LIBRARY_PATH="$out" dotnet validation/file-media-audio/bin/Release/net10.0/FileMediaAudioValidation.dll \
    --adts "$out/$spec.aac"
done
```

The deterministic test covers a stalled video clock, explicit seek/reset,
bounded queues, gain saturation, mute progression, legacy block retention and
unsupported AAC reporting. `validation/macos-videotoolbox --file` verifies file decoder ordering, owned
frames, Drain/Reset/disposal and reentrant callbacks. `file-decoder.py` tests
45 real B-frames through the migrated native bridge. The existing live decoder tests
cover external B-frames, original PTS/DTS, low-delay streams, Drain/Reset and
callback disposal. Studio additionally verifies actual AAC file layers and
independently decodes their mixer recordings. Physical Windows/Linux playback
is outside the macOS validation performed for this migration.
