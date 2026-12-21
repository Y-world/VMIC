using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using NAudio.Wave;

namespace Vmic;

public sealed record AudioRange(double Start, double End)
{
    [JsonIgnore]
    public double Length => End - Start;
}

public sealed record Sound(string Path, string Name, double Seconds, bool Demo = false,
                           SoundShortcut? Shortcut = null, int Volume = 100,
                           [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Category = null,
                           [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AudioRange? Trim = null)
{
    public const string Uncategorized = "未分类";

    [JsonIgnore]
    public string DefaultCategory => Demo ? "内置音效" : Uncategorized;

    [JsonIgnore]
    public string CategoryName => string.IsNullOrWhiteSpace(Category) ? DefaultCategory : Category.Trim();

    [JsonIgnore]
    public double PlaybackSeconds => Trim?.Length ?? Seconds;

    [JsonIgnore]
    public string Duration => PlaybackSeconds < 10
        ? $"{PlaybackSeconds:0.0} 秒"
        : TimeSpan.FromSeconds(PlaybackSeconds).ToString(PlaybackSeconds >= 3600 ? @"h\:mm\:ss" : @"m\:ss");
}

internal sealed class Library
{
    public List<Sound> Sounds { get; set; } = [];
    public List<string> Categories { get; set; } = [];
    public HashSet<string> DisabledCategories { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Guid? Microphone { get; set; }
    public int Volume { get; set; } = 70;
    public bool CompensationEnabled { get; set; } = true;
    public int CompensationStrength { get; set; } = 100;

    public static string DirectoryPath { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VMIC");
    private static string SettingsPath => Path.Combine(DirectoryPath, "library.json");

    public static Library Load()
    {
        Directory.CreateDirectory(DirectoryPath);
        if (File.Exists(SettingsPath))
        {
            var saved = JsonSerializer.Deserialize<Library>(File.ReadAllText(SettingsPath)) ?? new Library();
            saved.Categories ??= [];
            saved.DisabledCategories = new HashSet<string>(saved.DisabledCategories ?? [], StringComparer.OrdinalIgnoreCase);
            var names = saved.CategoryNames();
            if (!saved.Categories.Contains(Sound.Uncategorized, StringComparer.OrdinalIgnoreCase))
                names = names.OrderBy(name => name == Sound.Uncategorized)
                    .ThenBy(name => name, StringComparer.CurrentCultureIgnoreCase);
            saved.Categories = names.ToList();
            return saved;
        }

        var library = new Library();
        library.Sounds.Add(CreateDemo("Soft Chime", "轻提示", [660, 880, 1108], 1.22));
        library.Sounds.Add(CreateDemo("Pixel Pop", "像素确认", [392, 523, 784], 0.92));
        library.Sounds.Add(CreateDemo("Low Pulse", "低频脉冲", [165, 147, 110], 1.45));
        library.RememberCategory("内置音效");
        library.Categories.Add(Sound.Uncategorized);
        return library;
    }

    public IEnumerable<string> CategoryNames() =>
        Categories.Concat(Sounds.Select(sound => sound.CategoryName)).Append(Sound.Uncategorized)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase);

    public bool RememberCategory(string name)
    {
        if (name == Sound.Uncategorized || Categories.Contains(name, StringComparer.OrdinalIgnoreCase))
            return false;

        int uncategorized = Categories.IndexOf(Sound.Uncategorized);
        Categories.Insert(uncategorized >= 0 ? uncategorized : Categories.Count, name);
        return true;
    }

    public bool IsCategoryEnabled(string name) => !DisabledCategories.Contains(name);

    public ILookup<SoundShortcut, Sound> ActiveShortcuts() => Sounds
        .Where(sound => sound.Shortcut is { IsValid: true } && IsCategoryEnabled(sound.CategoryName))
        .ToLookup(sound => sound.Shortcut!);

    public IEnumerable<IGrouping<SoundShortcut, Sound>> ConflictingShortcuts() =>
        ActiveShortcuts().Where(group => group.Skip(1).Any());

    public void Save()
    {
        Directory.CreateDirectory(DirectoryPath);
        string staging = SettingsPath + ".tmp";
        File.WriteAllText(staging, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(staging, SettingsPath, true);
    }

    public static Sound Inspect(string path)
    {
        using var reader = new MediaFoundationReader(path);
        ISampleProvider samples = AudioPlayback.StereoAt48k(reader);
        if (reader.TotalTime <= TimeSpan.Zero || samples.Read(new float[480], 0, 480) == 0)
            throw new InvalidDataException("文件里没有可解码的音频。");

        return new Sound(path, System.IO.Path.GetFileNameWithoutExtension(path), reader.TotalTime.TotalSeconds);
    }

    private static Sound CreateDemo(string key, string name, int[] notes, double duration)
    {
        string path = Path.Combine(DirectoryPath, key + ".wav");
        if (File.Exists(path))
            return new Sound(path, name, duration, Demo: true);

        const int rate = ApoTransport.SampleRate;
        using (var wave = new WaveFileWriter(path + ".tmp", new WaveFormat(rate, 16, 1)))
        {
            for (int frame = 0; frame < (int)(duration * rate); frame++)
            {
                double time = frame / (double)rate;
                double sample = 0;
                for (int note = 0; note < notes.Length; note++)
                {
                    double elapsed = time - note * duration * 0.19;
                    if (elapsed < 0) continue;

                    double phase = elapsed * notes[note] * Math.Tau;
                    double envelope = Math.Min(1, elapsed * 90) * Math.Exp(-elapsed * 8 / duration);
                    sample += envelope * (Math.Sin(phase) + Math.Sin(phase * 2) * 0.12) * 0.27;
                }
                wave.WriteSample((float)sample);
            }
        }
        File.Move(path + ".tmp", path, true);
        return new Sound(path, name, duration, Demo: true);
    }
}

public sealed record SoundCategory(string Name, int Count, bool IsEnabled = true, bool HasShortcutConflict = false)
{
    public string CountLabel => $"{Count} 个音效";
    public bool CanRename => Name != Sound.Uncategorized;
    public bool CanDelete => CanRename;
}

public sealed record SoundRow(Sound Sound, bool HasShortcutConflict);
