using System.Reflection;
using System.Runtime.InteropServices;
using HaishinKit.Mixer.Devices;

// Run separately so only this fixture redirects the Windows SDK imports.
static class MicrophoneChecks
{
    delegate void Configure(int resample);
    delegate int Complete();

    internal static async Task Run(string path)
    {
        nint stub = NativeLibrary.Load(Path.GetFullPath(path));
        NativeLibrary.SetDllImportResolver(typeof(MediaDeviceSession).Assembly, (name, _, _) =>
            name is "ole32.dll" or "mfplat.dll" or "mf.dll" or "mfreadwrite.dll" ? stub : 0);
        var configure = Marshal.GetDelegateForFunctionPointer<Configure>(NativeLibrary.GetExport(stub, "configure"));
        var complete = Marshal.GetDelegateForFunctionPointer<Complete>(NativeLibrary.GetExport(stub, "complete"));
        var mixer = typeof(MediaDeviceSession).GetMethod("MixerMicrophone", BindingFlags.NonPublic | BindingFlags.Static)!
            .CreateDelegate<Func<Action<ReadOnlySpan<short>>, MediaDeviceSession>>();
        var device = new MediaDevice("mf:fixture", "Fixture", MediaDeviceKind.Microphone);
        foreach (int resample in new[] { 0, 1 })
        foreach (bool borrow in new[] { false, true })
        {
            configure(resample);
            int blocks = 0;
            long before = 0, allocated = -1;
            var retained = new List<short[]>();
            var failure = new IOException("Microphone callback failed.");
            void Receive(ReadOnlySpan<short> samples)
            {
                Verify(samples, blocks++);
                if (blocks == 128) before = GC.GetAllocatedBytesForCurrentThread();
                if (blocks == (borrow ? 128 + 1024 : 8))
                {
                    allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                    throw failure;
                }
            }
            await using var session = borrow ? mixer(Receive) :
                MediaDeviceSession.Microphone(samples => { retained.Add(samples); Receive(samples); });
            await session.SwitchAsync(device);
            try
            {
                await session.Completion.WaitAsync(TimeSpan.FromSeconds(5));
                throw new IOException("Missing receiver exception.");
            }
            catch (IOException error) when (ReferenceEquals(error, failure)) { }
            if (complete() != blocks) throw new IOException("Wrong native PCM, timestamp, count or cleanup.");
            if (borrow)
            {
                if (allocated is < 0 or >= 1024 * 32)
                    throw new IOException($"Unexpected Media Foundation allocations ({allocated} bytes).");
                Console.WriteLine($"PASS Media Foundation variable PCM, cleanup and {allocated} bytes per 1024 blocks (resample={resample}).");
            }
            else
            {
                if (retained.Distinct().Count() != 8) throw new IOException("Reused a public PCM array.");
                for (int i = 0; i < retained.Count; ++i) Verify(retained[i], i);
                Console.WriteLine($"PASS Media Foundation retained PCM arrays and receiver failure (resample={resample}).");
            }
        }
    }

    static void Verify(ReadOnlySpan<short> samples, int i)
    {
        int count = i == 4 ? 8194 : i % 2 == 0 ? 1920 : 2;
        if (samples.Length != count || samples.ContainsAnyExcept((short)(i + 1)))
            throw new IOException($"Unexpected Media Foundation PCM at block {i}.");
    }
}
