using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Vmic;

public partial class SoundShortcutWindow : Window
{
    private readonly Func<SoundShortcut?, string?> saveShortcut;
    private readonly Func<SoundShortcut, IEnumerable<Sound>> findShortcutConflicts;
    private SoundShortcut? shortcut;
    private bool recording;
    private Key capturedKey;

    internal SoundShortcutWindow(Sound sound, Func<SoundShortcut?, string?> saveShortcut,
                                 Func<SoundShortcut, IEnumerable<Sound>> findShortcutConflicts)
    {
        InitializeComponent();
        this.saveShortcut = saveShortcut;
        this.findShortcutConflicts = findShortcutConflicts;
        shortcut = sound.Shortcut;
        SoundName.Text = sound.Name;
        UpdateRecorder();
    }

    private void OnRecord(object sender, RoutedEventArgs e)
    {
        recording = !recording;
        UpdateRecorder();
    }

    private void OnClear(object sender, RoutedEventArgs e)
    {
        shortcut = null;
        recording = false;
        UpdateRecorder();
    }

    private void OnPreviewShortcut(object sender, KeyEventArgs e)
    {
        var key = SoundShortcut.ReadKey(e);
        if (!recording)
        {
            if (capturedKey != Key.None && key == capturedKey && e.IsRepeat)
                e.Handled = true;
            return;
        }

        e.Handled = true;
        if (e.IsRepeat || SoundShortcut.IsModifier(key))
            return;

        uint virtualKey = (uint)KeyInterop.VirtualKeyFromKey(key);
        var candidate = new SoundShortcut(virtualKey, (uint)Keyboard.Modifiers);
        if (!candidate.IsValid)
            return;

        shortcut = candidate;
        capturedKey = key;
        recording = false;
        UpdateRecorder();
    }

    private void OnKeyReleased(object sender, KeyEventArgs e)
    {
        if (capturedKey != Key.None && SoundShortcut.ReadKey(e) == capturedKey)
        {
            capturedKey = Key.None;
            e.Handled = true;
        }
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        if (recording)
            return;

        string? error = saveShortcut(shortcut);
        if (error is null)
            DialogResult = true;
        else
            MessageBox.Show(this, error, "VMIC", MessageBoxButton.OK, MessageBoxImage.Error);
    }

    private void UpdateRecorder()
    {
        ShortcutText.Text = recording ? "" : shortcut?.Caption ?? "未设置";
        RecordButton.Content = recording ? "取消录制" : "录制快捷键";
        ClearButton.IsEnabled = shortcut is not null;
        SaveButton.IsEnabled = !recording;
        var conflicts = !recording && shortcut is not null ? findShortcutConflicts(shortcut).ToArray() : [];
        ConflictingSounds.ItemsSource = conflicts;
        ConflictList.Visibility = conflicts.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (conflicts.Length > 0)
            ShortcutText.SetResourceReference(Control.ForegroundProperty, "SystemFillColorCriticalBrush");
        else
            ShortcutText.ClearValue(Control.ForegroundProperty);
    }
}
