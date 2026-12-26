using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HaishinKit.Mixer.Devices;

// Exercise the SDK render loop using IAudioClient / IAudioRenderClient stubs on any OS.
static unsafe class WasapiRuntimeChecks
{
    const int Invalidated = unchecked((int)0x88890004); // AUDCLNT_E_DEVICE_INVALIDATED
    const int Capacity = 512, Writable = 480;
    static readonly Action<nint, AutoResetEvent, Func<CancellationToken, short[]>, CancellationToken> Render =
        typeof(MediaDeviceSession).Assembly.GetType("HaishinKit.Mixer.Devices.Wasapi.WasapiAudioOutput", true)!
            .GetMethod("RenderPcm", BindingFlags.NonPublic | BindingFlags.Static)!
            .CreateDelegate<Action<nint, AutoResetEvent, Func<CancellationToken, short[]>, CancellationToken>>();

    struct Client
    {
        public void** Methods;
        public Renderer Output;
        public int Owner, Probes, Starts, Stops, StopAfterWrites;
        public bool StallAfterWrite;
    }
    struct Renderer
    {
        public void** Methods;
        public int Writes, Releases, Samples, PacketFrames;
        public long LastWrite;
        public bool CheckSequence;
        public fixed short Packet[Writable * 2];
    }
    static volatile bool waiting;
    static volatile CancellationTokenSource? stopOnFull;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int Initialize(Client* client, uint mode, uint flags, long duration, long period, void* format, Guid* session) => 0;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int SetEvent(Client* client, nint handle) => 0;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int GetSize(Client* client, uint* size) { *size = Capacity; return 0; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int GetService(Client* client, Guid* id, Renderer** output) { *output = &client->Output; return 0; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int GetPadding(Client* client, uint* queued)
    {
        *queued = Capacity - Writable;
        // Block briefly, allow a single write, then stay full despite further notifications.
        if (client->StallAfterWrite && (client->Output.Writes > 0 || ++client->Probes <= 10)) *queued = Capacity;
        if (client->Owner != Environment.CurrentManagedThreadId || client->Output.PacketFrames != 0) return -1;
        if (stopOnFull != null && client->Output.Writes >= client->StopAfterWrites)
        {
            *queued = Capacity;
            stopOnFull.Cancel();
            return 0;
        }
        // One overfull report between packets must not underflow the available frame count.
        if (client->Output.CheckSequence && client->Output.Writes == 1 && ++client->Probes == 1)
            *queued = Capacity + 1;
        // Healthy while idle, then an explicit endpoint failure.
        return waiting && ++client->Probes == 2 ? Invalidated : 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int Start(Client* client)
    {
        if (client->Output.PacketFrames != 0 || client->Output.Writes != 1) return -1;
        client->Starts++;
        return 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int Stop(Client* client) { client->Stops++; return 0; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int GetBuffer(Renderer* output, uint frames, short** samples)
    {
        if (frames == 0 || frames > Writable || output->PacketFrames != 0) return -1;
        output->PacketFrames = (int)frames;
        *samples = output->Packet;
        new Span<short>(*samples, (int)frames * 2).Fill(-1);
        return 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int ReleaseBuffer(Renderer* output, uint frames, uint flags)
    {
        if (frames != output->PacketFrames || flags != 0) return -1;
        for (int i = 0; i < frames * 2; i++)
        {
            int expected = output->CheckSequence ? output->Samples + 1 : 0;
            if (output->Packet[i] != expected) return -1;
            output->Samples++;
        }
        output->PacketFrames = 0;
        output->Writes++;
        output->LastWrite = Environment.TickCount64;
        return 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static uint Release(Renderer* output) { output->Releases++; return 0; }

    internal static void Run()
    {
        void** client = stackalloc void*[15];
        client[3] = (delegate* unmanaged[Stdcall]<Client*, uint, uint, long, long, void*, Guid*, int>)&Initialize;
        client[4] = (delegate* unmanaged[Stdcall]<Client*, uint*, int>)&GetSize;
        client[6] = (delegate* unmanaged[Stdcall]<Client*, uint*, int>)&GetPadding;
        client[10] = (delegate* unmanaged[Stdcall]<Client*, int>)&Start;
        client[11] = (delegate* unmanaged[Stdcall]<Client*, int>)&Stop;
        client[13] = (delegate* unmanaged[Stdcall]<Client*, nint, int>)&SetEvent;
        client[14] = (delegate* unmanaged[Stdcall]<Client*, Guid*, Renderer**, int>)&GetService;
        void** renderer = stackalloc void*[5];
        renderer[2] = (delegate* unmanaged[Stdcall]<Renderer*, uint>)&Release;
        renderer[3] = (delegate* unmanaged[Stdcall]<Renderer*, uint, short**, int>)&GetBuffer;
        renderer[4] = (delegate* unmanaged[Stdcall]<Renderer*, uint, uint, int>)&ReleaseBuffer;
        Check(client, renderer, 0);
        Check(client, renderer, 3);
        Check(client, renderer, 3, cancel: true);
        Check(client, renderer, 1, providerError: new IOException("PCM source failed"));
        Check(client, renderer, 1, cancel: true, cleanupError: new IOException("PCM cleanup failed"));
        Check(client, renderer, 0, cancel: true, callbackError: new IOException("PCM cancellation callback failed"));
        Check(client, renderer, 1, cleanupError: new IOException("Secondary cleanup failure"));
        CheckStopAfterRead(client, renderer);
        Console.WriteLine("PASS: WASAPI idle disconnect, native error priority, provider and cleanup failures and cancellation.");
        foreach (int frames in new[] { 1, Writable, Writable + 1, 1024, 1025, 1920 })
            CheckBlock(client, renderer, frames);
        CheckBlock(client, renderer, 1920, cancelMidBlock: true);
        foreach (short[]? pcm in new short[]?[] { null, [], [1, 2, 3] })
            CheckInvalidBlock(client, renderer, pcm);
        Console.WriteLine("PASS: WASAPI stereo block validation, ordered partial writes after a full buffer and mid-block cancellation.");
        CheckStall(client, renderer);
        Console.WriteLine("PASS: Only a completed WASAPI write restarts the speaker write deadline.");
    }

    static void CheckStall(void** methods, void** renderer)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(7));
        using var ready = new AutoResetEvent(false);
        Client client = new() { Methods = methods, Output = new() { Methods = renderer },
            Owner = Environment.CurrentManagedThreadId, StallAfterWrite = true };
        var notifications = Task.Run(() =>
        {
            while (!stop.Token.WaitHandle.WaitOne(25)) ready.Set();
        });
        int calls = 0;
        try
        {
            Render((nint)(&client), ready, _ => ++calls == 1 ? new short[1920] :
                throw new IOException("Incomplete PCM block discarded."), stop.Token);
            throw new IOException("Missing speaker timeout.");
        }
        catch (IOException error) when (error.InnerException is TimeoutException &&
            error.Message.Contains("Windows") && Environment.TickCount64 - client.Output.LastWrite >= 2900) { }
        finally { stop.Cancel(); notifications.GetAwaiter().GetResult(); }
        if (calls != 1 || client.Output.Writes != 1 || client.Output.Releases != 1 || client.Starts != 1 || client.Stops != 1)
            throw new IOException("Unexpected WASAPI lifetime after a stalled partial write.");
    }

    static void CheckBlock(void** methods, void** renderer, int frames, bool cancelMidBlock = false)
    {
        using var stop = new CancellationTokenSource();
        using var ready = new AutoResetEvent(true); // Resume once after the overfull report.
        Client client = new() { Methods = methods, Output = new() { Methods = renderer, CheckSequence = true },
            Owner = Environment.CurrentManagedThreadId, StopAfterWrites = 1 };
        var pcm = Enumerable.Range(1, frames * 2).Select(i => (short)i).ToArray();
        int calls = 0;
        waiting = false;
        try
        {
            Render((nint)(&client), ready, _ =>
            {
                if (++calls > 1) stop.Cancel();
                if (cancelMidBlock) stopOnFull = stop;
                return pcm;
            }, stop.Token);
            throw new IOException("Missing speaker cancellation.");
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally { stopOnFull = null; }
        int expected = cancelMidBlock ? Writable : frames;
        if (calls != (cancelMidBlock ? 1 : 2) || client.Output.Samples != expected * 2 ||
            (expected > Writable && client.Probes != 2) ||
            client.Output.Writes != (expected + Writable - 1) / Writable || client.Output.PacketFrames != 0 ||
            client.Output.Releases != 1 || client.Starts != 1 || client.Stops != 1)
            throw new IOException($"Unexpected write count, provider requests or lifetime for {frames} frames.");
    }

    static void CheckInvalidBlock(void** methods, void** renderer, short[]? pcm)
    {
        using var ready = new AutoResetEvent(false);
        Client client = new() { Methods = methods, Output = new() { Methods = renderer }, Owner = Environment.CurrentManagedThreadId };
        int calls = 0;
        try
        {
            Render((nint)(&client), ready, _ => ++calls == 1 ? pcm! : throw new IOException("Invalid PCM skipped."), default);
            throw new IOException("Invalid PCM accepted.");
        }
        catch (ArgumentException error) when (error.ParamName == "next") { }
        if (client.Output.Releases != 1 || client.Output.Writes != 0 || client.Starts != 0)
            throw new IOException("Unexpected device lifetime after invalid PCM.");
    }

    static void CheckStopAfterRead(void** methods, void** renderer)
    {
        using var stop = new CancellationTokenSource();
        using var ready = new AutoResetEvent(false);
        Client client = new() { Methods = methods, Output = new() { Methods = renderer }, Owner = Environment.CurrentManagedThreadId };
        var error = new IOException("Callback failed after delivering PCM");
        waiting = false;
        try
        {
            Render((nint)(&client), ready, token =>
            {
                token.Register(() => throw error);
                stopOnFull = stop;
                return [0, 0];
            }, stop.Token);
            throw new IOException("Lost the provider's cancellation callback failure.");
        }
        catch (AggregateException failure) when (ReferenceEquals(failure.InnerException, error)) { }
        finally { stopOnFull = null; }
        if (client.Output.Releases != 1 || client.Output.Writes != 0 || client.Starts != 0)
            throw new IOException("Unexpected lifetime while waiting for buffer space.");
    }

    static void Check(void** methods, void** renderer, int blocks, bool cancel = false,
        Exception? providerError = null, Exception? cleanupError = null, Exception? callbackError = null)
    {
        using var stop = new CancellationTokenSource();
        using var ready = new AutoResetEvent(false);
        Client client = new() { Methods = methods, Output = new() { Methods = renderer }, Owner = Environment.CurrentManagedThreadId };
        waiting = false;
        int? producer = null;
        int calls = 0;
        bool exited = false;
        short[] Next(CancellationToken token)
        {
            producer ??= Environment.CurrentManagedThreadId;
            if (producer != Environment.CurrentManagedThreadId) throw new IOException("PCM producer changed threads.");
            if (++calls <= blocks) return [0, 0];
            if (providerError != null) throw providerError;
            if (callbackError != null) token.Register(() => throw callbackError);
            waiting = true;
            if (cancel) stop.Cancel();
            try
            {
                if (!token.WaitHandle.WaitOne(TimeSpan.FromSeconds(5))) throw new TimeoutException("Still waiting for PCM.");
                if (cleanupError != null) throw cleanupError;
                token.ThrowIfCancellationRequested();
                throw new InvalidOperationException();
            }
            finally { exited = true; }
        }
        try
        {
            Render((nint)(&client), ready, Next, stop.Token);
            throw new IOException("Render loop unexpectedly returned.");
        }
        catch (OperationCanceledException) when (cancel && stop.IsCancellationRequested && cleanupError == null && callbackError == null) { }
        catch (AggregateException error) when (cancel && callbackError != null && ReferenceEquals(error.InnerException, callbackError)) { }
        catch (IOException error) when (ReferenceEquals(error, providerError) ||
            (cancel && ReferenceEquals(error, cleanupError)) ||
            (!cancel && error.HResult == Invalidated && client.Probes == 2)) { }
        int starts = blocks == 0 ? 0 : 1;
        if (calls != blocks + 1 || (providerError == null && !exited) || client.Output.Writes != blocks ||
            client.Output.Releases != 1 || client.Starts != starts || client.Stops != starts)
            throw new IOException("Unexpected provider or device lifetime.");
    }
}
