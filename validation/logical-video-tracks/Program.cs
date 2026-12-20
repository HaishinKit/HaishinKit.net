using HaishinKit.Mixer.Screens;
using HaishinKit.Mixer.Screens.Scene;
using HaishinKit.Mixer;
void Check(bool condition,string message) { if(!condition) throw new Exception(message); }
var mixer=new MediaMixer(8,4);
int reads=0;
var a=new ScreenFrame(new byte[]{40,40,40,40,128,128},2,2);
var b=new ScreenFrame(new byte[]{180,180,180,180,128,128},2,2);
var left=new VideoScreenObject(0) { Name="Left",Placement=new(0,0,4,4,true),Opacity=200,CornerRadius=1.5 };
var right=new VideoScreenObject(0) { Name="Right",Placement=new(4,0,4,4,true),ZIndex=1 };
var screen=new Screen([left.CreateScreenObject(mixer.VideoTracks),right.CreateScreenObject(mixer.VideoTracks)]);
mixer.VideoTracks.AttachVideo(0,_=>{reads++;return a;});
Check(screen.VideoAt(0).Length==2 && reads==1,"shared track pulled more than once per frame");
screen.VideoAt(0);Check(reads==1,"same frame fetched twice");
Check(screen.VideoAt(1).Length==2 && reads==2,"new frame did not pull");
mixer.VideoTracks.AttachVideo(0,_=>b);
Check(screen.VideoAt(1)[0].Pixels.Span[0]==180 && screen.VideoAt(1)[1].X==4,"rebind lost placement or cached old source");
mixer.VideoTracks.AttachVideo(0,null);Check(screen.VideoAt(1).Length==0,"detach retained video");
var snapshot=left.Capture();
var encoded=System.Text.Json.JsonSerializer.Serialize(snapshot);
Check(snapshot.Elements["track"]=="0" && snapshot.Size.Width==4 && snapshot.LayoutMargin.Left==0 && snapshot.IsVisible,"capture lost reference/layout");
Check(!encoded.Contains("DeviceId") && !encoded.Contains("SourceId"),"scene contains device/source identity");
var restored=VideoScreenObject.Restore(snapshot);
Check(restored.Track==0 && restored.Placement==left.Placement && restored.Opacity==200 && restored.CornerRadius==1.5 && restored.Id==left.Id,"SDK restore lost object fields");
var archive=new SceneFile(snapshot).Write();
var temp=Path.Combine(Path.GetTempPath(),Guid.NewGuid()+".scene");
try
{
    File.WriteAllBytes(temp,archive);
    var fromFile=VideoScreenObject.Restore(SceneFile.Read(temp).Snapshot);
    mixer.VideoTracks.AttachVideo(0,_=>b);
    var layer = new Screen([fromFile.CreateScreenObject(mixer.VideoTracks)]).VideoAt(5)[0];
    Check(layer.CornerRadius == 1.5, "Portable track lost corner radius");
    Check(layer.Pixels.Span[0]==180,"SDK saved scene did not follow current source");
}
finally { File.Delete(temp); }
int nullReads=0;mixer.VideoTracks.AttachVideo(0,_=>{nullReads++;return null;});
screen.VideoAt(2);screen.VideoAt(2);Check(nullReads==1,"missing frame not cached");
foreach(int invalid in new[]{-1})
{
 try { mixer.VideoTracks.AttachVideo(invalid,_=>a);throw new Exception("invalid track accepted"); }catch(ArgumentOutOfRangeException){}
}
mixer.VideoTracks.AttachVideo(1000,_=>a);Check(mixer.VideoTracks.GetVideo(1000,0)==a,"large track ID rejected");
Console.WriteLine("PASS: logical routing, shared frame, replacement/unbinding, placement and portable track snapshot; no devices");

var program = new byte[mixer.VideoFrameBytes];
var isolated = new byte[mixer.VideoFrameBytes];
var output = mixer.VideoOutputTracks;
int pulls = 0, ignored = 0;
long lastIndex = -1;
var camera = new ScreenObject(Guid.NewGuid(), "Camera", new(0, 0, 8, 4, Fit: true),
    index => { pulls++; lastIndex = index; return b; });
output.AttachObject(1, camera);
output.AttachObject(2, camera with { Video = _ => { ignored++; return a; } });
output.Render(1, 12, isolated);
Check(lastIndex == 12 && isolated[0] == 16 && isolated[2] == 180 && isolated[6] == 16, "isolated aspect fit");
output.AttachScreen(1, new Screen([camera with { Placement = new(0, 0, 8, 4) }, left.CreateScreenObject(mixer.VideoTracks)]));
output.Render(1, 13, isolated);
Check(isolated[0] == 180 && isolated[7] == 180, "screen did not replace object");
var one = new Sink();
var two = new Sink();
var secondary = new Sink(3);
output.AttachObject(3, camera with { Placement = new(0, 0, 8, 4), Video = mixer.VideoTracks.Source(1000) });
mixer.RegisterOutput(secondary);
mixer.RegisterOutput(one);
mixer.RegisterOutput(two);
mixer.StartRunning();
var time = TimeSpan.FromSeconds(5);
Check(mixer.TryMixAttachedVideo(96, program, time), "registered frame not delivered");
Check(lastIndex == 96 && pulls == 3 && ignored == 0 && one.Count == 1 && two.Count == 1 &&
    one.Pixel == 180 && two.Pixel == 180 && one.Time == time && secondary.Count == 1 &&
    secondary.Pixel == 40 && program[0] == 16, "track fan-out, timing or isolation");
output.AttachObject(1, camera with { IsVisible = false });
mixer.MixVideo([], program, time);
Check(one.Count == 2 && one.Pixel == 16 && pulls == 3 && secondary.Pixel == 40, "invisible object should be black");
output.AttachScreen(1, null);
output.Render(1, 15, isolated);
mixer.MixVideo([], program, time);
Check(one.Count == 2 && isolated[0] == 16 && isolated[^1] == 128, "detached output sent or retained stale video");
try { output.AttachObject(0, camera); throw new Exception("accepted program ID"); }
catch (ArgumentOutOfRangeException) { }
output.AttachObject(1, camera);
for (int i = 0; i < 100; i++) mixer.MixVideo([], program, time);
long before = GC.GetAllocatedBytesForCurrentThread();
for (int i = 0; i < 1000; i++) mixer.MixVideo([], program, time);
long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
Check(allocated == 0 && ignored == 0 && lastIndex == 1198, $"automatic output frame index or allocations ({allocated} bytes)");
Console.WriteLine("PASS: isolated video screens, fan-out, detach, clock, visibility, zero steady-state allocations");

sealed class Sink(byte accepted = 1) : IMediaTrackOutput
{
    public int Count;
    public byte Pixel;
    public TimeSpan Time;
    public bool AcceptsVideoTrack(byte trackId) => trackId == accepted;
    public bool AcceptsAudioTrack(byte trackId) => false;
    public void OnVideo(TimeSpan time, ReadOnlySpan<byte> frame, int width, int height) => Time = time;
    public void OnVideoTrack(byte trackId, TimeSpan time, ReadOnlySpan<byte> frame, int width, int height)
    {
        if (trackId != accepted || Time != time || width != 8 || height != 4 || frame.Length != 48)
            throw new Exception("unexpected independent video callback");
        Count++;
        Pixel = frame[0];
    }
    public void OnAudio(TimeSpan time, ReadOnlySpan<short> samples, HaishinKit.Mixer.Audio.MixerAudioFormat format) { }
    public void OnAudioTrack(byte trackId, TimeSpan time, ReadOnlySpan<short> samples,
        HaishinKit.Mixer.Audio.MixerAudioFormat format) => throw new Exception("unexpected audio");
}
