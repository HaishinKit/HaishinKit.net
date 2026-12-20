using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using HaishinKit.Mixer.Screens.Scene;

namespace RtmpMonitor;

internal sealed partial class SceneViewModel
{
    internal ScreenObjectSnapshot? PreviewNode => dragPreview?.Layers[Index].Node ?? SelectedLayer?.Node;

    internal void PreviewDrag(int dx, int dy, bool resizing)
    {
        if (SelectedLayer is not { } layer || Index < 0) return;
        var node = layer.Node;
        var size = node.Size;
        if (resizing)
        {
            int width = Math.Clamp(size.Width + dx, 1, 8192);
            int height = Math.Clamp(size.Height + dy, 1, 8192);
            if (node.Type == "text" && (long)width * height > 8_388_608) return;
            node = node with { Size = new(width, height) };
        }
        else
        {
            int x = Math.Clamp(node.LayoutMargin.Left + dx, 1 - size.Width, scene.Root.Size.Width - 1);
            int y = Math.Clamp(node.LayoutMargin.Top + dy, 1 - size.Height, scene.Root.Size.Height - 1);
            node = node with { LayoutMargin = new(y, x, 0, 0) };
        }
        var layers = scene.Layers.ToArray();
        layers[Index] = layer with { Node = node };
        dragPreview = scene with { Layers = layers };
        SetBounds(node);
    }

    internal void EndDrag(bool commit)
    {
        if (dragPreview == null) return;
        dragPreview = null;
        if (commit) Apply();
        else if (SelectedLayer != null) SetBounds(SelectedLayer.Node);
    }
}

public sealed partial class SceneView
{
    // Selection handles are never part of the rendered or recorded scene.
    public void AttachPreview(Image image, Canvas overlay)
    {
        var outline = new Border
        {
            BorderBrush = Brushes.DeepSkyBlue, BorderThickness = new(1.5), IsHitTestVisible = false,
            IsVisible = false,
            Child = new Border { Width = 11, Height = 11, Background = Brushes.DeepSkyBlue,
                BorderBrush = Brushes.White, BorderThickness = new(1),
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom }
        };
        overlay.Children.Add(outline);
        overlay.ClipToBounds = true;
        overlay.Background = Brushes.Transparent;
        SceneViewModel? model = null;
        SceneLayer? active = null;
        IPointer? pointer = null;
        Point start = default;
        Rect viewport = default, selection = default;
        bool resizing = false;
        var resizeCursor = new Cursor(StandardCursorType.BottomRightCorner);
        var moveCursor = new Cursor(StandardCursorType.SizeAll);

        bool OnHandle(Point point) => selection.Width > 0 && selection.Contains(point) &&
            point.X >= selection.Right - 16 && point.Y >= selection.Bottom - 16;

        Rect VideoArea()
        {
            if (!IsEffectivelyEnabled || !image.IsEffectivelyVisible || !overlay.IsEffectivelyVisible ||
                !overlay.IsEffectivelyEnabled || image.Source?.Size is not { Width: > 0, Height: > 0 } source)
                return default;
            double scale = Math.Min(overlay.Bounds.Width / source.Width, overlay.Bounds.Height / source.Height);
            if (scale <= 0) return default;
            double w = source.Width * scale, h = source.Height * scale;
            return new((overlay.Bounds.Width - w) / 2, (overlay.Bounds.Height - h) / 2, w, h);
        }

        Rect Box(ScreenObjectSnapshot node)
        {
            if (viewport.Width <= 0 || model == null || !node.IsVisible || node.Type == "video" && !model.HasCameraFrame)
                return default;
            var size = model.SelectedScene.Layout.Root.Size;
            double sx = viewport.Width / size.Width, sy = viewport.Height / size.Height;
            return new(viewport.Left + node.LayoutMargin.Left * sx, viewport.Top + node.LayoutMargin.Top * sy,
                node.Size.Width * sx, node.Size.Height * sy);
        }

        void Refresh()
        {
            var area = VideoArea();
            if (active != null && (area != viewport || !ReferenceEquals(model?.SelectedLayer, active))) Finish(false);
            bool changed = viewport != area;
            viewport = area;
            var box = model?.PreviewNode is { } node ? Box(node) : default;
            if (!changed && box == selection) return;
            selection = box;
            outline.IsVisible = box.Width > 0;
            if (!outline.IsVisible) return;
            Canvas.SetLeft(outline, box.Left);
            Canvas.SetTop(outline, box.Top);
            outline.Width = box.Width;
            outline.Height = box.Height;
            outline.Clip = new RectangleGeometry(new Rect(viewport.Left - box.Left, viewport.Top - box.Top,
                viewport.Width, viewport.Height));
        }

        void Finish(bool commit)
        {
            var held = pointer;
            active = null;
            pointer = null;
            if (held?.Captured == overlay) held.Capture(null);
            model?.EndDrag(commit);
        }

        void OnSelectionChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(SceneViewModel.SelectedLayer)) Refresh();
        }

        void Bind()
        {
            Finish(false);
            if (model != null) model.PropertyChanged -= OnSelectionChanged;
            model = DataContext as SceneViewModel;
            if (model != null) model.PropertyChanged += OnSelectionChanged;
            Refresh();
        }

        overlay.PointerPressed += (_, e) =>
        {
            if (model == null || pointer != null || !e.GetCurrentPoint(overlay).Properties.IsLeftButtonPressed) return;
            Refresh();
            start = e.GetPosition(overlay);
            if (viewport.Width <= 0 || !viewport.Contains(start)) return;
            resizing = OnHandle(start);
            if (!resizing)
            {
                var hit = model.Layers.FirstOrDefault(layer => Box(layer.Node) is { Width: > 0 } box && box.Contains(start));
                if (hit == null) return;
                model.SelectedLayer = hit;
            }
            active = model.SelectedLayer;
            pointer = e.Pointer;
            pointer.Capture(overlay);
            e.Handled = true;
        };
        overlay.PointerMoved += (_, e) =>
        {
            if (model == null) return;
            Refresh();
            var point = e.GetPosition(overlay);
            if (active == null)
            {
                overlay.Cursor = selection.Width > 0 && viewport.Contains(point) && selection.Contains(point)
                    ? OnHandle(point) ? resizeCursor : moveCursor : null;
                return;
            }
            if (pointer != e.Pointer) return;
            var delta = point - start;
            var size = model.SelectedScene.Layout.Root.Size;
            model.PreviewDrag((int)Math.Round(delta.X * size.Width / viewport.Width),
                (int)Math.Round(delta.Y * size.Height / viewport.Height), resizing);
            Refresh();
        };
        overlay.PointerReleased += (_, e) => { if (pointer == e.Pointer) { Finish(true); Refresh(); } };
        overlay.PointerCaptureLost += (_, _) => { if (pointer != null) { Finish(false); Refresh(); } };
        image.LayoutUpdated += (_, _) => Refresh();
        DataContextChanged += (_, _) => Bind();
        Bind();
    }
}
