using Avalonia.Controls;
using Avalonia.Layout;

namespace RtmpMonitor;

internal static class Confirmation
{
    public static Task<bool> ShowAsync(Window owner, string title, string message, string acceptText)
    {
        var cancel = new Button { Content = "キャンセル", IsCancel = true };
        var accept = new Button { Content = acceptText };
        var dialog = new Window
        {
            Title = title, CanResize = false, SizeToContent = SizeToContent.WidthAndHeight,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new(20), Spacing = 20,
                Children =
                {
                    new TextBlock { Text = message },
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8,
                        HorizontalAlignment = HorizontalAlignment.Right, Children = { cancel, accept } }
                }
            }
        };
        cancel.Click += (_, _) => dialog.Close(false);
        accept.Click += (_, _) => dialog.Close(true);
        return dialog.ShowDialog<bool>(owner);
    }
}
