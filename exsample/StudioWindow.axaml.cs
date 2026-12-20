using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using HaishinKit.Mixer.Screens;

namespace RtmpMonitor;

internal sealed partial class StudioWindow : Window
{
    readonly FramePresenter presenter = new();
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    readonly StudioViewModel model;
    readonly string folder;
    ScreenFrame? last;
    Window? floating;
    Image? mirror;
    bool closing, closed;
    public static bool SmokePassed { get; private set; }
    public StudioWindow() : this([]) { }

    public StudioWindow(string[] args)
    {
        bool localSmoke = SampleArguments.Smoke(args);
        bool smoke = localSmoke || args.Contains("--studio-smoke");
        bool interop = args.Any(arg => arg is "--interop-publish" or "--interop-receive");
        folder = smoke || interop ? Directory.CreateTempSubdirectory("HaishinKit-studio-").FullName :
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HaishinKit", "Recordings");
        InitializeComponent();
        DataContext = model = new StudioViewModel(folder, count => Confirmation.ShowAsync(this,
            "すべての配信を停止", $"配信 {count} 件を停止します。録画と視聴は継続します。", "停止"));
        SampleArguments.ApplyCodecs(args, model.Outputs[0]);
        model.Viewer.Nvdec = SampleArguments.Nvdec(args);
        if (SampleArguments.LocalMonitor(args)) model.Viewer.Mode = 1;
        if (localSmoke)
        {
            model.Settings.Resolution = 0;
            model.Settings.VideoRate = 800;
            model.Outputs[0].SimulateAudioGap = true;
        }
        else if (SampleArguments.LocalMonitor(args)) model.Page = 1;
        Editor.AttachPreview(ProgramVideo, Overlay);
        Studio.SizeChanged += (_, _) =>
        {
            var columns = Studio.ColumnDefinitions;
            columns[0].MaxWidth = Math.Clamp(Studio.Bounds.Width - columns[1].Width.Value - columns[2].MinWidth, 268, 340);
        };
        model.Settings.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SettingsViewModel.Theme))
                Application.Current!.RequestedThemeVariant = model.Settings.Theme switch
                {
                    1 => ThemeVariant.Light, 2 => ThemeVariant.Default, _ => ThemeVariant.Dark
                };
        };
        model.Outputs.CollectionChanged += (_, e) =>
        {
            if (e.NewItems != null) Dispatcher.UIThread.Post(OutputList.ScrollToEnd, DispatcherPriority.Background);
        };
        timer.Tick += (_, _) => RenderPreview();
        Closing += CloseStudio;
        Opened += async (_, _) =>
        {
            model.EnsurePreview();
            timer.Start();
            if (interop)
            {
                IsHitTestVisible = false;
                try { await InteropSmoke.RunAsync(model, args); }
                catch (Exception error) { Console.Error.WriteLine(error); }
                finally { if (!closing) Close(); }
                return;
            }
            if (!smoke) return;
            Console.WriteLine(folder);
            IsHitTestVisible = false;
            try
            {
                if (localSmoke)
                {
                    await StudioSmoke.CheckLocalRtmpAsync(this, model, folder);
                    localTestPassed = true;
                }
                else
                {
                    await StudioSmoke.RunAsync(this, model, args, folder);
                    beforeClosing = model.LastRecording;
                }
            }
            catch (Exception error) { Console.Error.WriteLine(error); }
            finally { if (!closing) Close(); }
        };
    }

    bool localTestPassed;
    string? beforeClosing;

    async void CloseStudio(object? sender, WindowClosingEventArgs e)
    {
        if (closed) return;
        e.Cancel = true;
        if (closing) return;
        closing = true;
        timer.Stop();
        IsEnabled = false;
        floating?.Close();
        await Task.Yield();
        try
        {
            await model.CloseAsync();
            if (localTestPassed) SmokePassed = true;
            if (beforeClosing != null)
            {
                if (model.LastRecording == beforeClosing || new FileInfo(model.LastRecording!).Length < 1000)
                    throw new IOException("Closing did not finalize the last recording. " + model.Notice);
                SmokePassed = true;
                Console.WriteLine("PASS: desktop studio");
            }
        }
        catch (Exception error) { Console.Error.WriteLine(error); }
        finally
        {
            presenter.Dispose();
            closed = true;
            Close();
        }
    }

    void RenderPreview()
    {
        model.Refresh();
        if (!model.Running) floating?.Close();
        if (!model.OnAir && mirror == null) return;
        var frame = model.Frame;
        if (ReferenceEquals(frame, last)) return;
        last = frame;
        ProgramVideo.Source = frame == null ? null : presenter.Render(frame);
        ProgramVideo.InvalidateVisual();
        if (mirror == null) return;
        mirror.Source = ProgramVideo.Source;
        mirror.InvalidateVisual();
    }

    void FloatProgram(object? sender, RoutedEventArgs e)
    {
        if (floating != null) { floating.Close(); return; }
        mirror = new Image { Source = ProgramVideo.Source, Stretch = Stretch.Uniform };
        floating = new Window
        {
            Title = "HaishinKit  ·  配信", Topmost = true, Background = Brushes.Black,
            Width = 480, Height = 300, MinWidth = 200, MinHeight = 150, Content = mirror
        };
        floating.Closed += (_, _) => { floating = null; mirror = null; };
        floating.Show(this);
    }

    async void SaveCopy(object? sender, RoutedEventArgs e)
    {
        if (model.LastRecording is not { } file) return;
        try
        {
            var ext = StudioViewModel.Extension;
            using var result = await StorageProvider.SaveFilePickerAsync(new()
            {
                SuggestedFileName = Path.GetFileName(file), DefaultExtension = ext, ShowOverwritePrompt = true,
                FileTypeChoices = [new(ext.ToUpperInvariant()) { Patterns = ["*." + ext] }]
            });
            if (result?.TryGetLocalPath() is string path) await model.ExportAsync(path);
        }
        catch (Exception error) { model.Report("保存先の選択失敗  " + error.GetType().Name); }
    }
}
