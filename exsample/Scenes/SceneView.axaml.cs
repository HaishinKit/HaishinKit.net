using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;

namespace RtmpMonitor;

public sealed partial class SceneView : UserControl
{
    private static readonly FilePickerFileType SceneFiles = new("HaishinKit シーン") { Patterns = ["*.scene", "*.json"] };
    private static readonly FilePickerFileType Images = new("画像") { Patterns = ["*.png", "*.jpg", "*.jpeg", "*.bmp"] };

    public SceneView()
    {
        InitializeComponent();
        Loaded += async (_, _) =>
        {
            if (DataContext is SceneViewModel model) await model.RefreshDevicesAsync();
        };
    }

    private async void DeleteScene(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner || DataContext is not SceneViewModel model) return;
        if (model.Scenes.Count == 1) { model.DeleteScene(); return; }
        if (await Confirmation.ShowAsync(owner, "シーンの削除", "選択中のシーンを削除しますか？", "削除"))
            model.DeleteScene();
    }

    private async Task<string?> PickFile(FilePickerFileType type)
    {
        if (TopLevel.GetTopLevel(this) is not { } top || DataContext is not SceneViewModel model) return null;
        try
        {
            var files = await top.StorageProvider.OpenFilePickerAsync(new() { FileTypeFilter = [type] });
            using var file = files.FirstOrDefault();
            if (file == null) return null;
            if (file.TryGetLocalPath() is { } path) return path;
        }
        catch (Exception) { }
        model.Notice = "ローカルファイルを選択してください。";
        return null;
    }

    private async void OpenScene(object? sender, RoutedEventArgs e)
    {
        if (DataContext is SceneViewModel model && await PickFile(SceneFiles) is { } path)
            model.OpenScene(path);
    }

    private async void SaveScene(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is not { } top || DataContext is not SceneViewModel model) return;
        try
        {
            using var file = await top.StorageProvider.SaveFilePickerAsync(new()
            {
                SuggestedFileName = "HaishinKit.scene", DefaultExtension = "scene", ShowOverwritePrompt = true,
                FileTypeChoices = [new FilePickerFileType("HaishinKit シーン") { Patterns = ["*.scene"] }]
            });
            if (file == null) return;
            if (file.TryGetLocalPath() is { } path) model.SaveScene(path);
            else model.Notice = "ローカルの保存先を選択してください。";
        }
        catch (Exception) { model.Notice = "保存先を開けません。"; }
    }

    private async void AddLayer(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not SceneViewModel model || Kind.SelectedItem is not ComboBoxItem { Tag: string type }) return;
        if (type != "image") model.AddLayer(type);
        else if (await PickFile(Images) is { } path) model.AddLayer(type, path);
    }
}
