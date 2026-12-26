using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Media;
using Avalonia.VisualTree;
using HaishinKit.Codecs;
using HaishinKit.Mixer.Devices;
using HaishinKit.Mixer.Screens;
using HaishinKit.Streaming;

namespace RtmpMonitor;

// Exercise the same commands as the desktop window on the Avalonia UI thread.
internal static class StudioSmoke
{
    public static async Task CheckLocalRtmpAsync(StudioWindow window, StudioViewModel vm, string folder)
    {
        var viewer = vm.Viewer;
        var row = vm.Outputs.Single();
        var view = window.GetVisualDescendants().OfType<PlaybackView>().Single();
        var output = window.GetVisualDescendants().OfType<OutputView>().Single();
        var test = window.FindControl<Button>("LocalTest")!;
        var video = output.FindControl<ComboBox>("VideoCodec")!;
        var audio = output.FindControl<ComboBox>("AudioCodec")!;
        if (!test.IsEffectivelyEnabled || !video.Items.Cast<string>().SequenceEqual(CodecChoices.VideoNames) ||
            !audio.Items.Cast<string>().SequenceEqual(CodecChoices.AudioNames) ||
            video.SelectedIndex != row.CodecIndex || audio.SelectedIndex != row.AudioCodecIndex)
            throw new InvalidOperationException("Local test controls disagree with the configured output.");
        void Toggle() => test.Command!.Execute(null);
        async Task Until(Func<bool> condition)
        {
            for (int i = 0; i < 200; i++)
            {
                if (condition()) return;
                await Task.Delay(100);
            }
            throw new TimeoutException($"{vm.Notice} / {row.Status} / {viewer.Status} / frames {viewer.VideoFrames} / {viewer.Db}");
        }

        string destination = row.Url;
        bool muted = viewer.Muted;
        using (var occupied = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0))
        {
            occupied.Start();
            viewer.ListenPort = ((System.Net.IPEndPoint)occupied.LocalEndpoint).Port.ToString();
            Toggle();
            await Until(() => !vm.TestingLocal);
            if (row.Attempt != 0 || occupied.Pending() || viewer.IsActive || viewer.Muted != muted || viewer.Mode != 1)
                throw new IOException("An occupied port must not start a publisher or change viewer settings.");
        }

        // Stall only this receiver's worker, then require decoded audio and video to recover.
        int blocks = 0;
        viewer.ObserveAudio = _ =>
        {
            if (Interlocked.Increment(ref blocks) == 50) Thread.Sleep(3000);
        };
        viewer.ListenPort = "19358";
        Toggle();
        await Until(() => Volatile.Read(ref blocks) > 60 && row.IsLive && row.BitrateKbps > 0 &&
            viewer.VideoFrames > 45 && viewer.Peak > 0 && view.HasSignal && (!viewer.Nvdec || viewer.UsingNvdec));
        // A decoder can be healthy even when the playback clock has stopped advancing.
        var previous = viewer.Frame;
        var decoded = viewer.VideoFrames;
        await Until(() => viewer.VideoFrames > decoded && viewer.Frame is { } frame &&
            !ReferenceEquals(frame, previous) && view.HasSignal);
        if (!vm.Watching || !viewer.Muted || !viewer.LinkedPublisher || row.Url != "rtmp://127.0.0.1:19358/live/test")
            throw new IOException("Local test did not switch to the muted loopback preview.");
        var root = (Control)window.Content!;
        using var capture = new RenderTargetBitmap(new PixelSize((int)root.Bounds.Width, (int)root.Bounds.Height));
        capture.Render(root);
        var path = Path.Combine(folder, "desktop-smoke.png");
        capture.Save(path, PngBitmapEncoderOptions.Default);
        Console.WriteLine("Screenshot: " + path);
        string result = $"{row.Codecs[row.CodecIndex]}/{row.AudioCodecs[row.AudioCodecIndex]} / {viewer.VideoInfo} / {viewer.Db} / {row.BitrateKbps:F0} kbps";

        await row.StopAsync();
        if (row.Url != destination || viewer.LinkedPublisher || !viewer.IsActive || viewer.BoundPort != 19358)
            throw new IOException("Stopping TX did not preserve the listener or restore the destination.");
        await viewer.StopAsync();
        viewer.ObserveAudio = null;
        if (vm.TestingLocal || !vm.CanTestLocal || viewer.Muted != muted || viewer.Mode != 1 || viewer.ListenPort != "19358")
            throw new IOException("Stopping RX did not restore local controls.");

        viewer.Mode = 2;
        viewer.ListenPort = "12345";
        Toggle();
        // Cancel before the worker reports its port. No late callback may start a second output.
        Toggle();
        await Until(() => !vm.TestingLocal);
        if (row.Attempt != 1 || viewer.Mode != 2 || viewer.ListenPort != "12345" || viewer.Muted != muted)
            throw new IOException("Cancelling a pending local test did not restore the previous listener.");
        // Stop from the viewing page and verify the original URL and credentials survive.
        viewer.Url = "https://example.invalid/whep";
        viewer.Bearer = "fixture";
        viewer.Mode = 1;
        viewer.ListenPort = "19358";
        Toggle();
        await Until(() => row.IsLive && viewer.HasMedia);
        viewer.ToggleCommand.Execute(null);
        if (row.Active && !row.Stopping)
            throw new IOException("The listener began closing before the linked publisher was cancelled.");
        await Until(() => !row.Active && !viewer.IsActive);
        if (!vm.Watching || row.Status != "停止中")
            throw new IOException("A normal stop was treated as a publisher failure: " + row.Status);
        if (row.Url != destination || vm.TestingLocal || viewer.LinkedPublisher || viewer.Muted != muted ||
            viewer.Url != "https://example.invalid/whep" || viewer.Bearer != "fixture")
            throw new IOException("Stopping local playback disturbed the configured endpoints.");
        if (viewer.HasSpeakerPicker)
        {
            await Until(() => !viewer.Scanning);
            var headphones = new MediaDevice("test-headphones", "Headphones", MediaDeviceKind.Speaker);
            var fallback = new MediaDevice("test-speaker", "Speaker", MediaDeviceKind.Speaker);
            viewer.ApplySpeakers([headphones, fallback]);
            viewer.Speaker = headphones;
            viewer.Muted = false;
            if (OperatingSystem.IsMacOS())
            {
                var choices = viewer.Speakers;
                int losses = viewer.SpeakerLossVersion;
                viewer.ApplySpeakerScan(new([], [new(MediaDeviceKind.Speaker, "CoreAudio",
                    MediaDeviceFailure.EnumerationFailed, "Temporary failure")]));
                if (viewer.Speakers != choices || viewer.Speaker != headphones || viewer.Muted || viewer.SpeakerLossVersion != losses)
                    throw new IOException("A failed speaker scan discarded the selected output.");
                viewer.ApplySpeakerScan(new([headphones, fallback], []));
                if (viewer.Speaker != headphones || viewer.Muted)
                    throw new IOException("The selected output changed after recovery.");
                viewer.ApplySpeakerScan(new([], []));
                if (viewer.Speaker != null || !viewer.Muted || viewer.SpeakerLossVersion != losses + 1)
                    throw new IOException("An empty speaker scan did not mute the lost output.");
                viewer.ApplySpeakers([headphones, fallback]);
                viewer.Speaker = headphones;
                viewer.Muted = false;
            }
            Toggle();
            viewer.ApplySpeakers([fallback]);
            Toggle();
            await Until(() => !vm.TestingLocal);
            if (!viewer.Muted || viewer.Speaker != fallback)
                throw new IOException("Ending the local test unmuted a replacement speaker.");
        }
        Console.WriteLine("PASS: local RTMP / " + result);
    }

    static void CheckCodecTables(StudioWindow window, SettingsViewModel settings)
    {
        if (!settings.VideoCodecRows.Any(row => row is { Name: "VP9", Provider: "libvpx", Mode: "ソフトウェア" }) ||
            settings.VideoCodecRows.Count(row => row.Mode == "ハードウェア") !=
                CodecCapabilities.HardwareEncoders.Union(CodecCapabilities.HardwareDecoders).Count() ||
            !AudioCodecRegistry.Shared.GetCodecs().Select(CodecChoices.Name)
                .SequenceEqual(settings.AudioCodecRows.Select(row => row.Name).Distinct()))
            throw new Exception("Codec tables do not cover registered providers.");
        window.UpdateLayout();
        var panel = window.GetVisualDescendants().OfType<EncoderTools>().Single();
        var headings = panel.GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text).ToArray();
        var icons = panel.GetVisualDescendants().OfType<Material.Icons.Avalonia.MaterialIcon>()
            .Where(icon => icon.IsEffectivelyVisible && icon.Bounds.Width > 0).Select(icon => icon.Kind).ToArray();
        if (!icons.Contains(Material.Icons.MaterialIconKind.VideoOutline) ||
            !icons.Contains(Material.Icons.MaterialIconKind.VolumeHigh) ||
            !headings.Contains("映像") || !headings.Contains("音声") ||
            new[] { "プロバイダー", "形式", "区分", "エンコード", "デコード" }.Any(key => headings.Count(h => h == key) != 2))
            throw new Exception("Codec section headings or icons are missing.");
    }

    public static async Task RunAsync(StudioWindow window, StudioViewModel vm, string[] args, string folder)
    {
        CheckAudioTiming();
        Directory.CreateDirectory(folder);
        var row = vm.Outputs.Single();
        var viewer = vm.Viewer;
        var settings = vm.Settings;
        string Diagnostic() => $"{vm.Notice} / {vm.RecordStatus} / {string.Join(", ", vm.Outputs.Select(x => x.Status))} / {viewer.Status} {viewer.Resolution}";
        async Task Until(Func<bool> ready)
        {
            for (int i = 0; i < 200; i++)
            {
                if (ready()) return;
                await Task.Delay(100);
            }
            throw new TimeoutException(Diagnostic());
        }
        async Task Capture(string name)
        {
            await Task.Delay(350);
            if (window.Content is not Control root) throw new InvalidOperationException("Window has no content.");
            using var capture = new RenderTargetBitmap(new PixelSize((int)root.Bounds.Width, (int)root.Bounds.Height));
            capture.Render(root);
            capture.Save(Path.Combine(folder, name + ".png"), PngBitmapEncoderOptions.Default);
        }
        void ApplyPreset(int protocol, string port, string path)
        {
            settings.Protocol = protocol;
            settings.Port = port;
            settings.Path = path;
            settings.ApplyCommand.Execute(null);
            if (!row.Url.Contains($":{port}/") && !row.Url.Contains($":{port}?"))
                throw new Exception(settings.PresetStatus);
        }

        vm.Page = 0;
        await Until(() => vm.Frame is { Width: 1280, Height: 720 });
        await Until(() => window.FindControl<Image>("ProgramVideo")?.Source != null);
        await Capture("initial");
        settings.Theme = 1;
        await Capture("initial-light");
        vm.Page = 4;
        await Until(() => !settings.Checking);
        CheckCodecTables(window, settings);
        await Capture("codecs-light");
        settings.Theme = 0;
        await Capture("codecs");
        vm.Page = 0;

        void CheckPreview(Control view, string image, string toggle)
        {
            var button = view.FindControl<Button>(toggle)!;
            if (!button.IsEffectivelyEnabled || view.FindControl<Image>(image)?.Source == null)
                throw new Exception("Preview not rendered: " + image);
            button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            if (!window.OwnedWindows.Any(w => w.Content is Image { Source: not null }))
                throw new Exception("Detached preview not rendered: " + image);
            button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            if (window.OwnedWindows.Any(w => w.Content is Image)) throw new Exception("Detached preview remained open.");
        }
        CheckPreview(window, "ProgramVideo", "FloatButton");
        CheckSceneRoundTrip(folder);
        var scene = vm.Scene;
        scene.AddLayer("text");
        scene.Caption = "HaishinKit  ·  テスト";
        scene.ApplyCommand.Execute(null);
        if (!scene.IsText || scene.SelectedLayer?.Node.Elements["value"] != scene.Caption)
            throw new Exception(scene.LayoutNote);
        scene.DuplicateCommand.Execute(null);
        scene.DeleteLayerCommand.Execute(null);
        if (scene.Layers.Length != 2) throw new Exception(scene.Notice);
        await Capture("publish");
        scene.DeleteLayerCommand.Execute(null);

        vm.RecordAudio = true;
        scene.Audio = scene.Microphones[1];
        if (scene.HasAudio) throw new Exception("Muted input requested an audio track.");
        scene.Audio = scene.Microphones[0];
        if (!scene.HasAudio) throw new Exception("Selected input lost its audio track.");
        vm.RecordCommand.Execute(null);
        await Until(() => vm.IsRecording && vm.RecordStatus == "録画中");
        viewer.Muted = true;
        if (args.Contains("--loopback"))
        {
            ApplyPreset(0, "21935", "live/debug");
            row.ToggleCommand.Execute(null);
            vm.AddCommand.Execute(null);
            var second = vm.Outputs[1];
            second.Url = row.Url.Replace("127.0.0.1", "localhost") + "/";
            second.ToggleCommand.Execute(null);
            if (second.Active) throw new Exception("Duplicate destination started.");
            second.ResolutionIndex = 1;
            second.FpsIndex = 1;
            second.Url = row.Url + "2";
            second.ToggleCommand.Execute(null);
            vm.Page = 1;
            await Until(() => row.IsLive && second.IsLive);
            await vm.RequestStopAsync(count => count == 2 ? Task.FromResult(false) :
                throw new Exception("Wrong number of active outputs."));
            if (!row.IsLive || !second.IsLive) throw new Exception("Cancelled stop interrupted publishing.");
            viewer.ToggleCommand.Execute(null);
            await Until(() => viewer.VideoFrames > 0 && viewer.Frame is { Width: 1280, Height: 720 });
            Console.WriteLine(Diagnostic());
            await Capture("playback");
            await viewer.StopAsync();
            viewer.Url = second.Url;
            viewer.ToggleCommand.Execute(null);
            // Some Media Foundation decoders expose the full coded macroblock height.
            await Until(() => viewer.VideoFrames > 0 && viewer.Frame is { Width: 640, Height: 360 or 368 });
            Console.WriteLine(Diagnostic());
            await row.StopAsync();
            if (!viewer.IsActive || !second.Active || !vm.IsRecording)
                throw new Exception("Stopping one session ended another.");
            await viewer.StopAsync();
            await second.StopAsync();
        }
        else
        {
            viewer.Mode = 1;
            viewer.ListenPort = "21936";
            viewer.ToggleCommand.Execute(null);
            await Until(() => viewer.Status.StartsWith("RTMP 受信待ち", StringComparison.Ordinal));
            row.Url = "rtmp://127.0.0.1:21936/live/test";
            row.ToggleCommand.Execute(null);
            vm.Page = 1;
            await Until(() => row.IsLive && viewer.Frame is { Width: 1280, Height: 720 });
            if (!row.Matches("rtmp://localhost:21936/live/test/") || row.Matches(row.Url + "2"))
                throw new Exception("RTMP stream matching disagrees with the publisher.");
            Console.WriteLine(Diagnostic());
            await Capture("playback");
            CheckPreview(window.GetVisualDescendants().OfType<PlaybackView>().Single(), "Video", "FloatPreview");
            // Reuse the listener immediately, without waiting for the UI to observe disconnection.
            await row.StopAsync();
            row.ResolutionIndex = 1;
            row.ToggleCommand.Execute(null);
            await Until(() => row.IsLive && viewer.Frame is { Width: 640, Height: 360 or 368 });
            await vm.RequestStopAsync(count => Task.FromResult(count == 1));
            await Until(() => !viewer.HasMedia && viewer.IsActive);
            if (viewer.Transport != "" || viewer.AudioState != "") throw new Exception("Stale listener statistics.");
            if (!vm.IsRecording || row.Active) throw new Exception("Stop all affected the wrong sessions.");
            await viewer.StopAsync();
        }
        await Task.Delay(1500);
        vm.RecordCommand.Execute(null);
        await Until(() => !vm.IsRecording && vm.CanExport);
        await CheckRecordingCopy(vm, folder);
        string? previous = vm.LastRecording;
        var existing = Directory.GetFiles(folder, $"Haishin-*.{StudioViewModel.Extension}").ToHashSet();
        vm.RecordCommand.Execute(null);
        vm.RecordCommand.Execute(null);
        await Until(() => !vm.IsRecording && vm.CanExport);
        if (vm.LastRecording == null || !File.Exists(vm.LastRecording) ||
            (vm.RecordStatus == "保存済み") != (previous != vm.LastRecording))
            throw new Exception("Short recording status disagrees with recording finalization.");
        if (vm.RecordStatus == "未保存" && Directory.GetFiles(folder, $"Haishin-*.{StudioViewModel.Extension}").Any(file => !existing.Contains(file)))
            throw new Exception("Stopping during startup left a recording behind.");
        vm.Page = 0;
        if (vm.Outputs.Count == 1) vm.AddCommand.Execute(null);
        window.FindControl<Grid>("Studio")!.ColumnDefinitions[0].Width = new GridLength(340);
        window.Width = window.MinWidth;
        window.Height = window.MinHeight;
        var outputs = window.FindControl<ScrollViewer>("OutputList")!;
        window.UpdateLayout();
        outputs.ScrollToEnd();
        await Capture("compact");
        var buttons = window.GetVisualDescendants().OfType<Button>()
            .Where(b => b.IsVisible && (b.Command == row.ToggleCommand || b.Command == row.RemoveCommand)).ToArray();
        if (buttons.Length != 2 || buttons.Any(b => b.Bounds.Width <= 0 ||
            b.TranslatePoint(default, window) is not { } point || point.X + b.Bounds.Width > window.Bounds.Width + 1))
            throw new Exception("Publish or remove action missing or clipped at minimum width.");
        var last = vm.Outputs[^1];
        var lastActions = outputs.GetVisualDescendants().OfType<Button>()
            .Where(b => b.IsVisible && (b.Command == last.ToggleCommand || b.Command == last.RemoveCommand)).ToArray();
        if (lastActions.Length != 2 || lastActions.Any(b => b.Bounds.Height <= 0 ||
            b.TranslatePoint(default, outputs) is not { } point || point.Y < -1 ||
            point.Y + b.Bounds.Height > outputs.Viewport.Height + 1))
            throw new Exception("Last destination actions clipped after scrolling at minimum height.");
        last.RemoveCommand.Execute(null);
        if (vm.Outputs.Count != 1 || row.CanRemove) throw new Exception("Incorrect output removal state.");
        vm.PreviewCommand.Execute(null);
        await Until(() => vm.Frame == null && vm.CanToggle);
        vm.Page = 2;
        settings.Resolution = 0;
        settings.Theme = 1;
        await Capture("light");
        settings.Theme = 0;
        for (int page = 3; page < 6; page++)
        {
            vm.Page = page;
            if (page == 4)
            {
                // Reopen before the first check yields back to the UI thread.
                var previousRows = settings.VideoCodecRows;
                vm.Page = 2;
                settings.VideoRate = 800;
                vm.Page = 4;
                await Until(() => !settings.Checking);
                settings.VideoRate = 1800;
                if (settings.VideoCodecRows == previousRows) throw new Exception("Codec results did not refresh.");
                var decoded = row.AudioCodecs[row.AudioCodecIndex];
                if (settings.ProbeStatus != "" ||
                    !settings.AudioCodecRows.Any(x => x.Name == decoded && x.Decoder == "利用可能"))
                    throw new Exception("Codec probe disagrees with successful playback of " + decoded + ". " + settings.ProbeStatus);
                CheckCodecTables(window, settings);
            }
            await Capture("page" + page);
        }
        vm.Page = 0;
        if (!vm.Running) vm.PreviewCommand.Execute(null);
        await Until(() => vm.Frame is { Width: 640, Height: 360 });

        if (args.Contains("--native"))
        {
            vm.Page = 1;
            viewer.Url = "srt://127.0.0.1:21892?mode=listener";
            viewer.ToggleCommand.Execute(null);
            await Until(() => viewer.BoundPort == 21892);
            if (!viewer.IsActive || viewer.HasMedia || vm.Status.Contains("ON")) throw new Exception("Incorrect idle SRT state. " + Diagnostic());
            await viewer.StopAsync();
            if (viewer.BoundPort != 0 || viewer.IsActive) throw new Exception("SRT listener did not stop. " + Diagnostic());
            foreach (var (protocol, port, path) in new[] { (2, "21889", "live/rtc"), (1, "21890", "live/test") })
            {
                vm.Page = 0;
                ApplyPreset(protocol, port, path);
                row.AudioCodecIndex = protocol == 2 ? 0 : CodecChoices.DefaultAudioIndex;
                row.ToggleCommand.Execute(null);
                await Until(() => row.IsLive);
                await Task.Delay(2800);
                vm.Page = 1;
                var probe = protocol == 2 ? new WhepDecoderProbe() : null;
                if (probe != null)
                {
                    viewer.VideoCodecs = new VideoCodecRegistry();
                    viewer.VideoCodecs.Register(probe);
                }
                try
                {
                    viewer.ToggleCommand.Execute(null);
                    await Until(() => viewer.VideoFrames > 0 && viewer.Peak > 0 &&
                        viewer.Frame is { Width: 640, Height: 360 or 368 });
                    if (probe != null)
                    {
                        if (!probe.Decoded) throw new Exception("WHEP bypassed the session's H.264 decoder.");
                        Console.WriteLine("PASS: WHEP decoded H.264 through the per-session registry.");
                    }
                    Console.WriteLine(Diagnostic());
                }
                finally
                {
                    viewer.VideoCodecs = null;
                    await viewer.StopAsync();
                    await row.StopAsync();
                }
            }
        }
        // The window owner tests finalization by closing with this recording still active.
        vm.Page = 0;
        vm.RecordAudio = false;
        vm.RecordCommand.Execute(null);
        await Until(() => vm.IsRecording && vm.RecordStatus == "映像のみ");
        await Task.Delay(1500);
        if (!vm.IsRecording) throw new Exception(Diagnostic());
    }

    // Observe real frames, not just a codec availability probe or factory lookup.
    private sealed class WhepDecoderProbe : IVideoDecoderFactory
    {
        public string Identifier => "sample-whep-h264";
        public IReadOnlyCollection<VideoStreamCodec> Codecs => [VideoStreamCodec.H264AnnexB];
        public bool IsAvailable(VideoStreamCodec codec) => codec == VideoStreamCodec.H264AnnexB;
        public volatile bool Decoded;
        public IVideoDecoder Create(VideoStreamCodec codec, VideoDecoderOutput output) =>
            VideoCodec.CreateDecoder(codec, (frame, pts, duration) =>
            {
                Decoded = true;
                output(frame, pts, duration);
            });
    }

    private static void CheckAudioTiming()
    {
        const long seconds = 54 * 3600;
        long sampleIndex = ProgramMixer.Rescale(seconds * 1_000_000_000, 1_000_000_000, 48000);
        if (sampleIndex != seconds * 48000 ||
            ProgramMixer.Rescale(sampleIndex, 48000, TimeSpan.TicksPerSecond) != TimeSpan.FromHours(54).Ticks)
            throw new Exception("Long-running preview lost its audio clock.");

        var reads = new List<long>();
        var played = new List<long>();
        long Advance(long tick, long due) => PlaybackReceiver.PullAudio(tick, due, (sample, count) =>
        {
            reads.Add(sample);
            return new HaishinKit.Mixer.Screens.ScreenAudioFrame(new short[count * 2], 2);
        }, (sample, _) => played.Add(sample), CancellationToken.None);

        long current = Advance(Advance(0, 1), 3);
        if (!played.SequenceEqual([0L, 960L, 1920L])) throw new Exception("Timer jitter dropped audio.");
        played.Clear();
        Advance(current, 12);
        if (!reads.SequenceEqual(Enumerable.Range(0, 12).Select(i => i * 960L)) || !played.SequenceEqual(reads.TakeLast(5)))
            throw new Exception("Stalled playback lost decoder continuity or queued stale audio.");
    }

    private static async Task CheckRecordingCopy(StudioViewModel vm, string folder)
    {
        string source = vm.LastRecording ?? throw new Exception(vm.Notice);
        if (new FileInfo(source).Length < 1000) throw new Exception("Empty recording.");
        string copy = Directory.CreateDirectory(Path.Combine(folder, "copy")).FullName;
        string destination = Path.Combine(copy, "saved" + Path.GetExtension(source));
        File.WriteAllText(destination, "original");
#if WINDOWS
        using (File.OpenRead(destination)) await vm.ExportAsync(destination);
        if (File.ReadAllText(destination) != "original" || Directory.GetFiles(copy).Length != 1)
            throw new Exception("Failed export left a partial copy or changed the destination.");
#endif
        await vm.ExportAsync(destination);
        if (!File.ReadAllBytes(source).SequenceEqual(File.ReadAllBytes(destination)))
            throw new Exception("Exported data differs from the recording.");
    }

    private static void CheckSceneRoundTrip(string output)
    {
        var path = Path.Combine(output, "overlay.png");
        using (var overlay = new RenderTargetBitmap(new PixelSize(2048, 1024)))
        {
            using (var drawing = overlay.CreateDrawingContext())
                drawing.FillRectangle(Brushes.White, new Rect(0, 0, 2048, 1024));
            overlay.Save(path, PngBitmapEncoderOptions.Default);
        }
        var scene = SceneLayout.New("重複画像");
        var image = SceneLayer.Create("image", scene.Root.Size, path);
#if WINDOWS
        var playback = new PlaybackReceiver();
        playback.OnVideo(image.Raster!);
        var first = playback.Latest!;
        playback.OnVideo(image.Raster!);
        if (first.Pixels.Equals(image.Raster!.Pixels) || !ReferenceEquals(first, playback.Latest))
            throw new Exception("Repeated frames should reuse the first private copy.");
#endif
        var copies = Enumerable.Range(0, 9).Select(_ =>
            image with { Node = image.Node with { Id = Guid.NewGuid().ToString() } }).ToArray();
        string archive = Path.Combine(output, "shared.scene");
        File.WriteAllBytes(archive, (scene with { Layers = copies }).Export());
        var loaded = SceneLayout.Read(archive);
        if (loaded.Layers.Length != copies.Length ||
            loaded.Layers.Any(l => !ReferenceEquals(l.Raster, loaded.Layers[0].Raster)))
            throw new Exception("Duplicate layers must share decoded images.");
        foreach (byte opacity in new byte[] { 0, 128 })
        {
            var shapeFields = new Dictionary<string, string>(image.Node.Elements)
            {
                ["preservesAspectRatio"] = "false",
                ["haishinstudio.desktop.fill"] = "#FFFFFFFF",
                ["haishinstudio.desktop.opacity"] = opacity.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["opacity"] = "255"
            };
            var shape = image with { Node = image.Node with { Elements = shapeFields, CornerRadius = 32 } };
            File.WriteAllBytes(archive, (scene with { Layers = [shape] }).Export());
            var layer = SceneLayout.Read(archive).Render(image.Raster!, null, 1280, 720).Single();
            if (layer.Opacity != opacity || layer.CornerRadius != 32)
                throw new Exception("Imported Studio shape lost opacity or corner radius.");
        }
        var distinct = copies.Select((layer, index) => layer with
        {
            Node = layer.Node with { Elements = new Dictionary<string, string> { ["source"] = $"media/{index}.png" } }
        }).ToArray();
        (scene with { Layers = distinct[..8] }).CollectResources();
        try
        {
            (scene with { Layers = distinct }).CollectResources();
            throw new Exception("An edit exceeded the shared raster limit.");
        }
        catch (InvalidDataException) { }
        var caption = SceneLayer.Create("text", scene.Root.Size);
        var portrait = (scene with { Layers = [caption] }).Render(image.Raster!, null, 720, 1280).Single();
        if (portrait.DrawWidth != 360 || portrait.DrawHeight != 44)
            throw new Exception("Portrait output stretched the caption.");
        var camera = SceneLayer.Create("video", scene.Root.Size);
        string cameraPath = Path.Combine(output, "camera.scene");
        File.WriteAllBytes(cameraPath, (scene with { Layers = [camera] }).Export());
        if (SceneLayout.Read(cameraPath).Render(image.Raster!, image.Raster, 1280, 720).Single().Opacity != 255)
            throw new Exception("Camera without opacity must remain opaque.");
        foreach (byte opacity in new byte[] { 0, 128 })
        {
            var video = new VideoScreenObject(0) { CornerRadius = 16, Opacity = opacity };
            File.WriteAllBytes(cameraPath, (scene with { Layers = [camera with { Node = video.Capture() }] }).Export());
            var layer = SceneLayout.Read(cameraPath).Render(image.Raster!, image.Raster, 640, 360).Single();
            if (layer.Opacity != opacity || layer.CornerRadius != 8)
                throw new Exception("Imported camera lost opacity or scaled corner radius.");
        }
        var fields = new Dictionary<string, string>(camera.Node.Elements) { ["videoGravity"] = "resizeAspectFill" };
        var stretched = new VideoScreenObject(0) { Placement = new(0, 0, 128, 128, false), CornerRadius = 64 };
        foreach (var node in new[] { camera.Node with { Elements = fields }, stretched.Capture() })
        {
            File.WriteAllBytes(cameraPath, (scene with { Layers = [camera with { Node = node }] }).Export());
            try
            {
                SceneLayout.Read(cameraPath);
                throw new Exception("Unsupported camera cropping or stretching was silently changed.");
            }
            catch (NotSupportedException) { }
        }
    }
}
