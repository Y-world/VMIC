using System.Windows;
using System.Windows.Controls;

namespace Vmic;

public partial class RenameWindow : Window
{
    private readonly Func<string, bool> canRename;

    public RenameWindow(string title, string name, Func<string, bool> canRename)
    {
        this.canRename = canRename;
        InitializeComponent();
        Title = title;
        NameBox.Text = name;
        Loaded += (_, _) =>
        {
            NameBox.Focus();
            NameBox.SelectAll();
        };
    }

    public string NewName => NameBox.Text.Trim();

    private void OnNameChanged(object sender, TextChangedEventArgs e)
    {
        if (SaveButton is not null)
            SaveButton.IsEnabled = canRename(NewName);
    }

    private void OnSave(object sender, RoutedEventArgs e) => DialogResult = true;
}
