using System.Runtime.InteropServices;

namespace Vmic;

internal sealed class GlobalSoundHotkeys(nint window) : IDisposable
{
    private const int MaximumId = 0xBFFF;
    private const uint NoRepeat = 0x4000;
    private readonly Dictionary<int, (string Path, SoundShortcut Shortcut)> registered = [];
    private readonly Dictionary<string, int> idsByPath = new(StringComparer.OrdinalIgnoreCase);
    private int lastId;

    public bool IsRegistered(string path) => idsByPath.ContainsKey(path);

    public void Synchronize(IEnumerable<Sound> sounds)
    {
        var desired = new Dictionary<string, SoundShortcut>(StringComparer.OrdinalIgnoreCase);
        foreach (var sound in sounds)
            if (sound.Shortcut is { } shortcut)
                desired.TryAdd(sound.Path, shortcut);

        foreach (var binding in registered.Values.ToArray())
            if (!desired.TryGetValue(binding.Path, out var shortcut) || shortcut != binding.Shortcut)
                Remove(binding.Path);

        foreach (var (path, shortcut) in desired)
            if (!IsRegistered(path))
                TryRegister(path, shortcut);
    }

    public bool TryRegister(string path, SoundShortcut shortcut)
    {
        if (!shortcut.IsValid || idsByPath.ContainsKey(path) || registered.Count == MaximumId)
            return false;

        do
        {
            lastId = lastId == MaximumId ? 1 : lastId + 1;
        } while (registered.ContainsKey(lastId));

        if (!RegisterHotKey(window, lastId, shortcut.Modifiers | NoRepeat, shortcut.VirtualKey))
            return false;

        registered.Add(lastId, (path, shortcut));
        idsByPath.Add(path, lastId);
        return true;
    }

    public void Remove(string path)
    {
        if (!idsByPath.Remove(path, out int id))
            return;

        UnregisterHotKey(window, id);
        registered.Remove(id);
    }

    public string? GetTarget(nint id, nint data)
    {
        if (!registered.TryGetValue(id.ToInt32(), out var binding))
            return null;

        uint keyData = unchecked((uint)data.ToInt64());
        return (keyData & 0xF) == binding.Shortcut.Modifiers && (keyData >> 16) == binding.Shortcut.VirtualKey
            ? binding.Path
            : null;
    }

    public void Clear()
    {
        foreach (int id in registered.Keys)
            UnregisterHotKey(window, id);
        registered.Clear();
        idsByPath.Clear();
    }

    public void Dispose() => Clear();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(nint window, int id, uint modifiers, uint key);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(nint window, int id);
}
