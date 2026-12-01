using Avalonia.Input;

namespace ProxmoxDesk.Vnc;

/// <summary>Maps Avalonia keys to X11 keysyms as used by the RFB protocol.</summary>
public static class KeySyms
{
    public const uint BackSpace = 0xff08, Tab = 0xff09, Return = 0xff0d, Escape = 0xff1b, Delete = 0xffff;
    public const uint Home = 0xff50, Left = 0xff51, Up = 0xff52, Right = 0xff53, Down = 0xff54, PageUp = 0xff55, PageDown = 0xff56, End = 0xff57;
    public const uint Insert = 0xff63, Pause = 0xff13, ScrollLock = 0xff14, SysReq = 0xff15, Print = 0xff61, Menu = 0xff67, NumLock = 0xff7f;
    public const uint ShiftL = 0xffe1, ShiftR = 0xffe2, ControlL = 0xffe3, ControlR = 0xffe4, CapsLock = 0xffe5;
    public const uint AltL = 0xffe9, AltR = 0xffea, SuperL = 0xffeb, SuperR = 0xffec;
    public const uint F1 = 0xffbe;

    public static uint FromChar(char c)
    {
        if (c == '\r') return Return;
        if (c == '\t') return Tab;
        if (c == '\b') return BackSpace;
        if (c >= 0x20 && c <= 0xff) return c;     // Latin-1 maps 1:1
        return 0x01000000u + c;                  // Unicode keysym
    }

    /// <summary>Returns the keysym for a key event, or 0 if it can't be mapped.</summary>
    public static uint FromKeyEvent(KeyEventArgs e)
    {
        var special = FromKey(e.Key);
        if (special != 0) return special;

        // Printable keys: prefer the produced symbol so the guest receives the right character for the user's layout.
        var sym = e.KeySymbol;
        if (!string.IsNullOrEmpty(sym) && sym.Length == 1 && !char.IsControl(sym[0]))
            return FromChar(sym[0]);

        // With Ctrl held, KeySymbol may be a control char or empty: fall back to the key itself.
        if (e.Key >= Key.A && e.Key <= Key.Z)
        {
            var ch = (char)('a' + (e.Key - Key.A));
            return (e.KeyModifiers & KeyModifiers.Shift) != 0 ? char.ToUpperInvariant(ch) : ch;
        }
        if (e.Key >= Key.D0 && e.Key <= Key.D9) return (uint)('0' + (e.Key - Key.D0));
        return e.Key switch
        {
            Key.OemMinus => '-', Key.OemPlus => '=', Key.OemComma => ',', Key.OemPeriod => '.',
            Key.OemQuestion => '/', Key.OemSemicolon => ';', Key.OemQuotes => '\'', Key.OemOpenBrackets => '[',
            Key.OemCloseBrackets => ']', Key.OemPipe => '\\', Key.OemTilde => '`',
            _ => 0,
        };
    }

    private static uint FromKey(Key key)
    {
        if (key >= Key.F1 && key <= Key.F24) return F1 + (uint)(key - Key.F1);
        return key switch
        {
            Key.Back => BackSpace,
            Key.Tab => Tab,
            Key.Enter => Return,
            Key.Escape => Escape,
            Key.Delete => Delete,
            Key.Home => Home,
            Key.End => End,
            Key.PageUp => PageUp,
            Key.PageDown => PageDown,
            Key.Left => Left,
            Key.Right => Right,
            Key.Up => Up,
            Key.Down => Down,
            Key.Insert => Insert,
            Key.Pause => Pause,
            Key.Scroll => ScrollLock,
            Key.PrintScreen => Print,
            Key.Apps => Menu,
            Key.NumLock => NumLock,
            Key.CapsLock => CapsLock,
            Key.LeftShift => ShiftL,
            Key.RightShift => ShiftR,
            Key.LeftCtrl => ControlL,
            Key.RightCtrl => ControlR,
            Key.LeftAlt => AltL,
            Key.RightAlt => AltR,
            Key.LWin => SuperL,
            Key.RWin => SuperR,
            Key.Space => ' ',
            _ => 0,
        };
    }
}
