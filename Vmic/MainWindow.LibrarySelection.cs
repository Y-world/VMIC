using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Vmic;

public partial class MainWindow
{
    private readonly ContextMenu soundContextMenu;
    private HashSet<string>? soundSelectionBeforeAll;

    private ListBox VisibleLibraryList => selectedCategory is null ? CategoryList : SoundsList;
    private IEnumerable<Sound> SelectedSounds => SoundsList.SelectedItems.OfType<SoundRow>().Select(row => row.Sound);

    private void OnToggleMultiSelect(object sender, RoutedEventArgs e)
    {
        ListBox list = VisibleLibraryList;
        if (list.SelectionMode != SelectionMode.Single)
        {
            CancelMultiSelect(list);
            return;
        }

        CloseCategoryForm();
        list.SelectionMode = SelectionMode.Multiple;
        if (list == SoundsList)
            SoundsList.ContextMenu = (ContextMenu)SoundsList.FindResource("SoundMultiSelectMenu");
        list.Focus();
        UpdateLibraryActions();
    }

    private void OnCancelMultiSelect(object sender, RoutedEventArgs e) => CancelMultiSelect(VisibleLibraryList);

    private void CancelMultiSelect(ListBox list)
    {
        if (list.SelectionMode == SelectionMode.Single)
            return;

        list.UnselectAll();
        list.SelectionMode = SelectionMode.Single;
        if (list == SoundsList)
        {
            soundSelectionBeforeAll = null;
            SoundsList.ContextMenu = soundContextMenu;
        }
        UpdateLibraryActions();
    }

    private void OnToggleSelectAllSounds(object sender, RoutedEventArgs e)
    {
        if (soundSelectionBeforeAll is { } previous)
        {
            soundSelectionBeforeAll = null;
            SoundsList.UnselectAll();
            foreach (var row in SoundsList.Items.OfType<SoundRow>().Where(row => previous.Contains(row.Sound.Path)))
                SoundsList.SelectedItems.Add(row);
        }
        else
        {
            soundSelectionBeforeAll = SelectedSounds.Select(sound => sound.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            SoundsList.SelectAll();
        }
        UpdateLibraryActions();
    }

    private void OnLibrarySelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ready && sender == VisibleLibraryList)
            UpdateLibraryActions();
    }

    private void UpdateLibraryActions()
    {
        bool insideCategory = selectedCategory is not null;
        var list = VisibleLibraryList;
        bool multiple = list.SelectionMode != SelectionMode.Single;
        AddCategoryButton.Visibility = !multiple && !insideCategory ? Visibility.Visible : Visibility.Collapsed;
        ImportButton.Visibility = !multiple && insideCategory ? Visibility.Visible : Visibility.Collapsed;
        DeleteCategoryButton.Visibility = !multiple && insideCategory && !SameCategory(selectedCategory, Sound.Uncategorized)
            ? Visibility.Visible : Visibility.Collapsed;
        CancelMultiSelectButton.Visibility = multiple ? Visibility.Visible : Visibility.Collapsed;
        CancelMultiSelectButton.Content = insideCategory ? "取消" : "取消多选";
        DeleteSelectedButton.Visibility = multiple && !insideCategory ? Visibility.Visible : Visibility.Collapsed;
        DeleteSelectedButton.IsEnabled = !insideCategory &&
            CategoryList.SelectedItems.OfType<SoundCategory>().Any(category => category.CanDelete);
        SelectAllSoundsButton.Visibility = multiple && insideCategory ? Visibility.Visible : Visibility.Collapsed;
        SelectAllSoundsButton.Content = soundSelectionBeforeAll is null ? "全选" : "取消全选";
        SelectAllSoundsButton.IsEnabled = SoundsList.HasItems || soundSelectionBeforeAll is not null;
    }

    private static void SetLibraryRows<T>(ListBox list, List<T> rows, Func<T, string> key)
    {
        if (list.SelectionMode == SelectionMode.Single)
        {
            list.ItemsSource = rows;
            return;
        }

        var selected = list.SelectedItems.Cast<T>().Select(key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        list.ItemsSource = rows;
        foreach (T row in rows.Where(row => selected.Contains(key(row))))
            list.SelectedItems.Add(row);
    }

    private void OnSoundListKeyDown(object sender, KeyEventArgs e) => HandleMultiSelectKey(SoundsList, e);

    private void OnSoundRowRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (SoundsList.SelectionMode == SelectionMode.Multiple)
            e.Handled = true;
    }

    private bool HandleMultiSelectKey(ListBox list, KeyEventArgs e)
    {
        if (list.SelectionMode == SelectionMode.Single)
            return false;

        if (e.Key == Key.Escape)
        {
            CancelMultiSelect(list);
            e.Handled = true;
        }
        else if (e.Key == Key.Delete && (list == SoundsList ? list.SelectedItems.Count > 0 : DeleteSelectedButton.IsEnabled))
        {
            DeleteSelected();
            e.Handled = true;
        }
        return true;
    }

    private void OnDeleteSelected(object sender, RoutedEventArgs e) => DeleteSelected();

    private void DeleteSelected()
    {
        if (selectedCategory is null)
            DeleteCategories(CategoryList.SelectedItems.OfType<SoundCategory>().Select(category => category.Name));
        else
            RemoveSounds(SelectedSounds);
    }

    private void OnDeleteCategoryFromMenu(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { DataContext: SoundCategory category })
            return;

        if (CategoryList.SelectionMode != SelectionMode.Single && CategoryList.SelectedItems.Contains(category))
            DeleteSelected();
        else
            DeleteCategories([category.Name]);
    }

    private void OnRemove(object sender, RoutedEventArgs e)
    {
        if (SoundsList.SelectionMode == SelectionMode.Multiple)
            RemoveSounds(SelectedSounds);
        else if (sender is MenuItem { DataContext: Sound sound })
            RemoveSounds([sound]);
    }

    private void OnMoveSelectedSounds(object sender, RoutedEventArgs e)
    {
        var sounds = SelectedSounds.ToHashSet();
        if (sounds.Count == 0)
            return;

        var destinations = library.CategoryNames().Where(name => !SameCategory(name, selectedCategory)).ToList();
        if (destinations.Count == 0)
            return;

        editingSound = true;
        hotkeys?.Clear();
        try
        {
            var dialog = new MoveSoundsWindow(destinations) { Owner = this };
            if (dialog.ShowDialog() == true && dialog.Destination is { } destination)
                MoveSounds(sounds, destination);
        }
        finally
        {
            editingSound = false;
            RegisterSoundShortcuts();
        }
    }

    private void MoveSounds(HashSet<Sound> sounds, string destination)
    {
        var previous = library.Sounds;
        library.Sounds = previous.Select(sound => sounds.Contains(sound)
            ? sound with { Category = SameCategory(destination, sound.DefaultCategory) ? null : destination }
            : sound).ToList();
        if (SaveError() is { } error)
        {
            library.Sounds = previous;
            ShowError(error);
            return;
        }

        if (activeSound is { } current && sounds.Contains(current))
            activeSound = library.Sounds.Find(sound => sound.Path == current.Path);
        CancelMultiSelect(SoundsList);
        RefreshLibrary();
    }

    private void RemoveSounds(IEnumerable<Sound> sounds)
    {
        var removed = sounds.ToHashSet();
        removed.IntersectWith(library.Sounds);
        if (removed.Count == 0)
            return;

        string target = removed.Count == 1 ? $"「{removed.Single().Name}」" : $"选中的 {removed.Count} 条音效";
        if (MessageBox.Show(this, $"删除{target}？", "删除音效", MessageBoxButton.YesNo, MessageBoxImage.Warning,
                MessageBoxResult.No) != MessageBoxResult.Yes)
            return;

        var previous = library.Sounds;
        library.Sounds = previous.Where(sound => !removed.Contains(sound)).ToList();
        if (SaveError() is { } error)
        {
            library.Sounds = previous;
            ShowError(error);
            return;
        }

        if (activeSound is { } current && removed.Contains(current))
            playback?.Cancel();

        CancelMultiSelect(SoundsList);
        RegisterSoundShortcuts();
        RefreshLibrary();
    }

    private void DeleteCategories(IEnumerable<string> names)
    {
        var removed = names.ToHashSet(StringComparer.OrdinalIgnoreCase);
        removed.Remove(Sound.Uncategorized);
        removed.IntersectWith(library.Categories);
        if (removed.Count == 0)
            return;

        int affected = library.Sounds.Count(sound => removed.Contains(sound.CategoryName));
        if (affected > 0)
        {
            string target = removed.Count == 1 ? $"「{removed.Single()}」" : $"选中的 {removed.Count} 个分类";
            if (MessageBox.Show(this, $"删除{target}？其中的 {affected} 个音频将移到「未分类」。",
                    "删除分类", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                return;
        }

        var previousCategories = library.Categories;
        var previousSounds = library.Sounds;
        var disabled = library.DisabledCategories.Where(removed.Contains).ToList();
        library.Categories = previousCategories.Where(name => !removed.Contains(name)).ToList();
        library.Sounds = previousSounds.Select(sound => removed.Contains(sound.CategoryName)
            ? sound with { Category = Sound.Uncategorized } : sound).ToList();
        library.DisabledCategories.ExceptWith(removed);
        if (SaveError() is { } error)
        {
            library.Categories = previousCategories;
            library.Sounds = previousSounds;
            library.DisabledCategories.UnionWith(disabled);
            ShowError(error);
            return;
        }

        if (activeSound is { } current && removed.Contains(current.CategoryName))
            activeSound = library.Sounds.Find(sound => sound.Path == current.Path);
        bool returnToCategories = selectedCategory is not null && removed.Contains(selectedCategory);
        if (returnToCategories)
            selectedCategory = null;

        CancelMultiSelect(CategoryList);
        RegisterSoundShortcuts();
        RefreshLibrary();
        if (returnToCategories)
            AddCategoryButton.Focus();
    }
}
