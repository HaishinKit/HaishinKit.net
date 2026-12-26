using System.Collections.Concurrent;
using HaishinKit.Mixer.Audio;
using HaishinKit.Mixer.Devices;

void Require(bool value, string error) { if (!value) throw new IOException(error); }
async Task Wait(Func<bool> condition)
{
    for (int i=0;i<300;i++) { if (condition()) return; await Task.Delay(10); }
    throw new IOException("Audio SDK fixture timed out");
}
AudioBusChecks.Run();
await AudioRuntimeChecks.Run();
var input = new PcmInputBuffer();
input.Append([1,2]); input.Muted=true; input.Append([3,4]); input.Muted=false;
var pcm = new short[4]; input.Read(pcm); Require(pcm.All(x=>x==0),"Muted PCM survived transition");
var source = Enumerable.Range(0,12000).Select(i=>(short)i).ToArray(); input.Append(source); Array.Clear(source);
var retained = new short[9600]; input.Read(retained);
Require(retained[0]==2400 && retained[^1]==11999,"Bounded FIFO ownership or oldest drop failed");
input.Read(pcm); Require(pcm.All(x=>x==0),"FIFO underflow did not zero-fill");
Console.WriteLine("PASS: PCM FIFO ownership, 100ms bounds, mute transitions and zero-fill");

var a=new PcmInputBuffer();var b=new PcmInputBuffer();
var device=new MediaDevice("fixture:a","A",MediaDeviceKind.Microphone);
using var first=new MicrophoneInputTrack(device,a){Gain=200};
using var second=new MicrophoneInputTrack(device with {Id="fixture:b"},b){Gain=50};
using var mixer=new MultiMicrophoneMixer();
MicrophoneInputTrack[] tracks=[first,second];
a.Append([10000,-10000,1000,-1000]);b.Append([-20000,20000,1000,-1000]);
pcm=[30000,-30000,1000,-1000];mixer.Mix(tracks,pcm,100,false);
Require(pcm.AsSpan().SequenceEqual(new short[]{short.MaxValue,short.MinValue,3500,-3500}),"Gain or final saturation failed");
mixer.ReleasePrimary(first.Device);
a.Append([20000,-20000,20000,-20000]);b.Append([2000,-2000,2000,-2000]);
Array.Clear(pcm);mixer.Mix(tracks,pcm,100,false);
Require(pcm.AsSpan().SequenceEqual(new short[]{1000,-1000,1000,-1000}),"Primary microphone was captured twice");
mixer.Stop();mixer.ReleasePrimary(null);
a.Append([1000,1000,1000,1000]);b.Append([1000,1000,1000,1000]);
pcm.AsSpan().Fill(30000);mixer.Mix(tracks,pcm,100,true);
Require(pcm.All(x=>x==30000),"Microphone mute changed unrelated base audio");
Console.WriteLine("PASS: multiple buffered microphone tracks, gains, final saturation, primary exclusion and microphone-only mute; no device input");

var aOwned=new PcmInputBuffer();var bOwned=new PcmInputBuffer();var cOwned=new PcmInputBuffer();
using var aTrack=new MicrophoneInputTrack(device,aOwned);using var bTrack=new MicrophoneInputTrack(device with {Id="fixture:b-owned"},bOwned);
using var cTrack=new MicrophoneInputTrack(device with {Id="fixture:c-owned"},cOwned);
using(var ownedMixer=new MultiMicrophoneMixer())
{
    MicrophoneInputTrack[] reused=[aTrack,bTrack];Array.Clear(pcm);ownedMixer.Mix(reused,pcm,100,false);
    bOwned.Append([99,99]);reused[1]=cTrack;ownedMixer.Mix(reused,pcm,100,false);
    bOwned.Read(pcm);Require(pcm.All(x=>x==0),"Mutating a reused membership array leaked the removed track");
}
Console.WriteLine("PASS: mixer owns membership snapshots and stops tracks removed through a reused caller array");

var frames=new ConcurrentQueue<short[]>();var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
using var release=new ManualResetEventSlim();int active=0, maxActive=0;
void Renderer(MediaDevice selected,Func<CancellationToken,short[]> next,CancellationToken token)
{
    maxActive=Math.Max(maxActive,Interlocked.Increment(ref active));entered.TrySetResult();
    try { release.Wait(token);while(true)frames.Enqueue(next(token)); }
    finally { Interlocked.Decrement(ref active); }
}
await using(var monitor=new AudioMonitorOutput(Renderer,queueCapacity:2))
{
    await monitor.SetAsync(new("fixture:speaker","Mock",MediaDeviceKind.Speaker));await entered.Task;
    monitor.Push(new short[1024 * 2]);
    try { monitor.Push(new short[1025 * 2]); throw new IOException("Direct monitor accepted more than 1024 stereo frames."); }
    catch (ArgumentException error) when (error.ParamName == "samples") { }
    short[] block=[1,1];monitor.Push(block);Array.Clear(block);monitor.Push(new short[]{2,2});monitor.Push(new short[]{3,3});
    release.Set();await Wait(()=>frames.Count==2);
    Require(frames.Select(x=>x[0]).SequenceEqual(new short[]{2,3}),"Monitor queue did not drop oldest / own PCM");
    await monitor.SetAsync(new("fixture:second","Second",MediaDeviceKind.Speaker));
    monitor.Push(new short[]{4,4});await Wait(()=>frames.Count==3);
    Require(maxActive==1 && frames.Last()[0]==4,"Switch overlapped renderer sessions or kept stale blocks");
    monitor.Push([7,7]);await Wait(()=>frames.Count==4);
    monitor.Push([8,8]);await Wait(()=>frames.Count==5);
    Require(frames.Select(x=>x[0]).SequenceEqual(new short[]{2,3,4,7,8}),"Monitor reused PCM retained by a host renderer");
    var longPcm=Enumerable.Repeat((short)6,4800).ToArray();
    var audioMixer=new HaishinKit.Mixer.MediaMixer(2,2,null,new MixerAudioFormat(48000,2));
    var sink=new Counter();audioMixer.RegisterOutput(monitor);audioMixer.RegisterOutput(sink);
    audioMixer.MixAudio([new AudioTrack(longPcm,2)],new short[4800],TimeSpan.Zero);
    await Wait(()=>frames.Any(frame=>frame[0]==6));
    Require(sink.Blocks==1 && !monitor.Completion.IsFaulted,"Long monitor PCM block interrupted another mixer output");
    await monitor.SetAsync(null);int stoppedCount=frames.Count;monitor.Push(new short[]{5,5});await Task.Delay(30);
    Require(!monitor.Enabled && frames.Count==stoppedCount,"Disabled monitor kept rendering");
}
Require(active==0,"Speaker renderer leaked on disposal");
await using(var failed=new AudioMonitorOutput((device,next,token)=>throw new IOException("synthetic render failure")))
{
    await failed.SetAsync(new("fixture:failure","Failure",MediaDeviceKind.Speaker));
    await Wait(()=>failed.LastError!=null);
    Require(failed.Completion.IsFaulted,"Asynchronous speaker failure not reported");
}
Console.WriteLine("PASS: monitor bounded ownership, serialized switching, cancellation, disposal and asynchronous error propagation; no speaker opened");

sealed class Counter : HaishinKit.Mixer.IMediaMixerOutput
{
    public int Blocks;
    public void OnVideo(TimeSpan time,ReadOnlySpan<byte> pixels,int width,int height) { }
    public void OnAudio(TimeSpan time,ReadOnlySpan<short> pcm,int sampleRate)=>Blocks++;
}
