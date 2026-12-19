using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace SheepAssistant.Desktop;

public partial class WorkspaceDialog : Wpf.Ui.Controls.FluentWindow
{
    public WorkspaceDialog() => InitializeComponent();

    internal UIElement Body { set => Card.Child = value; }

    internal static bool ShowMessage(Window? owner, string title, string message, bool confirm = false, bool warning = false,
        string? acceptText = null, string? keepText = null)
    {
        var dialog = new WorkspaceDialog { Title = title };
        if (owner != null)
            dialog.Owner = owner;
        else
        {
            dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            dialog.ShowInTaskbar = true;
        }

        var icon = new TextBlock
        {
            Style = (Style)dialog.FindResource("Glyph"),
            FontSize = 18,
            Text = warning ? "\uE7BA" : confirm ? "\uE897" : "\uE946",
            Foreground = warning ? new SolidColorBrush(Color.FromRgb(140, 82, 23)) : (Brush)dialog.FindResource("Pine")
        };
        var badge = new Border
        {
            Width = 36,
            Height = 36,
            CornerRadius = new CornerRadius(9),
            Background = warning ? new SolidColorBrush(Color.FromRgb(255, 240, 216)) : (Brush)dialog.FindResource("Mint"),
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 0, 12, 0),
            Child = icon
        };
        var content = new DockPanel();
        DockPanel.SetDock(badge, Dock.Left);
        content.Children.Add(badge);
        content.Children.Add(new TextBlock
        {
            Text = message,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 21,
            VerticalAlignment = VerticalAlignment.Center
        });

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 18, 0, 0)
        };
        if (confirm)
            buttons.Children.Add(new Button
            {
                Content = keepText ?? "取消", Style = (Style)dialog.FindResource("Action"),
                MinWidth = 76, Margin = new Thickness(0, 0, 9, 0), IsCancel = true, IsDefault = keepText != null
            });
        var accept = new Button
        {
            Content = acceptText ?? "确定", Style = (Style)dialog.FindResource("Primary"),
            MinWidth = 84, IsDefault = keepText == null, IsCancel = !confirm
        };
        accept.Click += (_, _) => dialog.DialogResult = true;
        buttons.Children.Add(accept);
        var body = new StackPanel();
        body.Children.Add(content);
        body.Children.Add(buttons);
        dialog.Body = body;
        return dialog.ShowDialog() == true;
    }
}
