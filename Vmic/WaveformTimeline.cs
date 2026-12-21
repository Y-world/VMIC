using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using NAudio.Wave;

namespace Vmic;

public sealed class WaveformTimeline : FrameworkElement
{
    private const double Inset = 12;
    private const double RulerHeight = 25;
    private const double GripRadius = 8;
    private enum DragPart { None, Start, End, Playhead }

    private double duration = 1;
    private double start;
    private double end = 1;
    private double position;
    private double gripOffset;
    private DragPart dragPart;
    private (float Low, float High)[] peaks = [];
    private StreamGeometry? waveform;
    private Rect waveformBounds;

    internal event Action<double, double>? RangeDragged;
    internal event Action<double>? PlayheadMoved;
    internal event Action? ScrubFinished;
    internal bool IsScrubbing => dragPart == DragPart.Playhead;
    internal double Position => position;

    internal void SetDuration(double length)
    {
        duration = length;
        end = length;
        InvalidateVisual();
    }

    internal void SetSelection(double first, double last)
    {
        start = first;
        end = last;
        InvalidateVisual();
    }

    internal void SetPosition(double value)
    {
        position = Math.Clamp(value, 0, duration);
        InvalidateVisual();
    }

    internal void SetWaveform((float Low, float High)[] data)
    {
        peaks = data;
        waveform = null;
        InvalidateVisual();
    }

    internal static (float Low, float High)[] ReadWaveform(string path, double duration, CancellationToken token)
    {
        using var reader = new MediaFoundationReader(path);
        var samples = reader.ToSampleProvider();
        int channels = samples.WaveFormat.Channels;
        float[] buffer = new float[4096 * channels];
        var result = new (float Low, float High)[1400];
        double binsPerFrame = result.Length / (duration * samples.WaveFormat.SampleRate);
        long frame = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            int count = samples.Read(buffer, 0, buffer.Length);
            if (count == 0)
                return result;

            for (int offset = 0; offset < count; offset += channels, frame++)
            {
                int bin = Math.Min(result.Length - 1, (int)(frame * binsPerFrame));
                ref var peak = ref result[bin];
                for (int channel = 0; channel < channels; channel++)
                {
                    float value = buffer[offset + channel];
                    peak.Low = Math.Min(peak.Low, value);
                    peak.High = Math.Max(peak.High, value);
                }
            }
        }
    }

    private double TrackWidth => Math.Max(1, ActualWidth - Inset * 2);
    private double XAt(double time) => Inset + time / duration * TrackWidth;
    private double TimeAt(double x) => Math.Clamp((x - Inset) / TrackWidth, 0, 1) * duration;

    protected override void OnRender(DrawingContext drawing)
    {
        if (ActualHeight <= RulerHeight + Inset)
            return;

        var surface = new Rect(0, 0, ActualWidth, ActualHeight);
        var plot = new Rect(Inset, RulerHeight, TrackWidth, ActualHeight - RulerHeight - Inset);
        Brush background = ThemeBrush("SolidBackgroundFillColorSecondaryBrush", SystemColors.WindowBrush);
        Brush divider = ThemeBrush("DividerStrokeColorDefaultBrush", SystemColors.ControlDarkBrush);
        Brush muted = ThemeBrush("TextFillColorTertiaryBrush", SystemColors.GrayTextBrush);
        Brush accent = ThemeBrush("AccentTextFillColorPrimaryBrush", SystemColors.HighlightBrush);
        Brush cursor = ThemeBrush("TextFillColorPrimaryBrush", SystemColors.WindowTextBrush);
        drawing.DrawRectangle(background, null, surface);

        double left = XAt(start);
        double right = XAt(end);
        var selected = new Rect(left, plot.Top, Math.Max(0, right - left), plot.Height);
        var selectionFill = accent.CloneCurrentValue();
        selectionFill.Opacity *= 0.14;
        drawing.DrawRectangle(selectionFill, null, selected);

        double middle = plot.Top + plot.Height / 2;
        drawing.DrawLine(new Pen(divider, 1), new Point(plot.Left, middle), new Point(plot.Right, middle));
        var gridPen = new Pen(divider, 1);
        string rulerFormat = duration switch
        {
            < 1 => @"m\:ss\.fff",
            < 5 => @"m\:ss\.ff",
            < 60 => @"m\:ss\.f",
            < 3600 => @"m\:ss",
            _ => @"h\:mm\:ss"
        };
        for (int tick = 0; tick <= 5; tick++)
        {
            double seconds = duration * tick / 5;
            double x = XAt(seconds);
            drawing.DrawLine(gridPen, new Point(x, plot.Top - 4), new Point(x, plot.Bottom));
            var label = new FormattedText(
                TimeSpan.FromSeconds(seconds).ToString(rulerFormat),
                CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                new Typeface("Segoe UI"), 11, muted, VisualTreeHelper.GetDpi(this).PixelsPerDip);
            drawing.DrawText(label, new Point(Math.Clamp(x - label.Width / 2, 0, Math.Max(0, ActualWidth - label.Width)), 3));
        }

        StreamGeometry trace = GetWaveform(plot);
        drawing.DrawGeometry(null, new Pen(muted, 1), trace);
        drawing.PushClip(new RectangleGeometry(selected));
        drawing.DrawGeometry(null, new Pen(accent, 1), trace);
        drawing.Pop();

        var handle = new Pen(accent, 2);
        drawing.DrawLine(handle, new Point(left, plot.Top), new Point(left, plot.Bottom));
        drawing.DrawLine(handle, new Point(right, plot.Top), new Point(right, plot.Bottom));
        drawing.DrawRoundedRectangle(accent, null, new Rect(left - 4, middle - 12, 8, 24), 2, 2);
        drawing.DrawRoundedRectangle(accent, null, new Rect(right - 4, middle - 12, 8, 24), 2, 2);

        double playhead = XAt(position);
        drawing.DrawLine(new Pen(cursor, 1), new Point(playhead, plot.Top), new Point(playhead, plot.Bottom));
        drawing.DrawRoundedRectangle(cursor, null, new Rect(playhead - 3, plot.Top - 5, 6, 5), 1, 1);
    }

    private Brush ThemeBrush(string key, Brush fallback) => TryFindResource(key) as Brush ?? fallback;

    private StreamGeometry GetWaveform(Rect plot)
    {
        if (waveform is not null && waveformBounds == plot)
            return waveform;

        var trace = new StreamGeometry();
        using (var context = trace.Open())
        {
            double half = plot.Height * 0.47;
            double center = plot.Top + plot.Height / 2;
            for (int index = 0; index < peaks.Length; index++)
            {
                var (low, high) = peaks[index];
                if (high == low) continue;
                double x = plot.Left + (index + 0.5) * plot.Width / peaks.Length;
                context.BeginFigure(new Point(x, center - Math.Clamp(high, 0, 1) * half), false, false);
                context.LineTo(new Point(x, center - Math.Clamp(low, -1, 0) * half), true, false);
            }
        }
        trace.Freeze();
        waveformBounds = plot;
        return waveform = trace;
    }

    private DragPart PartAt(Point point)
    {
        double first = Math.Abs(point.X - XAt(start));
        double last = Math.Abs(point.X - XAt(end));
        if (point.Y < RulerHeight || Math.Min(first, last) > GripRadius)
            return DragPart.Playhead;
        return first <= last ? DragPart.Start : DragPart.End;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (!CaptureMouse())
            return;

        Point point = e.GetPosition(this);
        dragPart = PartAt(point);
        gripOffset = dragPart switch
        {
            DragPart.Start => point.X - XAt(start),
            DragPart.End => point.X - XAt(end),
            _ => 0
        };
        if (IsScrubbing)
            MoveDrag(point.X);
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        Point point = e.GetPosition(this);
        if (IsMouseCaptured && dragPart != DragPart.None)
            MoveDrag(point.X);
        Cursor = (IsMouseCaptured ? dragPart : PartAt(point)) == DragPart.Playhead ? Cursors.IBeam : Cursors.SizeWE;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (!IsMouseCaptured)
            return;

        MoveDrag(e.GetPosition(this).X);
        ReleaseMouseCapture();
        e.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        bool scrubbed = IsScrubbing;
        dragPart = DragPart.None;
        if (scrubbed)
            ScrubFinished?.Invoke();
    }

    private void MoveDrag(double x)
    {
        double time = TimeAt(x - gripOffset);
        switch (dragPart)
        {
            case DragPart.Start:
                RangeDragged?.Invoke(Math.Min(time, Math.Max(0, end - 0.001)), end);
                break;
            case DragPart.End:
                RangeDragged?.Invoke(start, Math.Max(time, Math.Min(duration, start + 0.001)));
                break;
            case DragPart.Playhead:
                SetPosition(time);
                PlayheadMoved?.Invoke(time);
                break;
        }
    }
}
