# Decoded playback startup regression

Run `dotnet run --project validation/playback-startup/PlaybackStartupValidation.csproj -c Release` from the SDK root. The harness calls the actual internal scheduler through reflection and supplies a manual `TimeProvider`; it opens no devices or network connections.

The late-video fixture preloads 2.56 seconds of PCM, then a bounded 24-frame queue beginning at 2 seconds. Both producers subsequently advance at real-time rates. Before the fix, audio is audible while video remains ahead of the consumer and is never shown. The same compiled harness fails with the pre-fix SDK DLL and passes with the fix.

Cases cover initial delayed video, audio-clock handoff after the first displayed picture, bounded queue eviction before consumption, 30/60 fps queues, 120 fps short queues with both accurate and nominal 30 fps frame durations, 20 consecutive full PCM reads and advancing pictures at the 40 ms overlap boundary with initial delays of 0, 15 and 20 ms at 125 fps, preview and audio clock handoffs, reset after displaying old media, managed/legacy audio clocks, silent PCM and waiting for overlapping buffered tracks. The test checks both immediate presentation and continued frame progression.

The scheduler now waits for shared startup media, preserves elapsed fallback-clock time when PCM takes over, and rebases an initial PCM head when the first retained picture has already moved ahead. Once a picture is displayed, ordinary playback does not use this initial-frame correction. Track PTS, codecs, transport buffering and cursor read counts are unchanged.
