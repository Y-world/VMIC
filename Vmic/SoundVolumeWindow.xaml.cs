using System.Windows;

namespace Vmic;

public partial class SoundVolumeWindow : Window
{
    private readonly Func<int, string?> saveVolume;

    internal SoundVolumeWindow(Sound sound, Func<int, string?> saveVolume)
    {
        this.saveVolume = saveVolume;
        InitializeComponent();
        VolumeSliderDrag.Attach(SoundVolume);
        SoundName.Text = sound.Name;
        SoundVolume.Value = Math.Clamp(sound.Volume, 0, 100);
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        if (saveVolume((int)SoundVolume.Value) is { } error)
            MessageBox.Show(this, error, "VMIC", MessageBoxButton.OK, MessageBoxImage.Error);
        else
            DialogResult = true;
    }
}
