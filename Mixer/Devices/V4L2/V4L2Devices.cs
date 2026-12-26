using System.Runtime.InteropServices;
using System.Text;

namespace HaishinKit.Mixer.Devices;

internal sealed class V4L2Devices(Func<IEnumerable<string>> enumerate, V4L2Devices.Probe capture, V4L2Devices.Probe output)
{
    internal delegate int Probe(string path, byte[] name, int capacity);
    internal static readonly V4L2Devices Linux = new(() => Directory.EnumerateFiles("/dev", "video*"), ProbeCapture, ProbeOutput);

    private const string Prefix = "/dev/video";
    internal static bool IsDevicePath(string? path) => path != null && path.StartsWith(Prefix, StringComparison.Ordinal) &&
        path.Length > Prefix.Length && !path.AsSpan(Prefix.Length).ContainsAnyExceptInRange('0', '9');

    private string[] Paths() => enumerate().Where(IsDevicePath).Order(StringComparer.Ordinal).ToArray();

    internal IReadOnlyList<MediaDevice> ListCameras() => Read(Paths(), MediaDeviceKind.Camera, capture).ToList();
    internal IReadOnlyList<MediaDevice> ListOutputs() => Read(Paths(), MediaDeviceKind.VirtualCamera, output).ToList();

    internal void Discover(EndpointDiscovery scan, bool includeOutputs)
    {
        // Share one snapshot but probe each direction independently. A bridge can lack either export.
        string[] paths = [];
        scan.Probe("V4L2", () =>
        {
            paths = Paths();
            foreach (var camera in Read(paths, MediaDeviceKind.Camera, capture, scan.ReportV4L2))
                scan.Devices.Add(camera with { Id = "v4l2:" + camera.Id });
        }, MediaDeviceKind.Camera);
        if (includeOutputs && paths.Length > 0)
            scan.Probe("V4L2", () => scan.Devices.AddRange(Read(paths, MediaDeviceKind.VirtualCamera, output)),
                MediaDeviceKind.VirtualCamera);
    }

    private static IEnumerable<MediaDevice> Read(string[] paths, MediaDeviceKind kind, Probe probe,
        Action<string, int>? report = null)
    {
        var card = new byte[33]; // v4l2_capability.card and the bridge's trailing NUL.
        foreach (string path in paths)
        {
            Array.Clear(card);
            int result = probe(path, card, card.Length);
            if (result < 0)
            {
                report?.Invoke(path, result);
                continue;
            }
            card[^1] = 0;
            string name = Encoding.UTF8.GetString(card, 0, Array.IndexOf(card, (byte)0)).Trim();
            yield return new MediaDevice(path, name.Length == 0 ? path : name, kind);
        }
    }

    [DllImport("hkv4l2", EntryPoint = "hk_v4l2_probe")]
    private static extern int ProbeCapture(string path, [Out] byte[] name, int capacity);

    [DllImport("hkv4l2", EntryPoint = "hk_v4l2_output_probe")]
    private static extern int ProbeOutput(string path, [Out] byte[] name, int capacity);
}
