using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Vmic;

internal sealed class MicrophoneMonitor : IDisposable
{
    private readonly WasapiCapture capture;
    private readonly BufferedWaveProvider buffer;
    private WasapiOut? output;
    private MMDevice? speakers;

    public event EventHandler<StoppedEventArgs>? Stopped;

    public MicrophoneMonitor(Microphone microphone)
    {
        capture = AudioDevices.OpenCapture(microphone);
        buffer = new BufferedWaveProvider(capture.WaveFormat)
        {
            BufferDuration = TimeSpan.FromMilliseconds(150),
            DiscardOnBufferOverflow = true
        };
    }

    public void Start()
    {
        using var devices = new MMDeviceEnumerator();
        speakers = devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        output = new WasapiOut(speakers, AudioClientShareMode.Shared, true, 30);
        output.Init(buffer);
        output.PlaybackStopped += OnStopped;
        capture.RecordingStopped += OnStopped;
        capture.DataAvailable += OnDataAvailable;
        capture.StartRecording();
        output.Play();
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        // Drop stale audio after a render stall to keep monitoring live.
        if (buffer.BufferedBytes + e.BytesRecorded > buffer.BufferLength)
            buffer.ClearBuffer();
        buffer.AddSamples(e.Buffer, 0, e.BytesRecorded);
    }

    private void OnStopped(object? sender, StoppedEventArgs e) => Stopped?.Invoke(this, e);

    public void Dispose()
    {
        capture.DataAvailable -= OnDataAvailable;
        capture.RecordingStopped -= OnStopped;
        if (output is not null)
        {
            output.PlaybackStopped -= OnStopped;
            output.Dispose();
        }
        capture.Dispose();
        speakers?.Dispose();
    }
}

