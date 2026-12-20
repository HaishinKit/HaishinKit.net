#if WINDOWS
using System.Diagnostics;
using HaishinKit.Mixer.Devices;
using HaishinKit.Mixer.Screens;

// An isolated process ensures the test exercises normal window discovery. It
// draws only synthetic colors and never saves the desktop or a window image.
internal static class WindowFixture
{
    internal static void Show(string title)
    {
        using var form = new Form
        {
            Text = title, BackColor = Color.Red, ClientSize = new Size(400, 200),
            StartPosition = FormStartPosition.CenterScreen
        };
        using var cover = new Form
        {
            Text = "WGC occlusion check", BackColor = Color.Blue,
            StartPosition = FormStartPosition.Manual, ShowInTaskbar = false
        };
        form.Shown += async (_, _) =>
        {
            cover.Bounds = new Rectangle(form.Location, new Size(450, 450));
            cover.Show(form);
            Console.WriteLine("ready");
            while (await Task.Run(Console.ReadLine) is string command)
            {
                if (command == "rename")
                {
                    form.Text = title + " renamed";
                    Console.WriteLine("renamed");
                    continue;
                }
                if (command == "repaint")
                {
                    form.BackColor = Color.Yellow;
                    form.Refresh();
                    Console.WriteLine("repainted");
                    continue;
                }
                if (command == "restore")
                {
                    form.ClientSize = new Size(400, 200);
                    form.BackColor = Color.Red;
                    form.Refresh();
                    Console.WriteLine("restored");
                    continue;
                }
                if (command != "resize") break;
                form.ClientSize = new Size(180, 360);
                form.BackColor = Color.Lime;
                form.Refresh();
                Console.WriteLine("resized");
            }
            form.Close();
        };
        Application.Run(form);
    }

    internal static async Task RunAsync(int frameRate = 30)
    {
        string title = $"WGC test {Guid.NewGuid():N}";
        var info = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true
        };
        if (Path.GetFileNameWithoutExtension(info.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            info.ArgumentList.Add(typeof(WindowFixture).Assembly.Location);
        info.ArgumentList.Add("--fixture");
        info.ArgumentList.Add(title);
        using var child = Process.Start(info)!;
        try
        {
            var timeout = TimeSpan.FromSeconds(8);
            if (await child.StandardOutput.ReadLineAsync().WaitAsync(timeout) != "ready")
                throw new Exception("Window creation failed.");
            var window = (await MediaDevices.ListScreensAsync()).Single(d => d.Name.EndsWith(title, StringComparison.Ordinal));
            if (!(await MediaDevices.ListScreensAsync()).Contains(window))
                throw new Exception("Selection lost on refresh.");
            foreach (bool sourceSize in new[] { false, true })
            {
                var first = new TaskCompletionSource<ScreenFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
                var portrait = new TaskCompletionSource<ScreenFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
                var restored = new TaskCompletionSource<ScreenFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
                void Receive(ScreenFrame frame)
                {
                    first.TrySetResult(frame);
                    if (frame.Width < frame.Height) portrait.TrySetResult(frame);
                    if (portrait.Task.IsCompleted && frame.Width > frame.Height) restored.TrySetResult(frame);
                }
                await using var capture = sourceSize ? MediaDeviceSession.ScreenAtSourceSize(Receive, frameRate)
                    : MediaDeviceSession.Screen(Receive);
                await capture.SwitchAsync(window);
                await await Task.WhenAny(first.Task, capture.Completion).WaitAsync(timeout);
                var image = await first.Task.WaitAsync(timeout);
                if ((image.Width | image.Height) % 2 != 0 || image.Width < 2 || image.Height < 2 ||
                    sourceSize == (image.Width == 1280 && image.Height == 720))
                    throw new Exception("Unexpected default or source-sized window dimensions.");
                if (!sourceSize)
                {
                    await child.StandardInput.WriteLineAsync("rename");
                    if (await child.StandardOutput.ReadLineAsync().WaitAsync(timeout) != "renamed")
                        throw new Exception("Window rename command failed.");
                    var renamed = (await MediaDevices.ListScreensAsync([window]))
                        .Single(d => d.Name.EndsWith(title + " renamed", StringComparison.Ordinal));
                    if (renamed.Id != window.Id) throw new Exception("Window selection lost after title change.");
                    window = renamed;
                    continue;
                }
                async Task<ScreenFrame> ChangeSize(string command, string response, Task<ScreenFrame> signal)
                {
                    await child.StandardInput.WriteLineAsync(command);
                    if (await child.StandardOutput.ReadLineAsync().WaitAsync(timeout) != response)
                        throw new Exception("Window resize command failed.");
                    await await Task.WhenAny(signal, capture.Completion).WaitAsync(timeout);
                    return await signal.WaitAsync(timeout);
                }
                var resized = await ChangeSize("resize", "resized", portrait.Task);
                var original = await ChangeSize("restore", "restored", restored.Task);
                if ((resized.Width | resized.Height) % 2 != 0 || resized.Pixels.Length != resized.Width * resized.Height * 3 / 2 ||
                    resized.Width >= image.Width || resized.Height <= image.Height ||
                    (original.Width, original.Height) != (image.Width, image.Height))
                    throw new Exception("Source-sized capture did not follow window resize and restore.");
            }
            var red = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var green = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var yellow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int count = 0;
            void Frame(ScreenFrame frame)
            {
                Interlocked.Increment(ref count);
                if (frame.Width != 320 || frame.Height != 180) throw new Exception("Unexpected frame dimensions.");
                var data = frame.Pixels.Span;
                int center = data[90 * 320 + 160], left = data[90 * 320 + 48];
                if (center is > 35 and < 60) throw new Exception("Occluding blue window captured.");
                if (center is > 65 and < 100 && left is > 65 and < 100) red.TrySetResult();
                if (center is > 125 and < 165 && left <= 20) green.TrySetResult();
                if (center is > 190 and < 225 && left <= 20) yellow.TrySetResult();
            }
            await using var session = MediaDeviceSession.Screen(Frame, 320, 180, frameRate);
            await session.SwitchAsync(window);
            var worker = session.Completion;
            async Task WaitFor(Task signal)
            {
                await await Task.WhenAny(signal, worker).WaitAsync(timeout);
                if (!signal.IsCompletedSuccessfully) throw new Exception("Premature end of capture.");
            }
            await WaitFor(red.Task);
            await child.StandardInput.WriteLineAsync("resize");
            if (await child.StandardOutput.ReadLineAsync().WaitAsync(timeout) != "resized") throw new Exception("Resize failed");
            await WaitFor(green.Task);

            // Stop while the window is still alive and force an update while detached.
            await session.SwitchAsync(null).WaitAsync(timeout);
            await worker.WaitAsync(timeout);
            int detached = Volatile.Read(ref count);
            await child.StandardInput.WriteLineAsync("repaint");
            if (await child.StandardOutput.ReadLineAsync().WaitAsync(timeout) != "repainted")
                throw new Exception("Repaint failed.");
            await Task.Delay(200);
            if (detached != Volatile.Read(ref count)) throw new Exception("Frame delivered while detached.");

            await session.SwitchAsync(window).WaitAsync(timeout);
            worker = session.Completion;
            await WaitFor(yellow.Task);
            await child.StandardInput.WriteLineAsync("close");
            await child.WaitForExitAsync().WaitAsync(timeout);
            try { await worker.WaitAsync(timeout); throw new Exception("Expected window loss."); }
            catch (IOException) { }
            await session.SwitchAsync(null);
            int stopped = Volatile.Read(ref count);
            await Task.Delay(120);
            if (stopped != Volatile.Read(ref count)) throw new Exception("Late frame after stop.");
            Console.WriteLine($"PASS: WGC {frameRate} fps window content, occlusion, resize, padding, active stop, restart and target closure.");
        }
        finally
        {
            child.StandardInput.Close();
            if (!child.HasExited) await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }
}
#endif
