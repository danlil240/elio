using System.Text.RegularExpressions;
using Elio.Terminal;
using Elio.UI.Terminal;
using SkiaSharp;

namespace Elio.Tests;

public sealed class OutputHighlightRenderTests
{
    private const int Columns = 32;
    private static readonly TerminalTheme Theme = TerminalTheme.Default;

    [Fact]
    public void MatchesUseTextOffsetsAndLaterRulesWinEvenForBlack()
    {
        TerminalCell[] cells =
        [
            new() { Codepoint = '输' }, default, new() { Codepoint = '出' }, default,
            new() { Codepoint = 0x1F600 }, default, new() { Codepoint = 'e', Cluster = "e\u0301" },
            new() { Codepoint = 'A' }, new() { Codepoint = 'B' }, default
        ];
        var row = new OutputHighlightRow();
        (Regex, uint)[] rules = [(new Regex("^输出😀e\u0301AB$"), 1), (new Regex("B"), 0), (new Regex("$"), 2)];
        ReadOnlySpan<uint?> colors = row.For(cells, rules);
        Assert.Equal(1u, colors[0]);
        Assert.Equal(1u, colors[7]);
        Assert.Equal(0u, colors[8]);
        Assert.Null(colors[9]);
        Assert.Null(row.For(cells, [(new Regex("missing"), 2)])[7]);
    }

    [EngineFact]
    public async Task TextColorMatchesWhatAProgramWouldPrintAndLeavesStyledCellsAlone()
    {
        await using var plain = new TerminalSession(new ScriptedTransport(), Columns, 2);
        await using var colored = new TerminalSession(new ScriptedTransport(), Columns, 2);
        plain.Feed("one two "u8);
        colored.Feed("\u001b[31mone\u001b[0m two "u8);
        foreach (TerminalSession session in new[] { plain, colored })
            session.Feed("\u001b[32mone\u001b[0;44mone\u001b[0;2mone\u001b[0;8mone\u001b[0m"u8);

        TerminalFonts fonts = TerminalFonts.For(1, 16);
        var rule = (new Regex("one"), Theme.Ansi[1]);
        using var original = new TerminalRenderer(fonts, true, [], Theme.SelectionBackground);
        using var background = new TerminalRenderer(fonts, true, [rule], Theme.SelectionBackground);
        using var text = new TerminalRenderer(fonts, true, [rule], Theme.SelectionBackground, true, Theme.Foreground);
        byte[] expected = Draw(original, colored);
        Assert.Equal(expected, Draw(text, plain));
        Assert.NotEqual(expected, Draw(background, plain));
    }

    [EngineFact]
    public async Task InputSelectionAndTheAlternateScreenKeepTheirOwnColors()
    {
        await using var terminal = new TerminalSession(new ScriptedTransport(), Columns, 2);
        terminal.Feed("one"u8);
        TerminalFonts fonts = TerminalFonts.For(1, 16);
        using var text = new TerminalRenderer(fonts, true, [(new Regex("one"), Theme.Ansi[1])], Theme.SelectionBackground, true, Theme.Foreground);
        using var plain = new TerminalRenderer(fonts, true, [], Theme.SelectionBackground);
        byte[] before = Draw(plain, terminal);
        byte[] marked = Draw(text, terminal);
        Assert.NotEqual(before, marked);

        var input = new InputHighlight(0, 0, _ => [new HighlightSpan(0, 3, HighlightKind.Command)], _ => Theme.Ansi[2], 1);
        Assert.Equal(Draw(plain, terminal, input), Draw(text, terminal, input));
        Assert.Equal(marked, Draw(text, terminal));

        Assert.Equal(1, terminal.Find("one").Total);
        using var selected = new TerminalRenderer(fonts, true, [], Theme.SelectionBackground);
        Assert.Equal(Draw(text, terminal), Draw(selected, terminal));
        Assert.Equal("one", terminal.SelectedText());
        terminal.Find(string.Empty);
        Assert.Equal(marked, Draw(text, terminal));

        terminal.Feed("\u001b[?1049h\u001b[Hone"u8);
        Assert.Equal(before, Draw(text, terminal));
        terminal.Feed("\u001b[?1049l"u8);
        Assert.Equal(marked, Draw(text, terminal));
    }

    private static byte[] Draw(TerminalRenderer renderer, TerminalSession terminal, InputHighlight? input = null)
    {
        using var bitmap = new SKBitmap((int)(Columns * renderer.Fonts.CellWidth), (int)(2 * renderer.Fonts.CellHeight));
        using var canvas = new SKCanvas(bitmap);
        Assert.NotNull(renderer.Draw(canvas, terminal, bitmap.Width, bitmap.Height, true, false, null, input));
        return bitmap.Bytes;
    }
}
