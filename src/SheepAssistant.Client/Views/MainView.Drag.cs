using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace SheepAssistant.Client;

public sealed partial class MainView
{
    RowDrag? drag, settling;

    void BeginDrag(object? sender, PointerPressedEventArgs e)
    {
        if (drag != null || model is not { CanEdit: true } || top == null ||
            !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed ||
            e.Source is not TextBlock handle || !handle.Classes.Contains("handle") ||
            handle.DataContext is not (TaskItem or AccountItem) ||
            handle.FindAncestorOfType<ItemsControl>() is not { ItemsPanelRoot: { } panel } list ||
            list.FindAncestorOfType<ScrollViewer>() is not { } viewport) return;

        CancelDrag();
        var rows = panel.Children.Select(c => new Row(c)).ToArray();
        int index = Array.FindIndex(rows, r => r.Item == handle.DataContext);
        if (index < 0) return;
        e.PreventGestureRecognition();
        e.Pointer.Capture(this);
        drag = new RowDrag(top, e.Pointer, list, panel, viewport, rows, index, e.GetPosition(panel).Y);
        e.Handled = true;
    }

    void MoveDrag(object? sender, PointerEventArgs e)
    {
        if (drag == null || drag.Pointer != e.Pointer) return;
        drag.Move(e);
        e.Handled = true;
    }

    void EndDrag(object? sender, PointerReleasedEventArgs e)
    {
        if (drag == null || drag.Pointer != e.Pointer) return;
        drag.Move(e, releasing: true);
        FinishDrag(model);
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
        ScrollViewer viewport, Row[] rows, int source, double startY)
    {
        public IPointer Pointer => pointer;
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
                picked.Lift();
                picked.Container.RenderTransform = picked.Offset;
                lifted = true;
            }
            // Hit-test the original slots, never the animated rows under the finger.
            int next = new Rect(viewport.Bounds.Size).Contains(e.GetPosition(viewport))
                ? Array.FindIndex(rows, row => row.Slot.Contains(point)) : -1;
            if (next < 0) next = source;
            // An outside release can arrive far from the last frame. Ease from what was visible.
            if (!releasing)
                picked.Offset.Y = Math.Clamp(dy, -picked.Slot.Top, Math.Max(0, panel.Bounds.Height - picked.Slot.Bottom));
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
        }
    }
}
