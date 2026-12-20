using System.Collections.ObjectModel;
using System.Windows.Input;
using HaishinKit.Mixer.Video;
using HaishinKit.Mixer.Screens;
using HaishinKit.Mixer.Screens.Scene;

namespace RtmpMonitor;

// Keep the selected entry stable while replacing its immutable render snapshot.
internal sealed class SceneEntry(SceneLayout layout)
{
    public SceneLayout Layout { get; set; } = layout;
    public override string ToString() => Layout.ToString();
}

internal sealed partial class SceneViewModel : ObservableObject
{
    private volatile SceneLayout scene = SceneLayout.New("シーン 1");
    private volatile SceneLayout? dragPreview;
    private int nextName = 2;
    private SceneEntry selectedScene;
    private SceneLayer? selectedLayer;

    public ObservableCollection<SceneEntry> Scenes { get; } = [];
    public SceneEntry SelectedScene
    {
        get => selectedScene;
        set
        {
            if (value == null || value == selectedScene) return;
            selectedScene = value;
            scene = value.Layout;
            ShowLayers(scene.Layers.Length - 1);
            Raise(nameof(SelectedScene));
        }
    }

    public SceneLayer[] Layers { get; private set; } = [];
    public SceneLayer? SelectedLayer
    {
        get => selectedLayer;
        set
        {
            if (value == null || ReferenceEquals(value, selectedLayer)) return;
            SelectLayer(value);
        }
    }

    public string Notice { get; set => Set(ref field, value); } = "";
    public string LayoutNote { get; private set => Set(ref field, value); } = "";
    public string Caption { get; set => Set(ref field, value); } = "";
    public string LeftValue { get; set => Set(ref field, value); } = "";
    public string TopValue { get; set => Set(ref field, value); } = "";
    public string LayerWidth { get; set => Set(ref field, value); } = "";
    public string LayerHeight { get; set => Set(ref field, value); } = "";
    public bool IsText => SelectedLayer?.Node.Type == "text";
    public bool HasLayer => SelectedLayer != null;
    private int Index => SelectedLayer == null ? -1 : Array.IndexOf(scene.Layers, SelectedLayer);
    public bool CanMoveFront => Index >= 0 && Index < scene.Layers.Length - 1;
    public bool CanMoveBack => Index > 0;
    public bool LayerVisible
    {
        get => SelectedLayer?.Node.IsVisible == true;
        set
        {
            if (SelectedLayer is not { } layer || value == LayerVisible) return;
            Replace(layer with { Node = layer.Node with { IsVisible = value } });
        }
    }

    public ICommand NewSceneCommand { get; }
    public ICommand DuplicateCommand { get; }
    public ICommand DeleteLayerCommand { get; }
    public ICommand FrontCommand { get; }
    public ICommand BackCommand { get; }
    public ICommand ApplyCommand { get; }
    public ICommand RefreshCommand { get; }

    public SceneViewModel()
    {
        selectedScene = new(scene);
        Scenes.Add(selectedScene);
        NewSceneCommand = new RelayCommand(() => AddScene(SceneLayout.New($"シーン {nextName++}")));
        DeleteLayerCommand = new RelayCommand(DeleteLayer);
        DuplicateCommand = new RelayCommand(DuplicateLayer);
        FrontCommand = new RelayCommand(() => Move(1));
        BackCommand = new RelayCommand(() => Move(-1));
        ApplyCommand = new RelayCommand(Apply);
        RefreshCommand = new RelayCommand(() => _ = RefreshDevicesAsync());
        ShowLayers(0);
    }

    public VideoLayer[] GetLayers(ScreenFrame testFrame, int width, int height) =>
        (dragPreview ?? scene).Render(testFrame, cameraInput.Frame, width, height);

    private void AddScene(SceneLayout layout)
    {
        var entry = new SceneEntry(layout);
        Scenes.Add(entry);
        SelectedScene = entry;
    }

    public void DeleteScene()
    {
        if (Scenes.Count == 1) { Notice = "最後のシーンは削除できません。"; return; }
        var removed = SelectedScene;
        int index = Scenes.IndexOf(removed);
        SelectedScene = Scenes[index + 1 < Scenes.Count ? index + 1 : index - 1];
        Scenes.Remove(removed);
        StopUnusedCamera();
    }

    public void OpenScene(string path)
    {
        try { AddScene(SceneLayout.Read(path)); }
        catch (NotSupportedException) { Notice = "未対応のレイヤー、配置、権利情報を含むシーンです。"; }
        catch (Exception) { Notice = "シーンの形式や画像サイズを確認してください。"; }
    }

    public void SaveScene(string path)
    {
        try
        {
            File.WriteAllBytes(path, scene.Export());
            Notice = "シーンを保存しました。";
        }
        catch (Exception) { Notice = "シーンを保存できません。保存先と画像容量を確認してください。"; }
    }

    private void ShowLayers(int index)
    {
        dragPreview = null;
        Notice = $"キャンバス  {scene.Root.Size.Width} × {scene.Root.Size.Height}";
        Layers = scene.Layers.Reverse().ToArray();
        Raise(nameof(Layers));
        SelectLayer(index >= 0 ? scene.Layers[index] : null);
    }

    private void SelectLayer(SceneLayer? layer)
    {
        dragPreview = null;
        selectedLayer = layer;
        Caption = layer?.Node.Elements.GetValueOrDefault("value", "") ?? "";
        if (layer != null) SetBounds(layer.Node);
        LayoutNote = layer == null ? "レイヤーを追加してください。" :
            layer.Node.Type == "video" && Camera is string ? "映像入力を選択してください。" : "";
        Raise(nameof(SelectedLayer));
        Raise(nameof(HasLayer));
        Raise(nameof(IsText));
        Raise(nameof(LayerVisible));
        Raise(nameof(CanMoveFront));
        Raise(nameof(CanMoveBack));
    }

    private void SetBounds(ScreenObjectSnapshot node)
    {
        LeftValue = node.LayoutMargin.Left.ToString();
        TopValue = node.LayoutMargin.Top.ToString();
        LayerWidth = node.Size.Width.ToString();
        LayerHeight = node.Size.Height.ToString();
    }

    private void Update(SceneLayer[] layers, int selected)
    {
        var candidate = scene with { Layers = layers };
        try { candidate.CollectResources(); }
        catch (InvalidDataException)
        {
            Notice = "変更できません。画像の容量またはテキストの描画サイズを減らしてください。";
            if (SelectedLayer != null) SetBounds(SelectedLayer.Node);
            return;
        }
        scene = SelectedScene.Layout = candidate;
        ShowLayers(selected);
    }

    public void AddLayer(string type, string? path = null)
    {
        try { Append(SceneLayer.Create(type, scene.Root.Size, path)); }
        catch (Exception) { Notice = "画像を開けません。形式とサイズを確認してください。"; }
    }

    private void Append(SceneLayer layer)
    {
        if (scene.Layers.Length >= 255) { Notice = "レイヤーは255個までです。"; return; }
        Update([.. scene.Layers, layer], scene.Layers.Length);
    }

    private void DuplicateLayer()
    {
        if (SelectedLayer is { } layer)
            Append(layer with { Node = layer.Node with { Id = Guid.NewGuid().ToString() } });
    }

    private void DeleteLayer()
    {
        int i = Index;
        if (i < 0) return;
        var layers = scene.Layers.Where((_, index) => index != i).ToArray();
        Update(layers, Math.Min(i, layers.Length - 1));
        StopUnusedCamera();
    }

    private void Move(int step)
    {
        int i = Index, j = i + step;
        if (i < 0 || j < 0 || j >= scene.Layers.Length) return;
        var layers = scene.Layers.ToArray();
        (layers[i], layers[j]) = (layers[j], layers[i]);
        Update(layers, j);
    }

    private void Replace(SceneLayer layer)
    {
        int i = Index;
        if (i < 0) return;
        var layers = scene.Layers.ToArray();
        layers[i] = layer;
        Update(layers, i);
    }

    private void Apply()
    {
        if (SelectedLayer is not { } layer) return;
        if (!int.TryParse(LeftValue, out int x) || !int.TryParse(TopValue, out int y) ||
            !int.TryParse(LayerWidth, out int w) || !int.TryParse(LayerHeight, out int h) ||
            !SceneLayer.ValidBounds(x, y, w, h))
        {
            LayoutNote = "位置は −8192～8192、幅と高さは 1～8192 の整数で入力してください。";
            return;
        }
        var node = layer.Node with { LayoutMargin = new(y, x, 0, 0), Size = new(w, h) };
        if (node.Type != "text") { Replace(layer with { Node = node }); return; }
        var fields = new Dictionary<string, string>(node.Elements) { ["value"] = Caption };
        try { Replace(SceneLayer.Prepare(node with { Elements = fields }, null)); }
        catch (Exception) { LayoutNote = "テキストと描画サイズを確認してください。"; }
    }
}
