using System.Windows;
using System.Windows.Controls;

namespace Vmic;

public partial class MoveSoundsWindow : Window
{
    private readonly Func<string, string?>? saveCategory;

    internal MoveSoundsWindow(IReadOnlyList<string> categories)
    {
        InitializeComponent();
        CategoryPicker.ItemsSource = categories;
        Loaded += (_, _) => CategoryPicker.Focus();
    }

    internal MoveSoundsWindow(IReadOnlyList<string> categories, string category, Func<string, string?> saveCategory)
        : this(categories)
    {
        this.saveCategory = saveCategory;
        Title = "分类";
        CategoryPicker.IsTextSearchEnabled = false;
        CategoryPicker.IsEditable = true;
        CategoryPicker.Text = category;
        ConfirmButton.IsEnabled = true;
    }

    internal string? Destination => CategoryPicker.IsEditable ? CategoryPicker.Text : CategoryPicker.SelectedItem as string;

    private void OnCategoryChanged(object sender, SelectionChangedEventArgs e) =>
        ConfirmButton.IsEnabled = Destination is not null;

    private void OnConfirm(object sender, RoutedEventArgs e)
    {
        if (Destination is not { } category) return;

        if (saveCategory?.Invoke(category) is { } error)
            MessageBox.Show(this, error, "VMIC", MessageBoxButton.OK, MessageBoxImage.Error);
        else
            DialogResult = true;
    }
}
