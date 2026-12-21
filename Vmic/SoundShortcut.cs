using System.Text.Json.Serialization;
using System.Windows.Input;

namespace Vmic;

public sealed record SoundShortcut(uint VirtualKey, uint Modifiers)
{
    internal bool IsValid => VirtualKey is > 0 and < 255 &&
        (Modifiers & ~0xFU) == 0 &&
        IsAssignable(KeyInterop.KeyFromVirtualKey((int)VirtualKey));

    internal string Caption
    {
        get
        {
            var parts = new List<string>();
            if ((Modifiers & 2) != 0) parts.Add("Ctrl");
            if ((Modifiers & 1) != 0) parts.Add("Alt");
            if ((Modifiers & 4) != 0) parts.Add("Shift");
            if ((Modifiers & 8) != 0) parts.Add("Win");
            parts.Add(KeyCaption(KeyInterop.KeyFromVirtualKey((int)VirtualKey)));
            return string.Join(" + ", parts);
        }
    }

    internal static bool IsModifier(Key key) => key is
        Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or
        Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin;

    private static bool IsAssignable(Key key) => key is not (Key.None or Key.F12) && !IsModifier(key);

    internal static Key ReadKey(KeyEventArgs args) => args.Key switch
    {
        Key.System => args.SystemKey,
        Key.ImeProcessed => args.ImeProcessedKey,
        Key.DeadCharProcessed => args.DeadCharProcessedKey,
        _ => args.Key
    };

    private static string KeyCaption(Key key) => key switch
    {
        >= Key.D0 and <= Key.D9 => ((int)(key - Key.D0)).ToString(),
        >= Key.NumPad0 and <= Key.NumPad9 => $"小键盘 {key - Key.NumPad0}",
        Key.Add => "小键盘 +",
        Key.Subtract => "小键盘 −",
        Key.Multiply => "小键盘 ×",
        Key.Divide => "小键盘 ÷",
        Key.Decimal => "小键盘 .",
        Key.Return => "Enter",
        Key.Escape => "Esc",
        Key.Back => "Backspace",
        Key.Capital => "Caps Lock",
        Key.Prior => "Page Up",
        Key.Next => "Page Down",
        Key.OemComma => ",",
        Key.OemPeriod => ".",
        Key.OemMinus => "-",
        Key.OemPlus => "=",
        _ => key.ToString()
    };
}
