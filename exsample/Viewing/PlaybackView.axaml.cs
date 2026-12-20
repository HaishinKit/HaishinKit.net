using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;

namespace RtmpMonitor;

internal sealed partial class PlaybackView : UserControl
{
    private readonly FramePresenter presenter = new();
    internal bool HasSignal => presenter.HasSignal;
    private PlaybackViewModel? model;
    private Window? floating;
    private Image? mirror;

    public PlaybackView()
    {
        InitializeComponent();
        AttachedToVisualTree += (_, _) => Observe(DataContext as PlaybackViewModel);
        DetachedFromVisualTree += (_, _) => Observe(null);
        DataContextChanged += (_, _) =>
        {
            if (TopLevel.GetTopLevel(this) != null) Observe(DataContext as PlaybackViewModel);
        };
    }

    private void Observe(PlaybackViewModel? next)
    {
        if (ReferenceEquals(model, next)) return;
        if (model != null) model.PropertyChanged -= OnChanged;
        model = next;
        if (model != null)
        {
            model.PropertyChanged += OnChanged;
            _ = model.RefreshSpeakersAsync();
        }
        RenderFrame();
    }

    private void OnChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(PlaybackViewModel.Frame)) RenderFrame();
    }

    private void RenderFrame()
    {
        if (model?.Frame is not { } frame)
        {
            floating?.Close();
            Video.Source = null;
            presenter.Dispose();
            return;
        }
        Video.Source = presenter.Render(frame);
        Video.InvalidateVisual();
        if (mirror == null) return;
        mirror.Source = Video.Source;
        mirror.InvalidateVisual();
    }

    private void EndpointKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || model is not { IsActive: false }) return;
        e.Handled = true;
        model.ToggleCommand.Execute(null);
    }

    private void ToggleFloating(object? sender, RoutedEventArgs e)
    {
        if (floating != null) { floating.Close(); return; }
        if (TopLevel.GetTopLevel(this) is not Window owner || Video.Source == null) return;
        mirror = new Image { Source = Video.Source, Stretch = Stretch.Uniform };
        floating = new Window
        {
            Title = "HaishinKit  ·  視聴", Content = mirror, Background = Brushes.Black,
            Width = 480, Height = 300, MinWidth = 200, MinHeight = 150, ShowInTaskbar = false, Topmost = true
        };
        floating.Closed += (_, _) =>
        {
            floating = null;
            mirror = null;
            FloatPreview.Content = "別ウィンドウ";
        };
        FloatPreview.Content = "別ウィンドウを閉じる";
        floating.Show(owner);
    }
}
