using System.Text;
using Console.Lib;

namespace LALR.CC.Tui.Tests;

/// <summary>
/// A terminal with no console behind it: it hands the app a script of keys and mouse events, and keeps what the app draws as rows of
/// characters. A step of the script may also look at the screen; it runs when the app asks for the next input, which it does once it has
/// drawn what the one before changed.
/// </summary>
internal sealed class ScriptedTerminal : IVirtualTerminal
{
    private readonly Queue<object> _script = new();
    private readonly char[][] _rows;
    private readonly int _width;
    private int _column;
    private int _row;

    public ScriptedTerminal(int width = 160, int height = 24)
    {
        _width = width;
        _rows = new char[height][];
        Clear();
    }

    // ---- The script ----

    public ScriptedTerminal Key(ConsoleKey key, ConsoleModifiers modifiers = default)
    {
        _script.Enqueue(new ConsoleInputEvent(null, key, modifiers));
        return this;
    }

    public ScriptedTerminal Type(string text)
    {
        foreach (var rune in text.EnumerateRunes())
        {
            _script.Enqueue(new ConsoleInputEvent(null, ConsoleKey.None, default, rune));
        }

        return this;
    }

    public ScriptedTerminal Mouse(int column, int row, int button = 0, bool release = false, bool motion = false)
    {
        // The terminal reports pixels, as VirtualTerminal does.
        var (cellWidth, cellHeight) = ((int)CellSize.Width, (int)CellSize.Height);
        _script.Enqueue(new ConsoleInputEvent(new MouseEvent(button, (column * cellWidth) + 1, (row * cellHeight) + 1, release) { IsMotion = motion }, ConsoleKey.None, default));
        return this;
    }

    /// <summary>Looks at the screen here in the script.</summary>
    public ScriptedTerminal Then(Action<ScriptedTerminal> look)
    {
        _script.Enqueue(look);
        return this;
    }

    // ---- The screen ----

    public string Row(int row) => new string(_rows[row]).TrimEnd();

    public string Screen => string.Join('\n', Enumerable.Range(0, _rows.Length).Select(Row));

    // ---- IVirtualTerminal ----

    public bool HasInput()
    {
        while (_script.TryPeek(out var step) && step is Action<ScriptedTerminal> look)
        {
            _script.Dequeue();
            look(this);
        }

        // The script ends by quitting, so an app that is still asking has missed its Ctrl+C and would ask for ever.
        return _script.Count > 0 ? true : throw new InvalidOperationException("the script is over and the app has not quit");
    }

    public ConsoleInputEvent TryReadInput() => (ConsoleInputEvent)_script.Dequeue();

    public void Clear()
    {
        for (var row = 0; row < _rows.Length; row++)
        {
            _rows[row] = [.. Enumerable.Repeat(' ', _width)];
        }
    }

    public void SetCursorPosition(int left, int top) => (_column, _row) = (left, top);

    public void Write(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\e')
            {
                // A control sequence ends at its letter. The app sends colours only; the cursor is moved through SetCursorPosition.
                for (i++; i < text.Length && !char.IsLetter(text[i]); i++)
                {
                }
            }
            else if (text[i] == '\r')
            {
                _column = 0;
            }
            else
            {
                if (_row < _rows.Length && _column < _width)
                {
                    _rows[_row][_column] = text[i];
                }
                _column++;
            }
        }
    }

    public void WriteLine(string? text = null)
    {
        Write(text ?? "");
        (_column, _row) = (0, _row + 1);
    }

    public (int Column, int Row) Offset => (0, 0);
    public (int Width, int Height) Size => (_width, _rows.Length);
    public TermCell CellSize => new(10, 20);
    public void Flush() { }
    public Stream OutputStream => Stream.Null;
    public Task InitAsync() => Task.CompletedTask;
    public ImageDisplayCapability ImageDisplayCapability => ImageDisplayCapability.NoColor;
    public bool HasSixelSupport => false;
    public bool HasColorSupport => false;
    public bool IsInputRedirected => false;
    public bool IsOutputRedirected => false;
    public bool IsAlternateScreen { get; private set; }
    public void EnterAlternateScreen() => IsAlternateScreen = true;
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
