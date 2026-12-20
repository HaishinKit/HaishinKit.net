# Decoded stream consumer cursor

`HaishinKit.Playback.StreamPlaybackCursor` owns a consumer sample offset, not its `IStreamPlayback` source. Serialize `Select`, `ReadAudio`, `Drain`, `Resume` and source disposal on the same consumer/lock. `Select` resets when source identity or policy changes; `Reset` restarts a selected source explicitly. Reads use 960 samples/channel at the existing 48 kHz playback clock.

Sessions created by the built-in RTMP and SRT playback and listener factories inherit the same policies as their underlying inputs. The default policy enables one additional startup read for an SRT listener only when audio is missing and video is ready. A non-null silent block ends startup catch-up. On all three desktop targets, RTMP muted draining allows one extra read after ten repeated frame observations, preserving the existing 20 ms consumer cadence (one extra read per 200 ms after the initial observation). `Resume` clears paused observations. Policies can be explicitly overridden or disabled with `PlaybackCatchUpPolicy`. This does not change decoder buffering, transport clocks, or normal playing audio.

Run `dotnet run --project validation/playback-cursor/PlaybackCursorValidation.csproj` for synthetic tests without network or physical devices.
