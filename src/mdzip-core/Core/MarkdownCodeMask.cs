using System.Text;
using System.Text.RegularExpressions;

namespace MDZip.Core;

/// <summary>
/// Hides Markdown code before image references are scanned, so that image syntax in a code
/// example isn't counted as an image (mdzip-core#6). Port of core-js's <c>maskMarkdownCode</c>
/// (core-js 2.1.2, #8 and #11), kept in step with it.
/// </summary>
/// <remarks>
/// Blanked text becomes spaces, with line breaks kept, so the result has the same length as the
/// input and every offset in it is an offset in the original.
/// <list type="bullet">
/// <item>Fenced code (<c>```</c> or <c>~~~</c>, closed by a fence-only line of the same character
/// at least as long) and indented code (which can't interrupt a paragraph) are blanked.</item>
/// <item>Inline code spans are blanked: a backtick run closed by the next run of the same length,
/// not escaped, not inside an HTML tag and not across a blank line.</item>
/// <item>In a CommonMark HTML block (§4.6), Markdown image syntax is raw HTML and is blanked, but
/// an <c>&lt;img src&gt;</c> there is kept, and its backticks aren't code spans.</item>
/// </list>
/// </remarks>
internal static class MarkdownCodeMask
{
    private const RegexOptions Options = RegexOptions.CultureInvariant;
    private const RegexOptions OptionsI = RegexOptions.CultureInvariant | RegexOptions.IgnoreCase;

    private sealed record HtmlBlockStart(Regex Start, Regex? End, bool InterruptsParagraph);

    // CommonMark HTML blocks (spec section 4.6). Conditions 1-5 end on the line matching End;
    // 6 and 7 at a blank line.
    private static readonly HtmlBlockStart[] HtmlBlockStarts =
    [
        new(new Regex(@"^ {0,3}<(?:pre|script|style|textarea)(?:[\s>]|$)", OptionsI),
            new Regex(@"</(?:pre|script|style|textarea)>", OptionsI), true),
        new(new Regex(@"^ {0,3}<!--", Options), new Regex(@"-->", Options), true),
        new(new Regex(@"^ {0,3}<\?", Options), new Regex(@"\?>", Options), true),
        new(new Regex(@"^ {0,3}<![A-Za-z]", Options), new Regex(@">", Options), true),
        new(new Regex(@"^ {0,3}<!\[CDATA\[", Options), new Regex(@"\]\]>", Options), true),
        new(new Regex(
                @"^ {0,3}</?(?:address|article|aside|base|basefont|blockquote|body|caption|center|col|colgroup|dd|details|dialog|dir|div|dl|dt|fieldset|figcaption|figure|footer|form|frame|frameset|h[1-6]|head|header|hr|html|iframe|legend|li|link|main|menu|menuitem|nav|noframes|ol|optgroup|option|p|param|search|section|summary|table|tbody|td|tfoot|th|thead|title|tr|track|ul)(?:[\s>]|/>|$)",
                OptionsI),
            null, true),
        new(new Regex(
                @"^ {0,3}(?:<(?!(?:pre|script|style|textarea)[\s/>])[A-Za-z][A-Za-z0-9-]*(?:\s+[A-Za-z_:][\w.:-]*(?:\s*=\s*(?:[^\s""'=<>`]+|'[^']*'|""[^""]*""))?)*\s*/?>|</[A-Za-z][A-Za-z0-9-]*\s*>)[ \t]*$",
                OptionsI),
            null, false),
    ];

    private static readonly Regex FenceOpen = new(@"^ {0,3}(`{3,}|~{3,})(.*)$", Options);
    private static readonly Regex FenceClose = new(@"^ {0,3}(`+|~+)[ \t]*$", Options);
    private static readonly Regex BlankLine = new(@"^[ \t]*$", Options);
    private static readonly Regex IndentedCode = new(@"^(?: {4}| {0,3}\t)", Options);
    private static readonly Regex BacktickRun = new("`+", Options);
    private static readonly Regex HtmlTag = new(@"<[A-Za-z/](?:[^>""']|""[^""]*""|'[^']*')*>", Options);
    private static readonly Regex ParagraphBreak = new(@"\r?\n[ \t]*\r?\n", Options);

    /// <summary>Returns <paramref name="markdown"/> with its code blanked (see the class remarks).</summary>
    /// <param name="markdown">The Markdown text.</param>
    /// <param name="markdownImage">The Markdown image pattern, blanked inside HTML blocks.</param>
    public static string Mask(string markdown, Regex markdownImage)
    {
        var blocks = MaskBlocks(markdown, markdownImage, out var htmlRanges);
        return MaskCodeSpans(blocks, htmlRanges);
    }

    private static string Blank(string text)
    {
        var chars = text.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            if (chars[i] is not ('\r' or '\n'))
                chars[i] = ' ';
        }
        return new string(chars);
    }

    private static string MaskBlocks(string markdown, Regex markdownImage, out List<(int Start, int End)> htmlRanges)
    {
        var output = new StringBuilder(markdown.Length);
        var ranges = new List<(int Start, int End)>();
        string? fence = null;
        var indented = false;
        var paragraph = false;
        // The open HTML block: inHtml, with htmlEnd its end pattern or null for one that ends at
        // a blank line.
        var inHtml = false;
        Regex? htmlEnd = null;

        var offset = 0;
        while (offset < markdown.Length)
        {
            var newline = markdown.IndexOf('\n', offset);
            var lineEnd = newline < 0 ? markdown.Length : newline + 1;
            var line = markdown[offset..lineEnd];
            var content = line.TrimEnd('\r', '\n');
            output.Append(MaskLine(line, content, offset));
            offset = lineEnd;
        }

        htmlRanges = ranges;
        return output.ToString();

        string InHtmlBlock(string line, int lineOffset)
        {
            ranges.Add((lineOffset, lineOffset + line.Length));
            return markdownImage.Replace(line, match => Blank(match.Value));
        }

        string MaskLine(string line, string content, int lineOffset)
        {
            if (inHtml)
            {
                if (htmlEnd is null)
                {
                    if (BlankLine.IsMatch(content))
                    {
                        inHtml = false;
                        paragraph = false;
                        return line;
                    }
                }
                else if (htmlEnd.IsMatch(content))
                {
                    inHtml = false;
                    htmlEnd = null;
                    paragraph = false;
                }
                return InHtmlBlock(line, lineOffset);
            }
            return MaskMarkdownLine(line, content, lineOffset);
        }

        string MaskMarkdownLine(string line, string content, int lineOffset)
        {
            if (fence is not null)
            {
                var close = FenceClose.Match(content);
                if (close.Success && close.Groups[1].Value[0] == fence[0] && close.Groups[1].Value.Length >= fence.Length)
                    fence = null;
                return Blank(line);
            }

            var open = FenceOpen.Match(content);
            if (open.Success && (open.Groups[1].Value[0] != '`' || !open.Groups[2].Value.Contains('`')))
            {
                fence = open.Groups[1].Value;
                paragraph = false;
                indented = false;
                return Blank(line);
            }

            if (BlankLine.IsMatch(content))
            {
                paragraph = false;
                return line;
            }

            // Indented code cannot interrupt an existing paragraph.
            if (IndentedCode.IsMatch(content) && (indented || !paragraph))
            {
                indented = true;
                return Blank(line);
            }
            indented = false;

            foreach (var kind in HtmlBlockStarts)
            {
                if (paragraph && !kind.InterruptsParagraph)
                    continue;
                var start = kind.Start.Match(content);
                if (!start.Success)
                    continue;
                // Conditions 1-5 can end on their opening line.
                var endsHere = kind.End is not null && kind.End.IsMatch(content[(start.Index + start.Length)..]);
                inHtml = !endsHere;
                htmlEnd = endsHere ? null : kind.End;
                paragraph = false;
                return InHtmlBlock(line, lineOffset);
            }

            paragraph = true;
            return line;
        }
    }

    private static string MaskCodeSpans(string blocks, List<(int Start, int End)> htmlRanges)
    {
        // Exact-length backtick runs delimit spans; shorter runs are literal content.
        // Both lists are in source order, so one pass drops the runs in HTML blocks.
        var runs = new List<Match>();
        var rangeIndex = 0;
        foreach (Match run in BacktickRun.Matches(blocks))
        {
            while (rangeIndex < htmlRanges.Count && htmlRanges[rangeIndex].End <= run.Index)
                rangeIndex++;
            if (rangeIndex >= htmlRanges.Count || htmlRanges[rangeIndex].Start > run.Index)
                runs.Add(run);
        }

        // closing[i]: the next run after i with the same length.
        var closing = new int[runs.Count];
        var next = new Dictionary<int, int>();
        for (var i = runs.Count - 1; i >= 0; i--)
        {
            closing[i] = next.TryGetValue(runs[i].Length, out var following) ? following : -1;
            next[runs[i].Length] = i;
        }

        var tags = HtmlTag.Matches(blocks);
        var tagIndex = 0;
        var output = new StringBuilder(blocks.Length);
        var copied = 0;
        for (var i = 0; i < runs.Count; i++)
        {
            var start = runs[i].Index;

            // Backticks in a real HTML attribute are literal, not Markdown delimiters.
            while (tagIndex < tags.Count && tags[tagIndex].Index + tags[tagIndex].Length <= start)
                tagIndex++;
            if (tagIndex < tags.Count && tags[tagIndex].Index <= start)
                continue;

            var slashes = 0;
            for (var p = start - 1; p >= 0 && blocks[p] == '\\'; p--)
                slashes++;
            if (slashes % 2 == 1)
                continue;

            var endRun = closing[i];
            if (endRun < 0)
                continue;
            var end = runs[endRun].Index + runs[endRun].Length;

            // A code span cannot cross a blank line (a paragraph boundary).
            if (ParagraphBreak.IsMatch(blocks[start..end]))
                continue;

            output.Append(blocks, copied, start - copied);
            output.Append(Blank(blocks[start..end]));
            copied = end;
            i = endRun;
        }

        output.Append(blocks, copied, blocks.Length - copied);
        return output.ToString();
    }
}
