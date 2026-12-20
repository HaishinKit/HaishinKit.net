using System.Collections.ObjectModel;
using HaishinKit.Mixer.Devices;

namespace RtmpMonitor;

internal sealed partial class SceneViewModel
{
    private const string Off = "オフ", Muted = "ミュート", Tone = "テスト音（ステレオ）";
    private readonly SceneDevice cameraInput = new(), microphoneInput = new();
    private volatile bool testTone = true;
    private bool scanning;
    private object camera = Off, audio = Tone;

    public ObservableCollection<object> Cameras { get; } = [Off];
    public ObservableCollection<object> Microphones { get; } = [Tone, Muted];
    public string DeviceNotice { get; private set => Set(ref field, value); } = "";
    // Keep the requested track while the microphone changes. Read supplies silence until it is ready.
    public bool HasAudio => testTone || Audio is MediaDevice;
    public bool HasCameraFrame => cameraInput.Frame != null;

    public object Camera
    {
        get => camera;
        set
        {
            if (value == null || !Set(ref camera, value)) return;
            DeviceNotice = "";
            if (value is MediaDevice && !scene.Layers.Any(x => x.Node.Type == "video"))
            {
                AddLayer("video");
                if (!scene.Layers.Any(x => x.Node.Type == "video")) { Camera = Off; return; }
            }
            if (SelectedLayer?.Node.Type == "video")
                LayoutNote = value is MediaDevice ? "" : "映像入力を選択してください。";
            _ = cameraInput.SwitchAsync(value as MediaDevice, () =>
            {
                Camera = Off;
                DeviceNotice = "映像入力が停止しました。接続とアクセス許可を確認してください。";
            });
        }
    }

    public object Audio
    {
        get => audio;
        set
        {
            if (value == null || !Set(ref audio, value)) return;
            DeviceNotice = "";
            testTone = value is Tone;
            _ = microphoneInput.SwitchAsync(value as MediaDevice, () =>
            {
                Audio = Muted;
                DeviceNotice = "マイクが停止しました。接続とアクセス許可を確認してください。";
            });
        }
    }

    public void MixAudio(short[] stereo)
    {
        if (!testTone) microphoneInput.Read(stereo);
    }

    private void StopUnusedCamera()
    {
        if (!Scenes.Any(s => s.Layout.Layers.Any(layer => layer.Node.Type == "video")))
            Camera = Off;
    }

    public Task StopAsync()
    {
        Set(ref camera, Off, nameof(Camera));
        if (!testTone) Set(ref audio, Muted, nameof(Audio));
        return Task.WhenAll(cameraInput.SwitchAsync(null, null), microphoneInput.SwitchAsync(null, null));
    }

    public async Task RefreshDevicesAsync()
    {
        if (scanning) return;
        scanning = true;
        try
        {
            var devices = await Task.Run(MediaDevices.ListDevices);
            Refresh(Cameras, Camera, devices.Where(d => d.Kind is MediaDeviceKind.Camera or MediaDeviceKind.Screen));
            Refresh(Microphones, Audio, devices.Where(d => d.Kind == MediaDeviceKind.Microphone));
            DeviceNotice = Cameras.Count == 1 && Microphones.Count == 2 ? "入力デバイスが見つかりません。" : "";
        }
        catch (Exception) { DeviceNotice = "入力デバイスを取得できません。"; }
        finally { scanning = false; }

        static void Refresh(ObservableCollection<object> choices, object selected, IEnumerable<MediaDevice> devices)
        {
            foreach (var device in choices.OfType<MediaDevice>().ToArray())
                if (!device.Equals(selected)) choices.Remove(device);
            foreach (var device in devices)
                if (!device.Equals(selected)) choices.Add(device);
        }
    }
}
