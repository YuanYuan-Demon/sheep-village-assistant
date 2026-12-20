using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace SheepAssistant.Client;

public sealed partial class MainView
{
    sealed record RowPress(IPointer Pointer, Border Row, Point Start, long Timestamp);
    RowPress? press;
    RowDrag? drag, settling;
    IDisposable? hideDragHint;

    void BeginDrag(object? sender, PointerPressedEventArgs e)
    {
        if (drag != null || model is not { CanEdit: true } || !e.Pointer.IsPrimary ||
            !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || e.Source is not Visual source) return;

        press = null;
        var row = source.GetSelfAndVisualAncestors().OfType<Border>().FirstOrDefault(b => b.Classes.Contains("row"));
        if (row?.DataContext is not (TaskItem or AccountItem)) return;
        CancelDrag();
        press = new RowPress(e.Pointer, row, e.GetPosition(this), Stopwatch.GetTimestamp());
        if (source is TextBlock handle && handle.Classes.Contains("handle")) CaptureRow(press, e);
    }

    void CaptureRow(RowPress start, PointerEventArgs e)
    {
        press = null;
        if (top == null || start.Row.FindAncestorOfType<ItemsControl>() is not { ItemsPanelRoot: { } panel } list ||
            list.FindAncestorOfType<ScrollViewer>() is not { } viewport ||
            this.TranslatePoint(start.Start, panel) is not { } origin) return;
        var rows = panel.Children.Select(c => new Row(c)).ToArray();
        int index = Array.FindIndex(rows, r => r.Item == start.Row.DataContext);
        if (index < 0) return;
        e.PreventGestureRecognition();
        e.Pointer.Capture(this);
        drag = new RowDrag(top, e.Pointer, list, panel, viewport, rows, index, origin.Y, start.Timestamp);
        e.Handled = true;
    }

    void MoveDrag(object? sender, PointerEventArgs e)
    {
        if (press is { } start && start.Pointer == e.Pointer)
        {
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) { press = null; return; }
            var delta = e.GetPosition(this) - start.Start;
            // Leave taps to the button/checkbox and quick touch swipes to the ScrollViewer.
            if (e.Pointer.Type == PointerType.Touch && Stopwatch.GetElapsedTime(start.Timestamp).TotalMilliseconds < 300)
            {
                if (Math.Abs(delta.X) >= 6 || Math.Abs(delta.Y) >= 6) press = null;
                return;
            }
            if (Math.Abs(delta.Y) < 4) return;
            CaptureRow(start, e);
        }
        if (drag == null || drag.Pointer != e.Pointer) return;
        drag.Move(e);
        e.Handled = true;
    }

    void EndDrag(object? sender, PointerReleasedEventArgs e)
    {
        if (press?.Pointer == e.Pointer) press = null;
        if (drag == null || drag.Pointer != e.Pointer) return;
        // Count from the original press, including the touch hold before capture.
        bool commit = model != null && drag.PressDuration >= TimeSpan.FromSeconds((double)model.DragDelaySeconds);
        if (commit) drag.Move(e, releasing: true);
        else if (drag.Lifted && model != null)
        {
            DragHintText.Text = $"按住不足 {model.DragDelaySeconds:0.0##} 秒，顺序未改变";
            DragHint.IsVisible = true;
            hideDragHint = DispatcherTimer.RunOnce(() => DragHint.IsVisible = false, TimeSpan.FromSeconds(2));
        }
        FinishDrag(commit ? model : null);
        e.Handled = true;
    }

    void FinishDrag(ShellViewModel? commit)
    {
        if (drag is not { } current) return;
        drag = null;
        if (current.Pointer.Captured == this) current.Pointer.Capture(null);
        settling = current;
        current.Settle(commit, () => settling = null);
    }

    void CancelDrag()
    {
        hideDragHint?.Dispose();
        hideDragHint = null;
        DragHint.IsVisible = false;
        press = null;
        settling?.Reset();
        settling = null;
        if (drag is not { } current) return;
        drag = null;
        current.Reset();
        if (current.Pointer.Captured == this) current.Pointer.Capture(null);
    }

    sealed class Row(Control container)
    {
        public readonly object Item = container.DataContext!;
        public readonly Rect Slot = container.Bounds;
        public Control Container = container;
        public readonly TranslateTransform Offset = new();
        public double From, To;

        public void Lift()
        {
            Container.ZIndex = 1;
            Container.Classes.Add("lifted");
        }

        public void Clear()
        {
            if (Container.RenderTransform == Offset) Container.ClearValue(RenderTransformProperty);
            if (Container.Classes.Remove("lifted")) Container.ClearValue(ZIndexProperty);
        }
    }

    sealed class RowDrag(TopLevel host, IPointer pointer, ItemsControl list, Panel panel,
        ScrollViewer viewport, Row[] rows, int source, double startY, long pressedAt)
    {
        public IPointer Pointer => pointer;
        public TimeSpan PressDuration => Stopwatch.GetElapsedTime(pressedAt);
        public bool Lifted => lifted;
        readonly Row picked = rows[source];
        int target = source;
        bool lifted, pending, stopped;
        long started;
        Action? finished;

        public void Move(PointerEventArgs e, bool releasing = false)
        {
            var point = e.GetPosition(panel);
            double dy = point.Y - startY;
            if (!lifted)
            {
                if (releasing || Math.Abs(dy) < 3) return;
                list.Classes.Add("reordering");
                picked.Lift();
                picked.Container.RenderTransform = picked.Offset;
                lifted = true;
            }
            // A captured drag always drops by height, even outside the list horizontally.
            double viewTop = point.Y - e.GetPosition(viewport).Y;
            double top = Math.Max(rows[0].Slot.Top, viewTop);
            double bottom = Math.Min(rows[^1].Slot.Bottom, viewTop + viewport.Bounds.Height);
            double height = picked.Slot.Height;
            if (top >= bottom) return;
            double y = Math.Clamp(point.Y, top, Math.BitDecrement(bottom));
            int next = Array.FindIndex(rows, row => y < row.Slot.Bottom);
            if (!releasing)
                picked.Offset.Y = Math.Clamp(picked.Slot.Top + dy, top, Math.Max(top, bottom - height)) - picked.Slot.Top;
            if (target == next) return;
            target = next;
            for (int i = 0; i < rows.Length; i++)
            {
                if (i == source) continue;
                var row = rows[i];
                row.From = row.Offset.Y;
                row.To = i > source && i <= target ? -picked.Slot.Height :
                         i < source && i >= target ? picked.Slot.Height : 0;
                if (row.To != 0) row.Container.RenderTransform = row.Offset;
            }
            Animate();
        }

        public void Settle(ShellViewModel? model, Action done)
        {
            if (!lifted) { done(); return; }
            if (model != null && target != source)
            {
                // Move can recreate presenters. Keep each item's screen position across layout,
                // then ease the remaining distance to its new slot, including unequal row heights.
                foreach (var row in rows) row.Clear();
                model.Reorder(picked.Item, rows[target].Item);
                list.UpdateLayout();
                if (stopped) return;
                foreach (var row in rows)
                {
                    if (list.ContainerFromItem(row.Item) is not { } container) continue;
                    row.Container = container;
                    row.Offset.Y += row.Slot.Top - container.Bounds.Top;
                    if (row.Offset.Y != 0) container.RenderTransform = row.Offset;
                }
                picked.Lift();
            }
            // A row clamped to the list edge can already be in its final slot.
            if (rows.All(row => row.Offset.Y == 0))
            {
                Reset();
                done();
                return;
            }
            foreach (var row in rows)
            {
                row.From = row.Offset.Y;
                row.To = 0;
            }
            finished = done;
            Animate();
        }

        void Animate()
        {
            started = Stopwatch.GetTimestamp();
            if (!pending) host.RequestAnimationFrame(Frame);
            pending = true;
        }

        void Frame(TimeSpan _)
        {
            if (stopped) return;
            double t = Math.Min(1, Stopwatch.GetElapsedTime(started).TotalMilliseconds / 135);
            double remaining = (1 - t) * (1 - t) * (1 - t);
            foreach (var row in rows)
                if (finished != null || row != picked)
                    row.Offset.Y = row.To + (row.From - row.To) * remaining;
            pending = t < 1;
            if (pending) host.RequestAnimationFrame(Frame);
            else if (finished != null) { Reset(); finished(); }
        }

        public void Reset()
        {
            stopped = true;
            foreach (var row in rows) row.Clear();
            list.Classes.Remove("reordering");
        }
    }
}
