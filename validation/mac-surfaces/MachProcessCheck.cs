using System.Diagnostics;
using System.Runtime.InteropServices;
using HaishinKit.Mixer.Graphics;
using HaishinKit.Mixer.Video;

internal static class MachProcessCheck
{
    const int Width = 160, Height = 96;
    const string Library = "/usr/lib/libSystem.B.dylib";

    [DllImport(Library)] static extern int mach_port_allocate(uint task, int right, out uint name);
    [DllImport(Library)] static extern int mach_port_insert_right(uint task, uint name, uint right, uint type);
    [DllImport(Library)] static extern int mach_port_destroy(uint task, uint name);
    [DllImport(Library)] static extern int mach_port_deallocate(uint task, uint name);
    [DllImport(Library)] static extern int posix_spawnattr_init(out nint attributes);
    [DllImport(Library)] static extern int posix_spawnattr_destroy(ref nint attributes);
    // Darwin-specific test harness SPI, never required by the SDK or application.
    [DllImport(Library)] static extern int posix_spawnattr_set_registered_ports_np(ref nint attributes, uint[] names, uint count);
    [DllImport(Library)] static extern int posix_spawn(out int pid, string path, nint actions, ref nint attributes, string?[] argv, string?[] env);
    [DllImport(Library)] static extern int waitpid(int pid, out int status, int options);
    [DllImport(Library)] static extern int mach_ports_lookup(uint task, out nint names, out uint count);
    [DllImport(Library)] static extern int vm_deallocate(uint task, nint pointer, nuint size);

    static uint Self()
    {
        var library = NativeLibrary.Load(Library);
        try { return (uint)Marshal.ReadInt32(NativeLibrary.GetExport(library, "mach_task_self_")); }
        finally { NativeLibrary.Free(library); }
    }

    static void Check(int result)
    {
        if (result != 0) throw new IOException($"Mach kernel error {result}.");
    }

    static uint[] Lookup(uint task)
    {
        Check(mach_ports_lookup(task, out var memory, out uint count));
        try
        {
            uint[] ports = new uint[count];
            for (int i = 0; i < count; i++) ports[i] = (uint)Marshal.ReadInt32(memory, i * sizeof(uint));
            return ports;
        }
        finally { if (memory != 0) Check(vm_deallocate(task, memory, count * sizeof(uint))); }
    }

    static void Release(uint task, uint[] ports)
    {
        foreach (uint port in ports)
            if (port != 0 && port != uint.MaxValue) Check(mach_port_deallocate(task, port));
    }

    static byte[] Fixture(int seed)
    {
        var pixels = new byte[Width * Height * 3 / 2];
        new Random(seed).NextBytes(pixels);
        return pixels;
    }

    public static void Send(string ack, int seed)
    {
        var task = Self();
        var ports = Lookup(task);
        try
        {
            const int slot = 0;
            if (ports.Length == 0 || ports[slot] == 0) throw new IOException("No inherited send right.");
            using var frame = AppleVideoFrame.Upload(Width, Height, VideoLayerFormat.Nv12Bt601, Fixture(seed));
            if (!AppleSurfaceChannel.TrySend(ports[slot], frame, seed)) throw new IOException("Mach queue full.");
            if (!SpinWait.SpinUntil(() => File.Exists(ack), 12000) || File.ReadAllText(ack) != seed.ToString())
                throw new IOException("No frame acknowledgement.");
        }
        finally { Release(task, ports); }
    }

    // Install a send right only in our test child. No global service or port name.
    static int Spawn(uint endpoint, string ack, int seed)
    {
        var path = Environment.ProcessPath!;
        var argv = new List<string?> { path };
        if (Path.GetFileNameWithoutExtension(path).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            argv.Add(Environment.GetCommandLineArgs()[0]);
        argv.AddRange(["--mach-send", ack, seed.ToString(), null]);
        var env = new List<string?>();
        foreach (var key in new[] { "HOME", "PATH", "DOTNET_ROOT", "DYLD_LIBRARY_PATH", "TMPDIR" })
            if (Environment.GetEnvironmentVariable(key) is string value) env.Add($"{key}={value}");
        env.Add(null);
        Check(posix_spawnattr_init(out nint attributes));
        try
        {
            Check(posix_spawnattr_set_registered_ports_np(ref attributes, [endpoint], 1));
            Check(posix_spawn(out int pid, path, 0, ref attributes, argv.ToArray(), env.ToArray()));
            return pid;
        }
        finally { posix_spawnattr_destroy(ref attributes); }
    }

    public static void Receive()
    {
        var task = Self();
        Check(mach_port_allocate(task, 1, out uint endpoint));
        try
        {
            Check(mach_port_insert_right(task, endpoint, endpoint, 20));
            var temp = Directory.CreateTempSubdirectory();
            string ack = Path.Combine(temp.FullName, "ack");
            int seed = Random.Shared.Next();
            int pid = 0;
            try
            {
                pid = Spawn(endpoint, ack, seed);
                var timer = Stopwatch.StartNew();
                AppleVideoFrame? received;
                long sequence;
                while (!AppleSurfaceChannel.TryReceive(endpoint, out received, out sequence))
                {
                    if (waitpid(pid, out _, 1) != 0) { pid = 0; throw new IOException("Child exited before sending."); }
                    if (timer.Elapsed > TimeSpan.FromSeconds(10)) throw new IOException("No child frame.");
                    Thread.Sleep(5);
                }
                using (received)
                {
                    var pixels = new byte[received.ByteCount];
                    if (sequence != seed || received.Width != Width || received.Height != Height ||
                        received.Format != VideoLayerFormat.Nv12Bt601 || !received.TryCopyTo(pixels) ||
                        !pixels.AsSpan().SequenceEqual(Fixture(seed))) throw new InvalidDataException("Child pixels mismatch.");
                }
                File.WriteAllText(ack + ".tmp", sequence.ToString());
                File.Move(ack + ".tmp", ack);
                int exited = waitpid(pid, out int status, 0);
                pid = 0;
                if (exited <= 0 || status != 0) throw new IOException("Child failed.");
                Console.WriteLine("PASS: child IOSurface → inherited Mach port → parent, pixel parity, sequence and acknowledgement.");
            }
            finally
            {
                if (pid > 0) waitpid(pid, out _, 0);
                File.Delete(ack + ".tmp");
                File.Delete(ack);
                temp.Delete();
            }
        }
        finally { Check(mach_port_destroy(task, endpoint)); }
    }
}
