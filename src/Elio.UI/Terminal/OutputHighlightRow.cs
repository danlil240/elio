using System.Text;
using System.Text.RegularExpressions;
using Elio.Terminal;

namespace Elio.UI.Terminal;

/// <summary>Scratch space for the colors of one changed row. The terminal keeps its original cells.</summary>
internal sealed class OutputHighlightRow
{
    private char[] _text = [];
    private int[] _columns = [];
    private uint?[] _colors = [];

    public ReadOnlySpan<uint?> For(ReadOnlySpan<TerminalCell> cells, IReadOnlyList<(Regex Pattern, uint Color)> rules)
    {
        if (_colors.Length < cells.Length) _colors = new uint?[cells.Length];
        int end = cells.Length;
        while (end > 0 && cells[end - 1].Codepoint == 0) end--;
        if (end == 0) return default;

        // A wide glyph takes two cells. A cluster or a surrogate pair has several UTF-16 units in one cell.
        // Match the text without the padding, remembering which column each unit came from.
        int length = 0;
        for (int x = 0; x < end; x++)
        {
            ref readonly TerminalCell cell = ref cells[x];
            if (cell.Codepoint == 0 && x > 0 && TerminalRenderer.IsWide((int)cells[x - 1].Codepoint)) continue;

            bool blank = cell.Codepoint == 0 || (cell.Flags & CellFlags.Invisible) != 0;
            int count = blank ? 1 : cell.Cluster?.Length ?? (cell.Codepoint > char.MaxValue ? 2 : 1);
            if (length + count > _text.Length)
            {
                int capacity = Math.Max(end, 2 * (length + count));
                Array.Resize(ref _text, capacity);
                Array.Resize(ref _columns, capacity);
            }

            if (blank) _text[length] = ' ';
            else if (cell.Cluster is string cluster) cluster.CopyTo(_text.AsSpan(length));
            else if (count == 1) _text[length] = (char)cell.Codepoint;
            else new Rune(cell.Codepoint).EncodeToUtf16(_text.AsSpan(length));
            _columns.AsSpan(length, count).Fill(x);
            length += count;
        }

        Span<uint?> colors = _colors.AsSpan(0, cells.Length);
        Match(_text.AsSpan(0, length), rules, colors, _columns.AsSpan(0, length));
        return colors;
    }

    // In a preview the offsets are already in UTF-16 units. Later rules take precedence where matches overlap.
    internal static void Match(ReadOnlySpan<char> text, IReadOnlyList<(Regex Pattern, uint Color)> rules,
        Span<uint?> colors, ReadOnlySpan<int> columns = default)
    {
        colors.Clear();
        for (int i = 0; i < rules.Count; i++)
        {
            var (pattern, color) = rules[i];
            try
            {
                foreach (ValueMatch match in pattern.EnumerateMatches(text))
                {
                    if (match.Length == 0) continue;
                    int first = match.Index, last = match.Index + match.Length - 1;
                    if (!columns.IsEmpty) (first, last) = (columns[first], columns[last]);
                    colors[first..(last + 1)].Fill(color);
                }
            }
            catch (RegexMatchTimeoutException)
            {
                // A slow rule must not stop the terminal drawing the rest of the row.
            }
        }
    }
}
