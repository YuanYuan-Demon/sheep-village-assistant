using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;

namespace SheepAssistant.Desktop;

// Keep the persisted order unchanged until release. Only visual offsets move during the drag.
internal sealed class LiveReorder
{
    readonly Selector list;
    readonly Func<bool> prepare;
    readonly Action<int,int> move;
    readonly List<(FrameworkElement Row, TranslateTransform Offset)> rows = [];
    Point start;
    int source = -1, target = -1;
    double grab;
    ScrollViewer? scroll;

    public LiveReorder(Selector list, Func<DependencyObject,FrameworkElement?> handle, Func<bool> prepare, Action<int,int> move)
    {
        this.list = list;
        this.prepare = prepare;
        this.move = move;
        list.PreviewMouseLeftButtonDown += (_,e) =>
        {
            if (e.OriginalSource is not DependencyObject node || handle(node) is not { } row) return;
            int index = list.ItemContainerGenerator.IndexFromContainer(row);
            if (index < 0) return;
            e.Handled = true;
            row.Focus();
            list.SelectedIndex = index;
            if (list.SelectedIndex != index || list.Items.Count < 2 || !list.CaptureMouse()) return;
            start = e.GetPosition(list);
            grab = e.GetPosition(row).Y;
            source = target = index;
        };
        list.PreviewMouseMove += (_,e) =>
        {
            if (source < 0) return;
            if (e.LeftButton != MouseButtonState.Pressed) { Finish(false); return; }
            var point = e.GetPosition(list);
            if (rows.Count == 0 && Math.Abs(point.Y-start.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            if (rows.Count == 0 && !Begin(source,grab)) { Finish(false); return; }
            Update(point.Y);
            e.Handled = true;
        };
        list.PreviewMouseLeftButtonUp += (_,e) =>
        {
            if (source < 0) return;
            e.Handled = true;
            Finish(new Rect(list.RenderSize).Contains(e.GetPosition(list)));
        };
        list.LostMouseCapture += (_,_) => { if (source >= 0 && !list.IsMouseCaptured) Finish(false); };
        list.PreviewKeyDown += (_,e) =>
        {
            if (source < 0) return;
            if (e.Key == Key.Escape) Finish(false);
            e.Handled = true;
        };
    }

    internal bool Begin(int index, double grabOffset)
    {
        if (!prepare()) return false;
        list.UpdateLayout();
        source = target = index;
        for (int i = 0; i < list.Items.Count; i++)
        {
            if (list.ItemContainerGenerator.ContainerFromIndex(i) is not FrameworkElement row) return false;
            var offset = new TranslateTransform();
            row.RenderTransform = offset;
            rows.Add((row,offset));
        }
        var lifted = rows[index].Row;
        grab = Math.Min(grabOffset,lifted.ActualHeight / 2);
        scroll = null;
        for (DependencyObject? node = lifted; node != null && node != list; node = VisualTreeHelper.GetParent(node))
            if (node is ScrollViewer viewer) { scroll = viewer; break; }
        Panel.SetZIndex(lifted,100);
        lifted.Opacity = .96;
        lifted.Effect = new DropShadowEffect { BlurRadius = 10, ShadowDepth = 3, Opacity = .24, Color = Color.FromRgb(24,86,63) };
        list.Cursor = Cursors.SizeNS;
        return true;
    }

    internal void Update(double y)
    {
        if (scroll != null)
        {
            double top = list is DataGrid grid ? grid.ColumnHeaderHeight : 0;
            if (y < top+12) scroll.ScrollToVerticalOffset(scroll.VerticalOffset-9);
            else if (y > list.ActualHeight-12) scroll.ScrollToVerticalOffset(scroll.VerticalOffset+9);
        }
        double Top(int i) => rows[i].Row.TranslatePoint(new Point(),list).Y - rows[i].Offset.Y;
        double height = rows[source].Row.ActualHeight;
        double position = Math.Clamp(y-grab,Top(0),Math.Max(Top(0),Top(rows.Count-1)+rows[^1].Row.ActualHeight-height));
        rows[source].Offset.Y = position-Top(source);
        int next = 0;
        while (next < rows.Count-1 && position+height/2 > Top(next+1)) next++;
        if (target == next) return;
        target = next;
        for (int i = 0; i < rows.Count; i++)
        {
            if (i == source) continue;
            double shift = i > source && i <= target ? -height : i < source && i >= target ? height : 0;
            var transform = rows[i].Offset;
            var animation = new DoubleAnimation(transform.Y,shift,TimeSpan.FromMilliseconds(145))
                { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } };
            transform.BeginAnimation(TranslateTransform.YProperty,animation);
        }
    }

    internal void Finish(bool commit)
    {
        int from = source, to = target;
        source = target = -1;
        if (list.IsMouseCaptured) list.ReleaseMouseCapture();
        if (rows.Count == 0) return;
        if (from >= 0 && from < rows.Count)
        {
            var lifted = rows[from].Row;
            lifted.ClearValue(Panel.ZIndexProperty);
            lifted.ClearValue(UIElement.OpacityProperty);
            lifted.ClearValue(UIElement.EffectProperty);
        }
        foreach (var (row,_) in rows) row.ClearValue(UIElement.RenderTransformProperty);
        rows.Clear();
        list.ClearValue(FrameworkElement.CursorProperty);
        if (commit && from != to) move(from,to);
    }
}
