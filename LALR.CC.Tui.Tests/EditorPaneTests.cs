using Console.Lib;
using Xunit;

namespace LALR.CC.Tui.Tests;

/// <summary>The input pane and the grammar pane of the terminal app: what is typed is lexed and parsed, undone and saved (#19).</summary>
public sealed class EditorPaneTests
{
    private const string Grammar = """
        symbols: [S, L, word, WS]
        productions:
          - rules:
              - { lhs: S, rhs: [L] }
              - { lhs: L, rhs: [word] }
              - { lhs: L, rhs: [L, word] }
        lexer:
          root:
            - { symbol: word, match: '[a-z]+' }
            - { symbol: WS, match: '[ \n]+', action: ignore }
        """;

    private const ConsoleModifiers Ctrl = ConsoleModifiers.Control;

    // Ctrl+S writes here, in memory, not to disk.
    private readonly Dictionary<string, string> _saved = [];

    private const string GrammarPath = "words.lalr.yaml";

    // Runs the app over the script, which a Ctrl+C ends.
    private async Task RunAsync(ScriptedTerminal terminal, string input = "", string grammar = Grammar)
    {
        terminal.Key(ConsoleKey.C, Ctrl);
        await Program.RunAsync(terminal, GrammarPath, grammar, input, (path, text) =>
        {
            _saved[path] = text;
            return Task.CompletedTask;
        });
    }

    private static string Status(ScriptedTerminal terminal) => terminal.Row(terminal.Size.Height - 1);

    private static string Header(ScriptedTerminal terminal) => terminal.Row(0);

    [Fact]
    public async Task WhatIsTypedIsLexed()
    {
        await RunAsync(new ScriptedTerminal()
            .Then(static t => Assert.Contains("1 tokens", Status(t)))
            .Key(ConsoleKey.End, Ctrl).Type(" two three")
            .Then(static t => Assert.Contains("3 tokens", Status(t)))
            .Then(static t => Assert.Contains("one two three", t.Screen)), "one");
    }

    /// <summary>Taking text out is an edit too: the token count follows it.</summary>
    [Fact]
    public async Task WhatIsDeletedIsLexedAgain()
    {
        await RunAsync(new ScriptedTerminal()
            .Key(ConsoleKey.End, Ctrl).Key(ConsoleKey.Backspace).Key(ConsoleKey.Backspace)
            .Then(static t => Assert.Contains("1 tokens", Status(t)))
            .Key(ConsoleKey.Enter).Type("x")
            .Then(static t => Assert.Contains("2 tokens", Status(t))), "one b");
    }

    [Fact]
    public async Task UndoAndRedoAreLexedToo()
    {
        await RunAsync(new ScriptedTerminal()
            .Key(ConsoleKey.End, Ctrl).Type(" two")
            .Then(static t => Assert.Contains("2 tokens", Status(t)))
            .Key(ConsoleKey.Z, Ctrl).Key(ConsoleKey.Z, Ctrl)
            .Then(static t => Assert.Contains("1 tokens", Status(t)))
            .Key(ConsoleKey.Y, Ctrl).Key(ConsoleKey.Y, Ctrl)
            .Then(static t => Assert.Contains("2 tokens", Status(t))), "one");
    }

    /// <summary>The document as it was opened is where undo ends: one more press does not empty the pane.</summary>
    [Fact]
    public async Task UndoStopsAtTheTextThatWasOpened()
    {
        await RunAsync(new ScriptedTerminal()
            .Key(ConsoleKey.Z, Ctrl)
            .Then(static t => Assert.Contains("1 tokens", Status(t))), "one");
    }

    /// <summary>The caret's place is in lines and characters a person counts, not in bytes.</summary>
    [Fact]
    public async Task TheCaretIsCountedInCharacters()
    {
        await RunAsync(new ScriptedTerminal()
            .Then(static t => Assert.Contains("line 1, col 1 ", Status(t)))
            .Key(ConsoleKey.End, Ctrl)
            .Then(static t => Assert.Contains("line 2, col 3 ", Status(t))), "one\n🙂é");
    }

    [Fact]
    public async Task AChangedGrammarIsMarkedUntilItIsUndoneOrSaved()
    {
        await RunAsync(new ScriptedTerminal()
            .Key(ConsoleKey.F2)
            .Then(static t => Assert.DoesNotContain("yaml*", Header(t)))
            .Type("# ")
            .Then(static t => Assert.Contains("words.lalr.yaml*", Header(t)))
            .Then(static t => Assert.Contains("[Ctrl+S to save]", Status(t)))
            .Key(ConsoleKey.Z, Ctrl).Key(ConsoleKey.Z, Ctrl)
            .Then(static t => Assert.DoesNotContain("yaml*", Header(t)))
            .Type("# note\n")
            .Key(ConsoleKey.S, Ctrl)
            .Then(static t => Assert.DoesNotContain("yaml*", Header(t))));

        Assert.StartsWith("# note", _saved[GrammarPath]);
    }

    /// <summary>A grammar with Windows line ends is not changed by being opened, and keeps them when it is saved.</summary>
    [Fact]
    public async Task AFileKeepsItsLineEnds()
    {
        var windows = Grammar.ReplaceLineEndings("\r\n");
        await RunAsync(new ScriptedTerminal()
            .Then(static t => Assert.DoesNotContain("yaml*", Header(t)))
            .Key(ConsoleKey.F2)
            .Type("# ").Key(ConsoleKey.Enter)
            .Key(ConsoleKey.S, Ctrl)
            .Then(static t => Assert.DoesNotContain("yaml*", Header(t))), grammar: windows);

        Assert.Equal("# \r\n" + windows, _saved[GrammarPath]);
    }

    private const string CrlfGrammar = """
        symbols: [S, L, word, NL]
        productions:
          - rules:
              - { lhs: S, rhs: [L] }
              - { lhs: L, rhs: [word] }
              - { lhs: L, rhs: [L, word] }
        lexer:
          root:
            - { symbol: word, match: '[a-z]+' }
            - { symbol: NL, match: '\r\n' }
        """;

    /// <summary>An input with Windows line ends is lexed with them, as the compiled parser would see the file: the \r\n rule matches.</summary>
    [Fact]
    public async Task ACrlfInputIsLexedWithItsLineEnds()
    {
        await RunAsync(new ScriptedTerminal()
            .Then(static t => Assert.Contains("3 tokens", Status(t))), "a\r\nb", CrlfGrammar);
    }

    /// <summary>An input with Unix line ends has no \r\n to match: the lexer counts `a` and an error item for the LF it has no rule for (it stops there, so `b` is never lexed), and no NL token.</summary>
    [Fact]
    public async Task AnLfInputIsNotGivenCarriageReturns()
    {
        await RunAsync(new ScriptedTerminal()
            .Then(static t => Assert.Contains("2 tokens", Status(t))), "a\nb", CrlfGrammar);
    }

    /// <summary>A drag that started in the editor stays the editor's, wherever the pointer goes, and typing replaces what it selected.</summary>
    [Fact]
    public async Task ADragSelectsAndStaysInThePaneItBeganIn()
    {
        // The middle pane starts at column 36, its text after a gutter of 4.
        const int text = 40;
        await RunAsync(new ScriptedTerminal()
            .Mouse(text, 1).Mouse(text + 3, 1, motion: true).Mouse(5, 5, motion: true).Mouse(5, 5, release: true)
            .Then(static t => Assert.Contains("schema·[middle]·right", Header(t)))
            .Type("x")
            .Then(static t => Assert.Contains("x two", t.Screen))
            .Then(static t => Assert.DoesNotContain("one", t.Row(1))), "one two");
    }

    /// <summary>The keys that switch the panes are named on the screen of an ordinary window, in both modes.</summary>
    [Fact]
    public async Task TheHelpLineFitsAWindowOf120Columns()
    {
        await RunAsync(new ScriptedTerminal(width: 120)
            .Then(static t => Assert.EndsWith("[F2] ·input·/yaml", t.Row(t.Size.Height - 2)))
            .Key(ConsoleKey.F2)
            .Then(static t => Assert.EndsWith("[F2] input/·yaml·", t.Row(t.Size.Height - 2))));
    }

    /// <summary>A pointer that only passes over a pane does not take the keyboard there.</summary>
    [Fact]
    public async Task HoveringDoesNotMoveTheFocus()
    {
        await RunAsync(new ScriptedTerminal()
            .Mouse(5, 5, button: 3, motion: true)
            .Then(static t => Assert.Contains("schema·[middle]·right", Header(t)))
            .Mouse(5, 5)
            .Then(static t => Assert.Contains("[schema]·middle·right", Header(t))), "one");
    }
}
