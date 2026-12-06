using System.Net;
using System.Text;
using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product.Views;

internal static class ReleaseNotesMarkdown
{
    internal enum LineKind { Text, Heading, ListItem, Quote, Rule, Code }
    internal readonly record struct Link(UiTextRange Range, string Url);
    internal sealed record Line(string Text, LineKind Kind, int Level, string Marker,
        UiTextRange[] Bold, UiTextRange[] Code, Link[] Links);

    internal static List<Line> Parse(string markdown)
    {
        var lines = new List<Line>();
        using var reader = new StringReader(markdown);
        bool inCode = false, blank = false;
        while (reader.ReadLine() is { } raw)
        {
            var text = raw.AsSpan().Trim();
            if (text.StartsWith("```", StringComparison.Ordinal))
            {
                inCode = !inCode;
                continue;
            }
            if (inCode)
            {
                blank = false;
                lines.Add(new(raw.Length == 0 ? " " : raw, LineKind.Code, 0, "", [], [], []));
                continue;
            }
            if (text.IsEmpty && (blank || lines.Count == 0)) continue;
            if (text is "<details>" or "</details>") continue;

            var kind = LineKind.Text;
            int level = 0;
            string marker = "";
            if (text.Length >= 3 && IsSeparator(text))
            {
                kind = LineKind.Rule;
                text = [];
            }
            else if (text.StartsWith("<summary>", StringComparison.Ordinal) && text.EndsWith("</summary>", StringComparison.Ordinal))
            {
                kind = LineKind.Heading;
                level = 3;
                text = text[9..^10].Trim();
            }
            else if (!text.IsEmpty && text[0] == '#')
            {
                int hashes = text.Length - text.TrimStart('#').Length;
                if (hashes <= 6 && text.Length > hashes && char.IsWhiteSpace(text[hashes]))
                {
                    kind = LineKind.Heading;
                    level = hashes;
                    text = text[hashes..].Trim();
                    var heading = text.TrimEnd('#');
                    if (!heading.IsEmpty && char.IsWhiteSpace(heading[^1])) text = heading.TrimEnd();
                }
            }
            else if (!text.IsEmpty && text[0] == '>')
            {
                kind = LineKind.Quote;
                text = text[1..].TrimStart();
            }
            else if (TryReadListMarker(text, out int prefix))
            {
                kind = LineKind.ListItem;
                level = Math.Min(3, (raw.Length - raw.AsSpan().TrimStart().Length) / 2);
                marker = prefix == 1 ? "•" : text[..prefix].ToString();
                text = text[prefix..].TrimStart();
            }
            else if (text.Length > 2 && text[0] == '|' && text[^1] == '|')
            {
                // Present simple GitHub table rows as text so they remain readable at narrow widths.
                var cells = text[1..^1].ToString().Split('|', StringSplitOptions.TrimEntries);
                if (cells.All(cell => cell.Contains('-') && cell.All(c => c is '-' or ':'))) continue;
                text = string.Join("  ·  ", cells);
            }
            blank = text.IsEmpty && kind == LineKind.Text;
            var inline = new InlineText();
            inline.Append(text);
            lines.Add(new(inline.Text.ToString(), kind, level, marker,
                inline.Bold.ToArray(), inline.Code.ToArray(), inline.Links.ToArray()));
        }
        if (blank && lines.Count != 0) lines.RemoveAt(lines.Count - 1);
        return lines;
    }

    private static bool IsSeparator(ReadOnlySpan<char> text)
    {
        char mark = text[0];
        if (mark is not ('-' or '*' or '_')) return false;
        int count = 0;
        foreach (char c in text)
        {
            if (c == mark) count++;
            else if (!char.IsWhiteSpace(c)) return false;
        }
        return count >= 3;
    }

    private static bool TryReadListMarker(ReadOnlySpan<char> text, out int length)
    {
        length = 1;
        if (text.Length < 3) return false;
        if (text[0] is '-' or '*' or '+') return char.IsWhiteSpace(text[1]);
        int digits = 0;
        while (digits < text.Length && digits < 9 && char.IsAsciiDigit(text[digits])) digits++;
        length = digits + 1;
        return digits > 0 && length < text.Length && text[digits] is '.' or ')' && char.IsWhiteSpace(text[length]);
    }

    private sealed class InlineText
    {
        internal readonly StringBuilder Text = new();
        internal readonly List<UiTextRange> Bold = [];
        internal readonly List<UiTextRange> Code = [];
        internal readonly List<Link> Links = [];

        internal void Append(ReadOnlySpan<char> text, bool links = true, bool bold = true)
        {
            int plain = 0;
            for (int i = 0; i < text.Length;)
            {
                var rest = text[i..];
                char c = rest[0];
                if (c == '\\' && rest.Length > 1 && "\\`*_{}[]()#+-.!|<>".Contains(rest[1]))
                {
                    Literal(text[plain..i]);
                    Text.Append(rest[1]);
                    plain = i += 2;
                }
                else if (c == '`' && rest[1..].IndexOf('`') is int endCode && endCode > 0)
                {
                    Literal(text[plain..i]);
                    int start = Text.Length;
                    Text.Append(rest.Slice(1, endCode));
                    Code.Add(RangeFrom(start));
                    plain = i += endCode + 2;
                }
                else if (links && c == '[' && TryReadLink(rest, out int labelLength, out int consumed, out string url))
                {
                    Literal(text[plain..i]);
                    int start = Text.Length;
                    Append(rest.Slice(1, labelLength), links: false, bold: bold);
                    Links.Add(new(RangeFrom(start), url));
                    plain = i += consumed;
                }
                else if (bold && c is '*' or '_' && rest.Length > 4 && rest[1] == c &&
                         rest[2..].IndexOf(rest[..2], StringComparison.Ordinal) is int endBold && endBold > 0)
                {
                    Literal(text[plain..i]);
                    int start = Text.Length;
                    Append(rest.Slice(2, endBold), links: links, bold: false);
                    Bold.Add(RangeFrom(start));
                    plain = i += endBold + 4;
                }
                else if (links && c is ('<' or 'h' or 'H') && TryReadAutoLink(rest, out int count, out string link))
                {
                    Literal(text[plain..i]);
                    int start = Text.Length;
                    Text.Append(c == '<' ? rest.Slice(1, count - 2) : rest[..count]);
                    Links.Add(new(RangeFrom(start), link));
                    plain = i += count;
                }
                else i++;
            }
            Literal(text[plain..]);
        }

        private UiTextRange RangeFrom(int start) => new((uint)start, (uint)(Text.Length - start));
        private void Literal(ReadOnlySpan<char> value)
        {
            if (value.Contains('&')) Text.Append(WebUtility.HtmlDecode(value.ToString()));
            else Text.Append(value);
        }
    }

    private static bool TryReadLink(ReadOnlySpan<char> text, out int labelLength, out int count, out string url)
    {
        count = 0;
        url = "";
        labelLength = FindClosing(text, '[', ']') - 1;
        int start = labelLength + 2;
        if (labelLength <= 0 || start >= text.Length || text[start] != '(') return false;
        var destination = text[start..];
        int end = FindClosing(destination, '(', ')');
        if (end <= 1) return false;
        var value = destination[1..end].Trim();
        if (value.Length > 1 && value[0] == '<' && value[^1] == '>') value = value[1..^1];
        count = start + end + 1;
        return TryWebUrl(value, out url);
    }

    private static int FindClosing(ReadOnlySpan<char> text, char open, char close)
    {
        int depth = 0;
        for (int i = 1; i < text.Length; i++)
        {
            if (text[i] == '\\') i++;
            else if (text[i] == open) depth++;
            else if (text[i] == close && depth-- == 0) return i;
        }
        return -1;
    }

    private static bool TryReadAutoLink(ReadOnlySpan<char> text, out int count, out string url)
    {
        count = 0;
        url = "";
        if (text[0] == '<')
        {
            int end = text.IndexOf('>');
            if (end < 0) return false;
            count = end + 1;
            return TryWebUrl(text[1..end], out url);
        }
        if (!HasWebScheme(text)) return false;
        int length = 0, parentheses = 0;
        foreach (char c in text)
        {
            if (char.IsWhiteSpace(c) || c is '<' or '>' or '[' or ']' or '"' ||
                (c == ')' && parentheses-- == 0)) break;
            if (c == '(') parentheses++;
            length++;
        }
        var value = text[..length].TrimEnd(".,;:!?".AsSpan());
        count = value.Length;
        return TryWebUrl(value, out url);
    }

    private static bool HasWebScheme(ReadOnlySpan<char> value) =>
        value.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
        value.StartsWith("http://", StringComparison.OrdinalIgnoreCase);

    private static bool TryWebUrl(ReadOnlySpan<char> value, out string url)
    {
        url = "";
        if (!HasWebScheme(value) || value.Contains('\\')) return false;
        foreach (char c in value)
            if (char.IsWhiteSpace(c) || char.IsControl(c)) return false;
        if (!Uri.TryCreate(WebUtility.HtmlDecode(value.ToString()), UriKind.Absolute, out var uri) ||
            uri.Host.Length == 0 || uri.UserInfo.Length != 0) return false;
        url = uri.AbsoluteUri;
        return true;
    }
}
