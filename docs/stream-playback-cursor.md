# Decoded stream consumer cursor

`HaishinKit.Playback.StreamPlaybackCursor` owns a consumer sample offset, not its `IStreamPlayback` source. Serialize `Select`, `ReadAudio`, `Drain`, `Resume` and source disposal on the same consumer/lock. `Select` resets when source identity or policy changes; `Reset` restarts a selected source explicitly. Reads use 960 samples/channel at the existing 48 kHz playback clock.

Sessions created by the built-in RTMP and SRT playback and listener factories inherit the same policies as their underlying inputs. The default policy enables one additional startup read for an SRT listener only when audio is missing and video is ready. A non-null silent block ends startup catch-up. On all three desktop targets, RTMP muted draining allows one extra read after ten repeated frame observations, preserving the existing 20 ms consumer cadence (one extra read per 200 ms after the initial observation). `Resume` clears paused observations. Policies can be explicitly overridden or disabled with `PlaybackCatchUpPolicy`. This does not change decoder buffering, transport clocks, or normal playing audio.

Run `dotnet run --project validation/playback-cursor/PlaybackCursorValidation.csproj` for synthetic tests without network or physical devices.

## PCM lifetime in a playback session

With `SetAutomaticPlayback` or `RunPlaybackAsync`, the built-in RTMP, SRT
and WHEP receivers can reuse one PCM block of up to 64 KiB per loop.
All outputs receive the same samples for a tick. Copy `frame.Samples`
inside `IStreamPlaybackOutput.OnAudio` if you need them after returning.
The loop waits for synchronous callbacks before filling the next block.
Direct `GetAudio` and cursor reads from these receivers keep independent samples.

## Audio arriving ahead of video

The built-in RTMP, SRT and WHEP receivers buffer decoded PCM before the
consumer reads it. A video decoder can deliver its first pictures several
seconds after audio starts. Keeping the corresponding PCM lets playback
start when the two timelines overlap.

Windows, Linux and macOS use the same queue limits. Once the queue exceeds
128 blocks, it drops the oldest blocks until it holds at most 3.84 seconds
of PCM or returns to 128 blocks. There is also a hard limit of 1,536 blocks.
At 48 kHz, 3.84 seconds of stereo PCM16 takes 720 KiB, excluding object
overhead. Longer blocks can span more time, for example 128 blocks of 40 ms
cover 5.12 seconds.

The normal startup target remains 300 ms of PCM overlapping buffered video.
Playback reserves the first 40 ms for the mixer tick and its first read,
or the full video duration if shorter. Gaps after that reserve reduce the
amount of buffered audio without requiring a completely lossless stream.
The check tolerates timestamp rounding of up to 1.1 ms. Silent PCM counts
as audio. The consumer's catch-up policy is independent.

Run `dotnet run -c Release --project validation/playback-startup` to check
delayed video, queue limits, clock alignment, reset and PCM reuse with synthetic
media. The allocation check measures synchronous queue writes and managed
audio reads after warm-up. It excludes decoding, timers and output callbacks.
