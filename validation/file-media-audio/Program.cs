using HaishinKit.Playback;

if (args is ["--adts", var fixture])
{
    AdtsPlaybackChecks.Run(fixture);
    return;
}

// A late video frame must not make a file's audio replay samples that the mixer
// has already consumed. Use queued ramp PCM to make that error deterministic.
var output=new FileMediaAudioBuffer(48000*2*8, monotonicAudio:true);
var source=Enumerable.Range(0,1920*20).Select(i=>(short)(1+i%20000)).ToArray();
output.AddAudio(TimeSpan.Zero,source);
output.Present(TimeSpan.FromMilliseconds(40));
var block=new short[1920];
for(int n=0;n<12;n++)
{
    Array.Clear(block);output.Mix(block,100);
    if(!block.AsSpan().SequenceEqual(source.AsSpan(n*block.Length,block.Length)))
        throw new IOException($"PCM cursor rewound after {n*20} ms without a new video frame.");
}
output.Reset();
output.AddAudio(TimeSpan.FromSeconds(1),source);
output.Present(TimeSpan.FromMilliseconds(1040));
Array.Clear(block);output.Mix(block,100);
if(!block.AsSpan().SequenceEqual(source.AsSpan(0,block.Length)))
    throw new IOException("Explicit playback reset did not reset the audio cursor.");
Console.WriteLine("PASS: queued file audio stays monotonic while a video frame is late");

// Queue trimming must retain the latest bounded PCM and explicit mute still advances time.
var bounded = new FileMediaAudioBuffer(4);
bounded.AddAudio(TimeSpan.Zero, [10, -10, 20, -20]);
bounded.AddAudio(TimeSpan.FromTicks(2 * TimeSpan.TicksPerSecond / 48000), [30000, -30000, 40, -40]);
bounded.Present(TimeSpan.FromMilliseconds(40));
var mixed = new short[8]; bounded.Mix(mixed, 200);
if (!mixed.AsSpan().SequenceEqual(new short[] {0, 0, 0, 0, short.MaxValue, short.MinValue, 80, -80}))
    throw new IOException("Sample budget or saturating gain failed.");
bounded.Reset();
bounded.AddAudio(TimeSpan.Zero, [10, -10, 20, -20]);
bounded.Present(TimeSpan.FromMilliseconds(40));
var pair = new short[2]; bounded.Mix(pair, 0); bounded.Mix(pair, 100);
if (!pair.AsSpan().SequenceEqual(new short[] {20, -20})) throw new IOException("Mute did not advance PCM.");
// Standalone callers can still request the original 32-block policy.
var legacy = new FileMediaAudioBuffer(monotonicAudio: false);
for (int i = 0; i < 33; i++) legacy.AddAudio(TimeSpan.FromSeconds(i / 48000d), [(short)(i+1), (short)(i+1)]);
legacy.Present(TimeSpan.FromMilliseconds(40));
var retained = new short[66]; legacy.Mix(retained, 100);
if (retained[0] != 0 || retained[2] != 2 || retained[^1] != 33) throw new IOException("Legacy block budget changed.");
int warnings = 0;
using var decoder = new FileMediaAudioDecoder(new(), () => warnings++);
decoder.Aac([], [], TimeSpan.Zero); decoder.Aac([], [], TimeSpan.Zero);
if (warnings != 1) throw new IOException("Unsupported AAC should report only once.");
Console.WriteLine("PASS: sample/block budgets, saturating gain, mute cursor, malformed AAC callback");

var starved = new FileMediaAudioBuffer(monotonicAudio: true);
starved.Present(TimeSpan.FromMilliseconds(40));
starved.AddAudio(TimeSpan.Zero, [10, -10]);
var late = new short[2]; starved.Mix(late, 100);
for (int i = 0; i < 200; i++) { Array.Clear(late); starved.Mix(late, 100); if (late[0] != 0) throw new IOException("Starved audio replayed PCM."); }
starved.AddAudio(TimeSpan.FromTicks(208), [20, -20]);
Array.Clear(late); starved.Mix(late, 100);
if (late[0] != 20 || late[1] != -20) throw new IOException("Audio clock consumed not-yet-decoded PCM and failed to recover.");
Console.WriteLine("PASS: a starved file queue resumes at the next decoded sample without replay");

// A loop resets decodedUntil. Mixing before the first packet arrives must
// leave the head at the requested start instead of consuming future PCM.
starved.Reset();
starved.Present(TimeSpan.FromMilliseconds(40));
Array.Clear(late);
starved.Mix(late, 100);
starved.AddAudio(TimeSpan.Zero, [30, -30]);
starved.Mix(late, 100);
if (!late.AsSpan().SequenceEqual(new short[] { 30, -30 })) throw new IOException("Lost first PCM after reset.");
Console.WriteLine("PASS: file audio waits for the first decoded packet after reset");
OpusPlaybackChecks.Run();
