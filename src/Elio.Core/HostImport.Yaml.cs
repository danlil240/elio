using System.Globalization;
using System.Text;

namespace Elio.Core;

/// <content>
/// The YAML that Tabby writes its settings in: maps and lists by indentation or in brackets, plain and quoted text,
/// and text in blocks. A value comes out as a dictionary, a list, a string or null. It is not the whole of YAML.
/// The reader for Ansible inventories is another, which refuses what it does not read, while this one reads on:
/// Tabby's file holds much that the import never looks at.
/// </content>
public static partial class HostImport
{
    private const int MaxYamlDepth = 64;

    private sealed class YamlDocumentReader(string text)
    {
        private readonly List<string> _lines = [.. WithoutEncodingMark(text).Split('\n').Select(line => line.TrimEnd('\r'))];
        private int _line;

        public object? Read() => Node(-1, 0);

        private static int IndentOf(string line) => line.Length - line.TrimStart(' ').Length;

        private static bool IsItem(string content) => content == "-" || content.StartsWith("- ", StringComparison.Ordinal);

        // Comes to the next line that says something, and gives its indentation, or -1 at the end.
        private int Next()
        {
            for (; _line < _lines.Count; _line++)
            {
                string content = _lines[_line].Trim();
                if (content.Length > 0 && content[0] != '#' && content is not ("---" or "...")) return IndentOf(_lines[_line]);
            }

            return -1;
        }

        // What is indented further than the line above it, or nothing.
        private object? Node(int above, int depth)
        {
            int indent = Next();
            if (indent <= above) return null;
            if (depth > MaxYamlDepth) throw NotUnderstood(_line + 1);

            string content = _lines[_line].Trim();
            if (IsItem(content)) return List(indent, depth);
            if (SplitKey(content) is not null) return Map(indent, depth);

            _line++;
            return Value(content, indent - 1, depth);
        }

        private List<object?> List(int indent, int depth)
        {
            var list = new List<object?>();
            while (Next() == indent && IsItem(_lines[_line].Trim()))
            {
                string rest = _lines[_line].Trim()[1..].TrimStart();
                if (rest.Length == 0)
                {
                    _line++;
                    list.Add(Node(indent, depth + 1));
                }
                else if (IsItem(rest) || SplitKey(rest) is not null)
                {
                    // What follows the dash begins a map or a list of its own, which goes on below, indented as
                    // far as it starts. The dash is taken away, and the line is read again as the first of it.
                    _lines[_line] = new string(' ', _lines[_line].Length - rest.Length) + rest;
                    list.Add(Node(indent, depth + 1));
                }
                else
                {
                    _line++;
                    list.Add(Value(rest, indent, depth + 1));
                }
            }

            return list;
        }

        private Dictionary<string, object?> Map(int indent, int depth)
        {
            var map = new Dictionary<string, object?>(StringComparer.Ordinal);
            while (Next() == indent && !IsItem(_lines[_line].Trim()))
            {
                if (SplitKey(_lines[_line].Trim()) is not var (key, rest)) throw NotUnderstood(_line + 1);

                _line++;
                if (rest.Length > 0)
                {
                    map[key] = Value(rest, indent, depth + 1);
                }
                else
                {
                    // A list may stand as far to the left as the name it belongs to.
                    int below = Next();
                    map[key] = below == indent && IsItem(_lines[_line].Trim()) ? List(indent, depth + 1) : Node(indent, depth + 1);
                }
            }

            return map;
        }

        // "name: value" taken apart, or null when the text is not of that shape.
        private static (string Key, string After)? SplitKey(string content)
        {
            if (content[0] is '[' or '{' or '|' or '>') return null;

            int colon;
            string key;
            if (content[0] is '"' or '\'')
            {
                int end = ClosingQuote(content, 0);
                if (end < 0 || end + 1 >= content.Length || content[end + 1] != ':') return null;
                key = Unquote(content[..(end + 1)]);
                colon = end + 1;
            }
            else
            {
                colon = content.IndexOf(": ", StringComparison.Ordinal);
                if (colon < 0 && content.EndsWith(':')) colon = content.Length - 1;
                if (colon <= 0) return null;
                key = content[..colon].TrimEnd();
            }

            if (colon + 1 < content.Length && content[colon + 1] != ' ') return null;
            string rest = content[(colon + 1)..].Trim();
            return (key, rest.StartsWith('#') ? string.Empty : rest);
        }

        // A value that began on the line just read, and may go on over lines indented further than "above".
        private object? Value(string rest, int above, int depth)
        {
            // A mark that lets the value be named again elsewhere is of no use here, and neither is such a naming.
            if (rest.StartsWith('&'))
            {
                int space = rest.IndexOf(' ');
                if (space < 0) return Node(above, depth);
                rest = rest[(space + 1)..].TrimStart();
            }

            if (rest.StartsWith('*')) return null;
            if (rest[0] is '|' or '>') return Block(above, folded: rest[0] == '>');

            if (rest[0] is '[' or '{')
            {
                while (!IsWhole(rest))
                {
                    if (_line >= _lines.Count) throw NotUnderstood(_line);
                    rest += " " + _lines[_line++].Trim();
                }

                int at = 0;
                return Flow(rest, ref at, depth);
            }

            if (rest[0] is '"' or '\'')
            {
                while (ClosingQuote(rest, 0) < 0 && _line < _lines.Count) rest += " " + _lines[_line++].Trim();
                int end = ClosingQuote(rest, 0);
                return end < 0 ? throw NotUnderstood(_line) : Unquote(rest[..(end + 1)]);
            }

            int comment = rest.IndexOf(" #", StringComparison.Ordinal);
            if (comment >= 0) return Plain(rest[..comment].TrimEnd());

            // Plain text that was too long for its line goes on below.
            var whole = new StringBuilder(rest);
            while (_line < _lines.Count && _lines[_line].Trim().Length > 0 && IndentOf(_lines[_line]) > above)
            {
                whole.Append(' ').Append(_lines[_line++].Trim());
            }

            return Plain(whole.ToString());
        }

        private static string? Plain(string text) => text is "null" or "~" or "Null" or "NULL" ? null : text;

        private string Block(int above, bool folded)
        {
            var parts = new List<string>();
            int? indent = null;
            for (; _line < _lines.Count; _line++)
            {
                string line = _lines[_line];
                if (line.Trim().Length == 0)
                {
                    parts.Add(string.Empty);
                    continue;
                }

                if (IndentOf(line) <= above) break;
                indent ??= IndentOf(line);
                parts.Add(line[Math.Min(indent.Value, IndentOf(line))..]);
            }

            return string.Join(folded ? ' ' : '\n', parts).Trim();
        }

        // Where the quoted text that opens at "from" closes, or -1.
        private static int ClosingQuote(string text, int from)
        {
            char quote = text[from];
            for (int i = from + 1; i < text.Length; i++)
            {
                if (quote == '"' && text[i] == '\\') i++;
                else if (text[i] != quote) continue;
                else if (quote == '\'' && i + 1 < text.Length && text[i + 1] == '\'') i++;
                else return i;
            }

            return -1;
        }

        private static string Unquote(string quoted)
        {
            string inner = quoted[1..^1];
            if (quoted[0] == '\'') return inner.Replace("''", "'", StringComparison.Ordinal);
            if (!inner.Contains('\\')) return inner;

            var text = new StringBuilder(inner.Length);
            for (int i = 0; i < inner.Length; i++)
            {
                if (inner[i] != '\\' || i + 1 >= inner.Length)
                {
                    text.Append(inner[i]);
                    continue;
                }

                char escaped = inner[++i];
                int digits = escaped switch { 'x' => 2, 'u' => 4, 'U' => 8, _ => 0 };
                if (digits > 0 && i + digits < inner.Length
                    && int.TryParse(inner.AsSpan(i + 1, digits), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int code)
                    && Rune.IsValid(code))
                {
                    text.Append(new Rune(code).ToString());
                    i += digits;
                }
                else
                {
                    text.Append(escaped switch { 'n' => '\n', 't' => '\t', 'r' => '\r', _ => escaped });
                }
            }

            return text.ToString();
        }

        // Whether every bracket of a value written in brackets has been closed.
        private static bool IsWhole(string text)
        {
            int open = 0;
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] is '"' or '\'')
                {
                    int end = ClosingQuote(text, i);
                    if (end < 0) return false;
                    i = end;
                }
                else if (text[i] is '[' or '{')
                {
                    open++;
                }
                else if (text[i] is ']' or '}')
                {
                    open--;
                }
            }

            return open <= 0;
        }

        private object? Flow(string text, ref int at, int depth)
        {
            if (depth > MaxYamlDepth) throw NotUnderstood(_line);

            while (at < text.Length && text[at] == ' ') at++;
            if (at >= text.Length) return null;

            if (text[at] == '[')
            {
                var list = new List<object?>();
                for (at++; Skip(text, ref at, ']');) list.Add(Flow(text, ref at, depth + 1));
                return list;
            }

            if (text[at] == '{')
            {
                var map = new Dictionary<string, object?>(StringComparer.Ordinal);
                for (at++; Skip(text, ref at, '}');)
                {
                    int start = at;
                    object? key = Flow(text, ref at, depth + 1);
                    while (at < text.Length && text[at] == ' ') at++;
                    object? value = null;
                    if (at < text.Length && text[at] == ':')
                    {
                        at++;
                        value = Flow(text, ref at, depth + 1);
                    }

                    if (key is string name) map[name] = value;
                    if (at == start) throw NotUnderstood(_line);
                }

                return map;
            }

            if (text[at] is '"' or '\'')
            {
                int end = ClosingQuote(text, at);
                if (end < 0) throw NotUnderstood(_line);
                string quoted = Unquote(text[at..(end + 1)]);
                at = end + 1;
                return quoted;
            }

            int from = at;
            while (at < text.Length && text[at] is not (',' or ']' or '}') && !(text[at] == ':' && at + 1 < text.Length && text[at + 1] == ' ')) at++;
            if (at == from) throw NotUnderstood(_line);
            return Plain(text[from..at].Trim());
        }

        // Steps over the commas between the things in brackets. False once the closing one has been passed.
        private static bool Skip(string text, ref int at, char closing)
        {
            while (at < text.Length && text[at] is ' ' or ',') at++;
            if (at >= text.Length) return false;
            if (text[at] != closing) return true;
            at++;
            return false;
        }
    }
}
