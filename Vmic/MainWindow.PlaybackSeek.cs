using System.Windows;
using System.Windows.Input;

namespace Vmic;

public partial class MainWindow
{
    private bool activePreview;
    private double playbackPosition;
    private Sound? seekSound;

    private void DisplayPlaybackPosition(double seconds)
    {
        PlaybackProgress.Value = seconds;
        PlaybackTime.Text = $"{PlaybackClock(seconds)} / {PlaybackClock(PlaybackProgress.Maximum)}";
    }

    private void ResetPlaybackDisplay()
    {
        PlaybackName.Text = "等待播放";
        PlaybackTime.Text = "0:00";
        PlaybackProgress.Value = 0;
        PlaybackTrack.Cursor = Cursors.Arrow;
        StopButton.IsEnabled = false;
    }

    private void OnPlaybackSeekDown(object sender, MouseButtonEventArgs e)
    {
        if (activeSound is null || !PlaybackTrack.CaptureMouse())
            return;

        seekSound = activeSound;
        MovePlaybackSeek(e);
        e.Handled = true;
    }

    private void OnPlaybackSeekMove(object sender, MouseEventArgs e)
    {
        if (seekSound is not null && PlaybackTrack.IsMouseCaptured)
            MovePlaybackSeek(e);
    }

    private void MovePlaybackSeek(MouseEventArgs e)
    {
        double fraction = Math.Clamp(e.GetPosition(PlaybackTrack).X / PlaybackTrack.ActualWidth, 0, 1);
        DisplayPlaybackPosition(fraction * PlaybackProgress.Maximum);
    }

    private void OnPlaybackSeekUp(object sender, MouseButtonEventArgs e)
    {
        if (seekSound is not { } sound)
            return;

        MovePlaybackSeek(e);
        double offset = PlaybackProgress.Value;
        CancelPlaybackSeek();
        if (sound.PlaybackSeconds - offset < 0.001)
            OnStop(sender, e);
        else
            StartPlayback(sound, activePreview, offset);
        e.Handled = true;
    }

    private void OnPlaybackSeekLost(object sender, MouseEventArgs e)
    {
        if (seekSound is null)
            return;

        seekSound = null;
        if (activeSound is not null)
            DisplayPlaybackPosition(playbackPosition);
        else
            ResetPlaybackDisplay();
    }

    private void CancelPlaybackSeek()
    {
        if (seekSound is null)
            return;

        seekSound = null;
        if (PlaybackTrack.IsMouseCaptured)
            PlaybackTrack.ReleaseMouseCapture();
    }
}
