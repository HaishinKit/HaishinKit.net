using HaishinKit.Mixer.Devices;
using HaishinKit.Mixer.Screens;
using System.Collections.Concurrent;

static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
var opened = new ConcurrentDictionary<string,int>();
var closed = new ConcurrentDictionary<string,int>();
int active = 0, peak = 0;
VideoInputTrack Create() => new(2, 2, 30, (kind, receive) => MediaDeviceSession.Video(kind, receive, (device, callback, token) =>
{
    opened.AddOrUpdate(device.Id, 1, (_, x) => x+1);
    var count = Interlocked.Increment(ref active); peak = Math.Max(peak, count);
    try
    {
        if (device.Id == "bad") throw new IOException("synthetic disconnect");
        callback(new ScreenFrame(new byte[6], 2, 2));
        token.WaitHandle.WaitOne();
    }
    finally { Interlocked.Decrement(ref active); closed.AddOrUpdate(device.Id, 1, (_,x) => x+1); }
}));
var a = new MediaDevice("a", "A", MediaDeviceKind.Camera);
var b = new MediaDevice("b", "B", MediaDeviceKind.Screen);
var portal = new MediaDevice("portal", "Portal", MediaDeviceKind.Screen);
var bad = new MediaDevice("bad", "Bad", MediaDeviceKind.Camera);
using (var track = Create())
{
    track.Read(a);
    SpinWait.SpinUntil(() => opened.ContainsKey("a"), 2000);
    Check(SpinWait.SpinUntil(() => track.Read(a) != null, 2000), "frame missing");
    track.Read(b);
    Check(closed.GetValueOrDefault("a") == 1, "old capture not released before switch");
    Check(SpinWait.SpinUntil(() => track.Read(b) != null, 2000), "screen missing");
    track.Read(null);
    Check(active == 0 && track.Read(null) == null, "stop retained capture/frame");
    track.Dispose(); track.Dispose();
    try { track.Read(a); throw new Exception("read after dispose accepted"); } catch (ObjectDisposedException) { }
}
Check(peak == 1, "overlapping track capture");
opened.Clear(); closed.Clear();
using (var pool = new VideoInputPool(Create))
{
    var membership = new[]{a,a}; pool.Select(membership);
    pool.TryRead(a,out _,out _);
    Check(SpinWait.SpinUntil(() => opened.GetValueOrDefault("a") == 1,2000), "input not opened");
    for(int i=0;i<10;i++) pool.TryRead(a,out _,out _);
    Check(opened["a"]==1,"duplicate input opened twice");
    membership[0]=b; membership[1]=b;
    pool.TryRead(a,out _,out _); // snapshot still retains A
    pool.Select(membership);
    Check(closed["a"]==1,"mutated membership not reconciled");
    pool.TryRead(b,out _,out _);
    SpinWait.SpinUntil(()=>opened.ContainsKey("b"),2000);
    pool.Select(new[]{b}, b);
    Check(closed["b"]==1,"primary capture not released");
    foreach (var picker in new[] { portal, new MediaDevice("portal:multiple", "Monitors", MediaDeviceKind.Screen) })
    {
        pool.Select([picker]); pool.TryRead(picker,out _,out _);
        Check(SpinWait.SpinUntil(()=>opened.ContainsKey(picker.Id),2000),"portal open missing");
        pool.RetryFailed(picker);
        Check(!closed.ContainsKey(picker.Id), "retry interrupted healthy portal");
        pool.Reconnect(picker); Check(closed[picker.Id]==1,"portal not reopened");
        pool.TryRead(picker,out _,out _);
        Check(SpinWait.SpinUntil(()=>opened[picker.Id]==2,2000),"portal retry missing");
    }
    pool.Select(new[]{bad});
    // The worker can fail during the first read. The pool reports each error only once.
    Exception? error = null;
    Check(SpinWait.SpinUntil(() => !pool.TryRead(bad,out _,out error),2000) && error is IOException,"failure missing");
    pool.TryRead(bad,out _,out var repeated); Check(repeated==null && opened["bad"]==1,"failed capture restarted each tick");
    pool.RetryFailed(bad); pool.TryRead(bad,out _,out _);
    Check(SpinWait.SpinUntil(()=>opened["bad"]==2,2000),"failure reconnect missing");
    pool.Clear(); Check(active==0,"clear leaked capture");
}
Check(active==0,"capture leaked");
Console.WriteLine("PASS: camera/screen switching, stop/dispose, shared duplicates, membership snapshot, primary release, portal reconnect and failure retry; no physical devices opened");

int faultyActive = 0, started = 0;
VideoInputTrack Faulty() => new(2,2,30,(kind, receive) => MediaDeviceSession.Video(kind,receive,(device,callback,token) =>
{
    Interlocked.Increment(ref faultyActive);
    try
    {
        var registration = token.Register(() => throw new IOException("cleanup callback failed"));
        callback(new ScreenFrame(new byte[6],2,2));
        Interlocked.Increment(ref started);
        token.WaitHandle.WaitOne();
    }
    finally { Interlocked.Decrement(ref faultyActive); }
}));
var cleanupPool = new VideoInputPool(Faulty);
cleanupPool.Select(new[]{a,b}); cleanupPool.TryRead(a,out _,out _); cleanupPool.TryRead(b,out _,out _);
Check(SpinWait.SpinUntil(()=>started==2,2000),"cleanup fixtures did not start");
try { cleanupPool.Clear(); throw new Exception("cleanup error missing"); } catch(AggregateException) { }
Check(SpinWait.SpinUntil(()=>faultyActive==0,2000),"cleanup skipped a live input");
cleanupPool.Dispose(); cleanupPool.Dispose();
Console.WriteLine("PASS: a failing cleanup still releases every selected capture");
