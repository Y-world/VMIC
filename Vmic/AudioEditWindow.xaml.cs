using System.Globalization;
using System.Windows;

namespace Vmic;

public partial class AudioEditWindow : Window
{
    private readonly Sound sound;
    private readonly Func<int> volume;
    private readonly double duration;
    private readonly double maximum;
    private readonly int sampleRate;
    private bool syncing = true;
    private CancellationTokenSource? preview;
    private CancellationTokenSource? waveformLoad;
    private Task? previewTask;
    private bool closed;

    public AudioEditWindow(Sound sound, double duration, int sampleRate, Func<int> volume)
    {
        this.sound = sound;
        this.duration = duration;
        this.volume = volume;
        this.sampleRate = sampleRate;
        maximum = Math.Ceiling(duration * 1000) / 1000;

        InitializeComponent();
        SoundName.Text = sound.Name;
        Timeline.SetDuration(duration);
        Timeline.RangeDragged += OnRangeDragged;
        Timeline.PlayheadMoved += ShowPosition;
        Timeline.ScrubFinished += OnScrubFinished;
        Loaded += OnLoaded;
        double end = Math.Min(sound.Trim?.End ?? maximum, maximum);
        double start = sound.Trim?.Start ?? 0;
        if (start >= Math.Min(end, duration))
            (start, end) = (0, maximum);
        SetTimes(start, end >= duration ? maximum : end);
        SetPosition(start);
    }

    public AudioRange? Trim { get; private set; }

    private static string Format(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

    private static bool ReadTime(string text, out double value) =>
        double.TryParse(text.Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value) &&
        Math.Round(value, 3) == value;

    private bool TryReadRange(out AudioRange? range)
    {
        range = null;
        if (!ReadTime(StartTime.Text, out double start) || !ReadTime(EndTime.Text, out double end) ||
            !(start >= 0 && start < Math.Min(end, duration) && end <= maximum))
            return false;

        if (start != 0 || end < duration)
        {
            end = Math.Min(end, duration);
            if (Math.Round(start * sampleRate) == Math.Round(end * sampleRate))
                return false;
            range = new AudioRange(start, end);
        }
        return true;
    }

    private void SetTimes(double start, double end)
    {
        syncing = true;
        StartTime.Text = Format(start);
        EndTime.Text = Format(end);
        syncing = false;
        UpdateButtons();
    }

    private void OnRangeDragged(double start, double end)
    {
        double displayedStart = Math.Round(start, 3);
        double displayedEnd = end >= duration ? maximum : Math.Round(end, 3);
        if (StartTime.Text != Format(displayedStart) || EndTime.Text != Format(displayedEnd))
            SetTimes(displayedStart, displayedEnd);
    }

    private void OnTimeChanged(object sender, RoutedEventArgs e)
    {
        if (!syncing)
            UpdateButtons();
    }

    private void UpdateButtons()
    {
        preview?.Cancel();
        if (TryReadRange(out var range))
            Timeline.SetSelection(range?.Start ?? 0, range?.End ?? duration);
        RefreshButtons();
    }

    private void RefreshButtons()
    {
        bool valid = TryReadRange(out var range);
        PreviewButton.IsEnabled = valid || preview is not null;
        RestoreButton.IsEnabled = !valid || range is not null;
        SaveButton.IsEnabled = valid && range != sound.Trim;
    }

    private void OnRestore(object sender, RoutedEventArgs e)
    {
        SetTimes(0, maximum);
        SetPosition(0);
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        if (!TryReadRange(out var range)) return;
        Trim = range;
        DialogResult = true;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        using var request = new CancellationTokenSource();
        waveformLoad = request;
        try
        {
            var peaks = await Task.Run(() => WaveformTimeline.ReadWaveform(sound.Path, duration, request.Token), request.Token);
            if (!request.IsCancellationRequested)
                Timeline.SetWaveform(peaks);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (!closed)
                MessageBox.Show(this, "读取波形失败。 " + ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            waveformLoad = null;
        }
    }

    private void OnPreview(object sender, RoutedEventArgs e)
    {
        if (preview is not null)
        {
            preview.Cancel();
            return;
        }
        if (!TryReadRange(out var range)) return;

        StartPreview(range);
    }

    private void StartPreview(AudioRange? range)
    {
        double start = range?.Start ?? 0;
        double end = range?.End ?? duration;
        double from = Timeline.Position;
        if (from < start || end - from < 0.001)
            from = start;
        SetPosition(from);
        previewTask = RunPreview(from, end, from == 0 && range is null ? null : new AudioRange(from, end));
    }

    private async Task RunPreview(double from, double end, AudioRange? range)
    {
        using var request = new CancellationTokenSource();
        preview = request;
        PreviewButton.Content = "停止";
        var progress = new Progress<double>(passed =>
        {
            if (preview == request && !request.IsCancellationRequested && !Timeline.IsScrubbing)
                SetPosition(Math.Min(end, from + passed));
        });
        try
        {
            await AudioPlayback.PreviewAsync(sound.Path, volume, progress, request.Token, range);
            if (!request.IsCancellationRequested && !Timeline.IsScrubbing)
                SetPosition(end);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (!request.IsCancellationRequested)
                MessageBox.Show(this, "试听失败。 " + ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            preview = null;
            PreviewButton.Content = "试听";
            RefreshButtons();
        }
    }

    private async void OnScrubFinished()
    {
        if (preview is null || !TryReadRange(out var range))
            return;

        double position = Timeline.Position;
        preview.Cancel();
        if (previewTask is { } pending)
            await pending;
        if (!closed && preview is null && !Timeline.IsScrubbing && Timeline.Position == position &&
            TryReadRange(out var current) && current == range &&
            position >= (range?.Start ?? 0) && position < (range?.End ?? duration) - 0.001)
            StartPreview(range);
    }

    private void SetPosition(double position)
    {
        Timeline.SetPosition(position);
        ShowPosition(position);
    }

    private void ShowPosition(double position) =>
        PositionText.Text = TimeSpan.FromSeconds(position).ToString(duration >= 3600 ? @"h\:mm\:ss\.fff" : @"m\:ss\.fff");

    protected override void OnClosed(EventArgs e)
    {
        closed = true;
        waveformLoad?.Cancel();
        preview?.Cancel();
        base.OnClosed(e);
    }
}
