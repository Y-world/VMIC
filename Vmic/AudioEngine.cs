using System.IO;
using System.IO.MemoryMappedFiles;
using Microsoft.Win32;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Vmic;

internal sealed record Microphone(string Id, Guid Endpoint, string Name);

internal static class AudioDevices
{
    public static List<Microphone> Microphones()
    {
        using var enumerator = new MMDeviceEnumerator();
        var list = new List<Microphone>();
        foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
        {
            using (device)
            {
                string id = device.ID;
                if (Guid.TryParse(id[(id.LastIndexOf('.') + 1)..], out var endpoint))
                {
                    list.Add(new(id, endpoint, device.FriendlyName));
                }
            }
        }
        return list;
    }

    public static bool IsConfigured(Guid endpoint)
    {
        using var properties = Registry.LocalMachine.OpenSubKey(
            $@"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Capture\{endpoint:B}\FxProperties");
        object? effects = properties?.GetValue("{d04e05a6-594b-4fb6-a80d-01af5eed7d1d},15");
        return effects is string[] entries &&
            entries.Any(item => Guid.TryParse(item, out var id) && id == ApoTransport.ApoId);
    }

    public static bool EffectsAreDisabled(Guid endpoint)
    {
        const string disable = "{1da5d803-d492-4edd-8c23-e0c0ffee7f0e},5";
        using var properties = Registry.LocalMachine.OpenSubKey(
            $@"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Capture\{endpoint:B}\FxProperties");
        return properties?.GetValue(disable) is int standard && standard != 0;
    }

    public static WasapiCapture OpenCapture(Microphone microphone)
    {
        using var enumerator = new MMDeviceEnumerator();
        using var device = enumerator.GetDevice(microphone.Id);
        return new WasapiCapture(device, true, 30);
    }
}

internal sealed class ApoTransport : IDisposable
{
    internal static readonly Guid ApoId = new("5D171204-D7B1-4C6D-9980-31C8BCD96497");
    internal const int SampleRate = 48000;
    private const int Capacity = 8192;
    private const int Magic = 0x31434D56;
    private const int Gain = 4;
    private const int Written = 8;
    private const int Consumed = 16;
    private const int Start = 24;
    private const int Generation = 32;
    private const int Heartbeat = 40;
    private const int WriterHeartbeat = 48;
    private const int Data = 64;

    private readonly MemoryMappedFile mapping;
    private readonly MemoryMappedViewAccessor view;
    private unsafe byte* memory;

    private unsafe ApoTransport(string name, bool writable)
    {
        mapping = MemoryMappedFile.OpenExisting(name,
            writable ? MemoryMappedFileRights.ReadWrite : MemoryMappedFileRights.Read);
        try
        {
            view = mapping.CreateViewAccessor(0, Data + Capacity * 8,
                writable ? MemoryMappedFileAccess.ReadWrite : MemoryMappedFileAccess.Read);
            try
            {
                view.SafeMemoryMappedViewHandle.AcquirePointer(ref memory);
                if (Volatile.Read(ref *(int*)memory) != Magic)
                    throw new IOException("音频处理组件的通信版本不匹配。");
            }
            catch
            {
                if (memory != null)
                    view.SafeMemoryMappedViewHandle.ReleasePointer();
                view.Dispose();
                throw;
            }
        }
        catch
        {
            mapping.Dispose();
            throw;
        }
    }

    public static ApoTransport? TryOpen(Guid endpoint, bool writable = false)
    {
        try
        {
            return new ApoTransport(@"Global\VMIC.Audio.v1." + endpoint.ToString("B").ToUpperInvariant(), writable);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    private unsafe long Get(int offset) => Volatile.Read(ref *(long*)(memory + offset));
    private unsafe void Set(int offset, long value) => Volatile.Write(ref *(long*)(memory + offset), value);
    public long ProcessingHeartbeat => Get(Heartbeat);
    public long Acknowledged => Get(Consumed);
    public long WritePosition => Get(Written);

    public unsafe void SetGain(int gain) => Volatile.Write(ref *(int*)(memory + Gain), gain);

    public long StartOrStop()
    {
        long generation = Get(Generation) & ~1L;
        Set(Generation, generation + 1);
        long start = Get(Written);
        Set(Start, start);
        Set(WriterHeartbeat, Environment.TickCount64);
        Set(Generation, generation + 2);
        return start;
    }

    public unsafe void Write(float[] samples, int frames)
    {
        long position = Get(Written);
        int index = (int)(position % Capacity);
        int first = Math.Min(frames, Capacity - index);
        samples.AsSpan(0, first * 2).CopyTo(new Span<float>(memory + Data + index * 8, first * 2));
        int remaining = frames - first;
        if (remaining > 0)
            samples.AsSpan(first * 2, remaining * 2).CopyTo(new Span<float>(memory + Data, remaining * 2));

        Set(WriterHeartbeat, Environment.TickCount64);
        Set(Written, position + frames);
    }

    public unsafe void Dispose()
    {
        if (memory == null)
            return;

        view.SafeMemoryMappedViewHandle.ReleasePointer();
        memory = null;
        view.Dispose();
        mapping.Dispose();
    }
}

internal static class AudioPlayback
{
    public static async Task WaitForApoAsync(Guid endpoint, WasapiCapture capture, CancellationToken token)
    {
        var stopped = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnStopped(object? sender, StoppedEventArgs args) => stopped.TrySetResult(args.Exception);
        capture.RecordingStopped += OnStopped;
        try
        {
            long baseline;
            using (var previous = ApoTransport.TryOpen(endpoint))
                baseline = previous?.ProcessingHeartbeat ?? 0;
            capture.StartRecording();
            long deadline = Environment.TickCount64 + 1500;
            while (Environment.TickCount64 < deadline)
            {
                token.ThrowIfCancellationRequested();
                if (stopped.Task.IsCompleted)
                    throw (await stopped.Task) ?? new IOException("Windows 已关闭麦克风音频流。");

                using var transport = ApoTransport.TryOpen(endpoint);
                if (transport is not null && transport.ProcessingHeartbeat != baseline)
                    return;
                await Task.WhenAny(stopped.Task, Task.Delay(50, token));
            }
            token.ThrowIfCancellationRequested();
            throw new IOException("麦克风已打开，但 Windows 音频引擎未启动 VMIC APO。");
        }
        finally
        {
            capture.RecordingStopped -= OnStopped;
        }
    }

    public static ISampleProvider StereoAt48k(MediaFoundationReader reader, AudioRange? range = null,
                                              CancellationToken token = default)
    {
        ISampleProvider samples = reader.ToSampleProvider();
        if (range is { } clip)
        {
            int rate = reader.WaveFormat.SampleRate;
            int channels = reader.WaveFormat.Channels;
            long start = (long)Math.Round(clip.Start * rate);
            long end = (long)Math.Round(clip.End * rate);
            // Media Foundation can seek to a nearby compressed frame. Count decoded samples for exact cuts.
            if (start > 0)
                SkipSamples(samples, start * channels, token);
            samples = new ClipSamples(samples, (end - start) * channels);
        }
        samples = samples.WaveFormat.Channels switch
        {
            1 => new MonoToStereoSampleProvider(samples),
            2 => samples,
            _ => new Downmix(samples)
        };
        return samples.WaveFormat.SampleRate == ApoTransport.SampleRate
            ? samples
            : new WdlResamplingSampleProvider(samples, ApoTransport.SampleRate);
    }

    internal static float CompensationFactor(float deviceDb, int strength) =>
        deviceDb > 0 && float.IsFinite(deviceDb) && strength > 0
            ? MathF.Pow(10f, -deviceDb * strength / 2000f)
            : 1f;

    public static Task InjectAsync(Microphone microphone, string path, Func<int> volume, Func<int> compensation,
                                   IProgress<double> progress, CancellationToken token, AudioRange? range = null) =>
        Task.Run(() =>
        {
            using var transport = ApoTransport.TryOpen(microphone.Endpoint, writable: true)
                ?? throw new IOException("麦克风 APO 尚未加载。请先检测连接。");
            using var reader = new MediaFoundationReader(path);
            var samples = StereoAt48k(reader, range, token);
            using var enumerator = new MMDeviceEnumerator();
            using var device = enumerator.GetDevice(microphone.Id);
            float deviceDb = 0;
            long nextLevelRead = 0;
            float[] block = new float[1920];
            long heartbeat = transport.ProcessingHeartbeat;
            long lastProcessed = Environment.TickCount64;
            const int lookAhead = 3840;
            transport.SetGain(volume());
            long start = transport.StartOrStop();

            try
            {
                bool finished = false;
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    long sent = transport.WritePosition;
                    long acknowledged = Math.Max(start, Math.Min(sent, transport.Acknowledged));
                    if (finished && acknowledged == sent)
                        break;
                    if (heartbeat != transport.ProcessingHeartbeat)
                    {
                        heartbeat = transport.ProcessingHeartbeat;
                        lastProcessed = Environment.TickCount64;
                    }
                    if (Environment.TickCount64 - lastProcessed > 1350)
                        throw new IOException("麦克风音频流已停止。请让语音应用打开同一支麦克风。");

                    transport.SetGain(volume());
                    int frames = (int)Math.Min(block.Length / 2, lookAhead - (sent - acknowledged));
                    if (!finished && frames > 0)
                    {
                        int count = samples.Read(block, 0, frames * 2);
                        finished = count == 0;
                        if (count > 0)
                        {
                            int strength = compensation();
                            if (strength > 0 && Environment.TickCount64 >= nextLevelRead)
                            {
                                try { deviceDb = device.AudioEndpointVolume.MasterVolumeLevel; }
                                catch (System.Runtime.InteropServices.COMException) { deviceDb = 0; }
                                nextLevelRead = Environment.TickCount64 + 250;
                            }
                            // The APO gain is an integer percentage. Apply fractional attenuation before mixing.
                            float factor = CompensationFactor(deviceDb, strength);
                            if (factor != 1f)
                                for (int i = 0; i < count; i++)
                                    block[i] *= factor;
                            transport.Write(block, count / 2);
                        }
                    }

                    progress.Report((double)(acknowledged - start) / ApoTransport.SampleRate);
                    token.WaitHandle.WaitOne(8);
                }
                progress.Report((double)(transport.WritePosition - start) / ApoTransport.SampleRate);
            }
            finally
            {
                transport.StartOrStop();
            }
        }, token);

    public static async Task PreviewAsync(string path, Func<int> volume, IProgress<double>? progress,
                                          CancellationToken token, AudioRange? range = null)
    {
        using var reader = new MediaFoundationReader(path);
        var samples = range is null
            ? StereoAt48k(reader)
            : await Task.Run(() => StereoAt48k(reader, range, token), token);
        token.ThrowIfCancellationRequested();
        using var enumerator = new MMDeviceEnumerator();
        using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        using var output = new WasapiOut(device, AudioClientShareMode.Shared, true, 40);
        var gain = new VolumeSampleProvider(samples) { Volume = volume() / 100f };
        var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        output.PlaybackStopped += (_, args) =>
        {
            if (args.Exception is { } failure)
                complete.TrySetException(failure);
            else
                complete.TrySetResult();
        };
        output.Init(gain.ToWaveProvider());
        output.Play();
        try
        {
            var started = System.Diagnostics.Stopwatch.StartNew();
            double duration = range?.Length ?? reader.TotalTime.TotalSeconds;
            while (!complete.Task.IsCompleted)
            {
                gain.Volume = volume() / 100f;
                progress?.Report(Math.Clamp(started.Elapsed.TotalSeconds, 0, duration));
                await Task.WhenAny(complete.Task, Task.Delay(35, token));
                token.ThrowIfCancellationRequested();
            }
            await complete.Task;
        }
        finally
        {
            output.Stop();
        }
    }

    private static void SkipSamples(ISampleProvider samples, long remaining, CancellationToken token)
    {
        float[] buffer = new float[4096 * samples.WaveFormat.Channels];
        while (remaining > 0)
        {
            token.ThrowIfCancellationRequested();
            int read = samples.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
            if (read == 0)
                return;
            remaining -= read;
        }
    }

    private sealed class ClipSamples(ISampleProvider source, long sampleCount) : ISampleProvider
    {
        private long remaining = sampleCount;

        public WaveFormat WaveFormat => source.WaveFormat;

        public int Read(float[] buffer, int offset, int count)
        {
            int available = (int)Math.Min(count, remaining);
            if (available <= 0)
                return 0;

            int read = source.Read(buffer, offset, available);
            remaining -= read;
            return read;
        }
    }

    private sealed class Downmix(ISampleProvider input) : ISampleProvider
    {
        private readonly int channels = input.WaveFormat.Channels;
        private float[] buffer = [];
        public WaveFormat WaveFormat { get; } =
            WaveFormat.CreateIeeeFloatWaveFormat(input.WaveFormat.SampleRate, 2);

        public int Read(float[] output, int offset, int count)
        {
            int required = count / 2 * channels;
            if (buffer.Length < required)
                buffer = new float[required];

            int frames = input.Read(buffer, 0, required) / channels;
            for (int frame = 0; frame < frames; frame++)
            {
                int start = frame * channels;
                float ambient = 0;
                for (int channel = 2; channel < channels; channel++)
                    ambient += buffer[start + channel];

                ambient *= 0.35f / (channels - 2);
                output[offset + frame * 2] = buffer[start] * 0.65f + ambient;
                output[offset + frame * 2 + 1] = buffer[start + 1] * 0.65f + ambient;
            }
            return frames * 2;
        }
    }
}

