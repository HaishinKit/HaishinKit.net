using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using HaishinKit.Mixer.Screens;
using HaishinKit.Mixer.Screens.Scene;


var sdk = Assembly.Load("HaishinKit.csharp");
var adb = sdk.GetType("HaishinKit.Mixer.Devices.Android.AndroidAdb")!;
var captureType = sdk.GetType("HaishinKit.Mixer.Devices.Android.AndroidUsbCapture")!;
var parse = adb.GetMethod("ParseDevices", BindingFlags.NonPublic | BindingFlags.Static)!;
byte[] Device(byte transport, byte connection, byte state, byte serial) =>
    [10, 9, 8 + 2, 1, serial, 16, state, 56, connection, 80, transport];
byte[] listing = [.. Device(42, 1, 8, (byte)'U'), .. Device(43, 2, 8, (byte)'W'), .. Device(44, 1, 1, (byte)'A')];
var parsed = (Array)parse.Invoke(null, [new ReadOnlyMemory<byte>(listing)])!;
if (parsed.Length != 2) throw new Exception("USB device filtering failed");
object device = parsed.GetValue(0)!;
if (!(bool)device.GetType().GetProperty("Authorized")!.GetValue(device)!) throw new Exception("authorized device missing");
if ((bool)device.GetType().GetProperty("Authorized")!.GetValue(parsed.GetValue(1))!) throw new Exception("unauthorized device accepted");
Console.WriteLine("PASS USB enumeration excludes wireless and preserves authorization");
try { parse.Invoke(null, [new ReadOnlyMemory<byte>(new byte[]{10,100,1})]); throw new Exception("malformed response accepted"); }
catch(TargetInvocationException e) when (e.InnerException is InvalidDataException) { Console.WriteLine("PASS malformed ADB reply blocked"); }

if (args.Length != 1)
    throw new ArgumentException("Pass an Annex B H.264 fixture with access unit delimiters.");
var encoded = File.ReadAllBytes(args[0]);
var boundaries = new List<int>();
for (int i=0;i+4<encoded.Length;i++)
    if (encoded[i]==0 && encoded[i+1]==0 && encoded[i+2]==0 && encoded[i+3]==1 && (encoded[i+4]&31)==9) boundaries.Add(i);
boundaries.Add(encoded.Length);
if (boundaries.Count < 20) throw new Exception("missing H264 access units");
using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(45));
using var listener = new TcpListener(IPAddress.Loopback, 0);
listener.Start();
int port = ((IPEndPoint)listener.LocalEndpoint).Port;
var invalidAudioClosed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var removed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
int socketCount = 0, pushed = 0, withholdVideo = 0, limitAudio = 1, invalidAudio = 0;
_ = Task.Run(async () =>
{
    while (!limit.IsCancellationRequested)
    {
        var connection = await listener.AcceptTcpClientAsync(limit.Token);
        _ = Run(connection);
    }
});
object capture = Activator.CreateInstance(captureType, BindingFlags.NonPublic | BindingFlags.Instance, null, [port,null], null)!;
var start = captureType.GetMethod("StartVerified", BindingFlags.NonPublic | BindingFlags.Instance)!;
int acceptedStarts = 0;
void StartCapture()
{
    try
    {
        start.Invoke(capture, [device, new byte[] { 77, 88 }, true]);
        Interlocked.Increment(ref acceptedStarts);
    }
    catch (TargetInvocationException error) when (error.InnerException is InvalidOperationException) { }
}
Parallel.Invoke(StartCapture, StartCapture);
if (acceptedStarts != 1)
    throw new Exception("A capture session must accept exactly one start.");
Console.WriteLine("PASS concurrent starts are limited to one USB session");
var getFrame = captureType.GetMethod("GetVideo")!;
var renderAudio = (ScreenAudioSource)captureType.GetMethod("CreateAudio")!.Invoke(capture, [])!;
var renderVideo = (ScreenVideoSource)getFrame.CreateDelegate(typeof(ScreenVideoSource), capture);
var screen = new Screen([new ScreenObject(Guid.NewGuid(), "USB test", new(0, 0, 160, 96), renderVideo, renderAudio)]);
bool hasVideo = false, hasAudio = false;
long nextAudioSample = 0;
for (int i=0;i<100 && !(hasVideo && hasAudio);i++)
{
    hasVideo |= screen.VideoAt(i).Length == 1 && renderVideo(i)?.Width == 160;
    hasAudio |= screen.AudioAt(nextAudioSample,480).Length == 1;
    nextAudioSample += 480;
    await Task.Delay(35, limit.Token);
}
if (!hasVideo || !hasAudio || pushed != 1)
    throw new Exception($"video={hasVideo}, audio={hasAudio}, push={pushed}, state={captureType.GetProperty("Status")!.GetValue(capture)}");
var actual = renderAudio(nextAudioSample,480);
if (actual is not { Channels: 2 } || !actual.Value.Samples.ToArray().Any(sample => sample == 1234))
    throw new Exception("expected original device PCM");
Console.WriteLine("PASS pinned USB transport, real H.264 decoding, and original stereo PCM in scene");
await Task.Delay(1400, limit.Token);
string pcmStatus = (string)captureType.GetProperty("AudioStatus")!.GetValue(capture)!;
if (pcmStatus == "48 kHz / PCM" || renderAudio(0, 480) is not null || renderVideo(0) is null)
    throw new Exception("stale audio status or ended video after audio stall: " + pcmStatus);
Console.WriteLine("PASS audio stalls are reported while video keeps running");
var bufferType = captureType.GetNestedType("PcmBuffer", BindingFlags.NonPublic)!;
object buffer = Activator.CreateInstance(bufferType, nonPublic: true)!;
var append = bufferType.GetMethod("Append")!;
append.Invoke(buffer, [new byte[] { 1, 0, 1, 0 }]);
await Task.Delay(1100, limit.Token);
var resumedAudio = (ScreenAudioSource)bufferType.GetMethod("CreateReader")!.Invoke(buffer, [])!;
if (resumedAudio(0, 1) is not null)
    throw new Exception("Stale PCM was audible during a stall.");
append.Invoke(buffer, [new byte[] { 2, 0, 2, 0 }]);
if (resumedAudio(1, 1) is not { } resumed || !resumed.Samples.Span.SequenceEqual(new short[] { 2, 2 }))
    throw new Exception("Audio recovery replayed stale PCM.");
Console.WriteLine("PASS audio recovery discards PCM from before the stall");
await (Task)captureType.GetMethod("StopAsync")!.Invoke(capture, [])!;
await removed.Task.WaitAsync(limit.Token);
if (renderVideo(0) is not null || renderAudio(0,480) is not null)
    throw new Exception("capture held frames after stop");
Console.WriteLine("PASS stop clears media and cleans only the selected USB server file");
Volatile.Write(ref withholdVideo, 1);
Interlocked.Exchange(ref socketCount, 0);
object stalled = Activator.CreateInstance(captureType, BindingFlags.NonPublic | BindingFlags.Instance, null, [port,null], null)!;
captureType.GetMethod("StartVerified", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(stalled, [device, new byte[]{77,88}, false]);
await ((Task)captureType.GetProperty("Completion")!.GetValue(stalled)!).WaitAsync(TimeSpan.FromSeconds(12));
string status = (string)captureType.GetProperty("Status")!.GetValue(stalled)!;
if (status.Contains("停止中") || status.Contains("接続中") || status.Contains("Connecting") || status == "Stopped")
    throw new Exception("Initial video timeout shown as a normal stop: " + status);
Console.WriteLine("PASS missing first video frame times out with a capture error");
Volatile.Write(ref withholdVideo, 0);
Volatile.Write(ref invalidAudio, 1);
Interlocked.Exchange(ref socketCount, 0);
object badAudio = Activator.CreateInstance(captureType, BindingFlags.NonPublic | BindingFlags.Instance, null, [port,null], null)!;
captureType.GetMethod("StartVerified", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(badAudio, [device,new byte[]{77,88},true]);
await invalidAudioClosed.Task.WaitAsync(TimeSpan.FromSeconds(4));
for (int i=0;i<30 && getFrame.Invoke(badAudio,[0L]) is null;i++) await Task.Delay(50);
if (getFrame.Invoke(badAudio,[0L]) is null || ((Task)captureType.GetProperty("Completion")!.GetValue(badAudio)!).IsCompleted)
    throw new Exception("audio error stopped or starved video");
Console.WriteLine("PASS invalid audio closes its socket while video keeps decoding");
await (Task)captureType.GetMethod("StopAsync")!.Invoke(badAudio,[])!;

async Task Run(TcpClient connection)
{
    using (connection)
    {
        var stream = connection.GetStream();
        try
        {
            string command = await Request(stream);
            if(command == "host:version" || command == "host:track-devices-proto-binary")
            {
                byte[] response = command == "host:version" ? "0029"u8.ToArray() : listing;
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"OKAY{response.Length:X4}"),limit.Token);
                await stream.WriteAsync(response,limit.Token);
                return;
            }
            if(command != "host:transport-id:42") throw new Exception("unpinned transport: "+command);
            await stream.WriteAsync("OKAY"u8.ToArray(),limit.Token);
            command = await Request(stream);
            await stream.WriteAsync("OKAY"u8.ToArray(),limit.Token);
            if(command == "sync:")
            {
                while (true)
                {
                    byte[] header = await Read(stream,8);
                    string type=Encoding.ASCII.GetString(header,0,4);
                    if(type=="DONE") break;
                    byte[] body=await Read(stream,BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4)));
                    if(type=="DATA" && body.SequenceEqual(new byte[]{77,88})) Interlocked.Increment(ref pushed);
                }
                await stream.WriteAsync("OKAY\0\0\0\0"u8.ToArray(),limit.Token);
            }
            else if(command.StartsWith("shell:rm -f /data/local/tmp/haishinstudio-",StringComparison.Ordinal))
                removed.TrySetResult();
            else if(command.StartsWith("shell:CLASSPATH=",StringComparison.Ordinal))
                await stream.CopyToAsync(Stream.Null,limit.Token);
            else if(command.StartsWith("localabstract:scrcpy_",StringComparison.Ordinal))
            {
                bool video = Interlocked.Increment(ref socketCount)==1;
                if (!video && Volatile.Read(ref invalidAudio) == 1)
                {
                    await stream.WriteAsync(new byte[]{1,1,1,1},limit.Token);
                    if (await stream.ReadAsync(new byte[1],limit.Token) == 0) invalidAudioClosed.TrySetResult();
                    return;
                }
                await stream.WriteAsync(video ? new byte[]{0,104,50,54,52} : new byte[]{0,114,97,119},limit.Token);
                byte[] session = new byte[12];
                session[0]=128;
                BinaryPrimitives.WriteInt32BigEndian(session.AsSpan(4),160);
                BinaryPrimitives.WriteInt32BigEndian(session.AsSpan(8),96);
                if(video) await stream.WriteAsync(session,limit.Token);
                if(video && Volatile.Read(ref withholdVideo) != 0)
                {
                    await stream.CopyToAsync(Stream.Null,limit.Token);
                    return;
                }
                var pcm = new byte[1920];
                for(int i=0;i<pcm.Length;i+=2) BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i),1234);
                int count = !video && Volatile.Read(ref limitAudio) == 1 ? 30 : 150;
                for(int i=0;i<count;i++)
                {
                    int frame=i%(boundaries.Count-1);
                    ReadOnlyMemory<byte> data=video ? encoded.AsMemory(boundaries[frame],boundaries[frame+1]-boundaries[frame]) : pcm;
                    byte[] header=new byte[12];
                    BinaryPrimitives.WriteInt64BigEndian(header,i*(video?33333:10000));
                    BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(8),data.Length);
                    await stream.WriteAsync(header,limit.Token);
                    await stream.WriteAsync(data,limit.Token);
                    await Task.Delay(video?32:10,limit.Token);
                }
                if (!video) await stream.CopyToAsync(Stream.Null,limit.Token);
            }
        }
        catch (IOException) { }
        catch (OperationCanceledException) { }
    }
}

async Task<string> Request(Stream stream)
{
    var size = int.Parse(Encoding.ASCII.GetString(await Read(stream,4)),NumberStyles.HexNumber);
    return Encoding.ASCII.GetString(await Read(stream,size));
}

async Task<byte[]> Read(Stream stream,int length)
{
    var bytes = new byte[length];
    await stream.ReadExactlyAsync(bytes,limit.Token);
    return bytes;
}
