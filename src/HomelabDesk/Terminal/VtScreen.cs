using System.Text;

namespace ProxmoxDesk.Terminal;

[Flags]
public enum CellAttr : byte { None = 0, Bold = 1, Dim = 2, Italic = 4, Underline = 8, Inverse = 16, Hidden = 32, Strike = 64 }

/// <summary>One character cell. Colors: -1 = default, 0..255 = palette, 0x1000000 | RRGGBB = true colour.</summary>
public struct Cell
{
    public int Ch;
    public int Fg;
    public int Bg;
    public CellAttr Attr;
    public static readonly Cell Blank = new() { Ch = ' ', Fg = -1, Bg = -1 };
    public bool SameStyle(in Cell o) => Fg == o.Fg && Bg == o.Bg && Attr == o.Attr;
}

/// <summary>
/// An xterm-compatible terminal screen: parses the byte stream from the server (UTF-8, C0 controls, ESC/CSI/OSC sequences)
/// into a grid of cells with scrollback, scroll regions, the alternate screen and 16/256/true colours.
/// </summary>
public sealed class VtScreen
{
    public const int MaxScrollback = 5000;

    private Cell[][] _main, _alt;
    private Cell[][] _lines;
    private readonly List<Cell[]> _scrollback = new();
    private bool[] _tabs = Array.Empty<bool>();
    private readonly Decoder _utf8 = new UTF8Encoding(false).GetDecoder();
    private readonly char[] _chars = new char[8192];

    public int Cols { get; private set; }
    public int Rows { get; private set; }
    public int CursorX { get; private set; }
    public int CursorY { get; private set; }
    public bool CursorVisible { get; private set; } = true;
    public bool AppCursorKeys { get; private set; }
    public bool BracketedPaste { get; private set; }
    public bool AltScreen { get; private set; }
    public string Title { get; private set; } = "";
    public IReadOnlyList<Cell[]> Scrollback => _scrollback;
    /// <summary>Incremented on every change, so the view knows when to redraw.</summary>
    public long Version { get; private set; }

    /// <summary>Answers the terminal must send back (device attributes, cursor position).</summary>
    public event Action<string>? Reply;
    public event Action? Bell;

    private int _fg = -1, _bg = -1;
    private CellAttr _attr;
    private int _top, _bottom;
    private bool _wrapPending, _autoWrap = true, _originMode, _insertMode;
    private bool _g0Lines, _g1Lines, _useG1;
    private (int X, int Y, int Fg, int Bg, CellAttr Attr, bool Origin, bool G0, bool G1, bool UseG1) _saved;
    private (int X, int Y) _savedMainCursor;
    private int _lastChar = ' ';

    public VtScreen(int cols, int rows)
    {
        Cols = Math.Max(2, cols); Rows = Math.Max(2, rows);
        _main = NewLines(Rows, Cols); _alt = NewLines(Rows, Cols); _lines = _main;
        _bottom = Rows - 1;
        ResetTabs();
    }

    private static Cell[][] NewLines(int rows, int cols)
    {
        var l = new Cell[rows][];
        for (int i = 0; i < rows; i++) l[i] = NewLine(cols);
        return l;
    }

    private static Cell[] NewLine(int cols, Cell? fill = null)
    {
        var c = new Cell[cols];
        Array.Fill(c, fill ?? Cell.Blank);
        return c;
    }

    private Cell BlankCell => new() { Ch = ' ', Fg = -1, Bg = _bg, Attr = CellAttr.None };

    private void ResetTabs()
    {
        _tabs = new bool[Cols];
        for (int i = 8; i < Cols; i += 8) _tabs[i] = true;
    }

    public Cell[] Line(int row) => _lines[row];

    // ------------------------------------------------------------ resize

    public void Resize(int cols, int rows)
    {
        cols = Math.Max(2, cols); rows = Math.Max(2, rows);
        if (cols == Cols && rows == Rows) return;
        _main = ResizeBuffer(_main, cols, rows, !AltScreen);
        _alt = ResizeBuffer(_alt, cols, rows, false);
        _lines = AltScreen ? _alt : _main;
        Cols = cols; Rows = rows;
        _top = 0; _bottom = rows - 1;
        CursorX = Math.Min(CursorX, cols - 1);
        CursorY = Math.Min(CursorY, rows - 1);
        _wrapPending = false;
        ResetTabs();
        Version++;
    }

    private Cell[][] ResizeBuffer(Cell[][] buf, int cols, int rows, bool keepInScrollback)
    {
        var lines = buf.Select(l => FitLine(l, cols)).ToList();
        // shrinking: push lines off the top (into scrollback) so the cursor stays on screen
        while (lines.Count > rows)
        {
            if (CursorY >= rows && ReferenceEquals(buf, _lines))
            {
                if (keepInScrollback) PushScrollback(lines[0]);
                lines.RemoveAt(0); CursorY--;
            }
            else lines.RemoveAt(lines.Count - 1);
        }
        while (lines.Count < rows) lines.Add(NewLine(cols));
        return lines.ToArray();
    }

    private static Cell[] FitLine(Cell[] l, int cols)
    {
        if (l.Length == cols) return l;
        var n = NewLine(cols);
        Array.Copy(l, n, Math.Min(cols, l.Length));
        return n;
    }

    private void PushScrollback(Cell[] line)
    {
        _scrollback.Add(line);
        if (_scrollback.Count > MaxScrollback) _scrollback.RemoveRange(0, _scrollback.Count - MaxScrollback);
    }

    // ------------------------------------------------------------ input

    private enum State { Ground, Esc, EscIntermediate, Csi, Osc, OscEsc, Charset, Dcs, DcsEsc }
    private State _state;
    private readonly StringBuilder _params = new();
    private char _private, _intermediate, _charsetSlot;
    private readonly StringBuilder _osc = new();

    public void Feed(ReadOnlySpan<byte> data)
    {
        while (data.Length > 0)
        {
            var take = Math.Min(data.Length, 4096);
            var n = _utf8.GetChars(data[..take], _chars, false);
            for (int i = 0; i < n; i++)
            {
                int c = _chars[i];
                if (char.IsHighSurrogate(_chars[i]) && i + 1 < n && char.IsLowSurrogate(_chars[i + 1]))
                {
                    c = char.ConvertToUtf32(_chars[i], _chars[i + 1]); i++;
                }
                Process(c);
            }
            data = data[take..];
        }
        Version++;
    }

    private void Process(int c)
    {
        switch (_state)
        {
            case State.Ground:
                if (c < 0x20 || c == 0x7F) Control(c);
                else Print(c);
                return;
            case State.Esc: Escape(c); return;
            case State.EscIntermediate:
                if (c >= 0x30) _state = State.Ground;   // e.g. ESC # 8, ESC % G: ignored
                return;
            case State.Charset:
                var lines = c == '0';
                if (_charsetSlot == '(') _g0Lines = lines; else if (_charsetSlot == ')') _g1Lines = lines;
                _state = State.Ground;
                return;
            case State.Csi:
                if (c is >= '0' and <= '9' or ';' or ':') { _params.Append((char)c); return; }
                if (c is '?' or '>' or '<' or '=') { _private = (char)c; return; }
                if (c is >= 0x20 and <= 0x2F) { _intermediate = (char)c; return; }
                if (c < 0x20) { Control(c); return; }
                _state = State.Ground;
                Csi((char)c);
                return;
            case State.Osc:
                if (c == 7) { Osc(); _state = State.Ground; }
                else if (c == 0x1B) _state = State.OscEsc;
                else if (_osc.Length < 4096) _osc.Append(char.ConvertFromUtf32(c));
                return;
            case State.OscEsc:
                Osc(); _state = c == '\\' ? State.Ground : State.Ground;
                return;
            case State.Dcs:
                if (c == 0x1B) _state = State.DcsEsc;
                else if (c == 7) _state = State.Ground;
                return;
            case State.DcsEsc:
                _state = c == '\\' ? State.Ground : State.Dcs;
                return;
        }
    }

    private void Control(int c)
    {
        switch (c)
        {
            case 0x07: Bell?.Invoke(); break;
            case 0x08: if (CursorX > 0) CursorX--; _wrapPending = false; break;
            case 0x09: Tab(1); break;
            case 0x0A or 0x0B or 0x0C: LineFeed(); break;
            case 0x0D: CursorX = 0; _wrapPending = false; break;
            case 0x0E: _useG1 = true; break;
            case 0x0F: _useG1 = false; break;
            case 0x1B: _state = State.Esc; _params.Clear(); _private = '\0'; _intermediate = '\0'; break;
        }
    }

    private void Escape(int c)
    {
        _state = State.Ground;
        switch (c)
        {
            case '[': _state = State.Csi; _params.Clear(); _private = '\0'; _intermediate = '\0'; break;
            case ']': _state = State.Osc; _osc.Clear(); break;
            case 'P': _state = State.Dcs; break;
            case '(' or ')' or '*' or '+': _charsetSlot = (char)c; _state = State.Charset; break;
            case '#' or '%' or ' ': _state = State.EscIntermediate; break;
            case '7': SaveCursor(); break;
            case '8': RestoreCursor(); break;
            case 'D': LineFeed(); break;
            case 'E': CursorX = 0; LineFeed(); break;
            case 'M': ReverseIndex(); break;
            case 'H': if (CursorX < Cols) _tabs[CursorX] = true; break;
            case 'c': FullReset(); break;
            case '=' or '>': break;   // keypad modes
            case '\\': break;         // stray ST
        }
    }

    private void Osc()
    {
        var s = _osc.ToString();
        var semi = s.IndexOf(';');
        if (semi > 0 && s[..semi] is "0" or "2") Title = s[(semi + 1)..];
    }

    // ------------------------------------------------------------ printing

    private static readonly Dictionary<int, int> LineDrawing = new()
    {
        ['`'] = '◆', ['a'] = '▒', ['f'] = '°', ['g'] = '±', ['j'] = '┘', ['k'] = '┐', ['l'] = '┌', ['m'] = '└', ['n'] = '┼',
        ['o'] = '⎺', ['p'] = '⎻', ['q'] = '─', ['r'] = '⎼', ['s'] = '⎽', ['t'] = '├', ['u'] = '┤', ['v'] = '┴', ['w'] = '┬',
        ['x'] = '│', ['y'] = '≤', ['z'] = '≥', ['{'] = 'π', ['|'] = '≠', ['}'] = '£', ['~'] = '·',
    };

    private void Print(int c)
    {
        if ((_useG1 ? _g1Lines : _g0Lines) && LineDrawing.TryGetValue(c, out var mapped)) c = mapped;
        var wide = IsWide(c);
        if (_wrapPending || (wide && CursorX == Cols - 1))
        {
            if (_autoWrap) { CursorX = 0; LineFeed(); }
            _wrapPending = false;
        }
        var line = _lines[CursorY];
        if (_insertMode) Array.Copy(line, CursorX, line, CursorX + 1, Cols - CursorX - 1);
        line[CursorX] = new Cell { Ch = c, Fg = _fg, Bg = _bg, Attr = _attr };
        _lastChar = c;
        if (wide && CursorX + 1 < Cols) line[CursorX + 1] = new Cell { Ch = 0, Fg = _fg, Bg = _bg, Attr = _attr };
        var adv = wide ? 2 : 1;
        if (CursorX + adv >= Cols) { CursorX = Cols - 1; _wrapPending = true; }
        else CursorX += adv;
    }

    private static bool IsWide(int c) =>
        c >= 0x1100 && (c <= 0x115F || c is >= 0x2E80 and <= 0xA4CF and not 0x303F || c is >= 0xAC00 and <= 0xD7A3 ||
                        c is >= 0xF900 and <= 0xFAFF || c is >= 0xFE30 and <= 0xFE4F || c is >= 0xFF00 and <= 0xFF60 ||
                        c is >= 0xFFE0 and <= 0xFFE6 || c is >= 0x1F300 and <= 0x1F64F || c is >= 0x1F900 and <= 0x1F9FF ||
                        c is >= 0x20000 and <= 0x3FFFD);

    private void LineFeed()
    {
        _wrapPending = false;
        if (CursorY == _bottom) ScrollUp(1);
        else if (CursorY < Rows - 1) CursorY++;
    }

    private void ReverseIndex()
    {
        _wrapPending = false;
        if (CursorY == _top) ScrollDown(1);
        else if (CursorY > 0) CursorY--;
    }

    private void ScrollUp(int n)
    {
        n = Math.Min(n, _bottom - _top + 1);
        for (int i = 0; i < n; i++)
        {
            var gone = _lines[_top];
            if (!AltScreen && _top == 0) PushScrollback(gone);
            Array.Copy(_lines, _top + 1, _lines, _top, _bottom - _top);
            _lines[_bottom] = NewLine(Cols, BlankCell);
        }
    }

    private void ScrollDown(int n)
    {
        n = Math.Min(n, _bottom - _top + 1);
        for (int i = 0; i < n; i++)
        {
            Array.Copy(_lines, _top, _lines, _top + 1, _bottom - _top);
            _lines[_top] = NewLine(Cols, BlankCell);
        }
    }

    private void Tab(int n)
    {
        for (int k = 0; k < n; k++)
        {
            do CursorX++; while (CursorX < Cols - 1 && !_tabs[CursorX]);
            if (CursorX >= Cols - 1) { CursorX = Cols - 1; break; }
        }
    }

    // ------------------------------------------------------------ CSI

    private int[] Params(int min, int def)
    {
        var parts = _params.Length == 0 ? Array.Empty<string>() : _params.ToString().Split(';');
        var p = new int[Math.Max(min, parts.Length)];
        for (int i = 0; i < p.Length; i++)
        {
            var s = i < parts.Length ? parts[i].Split(':')[0] : "";
            p[i] = int.TryParse(s, out var v) ? v : def;
        }
        return p;
    }

    private int P(int def = 1) { var p = Params(1, 0)[0]; return p == 0 ? def : p; }

    private void Csi(char f)
    {
        if (_private == '>' || _private == '=' || _private == '<')
        {
            if (f == 'c' && _private == '>') Reply?.Invoke("\x1b[>0;276;0c");
            return;
        }
        if (_intermediate != '\0' && f != 'p') return;   // e.g. CSI SP q (cursor style)
        _wrapPending = f is not ('m' or 'n' or 'c' or 'h' or 'l' or 'r' or 's' or 'u' or 't' or 'g');
        switch (f)
        {
            case '@': { var n = Math.Min(P(), Cols - CursorX); var l = _lines[CursorY]; Array.Copy(l, CursorX, l, CursorX + n, Cols - CursorX - n); for (int i = 0; i < n; i++) l[CursorX + i] = BlankCell; break; }
            case 'A': CursorY = Math.Max(CursorY < _top ? 0 : _top, CursorY - P()); break;
            case 'B' or 'e': CursorY = Math.Min(CursorY > _bottom ? Rows - 1 : _bottom, CursorY + P()); break;
            case 'C' or 'a': CursorX = Math.Min(Cols - 1, CursorX + P()); break;
            case 'D': CursorX = Math.Max(0, CursorX - P()); break;
            case 'E': CursorY = Math.Min(_bottom, CursorY + P()); CursorX = 0; break;
            case 'F': CursorY = Math.Max(_top, CursorY - P()); CursorX = 0; break;
            case 'G' or '`': CursorX = Math.Clamp(P() - 1, 0, Cols - 1); break;
            case 'H' or 'f':
            {
                var p = Params(2, 1);
                var row = Math.Max(1, p[0]) - 1 + (_originMode ? _top : 0);
                CursorY = Math.Clamp(row, 0, _originMode ? _bottom : Rows - 1);
                CursorX = Math.Clamp(Math.Max(1, p[1]) - 1, 0, Cols - 1);
                break;
            }
            case 'I': Tab(P()); break;
            case 'Z': for (int k = 0; k < P(); k++) { do CursorX--; while (CursorX > 0 && !_tabs[CursorX]); if (CursorX < 0) CursorX = 0; } break;
            case 'J': EraseDisplay(Params(1, 0)[0]); break;
            case 'K': EraseLine(Params(1, 0)[0]); break;
            case 'L': if (CursorY >= _top && CursorY <= _bottom) { var t = _top; _top = CursorY; ScrollDown(P()); _top = t; CursorX = 0; } break;
            case 'M': if (CursorY >= _top && CursorY <= _bottom) { var t = _top; _top = CursorY; var n = Math.Min(P(), _bottom - CursorY + 1); for (int i = 0; i < n; i++) { Array.Copy(_lines, _top + 1, _lines, _top, _bottom - _top); _lines[_bottom] = NewLine(Cols, BlankCell); } _top = t; CursorX = 0; } break;
            case 'P': { var n = Math.Min(P(), Cols - CursorX); var l = _lines[CursorY]; Array.Copy(l, CursorX + n, l, CursorX, Cols - CursorX - n); for (int i = Cols - n; i < Cols; i++) l[i] = BlankCell; break; }
            case 'S': ScrollUp(P()); break;
            case 'T': ScrollDown(P()); break;
            case 'X': { var n = Math.Min(P(), Cols - CursorX); for (int i = 0; i < n; i++) _lines[CursorY][CursorX + i] = BlankCell; break; }
            case 'b': for (int i = 0, n = Math.Min(P(), 1000); i < n; i++) Print(_lastChar); break;
            case 'c': if (_private == '\0') Reply?.Invoke("\x1b[?62;22c"); break;
            case 'd': CursorY = Math.Clamp(P() - 1, 0, Rows - 1); break;
            case 'g': if (Params(1, 0)[0] == 3) Array.Fill(_tabs, false); else if (CursorX < Cols) _tabs[CursorX] = false; break;
            case 'h': SetModes(true); break;
            case 'l': SetModes(false); break;
            case 'm': Sgr(); break;
            case 'n':
                var q = Params(1, 0)[0];
                if (q == 5) Reply?.Invoke("\x1b[0n");
                else if (q == 6) Reply?.Invoke($"\x1b[{CursorY + 1 - (_originMode ? _top : 0)};{CursorX + 1}R");
                break;
            case 'r':
            {
                var p = Params(2, 0);
                var top = Math.Max(1, p[0]) - 1;
                var bot = (p[1] == 0 ? Rows : Math.Min(p[1], Rows)) - 1;
                if (bot > top) { _top = top; _bottom = bot; CursorX = 0; CursorY = _originMode ? _top : 0; }
                break;
            }
            case 's': SaveCursor(); break;
            case 'u': RestoreCursor(); break;
            case 'p' when _intermediate == '!': FullReset(); break;   // DECSTR soft reset
        }
    }

    private void SetModes(bool on)
    {
        foreach (var m in Params(1, 0))
        {
            if (_private == '?')
            {
                switch (m)
                {
                    case 1: AppCursorKeys = on; break;
                    case 6: _originMode = on; CursorX = 0; CursorY = on ? _top : 0; break;
                    case 7: _autoWrap = on; break;
                    case 25: CursorVisible = on; break;
                    case 47 or 1047: SwitchScreen(on, false); break;
                    case 1048: if (on) SaveCursor(); else RestoreCursor(); break;
                    case 1049: SwitchScreen(on, true); break;
                    case 2004: BracketedPaste = on; break;
                }
            }
            else if (m == 4) _insertMode = on;
        }
    }

    private void SwitchScreen(bool alt, bool saveCursor)
    {
        if (alt == AltScreen) return;
        if (alt)
        {
            if (saveCursor) _savedMainCursor = (CursorX, CursorY);
            _alt = NewLines(Rows, Cols);
            _lines = _alt;
        }
        else
        {
            _lines = _main;
            if (saveCursor) (CursorX, CursorY) = _savedMainCursor;
        }
        AltScreen = alt;
        _top = 0; _bottom = Rows - 1;
        _wrapPending = false;
    }

    private void EraseDisplay(int mode)
    {
        switch (mode)
        {
            case 0:
                EraseLine(0);
                for (int r = CursorY + 1; r < Rows; r++) _lines[r] = NewLine(Cols, BlankCell);
                break;
            case 1:
                EraseLine(1);
                for (int r = 0; r < CursorY; r++) _lines[r] = NewLine(Cols, BlankCell);
                break;
            case 2:
                // keep what was on screen in the scrollback, like xterm does on "clear"
                if (!AltScreen)
                {
                    var last = Rows - 1;
                    while (last >= 0 && _lines[last].All(c => c.Ch is ' ' or 0)) last--;
                    for (int r = 0; r <= last; r++) PushScrollback(_lines[r]);
                }
                for (int r = 0; r < Rows; r++) _lines[r] = NewLine(Cols, BlankCell);
                break;
            case 3:
                _scrollback.Clear();
                break;
        }
    }

    private void EraseLine(int mode)
    {
        var l = _lines[CursorY];
        int from = mode == 0 ? CursorX : 0, to = mode == 1 ? CursorX : Cols - 1;
        for (int i = from; i <= to && i < Cols; i++) l[i] = BlankCell;
    }

    private void Sgr()
    {
        var p = Params(1, 0);
        for (int i = 0; i < p.Length; i++)
        {
            var v = p[i];
            switch (v)
            {
                case 0: _fg = -1; _bg = -1; _attr = CellAttr.None; break;
                case 1: _attr |= CellAttr.Bold; break;
                case 2: _attr |= CellAttr.Dim; break;
                case 3: _attr |= CellAttr.Italic; break;
                case 4: _attr |= CellAttr.Underline; break;
                case 7: _attr |= CellAttr.Inverse; break;
                case 8: _attr |= CellAttr.Hidden; break;
                case 9: _attr |= CellAttr.Strike; break;
                case 21 or 22: _attr &= ~(CellAttr.Bold | CellAttr.Dim); break;
                case 23: _attr &= ~CellAttr.Italic; break;
                case 24: _attr &= ~CellAttr.Underline; break;
                case 27: _attr &= ~CellAttr.Inverse; break;
                case 28: _attr &= ~CellAttr.Hidden; break;
                case 29: _attr &= ~CellAttr.Strike; break;
                case >= 30 and <= 37: _fg = v - 30; break;
                case 39: _fg = -1; break;
                case >= 40 and <= 47: _bg = v - 40; break;
                case 49: _bg = -1; break;
                case >= 90 and <= 97: _fg = v - 90 + 8; break;
                case >= 100 and <= 107: _bg = v - 100 + 8; break;
                case 38 or 48:
                {
                    int color = -1;
                    if (i + 2 < p.Length && p[i + 1] == 5) { color = p[i + 2] & 255; i += 2; }
                    else if (i + 4 < p.Length && p[i + 1] == 2) { color = 0x1000000 | (p[i + 2] & 255) << 16 | (p[i + 3] & 255) << 8 | (p[i + 4] & 255); i += 4; }
                    if (v == 38) _fg = color; else _bg = color;
                    break;
                }
            }
        }
    }

    private void SaveCursor() => _saved = (CursorX, CursorY, _fg, _bg, _attr, _originMode, _g0Lines, _g1Lines, _useG1);

    private void RestoreCursor()
    {
        (CursorX, CursorY, _fg, _bg, _attr, _originMode, _g0Lines, _g1Lines, _useG1) = _saved;
        CursorX = Math.Min(CursorX, Cols - 1); CursorY = Math.Min(CursorY, Rows - 1);
        _wrapPending = false;
    }

    private void FullReset()
    {
        _fg = _bg = -1; _attr = CellAttr.None;
        _top = 0; _bottom = Rows - 1;
        _autoWrap = true; _originMode = _insertMode = false;
        AppCursorKeys = BracketedPaste = false; CursorVisible = true;
        _g0Lines = _g1Lines = _useG1 = false;
        if (AltScreen) SwitchScreen(false, false);
        for (int r = 0; r < Rows; r++) _lines[r] = NewLine(Cols);
        CursorX = CursorY = 0;
        ResetTabs();
    }

    // ------------------------------------------------------------ text

    /// <summary>Text of a line in "absolute" numbering: 0..Scrollback.Count-1 are history, then the screen rows.</summary>
    public Cell[] AbsLine(int abs) => abs < _scrollback.Count ? _scrollback[abs] : _lines[Math.Clamp(abs - _scrollback.Count, 0, Rows - 1)];
    public int TotalLines => _scrollback.Count + Rows;

    public string GetText(int fromLine, int fromCol, int toLine, int toCol)
    {
        var sb = new StringBuilder();
        for (int l = fromLine; l <= toLine; l++)
        {
            var line = AbsLine(l);
            int a = l == fromLine ? fromCol : 0, b = l == toLine ? toCol : line.Length - 1;
            var row = new StringBuilder();
            for (int i = Math.Max(0, a); i <= b && i < line.Length; i++)
                if (line[i].Ch != 0) row.Append(char.ConvertFromUtf32(line[i].Ch == 0 ? ' ' : line[i].Ch));
            sb.Append(l < toLine ? row.ToString().TrimEnd() : row.ToString());
            if (l < toLine) sb.Append('\n');
        }
        return sb.ToString();
    }
}
