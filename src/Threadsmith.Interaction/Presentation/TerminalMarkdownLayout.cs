namespace Threadsmith.Interaction.Presentation;

using System.Collections.Immutable;
using System.Globalization;
using Threadsmith.Interaction.Markdown;

/// <summary>Deterministic terminal-neutral layout for semantic markdown documents.</summary>
internal static class TerminalMarkdownLayout<TMetrics>
    where TMetrics : IDisplayTextMetrics<TMetrics>
{
    /// <summary>Formats a document into themed semantic segments for the active terminal width.</summary>
    internal static IReadOnlyList<PresentationTextSegment> Format(
        MarkdownDocument document,
        int width,
        Action<List<PresentationTextSegment>, MarkdownCodeBlock, string, string>? renderFenced = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        MarkdownValidator.Validate(document);
        var segments = new List<PresentationTextSegment>();
        var safeWidth = Math.Max(20, width);
        for (var index = 0; index < document.Blocks.Length; index++)
        {
            if (index > 0)
            {
                segments.Add(new PresentationTextSegment("\n", PresentationTextRole.Default));
            }

            AppendBlock(segments, document.Blocks[index], safeWidth, string.Empty, renderFenced);
        }

        if (segments.Count > 0 && !segments[^1].Text.EndsWith('\n'))
        {
            segments.Add(new PresentationTextSegment("\n", PresentationTextRole.Default));
        }

        return segments;
    }

    private static void AppendBlock(
        List<PresentationTextSegment> segments,
        MarkdownBlock block,
        int width,
        string prefix,
        Action<List<PresentationTextSegment>, MarkdownCodeBlock, string, string>? renderFenced)
    {
        switch (block)
        {
            case MarkdownParagraph paragraph:
                AppendWrappedSpans(
                    segments,
                    paragraph.Spans,
                    width,
                    prefix,
                    prefix,
                    PresentationTextRole.MarkdownQuote);
                break;
            case MarkdownHeading heading:
                AppendWrappedSpans(
                    segments,
                    heading.Spans,
                    width,
                    prefix,
                    prefix,
                    PresentationTextRole.MarkdownHeading,
                    PresentationTextRole.MarkdownHeading);
                AppendHeadingUnderline(segments, heading, width, prefix);
                break;
            case MarkdownQuote quote:
                foreach (var child in quote.Blocks)
                {
                    AppendBlock(segments, child, width, prefix + "> ", renderFenced);
                }

                break;
            case MarkdownList list:
                AppendList(segments, list, width, prefix, renderFenced);
                break;
            case MarkdownCodeBlock { FencedBody: not null } code when renderFenced is not null:
                renderFenced(segments, code, prefix, prefix);
                break;
            case MarkdownCodeBlock code:
                var language = code.Language is null ? string.Empty : code.Language;
                segments.Add(new PresentationTextSegment($"{prefix}```{language}\n", PresentationTextRole.MarkdownCode));
                foreach (var line in code.Code.Split('\n'))
                {
                    segments.Add(new PresentationTextSegment($"{prefix}{line}\n", PresentationTextRole.MarkdownCode));
                }

                segments.Add(new PresentationTextSegment($"{prefix}```\n", PresentationTextRole.MarkdownCode));
                break;
            case MarkdownTable table:
                AppendTable(segments, table, width, prefix);
                break;
            case MarkdownThematicBreak:
                segments.Add(new PresentationTextSegment($"{prefix}---\n", PresentationTextRole.MarkdownTableBorder));
                break;
            default:
                throw new InvalidOperationException($"Unsupported semantic markdown block '{block.GetType().Name}'.");
        }
    }

    private static void AppendHeadingUnderline(
        List<PresentationTextSegment> segments,
        MarkdownHeading heading,
        int width,
        string prefix)
    {
        if (heading.Level > 2)
        {
            return;
        }

        var boundedPrefix = BoundPrefix(prefix, width);
        var availableWidth = Math.Max(1, width - GetWidth(boundedPrefix));
        var headingWidth = heading.Spans.Sum(span => GetWidth(span.Text));
        var underlineWidth = Math.Min(availableWidth, Math.Max(3, headingWidth));
        var underline = heading.Level == 1 ? '═' : '─';
        segments.Add(new PresentationTextSegment(
            boundedPrefix + new string(underline, underlineWidth) + "\n",
            PresentationTextRole.MarkdownHeading));
    }

    private static void AppendList(
        List<PresentationTextSegment> segments,
        MarkdownList list,
        int width,
        string prefix,
        Action<List<PresentationTextSegment>, MarkdownCodeBlock, string, string>? renderFenced)
    {
        for (var index = 0; index < list.Items.Length; index++)
        {
            var item = list.Items[index];
            var marker = list.IsOrdered
                ? ((long)list.Start + index).ToString(CultureInfo.InvariantCulture) + ". "
                : "- ";
            var task = item.IsChecked switch
            {
                true => "[x] ",
                false => "[ ] ",
                null => string.Empty,
            };
            var itemPrefix = prefix + marker + task;
            if (item.Blocks.Length == 0)
            {
                segments.Add(new PresentationTextSegment(itemPrefix + "\n", PresentationTextRole.MarkdownListMarker));
                continue;
            }

            var continuation = prefix + new string(' ', GetWidth(marker + task));
            AppendListFirstBlock(segments, item.Blocks[0], width, itemPrefix, continuation, renderFenced);
            for (var blockIndex = 1; blockIndex < item.Blocks.Length; blockIndex++)
            {
                AppendBlock(segments, item.Blocks[blockIndex], width, continuation, renderFenced);
            }
        }
    }

    private static void AppendListFirstBlock(
        List<PresentationTextSegment> segments,
        MarkdownBlock block,
        int width,
        string prefix,
        string continuationPrefix,
        Action<List<PresentationTextSegment>, MarkdownCodeBlock, string, string>? renderFenced)
    {
        if (block is MarkdownParagraph paragraph)
        {
            AppendWrappedSpans(
                segments,
                paragraph.Spans,
                width,
                prefix,
                continuationPrefix,
                PresentationTextRole.MarkdownListMarker);
            return;
        }

        if (renderFenced is not null && block is MarkdownCodeBlock { FencedBody: not null } code)
        {
            renderFenced(segments, code, prefix, continuationPrefix);
            return;
        }

        AppendBlock(segments, block, width, prefix, renderFenced);
    }

    private static void AppendTable(
        List<PresentationTextSegment> segments,
        MarkdownTable table,
        int width,
        string prefix)
    {
        if (table.Rows.Length == 0)
        {
            return;
        }

        // Normalize ragged cells and measure rendered content before choosing a table layout.
        var columns = table.Rows.Max(row => row.Cells.Length);
        ImmutableArray<MarkdownSpan>[][] cellRows =
        [
            .. table.Rows.Select(row => row.Cells
                .Select(cell => cell.Select(span => span with { Text = span.Text.Replace('\n', ' ') }).ToImmutableArray())
                .Concat(Enumerable.Repeat(ImmutableArray<MarkdownSpan>.Empty, columns - row.Cells.Length))
                .ToArray()),
        ];
        var textRows = cellRows.Select(row => row.Select(cell =>
            string.Concat(CreateInlineSegments(cell, null).Select(segment => segment.Text))).ToArray()).ToArray();
        int[] columnWidths =
        [
            .. Enumerable.Range(0, columns)
                .Select(column => textRows.Max(row => GetWidth(row[column]))),
        ];
        var requiredWidth = GetWidth(prefix) + columnWidths.Sum() + (columns * 3) + 1;
        if (requiredWidth <= width)
        {
            for (var rowIndex = 0; rowIndex < textRows.Length; rowIndex++)
            {
                segments.Add(new PresentationTextSegment(prefix + "| ", PresentationTextRole.MarkdownTableBorder));
                for (var column = 0; column < columns; column++)
                {
                    segments.AddRange(CreateInlineSegments(
                        cellRows[rowIndex][column],
                        table.Rows[rowIndex].IsHeader ? PresentationTextRole.MarkdownStrong : null));
                    segments.Add(new PresentationTextSegment(
                        new string(' ', columnWidths[column] - GetWidth(textRows[rowIndex][column])),
                        PresentationTextRole.Default));
                    segments.Add(new PresentationTextSegment(" | ", PresentationTextRole.MarkdownTableBorder));
                }

                segments.Add(new PresentationTextSegment("\n", PresentationTextRole.Default));
                if (table.Rows[rowIndex].IsHeader)
                {
                    var separator = prefix + "|" + string.Join("|", columnWidths.Select(value => new string('-', value + 2))) + "|\n";
                    segments.Add(new PresentationTextSegment(separator, PresentationTextRole.MarkdownTableBorder));
                }
            }

            return;
        }

        // Fall back to wrapped labeled values when the aligned table exceeds the available width.
        var headers = textRows[0];
        if (table.Rows.Length == 1 && table.Rows[0].IsHeader)
        {
            for (var column = 0; column < columns; column++)
            {
                var valuePrefix = $"{prefix}- Column {column + 1}: ";
                var continuationPrefix = prefix + new string(' ', GetWidth($"- Column {column + 1}: "));
                AppendWrappedSpans(
                    segments,
                    cellRows[0][column],
                    width,
                    valuePrefix,
                    continuationPrefix,
                    PresentationTextRole.MarkdownTableBorder);
            }

            return;
        }

        var firstDataRow = table.Rows[0].IsHeader ? 1 : 0;
        for (var rowIndex = firstDataRow; rowIndex < textRows.Length; rowIndex++)
        {
            for (var column = 0; column < columns; column++)
            {
                var label = table.Rows[0].IsHeader && !string.IsNullOrWhiteSpace(headers[column])
                    ? headers[column]
                    : $"Column {column + 1}";
                var valuePrefix = $"{prefix}- {label}: ";
                var continuationPrefix = prefix + new string(' ', GetWidth($"- {label}: "));
                AppendWrappedSpans(
                    segments,
                    cellRows[rowIndex][column],
                    width,
                    valuePrefix,
                    continuationPrefix,
                    PresentationTextRole.MarkdownTableBorder);
            }

            if (rowIndex + 1 < textRows.Length)
            {
                segments.Add(new PresentationTextSegment("\n", PresentationTextRole.Default));
            }
        }
    }

    private static void AppendWrappedSpans(
        List<PresentationTextSegment> output,
        ImmutableArray<MarkdownSpan> spans,
        int width,
        string firstPrefix,
        string continuationPrefix,
        PresentationTextRole prefixRole,
        PresentationTextRole? forcedRole = null)
    {
        firstPrefix = BoundPrefix(firstPrefix, width);
        continuationPrefix = BoundPrefix(continuationPrefix, width);
        var inlineSegments = CreateInlineSegments(spans, forcedRole);
        output.Add(new PresentationTextSegment(firstPrefix, prefixRole));
        var column = GetWidth(firstPrefix);
        var pendingWhitespace = new List<PresentationTextSegment>();
        foreach (var segment in inlineSegments)
        {
            var index = 0;
            while (index < segment.Text.Length)
            {
                if (segment.Text[index] == '\n')
                {
                    pendingWhitespace.Clear();
                    output.Add(new PresentationTextSegment("\n" + continuationPrefix, prefixRole));
                    column = GetWidth(continuationPrefix);
                    index++;
                    continue;
                }

                var whitespace = char.IsWhiteSpace(segment.Text[index]);
                var end = index + 1;
                while (end < segment.Text.Length
                    && segment.Text[end] != '\n'
                    && char.IsWhiteSpace(segment.Text[end]) == whitespace)
                {
                    end++;
                }

                var token = segment.Text[index..end];
                if (whitespace)
                {
                    pendingWhitespace.Add(segment with { Text = token });
                    index = end;
                    continue;
                }

                var tokenWidth = GetWidth(token);
                var continuationWidth = GetWidth(continuationPrefix);
                var whitespaceWidth = pendingWhitespace.Sum(space => GetWidth(space.Text));
                if (column > continuationWidth && column + whitespaceWidth + tokenWidth > width)
                {
                    output.Add(new PresentationTextSegment("\n" + continuationPrefix, prefixRole));
                    column = continuationWidth;
                    pendingWhitespace.Clear();
                }
                else if (pendingWhitespace.Count > 0 && column > continuationWidth)
                {
                    output.AddRange(pendingWhitespace);
                    column += whitespaceWidth;
                    pendingWhitespace.Clear();
                }
                else
                {
                    pendingWhitespace.Clear();
                }

                // Split an oversized token at complete graphemes after trying whole-word wrapping.
                while (token.Length > 0 && column + GetWidth(token) > width)
                {
                    var available = width - column;
                    var length = available > 0
                        ? TMetrics.GetLengthThatFits(token, available)
                        : 0;
                    if (length == 0)
                    {
                        output.Add(new PresentationTextSegment("\n" + continuationPrefix, prefixRole));
                        column = continuationWidth;
                        continue;
                    }

                    var fitted = token[..length];
                    output.Add(new PresentationTextSegment(fitted, segment.Role, segment.LinkTarget));
                    token = token[length..];
                    column += GetWidth(fitted);
                    if (token.Length > 0)
                    {
                        output.Add(new PresentationTextSegment("\n" + continuationPrefix, prefixRole));
                        column = continuationWidth;
                    }
                }

                if (token.Length > 0)
                {
                    output.Add(new PresentationTextSegment(token, segment.Role, segment.LinkTarget));
                    column += GetWidth(token);
                }

                index = end;
            }
        }

        output.Add(new PresentationTextSegment("\n", PresentationTextRole.Default));
    }

    private static IReadOnlyList<PresentationTextSegment> CreateInlineSegments(
        ImmutableArray<MarkdownSpan> spans,
        PresentationTextRole? forcedRole)
    {
        var segments = new List<PresentationTextSegment>();
        foreach (var span in spans)
        {
            var role = forcedRole ?? GetRole(span);
            segments.Add(new PresentationTextSegment(span.Text, role, span.LinkTarget));
        }

        return segments;
    }

    private static PresentationTextRole GetRole(MarkdownSpan span)
    {
        return span.LinkTarget is not null
                ? PresentationTextRole.Hyperlink
                : span.Style.HasFlag(MarkdownSpanStyle.Code)
                    ? PresentationTextRole.MarkdownCode
                    : span.Style.HasFlag(MarkdownSpanStyle.Strong)
                        ? PresentationTextRole.MarkdownStrong
                        : span.Style.HasFlag(MarkdownSpanStyle.Strikethrough)
                            ? PresentationTextRole.MarkdownStrikethrough
                            : span.Style.HasFlag(MarkdownSpanStyle.Emphasis)
                                ? PresentationTextRole.MarkdownEmphasis
                                : PresentationTextRole.Default;
    }

    private static int GetWidth(string value)
    {
        return TMetrics.GetWidth(value);
    }

    private static string BoundPrefix(string value, int width)
    {
        var maximumWidth = Math.Max(0, width - 2);
        var length = TMetrics.GetLengthThatFits(value, maximumWidth);
        return value[..length];
    }
}
