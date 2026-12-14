using System.Text;
using System.Text.RegularExpressions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Text;
using Windows.UI.Text;
using PixelForge.Presentation.Localization;

namespace PixelForge.Presentation.Controls;

/// <summary>
/// Markdown/HTML renderer for untrusted Hugging Face README files.
///
/// Coverage (GitHub-flavored Markdown subset):
/// - Blocks: ATX and setext headings, paragraphs (soft breaks, hard breaks
///   via trailing spaces/backslash/&lt;br&gt;), fenced code (``` and ~~~,
///   with info strings), indented code, blockquotes (nested, recursive),
///   unordered/ordered/task lists (nested by indentation), thematic breaks,
///   GitHub tables (column alignment, inline formatting in cells),
///   reference-style link definitions, HTML comments (stripped), and HTML
///   blocks (div/p/center wrappers with align, picture, details/summary,
///   pre, hr, HTML tables).
/// - Inline: bold/italic/bold-italic (asterisk and underscore forms, with
///   intraword-underscore guards), strikethrough, code spans (multi-backtick
///   runs), links (inline, full/collapsed/shortcut references, autolinks,
///   bare URLs), images (inline, reference, linked badges, HTML img with
///   width/height/align attributes), inline HTML (a, b/strong, i/em, code,
///   s/del/strike, sub, sup, br, picture), HTML entities, and backslash
///   escapes. Unknown tags are stripped while their text content is kept.
/// - Images load through the caller's cache delegate (remote bytes are
///   never fetched directly by the UI) and are size-capped; explicit
///   width/height attributes are honored. Block images get a rounded
///   frame; linked block images (badges) open their URL on tap.
///
/// Deliberate simplifications: setext headings take the whole preceding
/// paragraph, list-item trailing content after a nested list is absorbed
/// into the nested list, and emphasis matching is delimiter-run based
/// rather than a full CommonMark delimiter stack. Untrusted input is
/// depth-capped so pathological nesting cannot overflow the stack.
/// </summary>
public static class MarkdownPreviewBuilder
{
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(250);

    // CAI-24: bound untrusted README size so a hostile/huge file cannot
    // freeze the UI thread or exhaust memory building WinUI elements.
    private const int MaxInputLines = 20_000;
    private const int MaxElements = 5_000;

    private static readonly Regex HeadingRegex = new(
        @"^\s{0,3}(#{1,6})\s+(.*?)\s*$", RegexOptions.Compiled | RegexOptions.CultureInvariant, MatchTimeout);
    private static readonly Regex ThematicBreakRegex = new(
        @"^\s{0,3}([-*_])(?:\s*\1\s*){2,}$", RegexOptions.Compiled | RegexOptions.CultureInvariant, MatchTimeout);
    private static readonly Regex SetextH1Regex = new(
        @"^\s*=+\s*$", RegexOptions.Compiled | RegexOptions.CultureInvariant, MatchTimeout);
    private static readonly Regex SetextH2Regex = new(
        @"^\s*-+\s*$", RegexOptions.Compiled | RegexOptions.CultureInvariant, MatchTimeout);
    private static readonly Regex TableSeparatorRegex = new(
        @"^\s*\|?\s*:?-{1,}:?\s*(?:\|\s*:?-{1,}:?\s*)*\|?\s*$", RegexOptions.Compiled | RegexOptions.CultureInvariant, MatchTimeout);
    private static readonly Regex ListItemRegex = new(
        @"^(?<indent>[ \t]*)(?:(?<bullet>[-*+])|(?<num>\d{1,9})[.)])(?:[ \t]+|(?<eol>[ \t]*$))(?<content>.*)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, MatchTimeout);
    private static readonly Regex TaskItemRegex = new(
        @"^\[([ xX])\][ \t]+(.*)$", RegexOptions.Compiled | RegexOptions.CultureInvariant, MatchTimeout);
    private static readonly Regex RefDefRegex = new(
        @"^\s{0,3}\[([^\]\n]+)\]:[ \t]*(?:<([^>\s]+)>|(\S+))(?:[ \t]+(?:""[^""]*""|'[^']*'|\([^)]*\)))?[ \t]*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, MatchTimeout);
    private static readonly Regex HtmlTagAtRegex = new(
        @"^<(?<close>/)?(?<name>[a-zA-Z][a-zA-Z0-9-]*)[^>]*?(?<selfclose>/)?>",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, MatchTimeout);
    private static readonly Regex EntityRegex = new(
        @"&(#\d+|#[xX][0-9a-fA-F]+|[a-zA-Z][a-zA-Z0-9]+);", RegexOptions.Compiled | RegexOptions.CultureInvariant, MatchTimeout);
    private static readonly Regex BareUrlRegex = new(
        @"https?://[^\s<>""']+|www\.[^\s<>""']+", RegexOptions.Compiled | RegexOptions.CultureInvariant, MatchTimeout);
    private static readonly Regex AutolinkRegex = new(
        @"^<([a-zA-Z][a-zA-Z0-9+.-]{1,31}:[^<>\s]*)>", RegexOptions.Compiled | RegexOptions.CultureInvariant, MatchTimeout);
    private static readonly Regex EmailRegex = new(
        @"^<([^\s<>@]+@[^\s<>@]+\.[^\s<>@]+)>", RegexOptions.Compiled | RegexOptions.CultureInvariant, MatchTimeout);
    private static readonly Regex DimensionRegex = new(
        @"^\s*(\d+(?:\.\d+)?)", RegexOptions.Compiled | RegexOptions.CultureInvariant, MatchTimeout);
    private static readonly Regex HtmlImgTagRegex = new(
        @"<img\b[^>]*>", RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, MatchTimeout);
    private static readonly Regex StripTagsRegex = new(
        @"<[^>]+>", RegexOptions.Compiled | RegexOptions.CultureInvariant, MatchTimeout);

    private static readonly string[] BlockHtmlTags =
    [
        "address", "article", "aside", "blockquote", "center", "details", "div", "dl", "dt", "dd",
        "fieldset", "figcaption", "figure", "footer", "form", "header", "hr", "img", "li", "main",
        "nav", "ol", "p", "picture", "pre", "section", "table", "ul", "a",
        "h1", "h2", "h3", "h4", "h5", "h6"
    ];

    private static readonly Dictionary<string, string> NamedEntities = new(StringComparer.OrdinalIgnoreCase)
    {
        ["amp"] = "&", ["lt"] = "<", ["gt"] = ">", ["quot"] = "\"", ["apos"] = "'",
        ["nbsp"] = "\u00A0", ["copy"] = "\u00A9", ["reg"] = "\u00AE", ["trade"] = "\u2122",
        ["hellip"] = "\u2026", ["mdash"] = "\u2014", ["ndash"] = "\u2013",
        ["lsquo"] = "\u2018", ["rsquo"] = "\u2019", ["ldquo"] = "\u201C", ["rdquo"] = "\u201D",
        ["laquo"] = "\u00AB", ["raquo"] = "\u00BB", ["times"] = "\u00D7", ["minus"] = "\u2212",
        ["deg"] = "\u00B0", ["plusmn"] = "\u00B1", ["middot"] = "\u00B7", ["bull"] = "\u2022",
        ["euro"] = "\u20AC", ["pound"] = "\u00A3", ["yen"] = "\u00A5", ["cent"] = "\u00A2",
        ["sect"] = "\u00A7", ["para"] = "\u00B6", ["dagger"] = "\u2020", ["Dagger"] = "\u2021",
        ["permil"] = "\u2030", ["prime"] = "\u2032", ["Prime"] = "\u2033", ["lsaquo"] = "\u2039",
        ["rsaquo"] = "\u203A", ["euro"] = "\u20AC", ["infin"] = "\u221E", ["ne"] = "\u2260",
        ["le"] = "\u2264", ["ge"] = "\u2265", ["rarr"] = "\u2192", ["larr"] = "\u2190",
        ["uarr"] = "\u2191", ["darr"] = "\u2193", ["harr"] = "\u2194", ["check"] = "\u2713",
        ["cross"] = "\u2717", ["star"] = "\u2605", ["heart"] = "\u2665"
    };

    private sealed class Ctx
    {
        public Ctx(Func<string, Task<string>>? imageCache) => ImageCache = imageCache;
        public Func<string, Task<string>>? ImageCache { get; }
        public Dictionary<string, string> References { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed class InlineState
    {
        public bool Bold;
        public bool Italic;
        public bool Strike;
        public double FontSize = 14;
        public double Baseline;
        // True while rendering inside a Hyperlink: WinUI rejects nested
        // Hyperlinks, so link recognition is disabled there (the inner
        // URL text must not be re-detected as a bare link).
        public bool SuppressLinks;
        public double ImageMaxWidth = 320;
        public double ImageMaxHeight = 240;
        public InlineState Clone() => new()
        {
            Bold = Bold, Italic = Italic, Strike = Strike, FontSize = FontSize, Baseline = Baseline,
            SuppressLinks = SuppressLinks, ImageMaxWidth = ImageMaxWidth, ImageMaxHeight = ImageMaxHeight
        };
    }

    public static Panel Build(string? markdown, Func<string, Task<string>>? imageCache = null,
        string? noReadmeText = null)
    {
        var panel = new StackPanel { Spacing = 8 };

        if (string.IsNullOrWhiteSpace(markdown))
        {
            panel.Children.Add(new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(noReadmeText)
                    ? Loc.T("This repository has no README.")
                    : noReadmeText,
                FontSize = 13,
                FontStyle = FontStyle.Italic,
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap
            });
            return panel;
        }

        var ctx = new Ctx(imageCache);
        try
        {
            var lines = PreProcess(markdown, ctx);
            var truncatedLines = lines.Count > MaxInputLines;
            if (truncatedLines)
                lines = lines.Take(MaxInputLines).ToList();

            var elements = BuildBlocks(lines, ctx);
            var truncatedElements = elements.Count > MaxElements;
            foreach (var element in elements.Take(MaxElements))
                panel.Children.Add(element);

            if (truncatedLines || truncatedElements)
                panel.Children.Add(CreateTruncationMarker());
            return panel;
        }
        catch (RegexMatchTimeoutException)
        {
            // CAI-24: a pathological line must degrade to a truncated
            // preview, never hang or crash the detail pane.
            panel.Children.Clear();
            panel.Children.Add(CreateTruncationMarker());
            return panel;
        }
    }

    // ------------------------------------------------------------------
    // Pre-processing: frontmatter, HTML comments, reference definitions.
    // ------------------------------------------------------------------
    private static TextBlock CreateTruncationMarker() => new()
    {
        Text = Loc.T("Preview truncated. Showing only the first part of this README."),
        FontSize = 13,
        FontStyle = FontStyle.Italic,
        TextAlignment = TextAlignment.Center,
        TextWrapping = TextWrapping.Wrap
    };

    private static List<string> PreProcess(string markdown, Ctx ctx)
    {
        var lines = markdown.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n').ToList();

        if (lines.Count > 2 && lines[0].Trim() == "---")
        {
            var end = lines.FindIndex(1, l => l.Trim() == "---");
            if (end > 0) lines = lines[(end + 1)..];
        }

        var result = new List<string>(lines.Count);
        var inFence = false;
        var fenceChar = '`';
        var inComment = false;

        foreach (var raw in lines)
        {
            var trimmed = raw.TrimStart();
            var fenceHere = trimmed.StartsWith("```", StringComparison.Ordinal) ||
                            trimmed.StartsWith("~~~", StringComparison.Ordinal);
            if (fenceHere && IndentCols(raw) <= 3)
            {
                if (!inFence) { inFence = true; fenceChar = trimmed[0]; }
                else if (trimmed[0] == fenceChar) inFence = false;
                result.Add(raw);
                continue;
            }
            if (inFence)
            {
                result.Add(raw);
                continue;
            }

            var line = raw;
            // Strip HTML comments (possibly spanning lines).
            var sb = new StringBuilder();
            var pos = 0;
            while (pos < line.Length)
            {
                if (inComment)
                {
                    var close = line.IndexOf("-->", pos, StringComparison.Ordinal);
                    if (close < 0) { pos = line.Length; break; }
                    pos = close + 3;
                    inComment = false;
                }
                else
                {
                    var open = line.IndexOf("<!--", pos, StringComparison.Ordinal);
                    if (open < 0) { sb.Append(line, pos, line.Length - pos); pos = line.Length; break; }
                    sb.Append(line, pos, open - pos);
                    pos = open + 4;
                    inComment = true;
                }
            }
            line = sb.ToString();

            var refMatch = RefDefRegex.Match(line);
            if (refMatch.Success)
            {
                var id = NormalizeRefId(refMatch.Groups[1].Value);
                var url = refMatch.Groups[2].Success ? refMatch.Groups[2].Value : refMatch.Groups[3].Value;
                if (id.Length > 0 && url.Length > 0 && !ctx.References.ContainsKey(id))
                    ctx.References[id] = url;
                continue; // definition lines produce no visible output
            }

            result.Add(line);
        }
        return result;
    }

    private static string NormalizeRefId(string id) =>
        Regex.Replace(id.Trim(), @"\s+", " ", RegexOptions.CultureInvariant, MatchTimeout).ToLowerInvariant();

    // ------------------------------------------------------------------
    // Block parsing.
    // ------------------------------------------------------------------
    private static List<UIElement> BuildBlocks(IReadOnlyList<string> lines, Ctx ctx)
    {
        var elements = new List<UIElement>();
        var i = 0;
        while (i < lines.Count)
        {
            var line = lines[i];
            if (string.IsNullOrWhiteSpace(line)) { i++; continue; }

            var indent = IndentCols(line);
            var trimmed = line.TrimStart();

            // Indented code block (block boundary context only).
            if (indent >= 4)
            {
                var code = new List<string>();
                while (i < lines.Count)
                {
                    var l = lines[i];
                    if (string.IsNullOrWhiteSpace(l))
                    {
                        // Include internal blanks only if more indented code follows.
                        var j = i + 1;
                        while (j < lines.Count && string.IsNullOrWhiteSpace(lines[j])) j++;
                        if (j < lines.Count && IndentCols(lines[j]) >= 4) { code.Add(""); i++; continue; }
                        break;
                    }
                    if (IndentCols(l) < 4) break;
                    code.Add(Dedent(l, 4));
                    i++;
                }
                if (code.Count > 0) elements.Add(CreateCodeBlock(string.Join("\n", code)));
                continue;
            }

            // Fenced code.
            if (indent <= 3 && IsFenceStart(trimmed, out var fenceChar, out var fenceLen))
            {
                i++;
                var code = new List<string>();
                while (i < lines.Count)
                {
                    var l = lines[i];
                    if (IsFenceClose(l, fenceChar, fenceLen)) { i++; break; }
                    code.Add(l);
                    i++;
                }
                elements.Add(CreateCodeBlock(string.Join("\n", code)));
                continue;
            }

            // ATX heading.
            var heading = HeadingRegex.Match(line);
            if (heading.Success)
            {
                var level = heading.Groups[1].Length;
                var text = heading.Groups[2].Value.Trim().TrimEnd('#').Trim();
                if (text.Length > 0)
                    elements.Add(CreateHeading(text, level, ctx));
                i++;
                continue;
            }

            // Thematic break.
            if (ThematicBreakRegex.IsMatch(line))
            {
                elements.Add(CreateDivider());
                i++;
                continue;
            }

            // Blockquote: collect consecutive '>' lines, dequote, recurse.
            if (indent <= 3 && trimmed.StartsWith('>'))
            {
                var inner = new List<string>();
                while (i < lines.Count)
                {
                    var l = lines[i];
                    var t = l.TrimStart();
                    if (IndentCols(l) <= 3 && t.StartsWith('>'))
                    {
                        var rest = t[1..];
                        if (rest.StartsWith(' ')) rest = rest[1..];
                        inner.Add(rest);
                        i++;
                    }
                    else break;
                }
                var innerElements = BuildBlocks(inner, ctx);
                if (innerElements.Count > 0)
                {
                    var stack = new StackPanel { Spacing = 6 };
                    foreach (var e in innerElements) stack.Children.Add(e);
                    elements.Add(new Border
                    {
                        BorderBrush = ResolveBrush("AccentTextBrush") ?? ResolveBrush("DividerBrush"),
                        BorderThickness = new Thickness(3, 0, 0, 0),
                        Padding = new Thickness(10, 1, 0, 1),
                        Margin = new Thickness(0, 2, 0, 2),
                        Child = stack
                    });
                }
                continue;
            }

            // GitHub table.
            if (i + 1 < lines.Count && IsTableStart(lines, i))
            {
                var (headers, rows, aligns) = ParseMarkdownTable(lines, ref i);
                var table = CreateTable(headers, rows, aligns, ctx);
                if (table is not null) elements.Add(table);
                continue;
            }

            // HTML block.
            if (indent <= 3 && IsHtmlBlockStart(trimmed))
            {
                var html = CollectHtmlBlock(lines, ref i);
                elements.AddRange(RenderHtmlBlock(html, ctx));
                continue;
            }

            // List.
            if (ParseListItem(line) is not null)
            {
                var blockLines = new List<string>();
                while (i < lines.Count)
                {
                    var l = lines[i];
                    if (string.IsNullOrWhiteSpace(l))
                    {
                        var j = i + 1;
                        while (j < lines.Count && string.IsNullOrWhiteSpace(lines[j])) j++;
                        if (j < lines.Count && (ParseListItem(lines[j]) is not null || IndentCols(lines[j]) >= 2))
                        {
                            blockLines.Add("");
                            i++;
                            continue;
                        }
                        break;
                    }
                    if (ParseListItem(l) is not null || IndentCols(l) >= 2)
                    {
                        blockLines.Add(l);
                        i++;
                        continue;
                    }
                    break;
                }
                elements.Add(RenderListLevel(blockLines, ctx));
                continue;
            }

            // Paragraph (possibly a setext heading).
            var paragraphLines = new List<string> { line };
            i++;
            var setextLevel = 0;
            while (i < lines.Count)
            {
                var l = lines[i];
                if (string.IsNullOrWhiteSpace(l)) break;
                if (SetextH1Regex.IsMatch(l)) { setextLevel = 1; i++; break; }
                if (SetextH2Regex.IsMatch(l)) { setextLevel = 2; i++; break; }
                if (IsBlockInterrupt(lines, i)) break;
                paragraphLines.Add(l);
                i++;
            }

            var joinedParts = JoinParagraphLines(paragraphLines);
            var joined = string.Join("\n", joinedParts);
            if (setextLevel > 0)
            {
                if (joined.Trim().Length > 0)
                    elements.Add(CreateHeading(joined.Trim(), setextLevel, ctx));
            }
            else
            {
                elements.AddRange(RenderParagraphText(joined, ctx));
            }
        }
        return elements;
    }

    private static bool IsBlockInterrupt(IReadOnlyList<string> lines, int index)
    {
        var line = lines[index];
        var trimmed = line.TrimStart();
        if (IndentCols(line) <= 3 && IsFenceStart(trimmed, out _, out _)) return true;
        if (HeadingRegex.IsMatch(line)) return true;
        if (ThematicBreakRegex.IsMatch(line)) return true;
        if (IndentCols(line) <= 3 && trimmed.StartsWith('>')) return true;
        if (IsHtmlBlockStart(trimmed)) return true;
        if (ParseListItem(line) is not null) return true;
        if (index + 1 < lines.Count && IsTableStart(lines, index)) return true;
        return false;
    }

    private static bool IsFenceStart(string trimmed, out char fenceChar, out int fenceLen)
    {
        fenceChar = '`';
        fenceLen = 0;
        if (trimmed.Length < 3) return false;
        var c = trimmed[0];
        if (c is not ('`' or '~')) return false;
        var len = 0;
        while (len < trimmed.Length && trimmed[len] == c) len++;
        if (len < 3) return false;
        fenceChar = c;
        fenceLen = len;
        return true;
    }

    private static bool IsFenceClose(string line, char fenceChar, int fenceLen)
    {
        if (IndentCols(line) > 3) return false;
        var t = line.Trim();
        if (t.Length < fenceLen) return false;
        for (var k = 0; k < t.Length; k++)
            if (t[k] != fenceChar) return false;
        return t.Length >= fenceLen;
    }

    private static bool IsHtmlBlockStart(string trimmed)
    {
        if (!trimmed.StartsWith('<')) return false;
        var m = HtmlTagAtRegex.Match(trimmed);
        if (!m.Success || m.Groups["close"].Success) return false;
        var name = m.Groups["name"].Value.ToLowerInvariant();
        return BlockHtmlTags.Contains(name);
    }

    private static string CollectHtmlBlock(IReadOnlyList<string> lines, ref int i)
    {
        var sb = new StringBuilder();
        var balance = 0;
        var first = true;
        while (i < lines.Count)
        {
            var line = lines[i];
            if (!first && balance <= 0 && string.IsNullOrWhiteSpace(line)) break;
            if (sb.Length > 0) sb.Append('\n');
            sb.Append(line);
            first = false;
            i++;
            balance = HtmlBalance(sb.ToString());
            if (balance <= 0)
            {
                // Peek: stop at blank line (handled at loop top) or EOF.
                if (i >= lines.Count || string.IsNullOrWhiteSpace(lines[i])) break;
                // Continue only while the next line is clearly part of the
                // same block (another tag or a continuation of the tag soup).
                var next = lines[i].TrimStart();
                if (!next.StartsWith('<')) break;
                // Allow following sibling tags in the same block (badge rows).
                if (balance <= 0 && !next.StartsWith('<'))
                    break;
            }
        }
        return sb.ToString();
    }

    private static int HtmlBalance(string html)
    {
        var balance = 0;
        foreach (Match m in Regex.Matches(html, @"<\/?([a-zA-Z][a-zA-Z0-9-]*)[^>]*?(?<sc>/)?>",
                     RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, MatchTimeout))
        {
            var name = m.Groups[1].Value.ToLowerInvariant();
            if (name is "img" or "br" or "hr" or "source" or "input" or "meta" or "link") continue;
            if (m.Groups["sc"].Success) continue;
            balance += html[m.Index + 1] == '/' ? -1 : 1;
        }
        return balance;
    }

    // ------------------------------------------------------------------
    // Paragraphs and headings.
    // ------------------------------------------------------------------
    private static List<string> JoinParagraphLines(IReadOnlyList<string> lines)
    {
        var paragraphs = new List<string>();
        var sb = new StringBuilder();
        foreach (var raw in lines)
        {
            var trimmed = raw.Trim();
            if (trimmed.Length == 0)
            {
                if (sb.Length > 0) { paragraphs.Add(sb.ToString().Trim()); sb.Clear(); }
                continue;
            }
            var hardBreak = raw.EndsWith("  ", StringComparison.Ordinal) ||
                            trimmed.EndsWith('\\');
            if (trimmed.EndsWith('\\')) trimmed = trimmed[..^1].TrimEnd();
            if (sb.Length > 0)
                sb.Append(hardBreak ? "<br>" : " ");
            else if (paragraphs.Count > 0 || sb.Length > 0)
                sb.Append(' ');
            sb.Append(trimmed);
        }
        if (sb.Length > 0) paragraphs.Add(sb.ToString().Trim());
        return paragraphs;
    }

    private static List<UIElement> RenderParagraphText(string text, Ctx ctx)
    {
        var result = new List<UIElement>();
        var t = text.Trim();
        if (t.Length == 0) return result;
        if (TryCreateStandaloneBlockImage(t, ctx, null, out var image))
        {
            result.Add(image!);
            return result;
        }
        result.Add(CreateRichTextBlock(text, ctx));
        return result;
    }

    private static RichTextBlock CreateHeading(string text, int level, Ctx ctx)
    {
        var size = level switch { 1 => 20, 2 => 17, 3 => 15, _ => 14 };
        return CreateRichTextBlock(text, ctx, fontSize: size, bold: true,
            margin: new Thickness(0, 6, 0, 2));
    }

    private static RichTextBlock CreateRichTextBlock(string text, Ctx ctx, double fontSize = 14,
        bool bold = false, bool italic = false, TextAlignment alignment = TextAlignment.Left,
        Thickness? margin = null, double imageMaxWidth = 320, double imageMaxHeight = 240)
    {
        var block = new RichTextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
            TextAlignment = alignment
        };
        var paragraph = new Paragraph
        {
            Margin = margin ?? new Thickness(0, 2, 0, 4),
            LineHeight = fontSize * 1.45
        };
        var state = new InlineState
        {
            Bold = bold, Italic = italic, FontSize = fontSize,
            ImageMaxWidth = imageMaxWidth, ImageMaxHeight = imageMaxHeight
        };
        AppendInlines(paragraph.Inlines, text, ctx, state, 0);
        block.Blocks.Add(paragraph);
        return block;
    }

    private static Border CreateDivider() => new()
    {
        Height = 1,
        Margin = new Thickness(0, 4, 0, 4),
        Background = ResolveBrush("DividerBrush")
    };

    private static Border CreateCodeBlock(string code)
    {
        var text = new TextBlock
        {
            Text = code,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true
        };
        return new Border
        {
            Background = ResolveBrush("SubtleSurfaceBrush"),
            BorderBrush = ResolveBrush("DividerBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10),
            Child = text
        };
    }

    // ------------------------------------------------------------------
    // Tables (Markdown + HTML share one renderer).
    // ------------------------------------------------------------------
    private enum CellAlign { Left, Center, Right }

    private static bool IsTableStart(IReadOnlyList<string> lines, int index)
    {
        if (index + 1 >= lines.Count) return false;
        var header = lines[index];
        var separator = lines[index + 1];
        if (!header.Contains('|')) return false;
        if (!TableSeparatorRegex.IsMatch(separator)) return false;
        var headerCells = SplitTableRow(header);
        var separatorCells = SplitTableRow(separator);
        return headerCells.Count >= 1 && headerCells.Count == separatorCells.Count &&
               separatorCells.All(c => c.All(ch => ch is '-' or ':' or ' '));
    }

    private static (List<string> Headers, List<List<string>> Rows, List<CellAlign> Aligns)
        ParseMarkdownTable(IReadOnlyList<string> lines, ref int i)
    {
        var headers = SplitTableRow(lines[i]);
        var separatorCells = SplitTableRow(lines[i + 1]);
        var aligns = separatorCells.Select(c =>
        {
            var t = c.Trim();
            var left = t.StartsWith(':');
            var right = t.EndsWith(':');
            return left && right ? CellAlign.Center : right ? CellAlign.Right : CellAlign.Left;
        }).ToList();
        i += 2;
        var rows = new List<List<string>>();
        while (i < lines.Count)
        {
            var line = lines[i];
            if (string.IsNullOrWhiteSpace(line) || !line.Contains('|')) break;
            var cells = SplitTableRow(line);
            while (cells.Count < headers.Count) cells.Add("");
            if (cells.Count > headers.Count) cells = cells[..headers.Count];
            rows.Add(cells);
            i++;
        }
        return (headers, rows, aligns);
    }

    private static List<string> SplitTableRow(string line)
    {
        var t = line.Trim();
        const char placeholder = '\u0001';
        t = t.Replace("\\|", placeholder.ToString());
        if (t.StartsWith('|')) t = t[1..];
        if (t.EndsWith('|')) t = t[..^1];
        var cells = new List<string>();
        var sb = new StringBuilder();
        var inCode = false;
        foreach (var c in t)
        {
            if (c == '`') inCode = !inCode;
            if (c == '|' && !inCode)
            {
                cells.Add(sb.ToString().Trim().Replace(placeholder, '|'));
                sb.Clear();
            }
            else sb.Append(c);
        }
        cells.Add(sb.ToString().Trim().Replace(placeholder, '|'));
        return cells;
    }

    private static UIElement? CreateTable(List<string> headers, List<List<string>> rows,
        List<CellAlign> aligns, Ctx ctx,
        IReadOnlyList<int>? headerSpans = null, IReadOnlyList<IReadOnlyList<int>>? rowSpans = null)
    {
        if (headers.Count == 0) return null;
        var totalCols = 0;
        for (var c = 0; c < headers.Count; c++)
            totalCols += headerSpans is not null && c < headerSpans.Count ? Math.Max(1, headerSpans[c]) : 1;
        if (totalCols == 0) return null;

        var grid = new Grid();
        for (var c = 0; c < totalCols; c++)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        void AddCell(int row, int col, int span, string content, bool header, CellAlign align)
        {
            // Image-only cells are centered even without an explicit align
            // (matching how the source pages present gallery tables), and
            // cell images get larger caps than prose inline images.
            var effectiveAlign = align;
            if (effectiveAlign == CellAlign.Left && !header && IsImageOnlyCell(content))
                effectiveAlign = CellAlign.Center;
            var alignment = effectiveAlign switch
            {
                CellAlign.Center => TextAlignment.Center,
                CellAlign.Right => TextAlignment.Right,
                _ => TextAlignment.Left
            };
            var cell = new Border
            {
                BorderBrush = ResolveBrush("DividerBrush"),
                BorderThickness = new Thickness(0, 0, 0, 1),
                Background = header ? ResolveBrush("SubtleSurfaceBrush") : null,
                Padding = new Thickness(8, 5, 8, 5),
                Child = CreateRichTextBlock(content, ctx, fontSize: 13, bold: header,
                    alignment: alignment, margin: new Thickness(0),
                    imageMaxWidth: 520, imageMaxHeight: 520)
            };
            Grid.SetRow(cell, row);
            Grid.SetColumn(cell, col);
            if (span > 1) Grid.SetColumnSpan(cell, span);
            grid.Children.Add(cell);
        }

        var headerCol = 0;
        for (var c = 0; c < headers.Count; c++)
        {
            var span = headerSpans is not null && c < headerSpans.Count ? Math.Max(1, headerSpans[c]) : 1;
            AddCell(0, headerCol, span, headers[c], true,
                c < aligns.Count ? aligns[c] : CellAlign.Left);
            headerCol += span;
        }

        for (var r = 0; r < rows.Count; r++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var col = 0;
            for (var c = 0; c < rows[r].Count; c++)
            {
                var span = rowSpans is not null && r < rowSpans.Count && c < rowSpans[r].Count
                    ? Math.Max(1, rowSpans[r][c])
                    : 1;
                AddCell(r + 1, col, span, rows[r][c], false,
                    col < aligns.Count ? aligns[col] : CellAlign.Left);
                col += span;
            }
        }

        return new Border
        {
            BorderBrush = ResolveBrush("DividerBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Margin = new Thickness(0, 4, 0, 4),
            Child = grid
        };
    }

    private static bool IsImageOnlyCell(string content)
    {
        var t = content.Trim();
        if (t.Length == 0) return false;
        var linked = MdLinkedImageAtRegex.Match(t);
        if (linked.Success && linked.Length == t.Length) return true;
        var md = MdImageAtRegex.Match(t);
        if (md.Success && md.Length == t.Length) return true;
        var htmlLinked = HtmlLinkedImageAtRegex.Match(t);
        if (htmlLinked.Success && htmlLinked.Length == t.Length) return true;
        var img = HtmlImgTagRegex.Match(t);
        return img.Success && img.Index == 0 && img.Length == t.Length;
    }

    private static UIElement? ParseHtmlTable(string tableInner, Ctx ctx)
    {
        var rowMatches = Regex.Matches(tableInner, @"<tr\b[^>]*>(.*?)</tr\s*>",
            RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeout);
        if (rowMatches.Count == 0) return null;

        var parsed = new List<(List<string> Cells, List<CellAlign> Aligns, List<int> Spans)>();
        foreach (Match row in rowMatches)
        {
            var cells = new List<string>();
            var aligns = new List<CellAlign>();
            var spans = new List<int>();
            foreach (Match cell in Regex.Matches(row.Groups[1].Value, @"<t([hd])\b([^>]*)>(.*?)</t\1\s*>",
                         RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeout))
            {
                cells.Add(cell.Groups[3].Value.Trim());
                var alignAttr = GetAttr(cell.Groups[2].Value, "align");
                aligns.Add(alignAttr?.ToLowerInvariant() switch
                {
                    "center" => CellAlign.Center,
                    "right" => CellAlign.Right,
                    _ => CellAlign.Left
                });
                var span = 1;
                var colspanAttr = GetAttr(cell.Groups[2].Value, "colspan");
                if (colspanAttr is not null && int.TryParse(colspanAttr, out var cs))
                    span = Math.Clamp(cs, 1, 6);
                spans.Add(span);
            }
            if (cells.Count > 0) parsed.Add((cells, aligns, spans));
        }
        if (parsed.Count == 0) return null;

        var totalCols = parsed.Max(p => p.Spans.Sum());
        if (totalCols == 0) return null;

        void Pad(List<string> cells, List<int> spans)
        {
            while (spans.Sum() < totalCols) { cells.Add(""); spans.Add(1); }
        }

        var headers = parsed[0].Cells;
        var headerSpans = parsed[0].Spans;
        Pad(headers, headerSpans);
        var aligns0 = parsed[0].Aligns;
        while (aligns0.Count < headers.Count) aligns0.Add(CellAlign.Left);

        var rows = new List<List<string>>();
        var rowSpans = new List<List<int>>();
        foreach (var p in parsed.Skip(1))
        {
            Pad(p.Cells, p.Spans);
            rows.Add(p.Cells);
            rowSpans.Add(p.Spans);
        }
        return CreateTable(headers, rows, aligns0, ctx, headerSpans, rowSpans);
    }

    // ------------------------------------------------------------------
    // Lists.
    // ------------------------------------------------------------------
    private sealed class ListItemInfo
    {
        public int Indent;
        public bool Ordered;
        public int Number;
        public string Content = "";
        public int ContentIndent;
    }

    private static ListItemInfo? ParseListItem(string line)
    {
        var m = ListItemRegex.Match(line);
        if (!m.Success) return null;
        var indentText = m.Groups["indent"].Value;
        var indent = 0;
        foreach (var c in indentText) indent += c == '\t' ? 4 : 1;
        var ordered = m.Groups["num"].Success;
        var markerLen = m.Groups["bullet"].Success ? 1 : m.Groups["num"].Value.Length + 1;
        var content = m.Groups["content"].Value;
        // Content indent: marker end column + separating spaces (cap spaces at 4 for stability).
        var afterMarker = line[(indentText.Length + markerLen)..];
        var spaces = 0;
        while (spaces < afterMarker.Length && (afterMarker[spaces] == ' ' || afterMarker[spaces] == '\t'))
            spaces += afterMarker[spaces] == '\t' ? 4 : 1;
        var contentIndent = indent + markerLen + Math.Min(spaces, 4);
        if (string.IsNullOrWhiteSpace(content) && spaces == 0 && !m.Groups["eol"].Success)
            return null;
        return new ListItemInfo
        {
            Indent = indent,
            Ordered = ordered,
            Number = ordered && int.TryParse(m.Groups["num"].Value, out var n) ? n : 1,
            Content = content.TrimEnd(),
            ContentIndent = contentIndent
        };
    }

    private static UIElement RenderListLevel(IReadOnlyList<string> lines, Ctx ctx)
    {
        var panel = new StackPanel { Spacing = 3 };
        int? orderedCounter = null;
        var idx = 0;
        while (idx < lines.Count)
        {
            var line = lines[idx];
            if (string.IsNullOrWhiteSpace(line)) { idx++; continue; }
            var item = ParseListItem(line);
            if (item is null)
            {
                panel.Children.Add(CreateRichTextBlock(line.Trim(), ctx, margin: new Thickness(0, 1, 0, 1)));
                idx++;
                continue;
            }

            var itemLines = new List<string> { item.Content };
            idx++;
            while (idx < lines.Count)
            {
                var l = lines[idx];
                if (string.IsNullOrWhiteSpace(l))
                {
                    var j = idx + 1;
                    while (j < lines.Count && string.IsNullOrWhiteSpace(lines[j])) j++;
                    if (j < lines.Count && IndentCols(lines[j]) > item.Indent)
                    {
                        itemLines.Add("");
                        idx++;
                        continue;
                    }
                    break;
                }
                if (IndentCols(l) > item.Indent)
                {
                    itemLines.Add(Dedent(l, Math.Min(item.ContentIndent, IndentCols(l))));
                    idx++;
                    continue;
                }
                break;
            }

            panel.Children.Add(RenderListItem(item, itemLines, ref orderedCounter, ctx));
        }
        return panel;
    }

    private static UIElement RenderListItem(ListItemInfo item, List<string> rawLines,
        ref int? orderedCounter, Ctx ctx)
    {
        string marker;
        var task = TaskItemRegex.Match(rawLines.Count > 0 ? rawLines[0] : "");
        if (task.Success)
        {
            var done = task.Groups[1].Value.Equals("x", StringComparison.OrdinalIgnoreCase);
            marker = done ? "\u2611" : "\u2610";
            rawLines[0] = task.Groups[2].Value;
        }
        else if (item.Ordered)
        {
            orderedCounter ??= item.Number;
            marker = $"{orderedCounter.Value}.";
            orderedCounter++;
        }
        else
        {
            orderedCounter = null;
            marker = "\u2022";
        }

        // Split into leading text lines and any nested-list remainder.
        var textLines = new List<string>();
        var subLines = new List<string>();
        var inSub = false;
        foreach (var l in rawLines)
        {
            if (!inSub && ParseListItem(l) is not null && textLines.Count > 0)
                inSub = true;
            if (inSub) subLines.Add(l);
            else textLines.Add(l);
        }

        var content = new StackPanel { Spacing = 2 };
        foreach (var para in JoinParagraphLines(textLines))
            content.Children.Add(CreateRichTextBlock(para, ctx, margin: new Thickness(0, 1, 0, 1)));
        if (subLines.Any(l => ParseListItem(l) is not null))
            content.Children.Add(RenderListLevel(subLines, ctx));

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(26) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var markerBlock = new TextBlock
        {
            Text = marker,
            FontSize = 14,
            Margin = new Thickness(0, 2, 6, 0),
            TextWrapping = TextWrapping.NoWrap
        };
        Grid.SetColumn(markerBlock, 0);
        Grid.SetColumn(content, 1);
        grid.Children.Add(markerBlock);
        grid.Children.Add(content);
        return grid;
    }

    // ------------------------------------------------------------------
    // HTML blocks.
    // ------------------------------------------------------------------
    private static List<UIElement> RenderHtmlBlock(string html, Ctx ctx)
    {
        var result = new List<UIElement>();
        var s = html.Trim();
        if (s.Length == 0) return result;

        string? align = null;
        // Unwrap whole-string container tags, capturing alignment on the way.
        for (var pass = 0; pass < 4; pass++)
        {
            var m = Regex.Match(s, @"^<(div|p|center|span|section)\b([^>]*)>(.*)</\1\s*>$",
                RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeout);
            if (!m.Success) break;
            align ??= ExtractAlign(m.Groups[2].Value);
            var inner = m.Groups[3].Value.Trim();
            if (inner.Length == 0) break;
            // Only unwrap when the closing tag really terminates the block:
            // the greedy match already anchors it at the end; nested same
            // tags inside are preserved as inner content.
            s = inner;
        }
        align ??= ExtractAlign(s[..Math.Min(s.Length, 400)]);

        var tableMatch = Regex.Match(s, @"<table\b[^>]*>(.*?)</table\s*>",
            RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeout);
        if (tableMatch.Success && s.StartsWith("<table", StringComparison.OrdinalIgnoreCase))
        {
            var table = ParseHtmlTable(tableMatch.Groups[1].Value, ctx);
            if (table is not null) { result.Add(table); return result; }
        }

        if (Regex.IsMatch(s, @"^<details\b", RegexOptions.IgnoreCase, MatchTimeout))
        {
            var details = RenderDetails(s, ctx);
            if (details is not null) { result.Add(details); return result; }
        }

        if (Regex.IsMatch(s, @"^<pre\b", RegexOptions.IgnoreCase, MatchTimeout))
        {
            var pre = Regex.Match(s, @"^<pre\b[^>]*>(.*)</pre\s*>$",
                RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeout);
            var code = pre.Success ? DecodeEntities(StripTags(pre.Groups[1].Value)) : StripTags(s);
            result.Add(CreateCodeBlock(code.Trim('\n')));
            return result;
        }

        if (Regex.IsMatch(s, @"^<hr\b", RegexOptions.IgnoreCase, MatchTimeout))
        {
            result.Add(CreateDivider());
            return result;
        }

        if (Regex.IsMatch(s, @"^(<br\b[^>]*>\s*)+$", RegexOptions.IgnoreCase, MatchTimeout))
            return result; // pure spacer

        var images = TryParseImageSequence(s, ctx, align);
        if (images is not null)
        {
            result.AddRange(images);
            return result;
        }

        if (TryCreateStandaloneBlockImage(s, ctx, align, out var single))
        {
            result.Add(single!);
            return result;
        }

        var alignment = align switch
        {
            "center" => TextAlignment.Center,
            "right" => TextAlignment.Right,
            _ => TextAlignment.Left
        };
        result.Add(CreateRichTextBlock(s, ctx, alignment: alignment));
        return result;
    }

    private static string? ExtractAlign(string tagText)
    {
        var m = Regex.Match(tagText, @"\balign\s*=\s*[""']?(left|center|right)", RegexOptions.IgnoreCase, MatchTimeout);
        if (m.Success) return m.Groups[1].Value.ToLowerInvariant();
        m = Regex.Match(tagText, @"text-align\s*:\s*(left|center|right)", RegexOptions.IgnoreCase, MatchTimeout);
        return m.Success ? m.Groups[1].Value.ToLowerInvariant() : null;
    }

    private static UIElement? RenderDetails(string s, Ctx ctx)
    {
        var summaryMatch = Regex.Match(s, @"<summary\b[^>]*>(.*?)</summary\s*>",
            RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeout);
        var summary = summaryMatch.Success ? summaryMatch.Groups[1].Value.Trim() : "";
        var body = s;
        if (summaryMatch.Success)
            body = s[..summaryMatch.Index] + s[(summaryMatch.Index + summaryMatch.Length)..];
        body = Regex.Replace(body, @"</?details\b[^>]*>", "", RegexOptions.IgnoreCase, MatchTimeout).Trim();
        if (body.Length == 0 && summary.Length == 0) return null;

        var stack = new StackPanel { Spacing = 4 };
        if (summary.Length > 0)
            stack.Children.Add(CreateRichTextBlock(summary, ctx, bold: true, margin: new Thickness(0)));
        if (body.Length > 0)
        {
            foreach (var para in body.Split(["\n\n"], StringSplitOptions.None))
            {
                var p = para.Trim();
                if (p.Length == 0) continue;
                stack.Children.Add(CreateRichTextBlock(p.Replace('\n', ' '), ctx, margin: new Thickness(0)));
            }
        }
        return new Border
        {
            BorderBrush = ResolveBrush("DividerBrush"),
            BorderThickness = new Thickness(3, 0, 0, 0),
            Padding = new Thickness(10, 2, 0, 2),
            Margin = new Thickness(0, 2, 0, 2),
            Child = stack
        };
    }

    private static List<UIElement>? TryParseImageSequence(string s, Ctx ctx, string? align)
    {
        var elements = new List<UIElement>();
        var pos = 0;
        while (pos < s.Length)
        {
            var rest = s[pos..].TrimStart();
            pos = s.Length - rest.Length;
            if (rest.Length == 0) break;
            var br = Regex.Match(rest, @"^<br\b[^>]*>\s*", RegexOptions.IgnoreCase, MatchTimeout);
            if (br.Success && br.Length > 0) { pos += br.Length; continue; }
            if (TryMatchLinkedImage(rest, out var elLinked, out var consumed, ctx, block: true, align, out _))
            {
                elements.Add(elLinked!);
                pos += consumed;
                continue;
            }
            if (TryMatchSingleImage(rest, out var elSingle, out var consumed2, ctx, block: true, align))
            {
                elements.Add(elSingle!);
                pos += consumed2;
                continue;
            }
            return null;
        }
        return elements.Count > 0 ? elements : null;
    }

    private static bool TryCreateStandaloneBlockImage(string text, Ctx ctx, string? align,
        out UIElement? element)
    {
        element = null;
        var t = text.Trim();
        if (TryMatchLinkedImage(t, out var linked, out var consumed, ctx, block: true, align, out _)
            && t[consumed..].Trim().Length == 0)
        {
            element = linked;
            return true;
        }
        if (TryMatchSingleImage(t, out var single, out var consumed2, ctx, block: true, align)
            && t[consumed2..].Trim().Length == 0)
        {
            element = single;
            return true;
        }
        return false;
    }

    private static readonly Regex MdLinkedImageAtRegex = new(
        @"^\[!\[(?<alt>[^\]]*)\]\(\s*<?(?<img>[^\s)]+)>?(?:\s+[""'][^""']*[""'])?\s*\)\]\(\s*<?(?<href>[^\s)]+)>?(?:\s+[""'][^""']*[""'])?\s*\)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, MatchTimeout);
    private static readonly Regex MdImageAtRegex = new(
        @"^!\[(?<alt>[^\]]*)\]\(\s*<?(?<url>[^\s)]+)>?(?:\s+[""'](?<title>[^""']*)[""'])?\s*\)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, MatchTimeout);
    private static readonly Regex HtmlLinkedImageAtRegex = new(
        @"^<a\b(?<aattrs>[^>]*)>\s*(?<img><img\b[^>]*>)\s*</a\s*>",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, MatchTimeout);
    private static readonly Regex HtmlPictureAtRegex = new(
        @"^<picture\b[^>]*>(?<inner>.*?)</picture\s*>",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Singleline);

    private static bool TryMatchLinkedImage(string text, out UIElement? element, out int consumed,
        Ctx ctx, bool block, string? align, out string? href,
        double inlineMaxWidth = 320, double inlineMaxHeight = 240)
    {
        element = null;
        consumed = 0;
        href = null;

        var html = HtmlLinkedImageAtRegex.Match(text);
        if (html.Success)
        {
            var imgTag = html.Groups["img"].Value;
            var src = GetAttr(imgTag, "src");
            if (string.IsNullOrWhiteSpace(src)) return false;
            href = GetAttr(html.Groups["aattrs"].Value, "href");
            var img = CreateImageElement(src, GetAttr(imgTag, "alt"), GetAttr(imgTag, "title"),
                ctx, block, ParseDim(GetAttr(imgTag, "width")), ParseDim(GetAttr(imgTag, "height")),
                GetAttr(imgTag, "align") ?? align, inlineMaxWidth, inlineMaxHeight);
            element = WrapLinkedImage(img, href, block);
            consumed = html.Length;
            return true;
        }

        var pic = HtmlPictureAtRegex.Match(text);
        if (pic.Success)
        {
            var imgTagMatch = HtmlImgTagRegex.Match(pic.Groups["inner"].Value);
            if (imgTagMatch.Success)
            {
                var imgTag = imgTagMatch.Value;
                var src = GetAttr(imgTag, "src");
                if (string.IsNullOrWhiteSpace(src)) return false;
                var img = CreateImageElement(src, GetAttr(imgTag, "alt"), GetAttr(imgTag, "title"),
                    ctx, block, ParseDim(GetAttr(imgTag, "width")), ParseDim(GetAttr(imgTag, "height")),
                    GetAttr(imgTag, "align") ?? align, inlineMaxWidth, inlineMaxHeight);
                element = img;
                consumed = pic.Length;
                return true;
            }
            return false;
        }

        var md = MdLinkedImageAtRegex.Match(text);
        if (md.Success)
        {
            href = md.Groups["href"].Value;
            var img = CreateImageElement(md.Groups["img"].Value, md.Groups["alt"].Value, null,
                ctx, block, null, null, align, inlineMaxWidth, inlineMaxHeight);
            element = WrapLinkedImage(img, href, block);
            consumed = md.Length;
            return true;
        }
        return false;
    }

    private static bool TryMatchSingleImage(string text, out UIElement? element, out int consumed,
        Ctx ctx, bool block, string? align,
        double inlineMaxWidth = 320, double inlineMaxHeight = 240)
    {
        element = null;
        consumed = 0;

        var img = HtmlImgTagRegex.Match(text);
        if (img.Success && img.Index == 0)
        {
            var tag = img.Value;
            var src = GetAttr(tag, "src");
            if (string.IsNullOrWhiteSpace(src)) return false;
            element = CreateImageElement(src, GetAttr(tag, "alt"), GetAttr(tag, "title"), ctx, block,
                ParseDim(GetAttr(tag, "width")), ParseDim(GetAttr(tag, "height")),
                GetAttr(tag, "align") ?? align, inlineMaxWidth, inlineMaxHeight);
            consumed = img.Length;
            return true;
        }

        var md = MdImageAtRegex.Match(text);
        if (md.Success)
        {
            element = CreateImageElement(md.Groups["url"].Value, md.Groups["alt"].Value,
                md.Groups["title"].Success ? md.Groups["title"].Value : null, ctx, block, null, null, align,
                inlineMaxWidth, inlineMaxHeight);
            consumed = md.Length;
            return true;
        }
        return false;
    }

    private static UIElement WrapLinkedImage(UIElement image, string? href, bool block)
    {
        if (block && image is FrameworkElement fe)
            AttachTapOpen(fe, href);
        return image;
    }

    // Linked images are tap-to-open instead of being wrapped in a
    // Hyperlink: WinUI rejects InlineUIContainer inside Hyperlink
    // inlines, which previously crashed rendering of README tables
    // whose cells contain <a><img></a> badges.
    private static void AttachTapOpen(FrameworkElement element, string? href)
    {
        if (string.IsNullOrWhiteSpace(href) || !IsNavigable(href) ||
            !Uri.TryCreate(href, UriKind.Absolute, out var uri))
            return;
        element.Tapped += async (_, _) =>
        {
            try { await Launcher.LaunchUriAsync(uri); } catch { }
        };
    }

    // ------------------------------------------------------------------
    // Images.
    // ------------------------------------------------------------------
    private static FrameworkElement CreateImageElement(string url, string? alt, string? title, Ctx ctx,
        bool block, double? width, double? height, string? align,
        double inlineMaxWidth = 320, double inlineMaxHeight = 240)
    {
        var image = new Image
        {
            Stretch = Stretch.Uniform,
            HorizontalAlignment = align?.ToLowerInvariant() switch
            {
                "center" => HorizontalAlignment.Center,
                "right" => HorizontalAlignment.Right,
                _ => HorizontalAlignment.Left
            },
            MaxWidth = block
                ? Math.Clamp(width ?? 680, 16, 720)
                : Math.Clamp(width ?? inlineMaxWidth, 16, inlineMaxWidth),
            MaxHeight = block
                ? (height.HasValue ? Math.Min(height.Value, 1200) : double.PositiveInfinity)
                : (height.HasValue ? Math.Min(height.Value, inlineMaxHeight) : inlineMaxHeight)
        };
        var tip = !string.IsNullOrWhiteSpace(title) ? title : alt;
        if (!string.IsNullOrWhiteSpace(tip))
            ToolTipService.SetToolTip(image, tip);

        // CAI-25: images load ONLY through the caller's cache delegate and
        // ONLY for absolute HTTPS URLs. There is deliberately no direct
        // file:// load path for untrusted markdown anymore.
        if (ctx.ImageCache is not null && IsAbsoluteHttps(url))
            _ = LoadImageAsync(image, url.Trim(), ctx.ImageCache);

        // All images get a rounded-corner frame: Border clips its child to
        // the corner radius, so previews and thumbnails render with
        // rounded edges (matching Hugging Face/GitHub presentation).
        return new Border
        {
            CornerRadius = new CornerRadius(block ? 10 : 8),
            HorizontalAlignment = image.HorizontalAlignment,
            Child = image
        };
    }

    private static async Task LoadImageAsync(Image image, string url, Func<string, Task<string>> imageCache)
    {
        string? path;
        try
        {
            path = await imageCache(url);
        }
        catch
        {
            // Preview caching is best-effort: a failed badge/preview simply
            // stays blank instead of breaking the README layout.
            return;
        }

        if (string.IsNullOrWhiteSpace(path)) return;
        var uri = LocalFileUri(path);
        var dispatcher = image.DispatcherQueue;
        if (dispatcher is null || dispatcher.HasThreadAccess)
        {
            try { image.Source = new BitmapImage(uri); } catch { }
        }
        else
        {
            dispatcher.TryEnqueue(() =>
            {
                try { image.Source = new BitmapImage(uri); } catch { }
            });
        }
    }

    private static Uri LocalFileUri(string path)
    {
        if (Uri.TryCreate(path, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeFile)
            return uri;
        return new Uri("file:///" + path.Replace('\\', '/').TrimStart('/'));
    }

    // ------------------------------------------------------------------
    // Inline parsing.
    // ------------------------------------------------------------------
    private static void AppendInlines(IList<Inline> target, string text, Ctx ctx, InlineState state, int depth)
    {
        if (text.Length == 0) return;
        if (depth > 24)
        {
            AddStateRun(target, StripTags(DecodeEntities(text)), state);
            return;
        }

        var buf = new StringBuilder();
        void Flush()
        {
            if (buf.Length == 0) return;
            AddStateRun(target, buf.ToString(), state);
            buf.Clear();
        }

        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];

            // Backslash escape of punctuation.
            if (c == '\\' && i + 1 < text.Length && IsPunctuation(text[i + 1]))
            {
                buf.Append(text[i + 1]);
                i += 2;
                continue;
            }

            // Code span.
            if (c == '`')
            {
                var runLen = CountRun(text, i, '`');
                var close = FindCodeSpanClose(text, i + runLen, runLen);
                if (close >= 0)
                {
                    var content = text[(i + runLen)..close];
                    if (content.Length >= 2 && content.StartsWith(' ') && content.EndsWith(' ') &&
                        content.Trim().Length > 0)
                        content = content[1..^1];
                    Flush();
                    target.Add(new Run
                    {
                        Text = content,
                        FontFamily = new FontFamily("Consolas"),
                        FontSize = Math.Max(11, state.FontSize - 1),
                        FontWeight = state.Bold ? FontWeights.SemiBold : FontWeights.Normal,
                        FontStyle = state.Italic ? FontStyle.Italic : FontStyle.Normal
                    });
                    i = close + runLen;
                    continue;
                }
                buf.Append('`', runLen);
                i += runLen;
                continue;
            }

            // Image.
            if (c == '!' && i + 1 < text.Length && text[i + 1] == '[')
            {
                if (TryParseLinkedDestination(text, i + 1, ctx, out var url, out var end, out var altRaw, isImage: true))
                {
                    Flush();
                    if (state.SuppressLinks)
                    {
                        // Inside a link: InlineUIContainer in Hyperlink
                        // inlines is rejected by WinUI; degrade to alt text.
                        // (Single-image links are handled in AppendLink.)
                        AddStateRun(target, PlainAltText(altRaw), state);
                    }
                    else
                    {
                        var img = CreateImageElement(url, PlainAltText(altRaw), null, ctx, block: false, null, null, null, state.ImageMaxWidth, state.ImageMaxHeight);
                        target.Add(new InlineUIContainer { Child = img });
                    }
                    i = end;
                    continue;
                }
                buf.Append('!');
                i++;
                continue;
            }

            // Link (may wrap an image: [![alt](img)](href)).
            if (c == '[' && !state.SuppressLinks)
            {
                if (TryParseLinkedDestination(text, i, ctx, out var url, out var end, out var innerRaw, isImage: false))
                {
                    Flush();
                    AppendLink(target, innerRaw, url, ctx, state, depth);
                    i = end;
                    continue;
                }
                buf.Append('[');
                i++;
                continue;
            }

            // Angle-bracket constructs: autolinks, inline HTML.
            if (c == '<')
            {
                var rest = text[i..];
                var autolink = state.SuppressLinks ? null : AutolinkRegex.Match(rest);
                if (autolink is { Success: true })
                {
                    Flush();
                    var url = autolink.Groups[1].Value;
                    AppendHyperlink(target, url, url, ctx, state, depth);
                    i += autolink.Length;
                    continue;
                }
                var email = state.SuppressLinks ? null : EmailRegex.Match(rest);
                if (email is { Success: true })
                {
                    Flush();
                    AppendHyperlink(target, email.Groups[1].Value, "mailto:" + email.Groups[1].Value, ctx, state, depth);
                    i += email.Length;
                    continue;
                }
                var commentEnd = rest.StartsWith("<!--", StringComparison.Ordinal)
                    ? rest.IndexOf("-->", StringComparison.Ordinal)
                    : -1;
                if (commentEnd >= 0)
                {
                    i += commentEnd + 3;
                    continue;
                }
                var tag = HtmlTagAtRegex.Match(rest);
                if (tag.Success)
                {
                    var name = tag.Groups["name"].Value.ToLowerInvariant();
                    var isClose = tag.Groups["close"].Success;
                    var selfClose = tag.Groups["selfclose"].Success;
                    var tagEnd = i + tag.Length;
                    if (!isClose && name == "img")
                    {
                        var src = GetAttr(tag.Value, "src");
                        Flush();
                        if (!string.IsNullOrWhiteSpace(src))
                        {
                            if (state.SuppressLinks)
                            {
                                AddStateRun(target, DecodeEntities(GetAttr(tag.Value, "alt") ?? ""), state);
                            }
                            else
                            {
                                var img = CreateImageElement(src, GetAttr(tag.Value, "alt"), GetAttr(tag.Value, "title"),
                                    ctx, block: false, ParseDim(GetAttr(tag.Value, "width")),
                                    ParseDim(GetAttr(tag.Value, "height")), GetAttr(tag.Value, "align"),
                                    state.ImageMaxWidth, state.ImageMaxHeight);
                                target.Add(new InlineUIContainer { Child = img });
                            }
                        }
                        i = tagEnd;
                        continue;
                    }
                    if (!isClose && name == "br")
                    {
                        Flush();
                        target.Add(new LineBreak());
                        i = tagEnd;
                        continue;
                    }
                    if (!isClose && name == "picture" && !selfClose)
                    {
                        var closeIdx = FindClosingTag(text, tagEnd, "picture");
                        if (closeIdx >= 0)
                        {
                            var inner = text[tagEnd..closeIdx];
                            var imgMatch = HtmlImgTagRegex.Match(inner);
                            if (imgMatch.Success)
                            {
                                var src = GetAttr(imgMatch.Value, "src");
                                Flush();
                                if (!string.IsNullOrWhiteSpace(src))
                                {
                                    if (state.SuppressLinks)
                                    {
                                        AddStateRun(target, DecodeEntities(GetAttr(imgMatch.Value, "alt") ?? ""), state);
                                    }
                                    else
                                    {
                                        var img = CreateImageElement(src, GetAttr(imgMatch.Value, "alt"),
                                            GetAttr(imgMatch.Value, "title"), ctx, block: false,
                                            ParseDim(GetAttr(imgMatch.Value, "width")),
                                            ParseDim(GetAttr(imgMatch.Value, "height")),
                                            GetAttr(imgMatch.Value, "align"),
                                            state.ImageMaxWidth, state.ImageMaxHeight);
                                        target.Add(new InlineUIContainer { Child = img });
                                    }
                                }
                            }
                            i = SkipPastTag(text, closeIdx);
                            continue;
                        }
                    }
                    if (!isClose && !selfClose && name is "a" or "b" or "strong" or "i" or "em" or "code" or "s" or "del" or "strike" or "sub" or "sup")
                    {
                        var closeIdx = FindClosingTag(text, tagEnd, name);
                        if (closeIdx >= 0)
                        {
                            var inner = text[tagEnd..closeIdx];
                            Flush();
                            AppendTaggedInline(target, name, tag.Value, inner, ctx, state, depth);
                            i = SkipPastTag(text, closeIdx);
                            continue;
                        }
                    }
                    // Block-ish tags inside a paragraph (e.g. a <div> caption
                    // under a thumbnail in a table cell): start a new line
                    // so following content is not glued after an image.
                    if (!isClose && name is "div" or "p")
                    {
                        if (buf.Length > 0 || target.Count > 0)
                        {
                            Flush();
                            target.Add(new LineBreak());
                        }
                        i = tagEnd;
                        continue;
                    }
                    // Unknown/void/closing tag: drop the tag, keep scanning its content.
                    i = tagEnd;
                    continue;
                }
                buf.Append('<');
                i++;
                continue;
            }

            // Strikethrough.
            if (c == '~' && i + 1 < text.Length && text[i + 1] == '~')
            {
                var close = FindClosingDelimiter(text, i + 2, '~', 2, underscore: false);
                if (close >= 0)
                {
                    var inner = text[(i + 2)..close];
                    if (inner.Length > 0)
                    {
                        Flush();
                        var st = state.Clone();
                        st.Strike = true;
                        AppendInlines(target, inner, ctx, st, depth + 1);
                        i = close + 2;
                        continue;
                    }
                }
                buf.Append("~~");
                i += 2;
                continue;
            }

            // Emphasis runs.
            if (c is '*' or '_')
            {
                if (TryConsumeEmphasis(target, text, ref i, ctx, state, depth, Flush))
                    continue;
                var runLen = CountRun(text, i, c);
                buf.Append(c, runLen);
                i += runLen;
                continue;
            }

            // HTML entity.
            if (c == '&')
            {
                var entity = EntityRegex.Match(text, i);
                if (entity.Success && entity.Index == i)
                {
                    var decoded = DecodeEntityBody(entity.Groups[1].Value);
                    if (decoded is not null)
                    {
                        buf.Append(decoded);
                        i += entity.Length;
                        continue;
                    }
                }
                buf.Append('&');
                i++;
                continue;
            }

            // Bare URL / www.
            if ((c == 'h' || c == 'w') && !state.SuppressLinks && IsUrlBoundary(text, i))
            {
                var rest = text[i..];
                var m = BareUrlRegex.Match(rest);
                if (m.Success && m.Index == 0)
                {
                    var token = TrimUrlToken(m.Value);
                    if (token.Length > 0)
                    {
                        Flush();
                        var href = token.StartsWith("www.", StringComparison.OrdinalIgnoreCase)
                            ? "https://" + token
                            : token;
                        AppendHyperlink(target, token, href, ctx, state, depth);
                        i += token.Length;
                        continue;
                    }
                }
            }

            buf.Append(c);
            i++;
        }
        Flush();
    }

    private static bool TryConsumeEmphasis(IList<Inline> target, string text, ref int i, Ctx ctx,
        InlineState state, int depth, Action flush)
    {
        var delim = text[i];
        var runLen = CountRun(text, i, delim);
        // Underscore emphasis is not recognized intraword (snake_case stays literal).
        if (delim == '_' && i > 0 && char.IsLetterOrDigit(text[i - 1])) return false;
        if (i + runLen >= text.Length || char.IsWhiteSpace(text[i + runLen])) return false;

        for (var use = Math.Min(runLen, 3); use >= 1; use--)
        {
            var close = FindClosingDelimiter(text, i + runLen, delim, use, delim == '_');
            if (close < 0) continue;
            var inner = text[(i + use)..close];
            if (inner.Length == 0 || char.IsWhiteSpace(inner[^1])) continue;
            flush();
            var st = state.Clone();
            if (use >= 2) st.Bold = true;
            if (use == 1 || use >= 3) st.Italic = true;
            AppendInlines(target, inner, ctx, st, depth + 1);
            i = close + use;
            return true;
        }
        return false;
    }

    private static void AppendTaggedInline(IList<Inline> target, string name, string openTag, string inner,
        Ctx ctx, InlineState state, int depth)
    {
        switch (name)
        {
            case "a":
            {
                var href = GetAttr(openTag, "href");
                if (string.IsNullOrWhiteSpace(href))
                {
                    AppendInlines(target, inner, ctx, state, depth + 1);
                    return;
                }
                // Image-only anchor: linked image (+ optional distinct caption).
                var trimmed = inner.Trim();
                if (TryMatchSingleImage(trimmed, out var imgEl, out var consumed, ctx, block: false, null, state.ImageMaxWidth, state.ImageMaxHeight)
                    && trimmed[consumed..].Trim().Length == 0 && imgEl is FrameworkElement fe)
                {
                    AttachTapOpen(fe, href);
                    target.Add(new InlineUIContainer { Child = fe });
                    return;
                }
                AppendLink(target, inner, href, ctx, state, depth);
                return;
            }
            case "b":
            case "strong":
            {
                var st = state.Clone(); st.Bold = true;
                AppendInlines(target, inner, ctx, st, depth + 1);
                return;
            }
            case "i":
            case "em":
            {
                var st = state.Clone(); st.Italic = true;
                AppendInlines(target, inner, ctx, st, depth + 1);
                return;
            }
            case "code":
            {
                target.Add(new Run
                {
                    Text = DecodeEntities(StripTags(inner)),
                    FontFamily = new FontFamily("Consolas"),
                    FontSize = Math.Max(11, state.FontSize - 1),
                    FontWeight = state.Bold ? FontWeights.SemiBold : FontWeights.Normal,
                    FontStyle = state.Italic ? FontStyle.Italic : FontStyle.Normal
                });
                return;
            }
            case "s":
            case "del":
            case "strike":
            {
                var st = state.Clone(); st.Strike = true;
                AppendInlines(target, inner, ctx, st, depth + 1);
                return;
            }
            case "sub":
            {
                var st = state.Clone();
                st.FontSize = Math.Max(9, state.FontSize * 0.8);
                st.Baseline = state.Baseline - 2;
                AppendInlines(target, inner, ctx, st, depth + 1);
                return;
            }
            case "sup":
            {
                var st = state.Clone();
                st.FontSize = Math.Max(9, state.FontSize * 0.8);
                st.Baseline = state.Baseline + 4;
                AppendInlines(target, inner, ctx, st, depth + 1);
                return;
            }
            default:
                AppendInlines(target, inner, ctx, state, depth + 1);
                return;
        }
    }

    private static void AppendLink(IList<Inline> target, string innerRaw, string url, Ctx ctx,
        InlineState state, int depth)
    {
        // Single-image link ([![alt](img)](href) or [<img>](href)): render
        // the image directly on the target with tap-to-open. Wrapping it in
        // a Hyperlink would nest an InlineUIContainer inside Hyperlink
        // inlines, which WinUI rejects.
        var trimmedInner = innerRaw.Trim();
        var mdImg = MdImageAtRegex.Match(trimmedInner);
        if (mdImg.Success && mdImg.Length == trimmedInner.Length)
        {
            var linkedImg = CreateImageElement(mdImg.Groups["url"].Value,
                PlainAltText(mdImg.Groups["alt"].Value),
                mdImg.Groups["title"].Success ? mdImg.Groups["title"].Value : null,
                ctx, block: false, null, null, null, state.ImageMaxWidth, state.ImageMaxHeight);
            AttachTapOpen(linkedImg, url);
            target.Add(new InlineUIContainer { Child = linkedImg });
            return;
        }
        if (TryMatchSingleImage(trimmedInner, out var htmlImg, out var htmlConsumed, ctx, block: false, null, state.ImageMaxWidth, state.ImageMaxHeight)
            && htmlConsumed == trimmedInner.Length && htmlImg is FrameworkElement hfe)
        {
            AttachTapOpen(hfe, url);
            target.Add(new InlineUIContainer { Child = hfe });
            return;
        }

        // Inner content renders with link recognition suppressed: nested
        // Hyperlinks are rejected by WinUI (and a URL used as its own link
        // text would otherwise recurse forever).
        var innerState = state.Clone();
        innerState.SuppressLinks = true;
        if (IsNavigable(url) && Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            var link = new Hyperlink { NavigateUri = uri };
            AppendInlines(link.Inlines, innerRaw, ctx, innerState, depth + 1);
            if (link.Inlines.Count == 0)
                link.Inlines.Add(new Run { Text = url, FontSize = state.FontSize });
            target.Add(link);
        }
        else
        {
            AppendInlines(target, innerRaw, ctx, innerState, depth + 1);
        }
    }

    private static void AppendHyperlink(IList<Inline> target, string display, string href, Ctx ctx,
        InlineState state, int depth)
    {
        if (IsNavigable(href) && Uri.TryCreate(href, UriKind.Absolute, out var uri))
        {
            var link = new Hyperlink { NavigateUri = uri };
            // Display text for bare/autolinks is the URL itself: add it as a
            // plain run instead of re-parsing (re-parsing re-detects the URL
            // and attempts a nested Hyperlink, which WinUI rejects).
            AddStateRun(link.Inlines, display, state);
            target.Add(link);
        }
        else
        {
            AddStateRun(target, display, state);
        }
    }

    /// <summary>
    /// Parses a link/image destination starting at the opening bracket
    /// (<paramref name="bracketIndex"/> points at '['). Handles inline
    /// destinations, full/collapsed references, and shortcut references.
    /// </summary>
    private static bool TryParseLinkedDestination(string text, int bracketIndex, Ctx ctx,
        out string url, out int end, out string innerRaw, bool isImage)
    {
        url = "";
        end = bracketIndex;
        innerRaw = "";
        var close = FindBracketClose(text, bracketIndex);
        if (close < 0) return false;
        innerRaw = text[(bracketIndex + 1)..close];
        var pos = close + 1;

        // Inline destination: (dest "title")
        var p = pos;
        while (p < text.Length && (text[p] == ' ' || text[p] == '\t')) p++;
        if (p < text.Length && text[p] == '(')
        {
            if (TryParseInlineDestination(text, p + 1, out var dest, out var after))
            {
                url = dest;
                end = after;
                return true;
            }
            return false;
        }

        // Full / collapsed reference: [id] or []
        if (p < text.Length && text[p] == '[')
        {
            var refClose = text.IndexOf(']', p + 1);
            if (refClose < 0) return false;
            var refId = text[(p + 1)..refClose];
            if (string.IsNullOrWhiteSpace(refId)) refId = innerRaw;
            if (ctx.References.TryGetValue(NormalizeRefId(refId), out var refUrl))
            {
                url = refUrl;
                end = refClose + 1;
                return true;
            }
            return false;
        }

        // Shortcut reference: [text] alone (only when a definition exists).
        if (ctx.References.TryGetValue(NormalizeRefId(innerRaw), out var shortUrl))
        {
            url = shortUrl;
            end = pos;
            return true;
        }
        return false;
    }

    private static bool TryParseInlineDestination(string text, int pos, out string dest, out int end)
    {
        dest = "";
        end = pos;
        var p = pos;
        while (p < text.Length && char.IsWhiteSpace(text[p])) p++;
        if (p >= text.Length) return false;

        if (text[p] == '<')
        {
            var gt = text.IndexOf('>', p + 1);
            if (gt < 0) return false;
            dest = text[(p + 1)..gt];
            p = gt + 1;
        }
        else
        {
            var start = p;
            var depthParen = 0;
            while (p < text.Length)
            {
                var c = text[p];
                if (c == '\\' && p + 1 < text.Length) { p += 2; continue; }
                if (char.IsWhiteSpace(c)) break;
                if (c == '(') depthParen++;
                else if (c == ')')
                {
                    if (depthParen == 0) break;
                    depthParen--;
                }
                p++;
            }
            dest = text[start..p];
        }

        while (p < text.Length && char.IsWhiteSpace(text[p])) p++;

        // Optional title.
        if (p < text.Length && text[p] is '"' or '\'')
        {
            var quote = text[p];
            var closeQuote = text.IndexOf(quote, p + 1);
            if (closeQuote < 0) return false;
            p = closeQuote + 1;
            while (p < text.Length && char.IsWhiteSpace(text[p])) p++;
        }
        else if (p < text.Length && text[p] == '(')
        {
            var closeParen = text.IndexOf(')', p + 1);
            if (closeParen < 0) return false;
            p = closeParen + 1;
            while (p < text.Length && char.IsWhiteSpace(text[p])) p++;
        }

        if (p < text.Length && text[p] == ')')
        {
            end = p + 1;
            return true;
        }
        return false;
    }

    private static bool TryMatchSingleImageAt(string text, int index, out string url, out int end)
    {
        url = "";
        end = index;
        var m = MdImageAtRegex.Match(text[index..]);
        if (!m.Success || m.Index != 0) return false;
        url = m.Groups["url"].Value;
        end = index + m.Length;
        return true;
    }

    private static int FindBracketClose(string text, int openIndex)
    {
        var depth = 0;
        var i = openIndex;
        while (i < text.Length)
        {
            var c = text[i];
            if (c == '\\' && i + 1 < text.Length) { i += 2; continue; }
            if (c == '`')
            {
                var runLen = CountRun(text, i, '`');
                var close = FindCodeSpanClose(text, i + runLen, runLen);
                i = close >= 0 ? close + runLen : i + runLen;
                continue;
            }
            if (c == '[') depth++;
            else if (c == ']')
            {
                depth--;
                if (depth == 0) return i;
            }
            i++;
        }
        return -1;
    }

    private static int FindCodeSpanClose(string text, int start, int runLen)
    {
        var i = start;
        while (i < text.Length)
        {
            if (text[i] == '`')
            {
                var len = CountRun(text, i, '`');
                if (len == runLen) return i;
                i += len;
                continue;
            }
            i++;
        }
        return -1;
    }

    private static int FindClosingDelimiter(string text, int start, char delim, int minLen, bool underscore)
    {
        var i = start;
        while (i < text.Length)
        {
            var c = text[i];
            if (c == '\\' && i + 1 < text.Length) { i += 2; continue; }
            if (c == '`')
            {
                var runLen = CountRun(text, i, '`');
                var close = FindCodeSpanClose(text, i + runLen, runLen);
                i = close >= 0 ? close + runLen : i + runLen;
                continue;
            }
            if (c == delim)
            {
                var len = CountRun(text, i, delim);
                if (i > start && !char.IsWhiteSpace(text[i - 1]) && len >= minLen)
                {
                    if (underscore && i + len < text.Length && char.IsLetterOrDigit(text[i + len]))
                    {
                        i += len;
                        continue;
                    }
                    return i;
                }
                i += len;
                continue;
            }
            i++;
        }
        return -1;
    }

    private static int FindClosingTag(string text, int start, string name)
    {
        var pattern = "</" + Regex.Escape(name) + @"\s*>";
        var m = Regex.Match(text[start..], pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeout);
        return m.Success ? start + m.Index : -1;
    }

    private static int SkipPastTag(string text, int tagStart)
    {
        var gt = text.IndexOf('>', tagStart);
        return gt < 0 ? text.Length : gt + 1;
    }

    private static int CountRun(string text, int start, char c)
    {
        var n = 0;
        while (start + n < text.Length && text[start + n] == c) n++;
        return n;
    }

    private static bool IsPunctuation(char c) => char.IsPunctuation(c) || char.IsSymbol(c);

    private static bool IsUrlBoundary(string text, int i)
    {
        if (i == 0) return true;
        var prev = text[i - 1];
        return !(char.IsLetterOrDigit(prev) || prev is '_' or '/' or '.' or '@' or '-' or '#');
    }

    private static string TrimUrlToken(string token)
    {
        var t = token;
        while (t.Length > 0)
        {
            var last = t[^1];
            if (last is '.' or ',' or ';' or ':' or '!' or '?' or '\'' or '"' or '>' or ']')
            {
                t = t[..^1];
                continue;
            }
            if (last == ')')
            {
                var opens = t.Count(c => c == '(');
                var closes = t.Count(c => c == ')');
                if (closes > opens) { t = t[..^1]; continue; }
            }
            break;
        }
        return t;
    }

    private static bool IsAbsoluteHttps(string? url) =>
        !string.IsNullOrWhiteSpace(url) &&
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps;

    private static bool IsNavigable(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        uri.Scheme is "http" or "https" or "mailto";

    private static void AddStateRun(IList<Inline> target, string text, InlineState state)
    {
        if (text.Length == 0) return;
        target.Add(new Run
        {
            Text = text,
            FontSize = state.FontSize,
            FontWeight = state.Bold ? FontWeights.SemiBold : FontWeights.Normal,
            FontStyle = state.Italic ? FontStyle.Italic : FontStyle.Normal,
            TextDecorations = state.Strike ? TextDecorations.Strikethrough : TextDecorations.None
        });
    }

    // ------------------------------------------------------------------
    // Small helpers.
    // ------------------------------------------------------------------
    private static int IndentCols(string line)
    {
        var n = 0;
        foreach (var c in line)
        {
            if (c == ' ') n++;
            else if (c == '\t') n += 4;
            else break;
        }
        return n;
    }

    private static string Dedent(string line, int cols)
    {
        var removed = 0;
        var i = 0;
        while (i < line.Length && removed < cols && line[i] is ' ' or '\t')
        {
            removed += line[i] == '\t' ? 4 : 1;
            i++;
        }
        var remaining = Math.Max(0, cols - removed);
        return new string(' ', remaining) + line[i..];
    }

    private static string? GetAttr(string tag, string name)
    {
        var m = Regex.Match(tag, $@"\b{Regex.Escape(name)}\s*=\s*(?:""([^""]*)""|'([^']*)'|([^\s>]+))",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeout);
        if (!m.Success) return null;
        for (var g = 1; g <= 3; g++)
            if (m.Groups[g].Success) return m.Groups[g].Value;
        return null;
    }

    private static double? ParseDim(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var m = DimensionRegex.Match(value);
        return m.Success && double.TryParse(m.Groups[1].Value, out var d) && d > 0 ? d : null;
    }

    private static string PlainAltText(string raw) => DecodeEntities(StripTags(raw)).Trim();

    private static string StripTags(string text) => StripTagsRegex.Replace(text, "");

    private static string DecodeEntities(string text)
    {
        return EntityRegex.Replace(text, m =>
        {
            var decoded = DecodeEntityBody(m.Groups[1].Value);
            return decoded ?? m.Value;
        });
    }

    private static string? DecodeEntityBody(string body)
    {
        if (body.StartsWith('#'))
        {
            try
            {
                var code = body.Length > 1 && body[1] is 'x' or 'X'
                    ? Convert.ToInt32(body[2..], 16)
                    : int.Parse(body[1..]);
                if (code is > 0 and < 0x110000 && code is not (>= 0xD800 and <= 0xDFFF))
                    return char.ConvertFromUtf32(code);
            }
            catch { }
            return null;
        }
        return NamedEntities.TryGetValue(body, out var value) ? value : null;
    }

    private static Brush? ResolveBrush(string key)
    {
        try
        {
            return Microsoft.UI.Xaml.Application.Current?.Resources.TryGetValue(key, out var value) == true
                ? value as Brush
                : null;
        }
        catch
        {
            return null;
        }
    }
}