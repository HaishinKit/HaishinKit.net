namespace RtmpMonitor;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Platform;
using Avalonia.Styling;

class App : Application
{
    [STAThread]
    public static int Main(string[] args)
    {
        HaishinKit.Codecs.SoftwareCodecs.RegisterAll();
        HaishinKit.Streaming.StreamingProtocols.RegisterAll();
        int result = AppBuilder.Configure<App>()
            .UsePlatformDetect().With(new X11PlatformOptions { RenderingMode = [X11RenderingMode.Software] })
            .StartWithClassicDesktopLifetime(args);
        if (args.Any(arg => arg is "--interop-publish" or "--interop-receive")) return InteropSmoke.Passed ? 0 : 1;
        if (SampleArguments.Smoke(args) || args.Contains("--studio-smoke")) return StudioWindow.SmokePassed ? 0 : 1;
        return result;
    }

    public override void Initialize()
    {
        Name = "HaishinKit";
        Styles.Add(new StyleInclude(new Uri("avares://HaishinKit.Desktop/"))
        {
            Source = new Uri("avares://HaishinKit.Desktop/SampleStyles.axaml")
        });
        Styles.Add(new Material.Icons.Avalonia.MaterialIconStyles(null));
        using var stream = AssetLoader.Open(new Uri("avares://HaishinKit.Desktop/Assets/HaishinKit.png"));
        Styles.Add(new Style(x => x.OfType<Window>())
        {
            Setters = { new Setter(Window.IconProperty, new WindowIcon(stream)) }
        });
        RequestedThemeVariant = ThemeVariant.Dark;
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            string[] args = desktop.Args ?? [];
            desktop.MainWindow = new StudioWindow(args);
        }
        base.OnFrameworkInitializationCompleted();
    }
}
