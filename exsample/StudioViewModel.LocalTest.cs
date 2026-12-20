using System.ComponentModel;
using System.Windows.Input;

namespace RtmpMonitor;

internal sealed partial class StudioViewModel
{
    // Preserve the existing publishing and viewing configuration, including WHEP credentials.
    sealed class LocalTest(PlaybackViewModel viewer, OutputViewModel output)
    {
        public int Mode { get; } = viewer.Mode;
        public string Port { get; } = viewer.ListenPort;
        public bool Muted { get; } = viewer.Muted;
        public int SpeakerLossVersion { get; } = viewer.SpeakerLossVersion;
        public OutputViewModel? Output { get; set; } = output;
        public bool Waiting { get; set; } = true;
    }

    LocalTest? local;
    public ICommand LocalTestCommand { get; }
    public bool TestingLocal => local != null;
    public bool BindingLocalPort => local is { Waiting: true };
    public bool CanTestLocal => !closing && !stopping && !Viewer.Stopping &&
        (TestingLocal || (!Viewer.IsActive && !Publishing));
    public string LocalTestLabel => local switch
    {
        null => "ローカルで送受信",
        { Output: null } => "待ち受けを停止",
        _ => "送受信を停止"
    };

    void RefreshLocalActions()
    {
        Viewer.LinkedPublisher = local?.Output != null;
        Raise(nameof(TestingLocal));
        Raise(nameof(BindingLocalPort));
        Raise(nameof(CanTestLocal));
        Raise(nameof(LocalTestLabel));
        Raise(nameof(CanToggle));
    }

    void ToggleLocalTest()
    {
        if (!CanTestLocal) return;
        if (local != null)
        {
            _ = Viewer.StopAsync();
            return;
        }

        if (Viewer.Mode == 1 && (!ushort.TryParse(Viewer.ListenPort, out var port) || port < 1024))
        {
            Report(Viewer.ListenerHint);
            return;
        }
        local = new LocalTest(Viewer, Outputs[0]);
        Viewer.Mode = 1;
        Viewer.Muted = true;
        RefreshLocalActions();
        Viewer.ToggleCommand.Execute(null);
    }

    void ViewerChanged(object? sender, PropertyChangedEventArgs change)
    {
        if (change.PropertyName is nameof(Viewer.IsActive) or nameof(Viewer.Stopping))
            Raise(nameof(CanTestLocal));
        if (local is not { } test) return;

        // Cancel the linked publisher before the listener disconnects, from either page.
        if (change.PropertyName == nameof(Viewer.Stopping) && Viewer.Stopping)
            _ = test.Output?.StopAsync();

        if (change.PropertyName == nameof(Viewer.BoundPort) && test.Waiting && Viewer.BoundPort > 0 &&
            Viewer.IsActive && !Viewer.Stopping && !stopping && !closing)
        {
            // Only publish after our own loopback listener has successfully bound the port.
            test.Waiting = false;
            var row = test.Output!;
            row.StartLocal(Viewer.BoundPort);
            if (!row.Active)
            {
                test.Output = null;
                _ = Viewer.StopAsync();
            }
            else Page = 1;
            RefreshLocalActions();
        }
        if (change.PropertyName == nameof(Viewer.IsActive) && !Viewer.IsActive)
        {
            // Also release the linked publisher when the receiver failed on its own.
            if (test.Output is { Active: true } row) _ = row.StopAsync();
            Viewer.Mode = test.Mode;
            Viewer.ListenPort = test.Port;
            // A device loss takes precedence over the pre-test volume setting.
            Viewer.Muted = test.Muted || Viewer.SpeakerLossVersion != test.SpeakerLossVersion;
            local = null;
            RefreshLocalActions();
        }
    }

    void LocalOutputStopped(OutputViewModel row)
    {
        if (local is not { } test || test.Output != row || test.Waiting) return;
        test.Output = null;
        if (!row.Stopping && Viewer.IsActive)
        {
            // Keep the publisher error visible after the listener shuts down.
            if (Watching) Page = 0;
            _ = Viewer.StopAsync();
        }
        RefreshLocalActions();
    }
}
