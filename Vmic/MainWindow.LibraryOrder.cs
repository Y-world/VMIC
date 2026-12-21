using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace Vmic;

public partial class MainWindow
{
    private const int RowHoldMilliseconds = 350;
    private RowPress? rowPress;
    private RowInsertionMark? insertionMark;
    private long lastDragScroll;

    private sealed record RowPress(ListBox List, object Row, Point Start, long Time);

    private static ListBoxItem? GetLibraryRow(ListBox list, object source) =>
        source is DependencyObject visual
            ? ItemsControl.ContainerFromElement(list, visual) as ListBoxItem
            : null;

    private static bool IsRowControl(DependencyObject? element, ListBoxItem row)
    {
        for (; element is not null && element != row;
             element = element is Visual ? VisualTreeHelper.GetParent(element) : (element as FrameworkContentElement)?.Parent)
        {
            if (element is Button or CheckBox or TextBlock { Name: "CategoryToggleLabel" })
                return true;
        }
        return false;
    }

    private void OnLibraryRowDown(object sender, MouseButtonEventArgs e)
    {
        var list = (ListBox)sender;
        if (list.SelectionMode != SelectionMode.Single)
            return;

        ListBoxItem? row = GetLibraryRow(list, e.OriginalSource);
        rowPress = row is not null && !IsRowControl(e.OriginalSource as DependencyObject, row)
            ? new RowPress(list, row.DataContext, e.GetPosition(list), Environment.TickCount64)
            : null;
    }

    private static bool MovedFromPress(RowPress press, Point current) =>
        Math.Abs(current.X - press.Start.X) >= SystemParameters.MinimumHorizontalDragDistance ||
        Math.Abs(current.Y - press.Start.Y) >= SystemParameters.MinimumVerticalDragDistance;

    private void OnLibraryRowUp(object sender, MouseButtonEventArgs e)
    {
        RowPress? press = rowPress;
        rowPress = null;
        if (press is { Row: SoundCategory category } && press.List == sender &&
            !MovedFromPress(press, e.GetPosition(press.List)) &&
            ReferenceEquals(GetLibraryRow(press.List, e.OriginalSource)?.DataContext, category))
        {
            e.Handled = true;
            OpenCategory(category);
        }
    }

    private void OnLibraryRowMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            rowPress = null;
            return;
        }

        if (rowPress is not { } press || press.List != sender ||
            Environment.TickCount64 - press.Time < RowHoldMilliseconds ||
            !MovedFromPress(press, e.GetPosition(press.List)))
            return;

        rowPress = null;
        e.Handled = true;
        lastDragScroll = 0;
        try
        {
            DragDrop.DoDragDrop(press.List, new DataObject(typeof(RowPress), press), DragDropEffects.Move);
        }
        finally
        {
            ClearInsertionMark();
        }
    }

    private static RowPress? GetRowDrag(ListBox list, DragEventArgs e) =>
        e.Data.GetData(typeof(RowPress)) is RowPress press && press.List == list ? press : null;

    private void OnLibraryDragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
            return;

        var list = (ListBox)sender;
        RowPress? press = GetRowDrag(list, e);
        e.Handled = true;
        e.Effects = DragDropEffects.None;
        if (press is null)
            return;

        ScrollForDrag(list, e);
        if (GetLibraryRow(list, e.OriginalSource) is not { } row || row.DataContext == press.Row)
        {
            ClearInsertionMark();
            return;
        }

        e.Effects = DragDropEffects.Move;
        bool after = e.GetPosition(row).Y >= row.ActualHeight / 2;
        if (insertionMark is { } mark && mark.AdornedElement == row && mark.After == after)
            return;

        ClearInsertionMark();
        if (AdornerLayer.GetAdornerLayer(row) is { } layer)
        {
            insertionMark = new RowInsertionMark(row, after);
            layer.Add(insertionMark);
        }
    }

    private void ScrollForDrag(ListBox list, DragEventArgs e)
    {
        if (Environment.TickCount64 - lastDragScroll < 100 || FindScrollViewer(list) is not { } viewer)
            return;

        Point position = e.GetPosition(viewer);
        if (position.Y < 26 && viewer.VerticalOffset > 0)
            viewer.LineUp();
        else if (position.Y > viewer.ActualHeight - 26 && viewer.VerticalOffset < viewer.ScrollableHeight)
            viewer.LineDown();
        else
            return;

        lastDragScroll = Environment.TickCount64;
    }

    private void OnLibraryDragLeave(object sender, DragEventArgs e) => ClearInsertionMark();

    private void OnLibraryDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
            return;

        var list = (ListBox)sender;
        RowPress? press = GetRowDrag(list, e);
        e.Handled = true;
        e.Effects = DragDropEffects.None;
        ClearInsertionMark();
        if (press is null || GetLibraryRow(list, e.OriginalSource) is not { } row)
            return;

        bool after = e.GetPosition(row).Y >= row.ActualHeight / 2;
        bool moved = (press.Row, row.DataContext) switch
        {
            (SoundCategory first, SoundCategory second) => MoveLibraryRow(library.Categories, first.Name, second.Name, after),
            (SoundRow first, SoundRow second) => MoveLibraryRow(library.Sounds, first.Sound, second.Sound, after),
            _ => false
        };
        if (moved)
            e.Effects = DragDropEffects.Move;
    }

    private bool MoveLibraryRow<T>(List<T> items, T item, T target, bool after)
    {
        int from = items.IndexOf(item);
        int targetIndex = items.IndexOf(target);
        if (from < 0 || targetIndex < 0 || from == targetIndex)
            return false;

        int to = targetIndex + (after ? 1 : 0) - (from < targetIndex ? 1 : 0);
        if (from == to)
            return false;

        items.RemoveAt(from);
        items.Insert(to, item);
        if (SaveError() is { } error)
        {
            items.RemoveAt(to);
            items.Insert(from, item);
            ShowError(error);
            return false;
        }

        RefreshLibrary();
        return true;
    }

    private void ClearInsertionMark()
    {
        if (insertionMark is not { } mark)
            return;

        AdornerLayer.GetAdornerLayer(mark.AdornedElement)?.Remove(mark);
        insertionMark = null;
    }

    private sealed class RowInsertionMark : Adorner
    {
        public RowInsertionMark(UIElement item, bool after) : base(item)
        {
            After = after;
            IsHitTestVisible = false;
        }

        public bool After { get; }

        protected override void OnRender(DrawingContext context)
        {
            var brush = TryFindResource("AccentTextFillColorPrimaryBrush") as Brush ?? SystemColors.HighlightBrush;
            Size size = AdornedElement.RenderSize;
            double y = After ? size.Height - 1 : 1;
            context.DrawLine(new Pen(brush, 2), new Point(3, y), new Point(size.Width - 3, y));
        }
    }
}
