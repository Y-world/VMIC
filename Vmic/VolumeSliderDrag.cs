using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace Vmic;

internal sealed class VolumeSliderDrag
{
    private readonly Slider slider;
    private Track? dragTrack;
    private double gripOffset;

    public static void Attach(Slider slider) => _ = new VolumeSliderDrag(slider);

    private VolumeSliderDrag(Slider slider)
    {
        this.slider = slider;
        slider.PreviewMouseLeftButtonDown += OnMouseDown;
        slider.PreviewMouseMove += OnMouseMove;
        slider.PreviewMouseLeftButtonUp += OnMouseUp;
        slider.LostMouseCapture += (_, _) => dragTrack = null;
    }

    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (slider.Template.FindName("PART_Track", slider) is not Track { Thumb: { } thumb } track)
            return;

        double mouseX = e.GetPosition(track).X;
        double thumbCenter = thumb.TranslatePoint(new Point(thumb.ActualWidth / 2, 0), track).X;
        gripOffset = thumb.IsMouseOver ? mouseX - thumbCenter : 0;
        if (!slider.CaptureMouse())
            return;

        dragTrack = track;
        slider.Focus();
        UpdateVolume(track, mouseX);
        e.Handled = true;
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (dragTrack is { } track && slider.IsMouseCaptured && e.LeftButton == MouseButtonState.Pressed)
        {
            UpdateVolume(track, e.GetPosition(track).X);
            e.Handled = true;
        }
    }

    private void OnMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (dragTrack is not { } track || !slider.IsMouseCaptured)
            return;

        UpdateVolume(track, e.GetPosition(track).X);
        slider.ReleaseMouseCapture();
        e.Handled = true;
    }

    private void UpdateVolume(Track track, double mouseX)
    {
        double thumbWidth = track.Thumb.ActualWidth;
        double travel = track.ActualWidth - thumbWidth;
        if (travel <= 0)
            return;

        double fraction = Math.Clamp((mouseX - gripOffset - thumbWidth / 2) / travel, 0, 1);
        if (track.IsDirectionReversed)
            fraction = 1 - fraction;

        double value = slider.Minimum + fraction * (slider.Maximum - slider.Minimum);
        if (slider.IsSnapToTickEnabled && slider.TickFrequency > 0)
            value = slider.Minimum + Math.Round((value - slider.Minimum) / slider.TickFrequency,
                MidpointRounding.AwayFromZero) * slider.TickFrequency;
        slider.SetCurrentValue(Slider.ValueProperty, Math.Clamp(value, slider.Minimum, slider.Maximum));
    }
}
