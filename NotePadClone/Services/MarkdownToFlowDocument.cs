using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;

namespace NotePadClone.Services;

/// <summary>
/// Modded addition: minimal Markdown → FlowDocument renderer (v1.2 browsing mode).
/// Coverage per requirements: headings, bold/italic, inline code, fenced + indented code blocks, quotes, ordered/unordered lists,
/// links (shown as styled text + ToolTip, not clickable), GFM pipe tables, horizontal rules.
/// Pure managed code, no external runtime dependency (no Markdig/NuGet — avoids restore risk on mainland-China networks).
/// Not supported (acceptable): nested lists, nested quotes, setext headings, HTML tags, images.
/// Tables (since v1.2.1): built as a WPF Grid hosted in a BlockUIContainer — WPF FlowDocument.Table
/// triggers a native crash (FailFast) in the non-managed PtsHost (TableParaClient) during reflow/window resize,
/// bypassing every managed safety net; so tables use Controls only (Grid/Border/readonly TextBox), never any in-table FlowDocument element.
/// Rendering is now two-phase — Plan() (parse to segments, same rules as ever) + incremental build
/// (batch by batch, table row by row, Dispatcher yields between batches). What gets built is identical;
/// only the timing changes. Small files still take the old one-shot synchronous path.
/// </summary>
public static class MarkdownToFlowDocument
{
    private static readonly FontFamily CodeFont = new("Consolas");

    // Neutral colors, readable in both dark and light themes.
    private static readonly Brush CodeBackground = new SolidColorBrush(Color.FromArgb(0x24, 0x00, 0x00, 0x00));
    private static readonly Brush LinkColor = new SolidColorBrush(Color.FromRgb(0x1E, 0x88, 0xE5));

    // These two are the "line" colors: table border/grid lines, heading underline, horizontal rule (SubtleBorder) and quote border (QuoteAccent).
    // Previously fixed black (even with alpha): a black line on a dark background is camouflage, i.e. no line. Now follows the app's dark-mode toggle.
    private static readonly Color SubtleBorderLight = Color.FromArgb(0x33, 0x00, 0x00, 0x00);
    private static readonly Color SubtleBorderDark = Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF);
    private static readonly Color QuoteAccentLight = Color.FromArgb(0x60, 0x95, 0x75, 0xCD); // Theme purple
    private static readonly Color QuoteAccentDark = Color.FromArgb(0xB0, 0xCE, 0x93, 0xD8); // one step lighter, visible on dark backgrounds

    // Shared instances (identity preserved): ApplyTheme mutates Color directly, so already-rendered browse-mode documents recolor immediately,
    // with no re-render (re-rendering large tables would violate the non-blocking constraints).
    // Initial value is dark: App.xaml always starts in Dark; ApplyTheme corrects it from the actual toggle when the window is Loaded.
    private static readonly SolidColorBrush SubtleBorder = new(SubtleBorderDark);
    private static readonly SolidColorBrush QuoteAccent = new(QuoteAccentDark);

    /// <summary>Resets the "line" colors from the app's current dark-mode toggle (dark = inverted). Called from the window's theme-changed event.</summary>
    public static void ApplyTheme(bool isDarkTheme)
    {
        SubtleBorder.Color = isDarkTheme ? SubtleBorderDark : SubtleBorderLight;
        QuoteAccent.Color = isDarkTheme ? QuoteAccentDark : QuoteAccentLight;
    }

    // Cell TextBox uses a minimal template (Border + PART_ContentHost, no chrome).
    // The full implicit MaterialDesign TextBox template (border/validation visuals/animations) makes each cell cost ~6ms to measure —
    // 1500 cells → probes measured FixTableColumnWidths freezing 9.4s plus attach freezing 5.5s. This template drops per-cell layout to the µs range.
    // The TextBox type is unchanged (per-cell Ctrl+C native selection still works), glyphs and text rendering unchanged — only the visual chrome is gone,
    // and cells were already BorderThickness=0/transparent, so there is no visual change.
    private static readonly ControlTemplate SlimTextBoxTemplate = BuildSlimTextBoxTemplate();

    private static ControlTemplate BuildSlimTextBoxTemplate()
    {
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.BorderThicknessProperty, new Thickness(0));
        border.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        var host = new FrameworkElementFactory(typeof(ScrollViewer));
        host.Name = "PART_ContentHost"; // TextBox finds its content host by this name; without it no text is drawn
        host.SetValue(ScrollViewer.HorizontalScrollBarVisibilityProperty, ScrollBarVisibility.Hidden);
        host.SetValue(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Hidden);
        host.SetValue(ScrollViewer.FocusableProperty, false);
        border.AppendChild(host);
        var template = new ControlTemplate(typeof(TextBox)) { VisualTree = border };
        template.Seal();
        return template;
    }

    // ===== Work-unit cost model (render progress + small/large file split) =====
    // One table cell = CellUnitCost units (TextBox construction is the costliest part — a 600-cell table takes seconds to render);
    // Non-table blocks = BlockUnitCost × block/line count (paragraphs, headings, code, etc. are much cheaper to build).
    internal const int CellUnitCost = 5;
    internal const int BlockUnitCost = 1;

    /// <summary>Total work units ≤ this value builds synchronously in one shot (near-instant, no flicker, no progress bar), no incremental path.
    /// The value choice and calibration measurements are recorded in the design notes (with CellUnitCost=5 = ~60 cells still near-instant;
    /// measured ~40-60ms for a 60-cell headless synchronous render, still < 0.3s in a real window with layout);</summary>
    internal const int IncrementalThresholdUnits = 300;

    /// <summary>Render Markdown text into a new FlowDocument (a fresh instance on every call).
    /// Now uses a "plan → build" two-phase approach with output identical to before — small files, tests and exception fallback all go through this entry point.</summary>
    public static FlowDocument Render(string markdown)
    {
        var doc = CreateDocument();
        var segments = Plan(markdown);
        foreach (var s in segments)
            BuildSegmentInto(doc, s);
        return doc;
    }

    /// <summary>Creates the empty document skeleton (for incremental rendering the empty document is attached to the viewer up front, then blocks are inserted one by one).</summary>
    internal static FlowDocument CreateDocument() => new()
    {
        PagePadding = new Thickness(20, 12, 20, 12),
        FontSize = 14,
    };

    /// <summary>Estimates the total render work units (parsing only, very cheap) — used by Document to decide whether to render incrementally.</summary>
    internal static int EstimateRenderUnits(string markdown) => Plan(markdown).Sum(s => s.Cost);

    /// <summary>Small/large file split — above the threshold render incrementally, otherwise use the old synchronous Render (instant).</summary>
    internal static bool ShouldRenderIncrementally(string markdown)
        => EstimateRenderUnits(markdown) > IncrementalThresholdUnits;

    // ===== Incremental segmented rendering =====

    /// <summary>
    /// Builds the same markdown incrementally into an existing (empty) FlowDocument canvas.
    /// - Block units: paragraphs/headings/code/quotes/lists/rules inserted one block at a time; tables inserted row by row (each row = columnCount TextBoxes);
    /// - Each batch awaits a gate (production = Dispatcher.Yield(Background), letting the UI breathe — scrollable, clickable, progress bar animates;
    ///   tests can inject a no-op gate to run the whole thing synchronously);
    /// - Progress = completed units / total units, rising monotonically 0→1 (the small-file fast path jumps straight to 1.0);
    /// - ct is checked between each block/table row and stops immediately on cancel (tab switch/new file/re-render);
    /// - The built structure is 100% identical to synchronous Render (no regression from the three v1.4.3 table fixes).
    /// </summary>
    internal static async Task RenderIncrementalIntoAsync(
        FlowDocument doc,
        string markdown,
        Action<double>? onProgress,
        CancellationToken ct,
        Func<CancellationToken, Task>? yield = null)
    {
        var gate = yield ?? DefaultYieldAsync;
        var segments = Plan(markdown);
        var total = segments.Sum(s => s.Cost);

        // Fast path: small files build synchronously in one shot — no incremental overhead, no flicker, progress straight to full.
        if (total <= IncrementalThresholdUnits)
        {
            foreach (var s in segments)
            {
                ct.ThrowIfCancellationRequested();
                BuildSegmentInto(doc, s);
            }
            onProgress?.Invoke(1.0);
            return;
        }

        var done = 0;
        foreach (var s in segments)
        {
            ct.ThrowIfCancellationRequested();

            // Table: insert the frame first (column/row definitions + bold header + per-table ScrollViewer + container), then insert body rows in batches —
            // progress advances batch by batch. Await the gate between batches (UI breathes); 10 rows per batch is a measured trade-off:
            // inserting row by row re-lays out the whole Grid every time (a 150-row table → ~40s); batch size 10 cuts layout passes 10x,
            // bringing total time back to seconds while progress stays a visible staircase.
            if (s.Kind == SegmentKind.Table)
            {
                const int TableRowsPerBatch = 25;
                var (grid, container) = CreateTableFrame(s.Header, s.ColumnCount, s.Alignments, s.Body.Count);
                doc.Blocks.Add(container);
                done += CellUnitCost * s.ColumnCount; // header row cost
                onProgress?.Invoke((double)done / total);
                await gate(ct);
                for (var r = 0; r < s.Body.Count; r += TableRowsPerBatch)
                {
                    ct.ThrowIfCancellationRequested();
                    var batchEnd = Math.Min(r + TableRowsPerBatch, s.Body.Count);
                    for (var rr = r; rr < batchEnd; rr++)
                        AddTableRow(grid, rr + 1, s.Body[rr], s.Alignments, isHeader: false);
                    done += CellUnitCost * s.ColumnCount * (batchEnd - r);
                    onProgress?.Invoke((double)done / total);
                    await gate(ct);
                }
                continue;
            }

            BuildSegmentInto(doc, s);
            done += s.Cost;
            onProgress?.Invoke((double)done / total);
            await gate(ct);
        }

        onProgress?.Invoke(1.0);
    }

    /// <summary>
    /// Fix for the final layout freeze — before attach, convert all table Auto column widths to fixed Pixel widths.
    /// Background: "detached build + single attach at the end" makes a 1500-cell table lay out all at once at attach time (measured UI freeze ≥2.5s),
    /// mainly due to Auto column widths: Grid re-measures every cell on any change (O(n²); measured 0.4→1.2s per batch as Auto-table batches were inserted).
    /// Measure once while detached (getting each column's widest content) → freeze to Pixel: later layouts never recompute column widths across cells.
    /// Side effect: any post-attach change (resize/re-render) no longer hits Auto's O(n²) path.
    /// Structure is unchanged (same cell counts/text/alignment/font weight), so test comparisons are unaffected.
    /// </summary>
    internal static void FixTableColumnWidths(FlowDocument doc)
    {
        foreach (Block block in doc.Blocks)
        {
            if (block is not BlockUIContainer container)
                continue;
            var grid = GetTableGridFromContainer(container);
            if (grid is not null)
                FixGridColumnWidths(grid);
        }
    }

    /// <summary>Converts column widths from Auto to fixed Pixel without running WPF layout — FormattedText measures text width (pure managed, no style templates/no layout frames),
    /// completely avoiding the costly per-cell TextBox measurement (probes measured ~6ms/cell → 1500 cells freeze 9.4s). The typeface is read from the cell TextBox's effective values
    /// (inherited FontFamily/FontSize/FontWeight, guaranteed consistent with rendering), taking the widest cell per column + padding + epsilon.</summary>
    private static void FixGridColumnWidths(Grid grid)
    {
        if (grid.ColumnDefinitions.Count == 0)
            return;

        var dip = Application.Current?.MainWindow is { } mw
            ? VisualTreeHelper.GetDpi(mw).PixelsPerDip
            : 1.0;
        var widths = new double[grid.ColumnDefinitions.Count];
        foreach (var child in grid.Children)
        {
            if (child is not Border border || border.Child is not TextBox tb)
                continue;
            var col = Grid.GetColumn(border);
            var typeface = new Typeface(tb.FontFamily, tb.FontStyle, tb.FontWeight, FontStretches.Normal);
            var ft = new FormattedText(
                tb.Text ?? string.Empty,
                System.Globalization.CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight,
                typeface,
                tb.FontSize,
                Brushes.Black,
                dip);
            // Cell Border padding 8+8, sub-pixel measurement differences between detached/attached, TextBoxView trailing whitespace, etc. — enough slack to avoid clipping
            var w = ft.WidthIncludingTrailingWhitespace + 8 + 8 + 3;
            if (w > widths[col])
                widths[col] = w;
        }
        for (var c = 0; c < grid.ColumnDefinitions.Count; c++)
            grid.ColumnDefinitions[c].Width = new GridLength(Math.Max(20, widths[c]), GridUnitType.Pixel);
    }

    /// <summary>
    /// For batched attach — detach each table's body rows (row ≥ 1) from the detached grid (header row 0 is kept),
    /// sorted and returned together with the Grid reference. Intent: at attach time only the header + other blocks are attached (a single small-enough layout),
    /// then body rows are pushed back into the grid in batches (UI breathes between batches) — no more one-shot 1500-cell layout freeze.
    /// The Border/TextBox themselves are unchanged (copy/selection still work), they only move in and out of the Children collection.
    /// Detach all at once = DetachTableBodyRows (tests); batched = DetachTableBodyRowsAsync (production).
    /// </summary>
    internal static void DetachTableBodyRows(FlowDocument doc, out List<(Grid Grid, int Row, List<Border> Cells)> rows)
    {
        rows = CollectTableBodyRows(doc);
        foreach (var g in rows.GroupBy(r => r.Grid))
        {
            foreach (var (_, _, cells) in g)
                foreach (var c in cells)
                    g.Key.Children.Remove(c);
        }
    }

    /// <summary>
    /// Same result as DetachTableBodyRows, but removals are done in batches (at most 10 rows each) with an await gate between batches.
    /// Probes measured a one-shot detach of 1500 cells freezing ~530ms (making a continuous freeze read 515ms, over the 500ms limit); split up, each batch is only tens of
    /// ms and the UI keeps breathing. Assumes a detached grid (before attach) — no one sees the intermediate state; cancellation is safe anyway (at worst it is unfinished,
    /// the taking-over render overwrites it). Output row data matches the synchronous version.
    /// </summary>
    internal static async Task<List<(Grid Grid, int Row, List<Border> Cells)>> DetachTableBodyRowsAsync(
        FlowDocument doc,
        CancellationToken ct,
        Func<CancellationToken, Task>? yield = null)
    {
        var gate = yield ?? DefaultYieldAsync;
        var rows = CollectTableBodyRows(doc);
        const int RowsPerSlice = 10;
        for (var i = 0; i < rows.Count; i += RowsPerSlice)
        {
            ct.ThrowIfCancellationRequested();
            var end = Math.Min(i + RowsPerSlice, rows.Count);
            for (var k = i; k < end; k++)
                foreach (var cell in rows[k].Cells)
                    rows[k].Grid.Children.Remove(cell);
            await gate(ct);
        }
        return rows;
    }

    /// <summary>Only computes which rows to detach (does not touch Children) — shared by sync/async detach.</summary>
    private static List<(Grid Grid, int Row, List<Border> Cells)> CollectTableBodyRows(FlowDocument doc)
    {
        var rows = new List<(Grid, int, List<Border>)>();
        foreach (Block block in doc.Blocks)
        {
            if (block is not BlockUIContainer container)
                continue;
            var grid = GetTableGridFromContainer(container);
            if (grid is null || grid.ColumnDefinitions.Count == 0)
                continue;

            var byRow = new SortedList<int, List<Border>>();
            foreach (var child in grid.Children)
            {
                if (child is not Border border)
                    continue;
                var r = Grid.GetRow(border);
                if (r == 0) // keep the header row
                    continue;
                if (!byRow.TryGetValue(r, out var list))
                    byRow[r] = list = new List<Border>();
                list.Add(border);
            }
            foreach (var (r, cells) in byRow)
                rows.Add((grid, r, cells));
        }
        return rows;
    }

    /// <summary>BlockUIContainer → per-table ScrollViewer → host Border → Grid (same unwrapping as the tests' GetTableGrid).</summary>
    private static Grid? GetTableGridFromContainer(BlockUIContainer container)
    {
        var current = container.Child as FrameworkElement;
        if (current is ScrollViewer scroll)
            current = scroll.Content as FrameworkElement;
        if (current is Border host)
            current = host.Child as FrameworkElement;
        return current as Grid;
    }

    /// <summary>Production gate: queue a no-op dispatcher operation at Background priority and await it —
    /// this returns the thread to the message loop so the UI (scrolling/clicks/progress-bar painting, Input priority 5 above Background 4) still gets time.
    /// Does not use Dispatcher.Yield(Background): measured to deadlock on the first await inside a .NET 8 WPF window-initialisation frame
    /// (progress stops dead at the first segment, UI fully frozen); InvokeAsync is a proper queued operation, always scheduled and always resumed, with the same priority semantics.
    /// With no Application (unit-test environment) it returns immediately — tests inject their own no-op gate.</summary>
    private static async Task DefaultYieldAsync(CancellationToken ct)
    {
        if (Application.Current is { } app)
            await app.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
        ct.ThrowIfCancellationRequested();
    }

    // ===== Block plan (Plan) = the build blueprint parsed in one pass =====

    private enum SegmentKind { Paragraph, Heading, Code, Quote, List, HorizontalRule, Table }

    /// <summary>A build unit. The Plan phase splits the whole text into blocks using the same parse rules as the old Render,
    /// and the build phase inserts them block by block/row by row. Cost = work-unit count (for progress).</summary>
    private sealed class Segment
    {
        public SegmentKind Kind;
        public string Text = string.Empty;           // heading / quote / code content
        public int Level;                            // heading level
        public bool Ordered;                         // whether the list is numbered
        public List<string> Items = [];              // list items
        public List<string> Lines = [];              // raw paragraph lines
        public List<string> Header = [];             // table header
        public List<List<string>> Body = [];         // table body
        public int ColumnCount;                      // total table columns
        public List<TextAlignment> Alignments = [];  // table alignment
        public int Cost;                             // progress work units
    }

    /// <summary>
    /// Splits markdown into a block blueprint — following the old Render's parse order and rules exactly
    /// (fence code → heading → hr → table → quote → bullet → numbered → indented code → paragraph),
    /// guaranteeing that what gets built is identical to before; only how it is built changes.
    /// </summary>
    private static List<Segment> Plan(string markdown)
    {
        var lines = SplitLines(markdown);
        var segments = new List<Segment>();
        var i = 0;
        while (i < lines.Count)
        {
            var raw = lines[i];
            var trimmed = raw.Trim();

            if (trimmed.Length == 0) { i++; continue; }

            // Fenced code blocks ```lang / ~~~lang
            if (TryMatchFence(trimmed, out var fenceChar))
            {
                var end = ConsumeFencedCode(lines, i, fenceChar, out var codeText);
                segments.Add(new Segment { Kind = SegmentKind.Code, Text = codeText, Cost = BlockUnitCost });
                i = end + 1;
                continue;
            }

            // Headings #..######
            if (TryMatchHeading(trimmed, out var level, out var headingText))
            {
                segments.Add(new Segment { Kind = SegmentKind.Heading, Text = headingText, Level = level, Cost = BlockUnitCost });
                i++;
                continue;
            }

            // Horizontal rules
            if (IsHorizontalRule(trimmed))
            {
                segments.Add(new Segment { Kind = SegmentKind.HorizontalRule, Cost = BlockUnitCost });
                i++;
                continue;
            }

            // GFM pipe table: current line contains '|' and the next line is the delimiter row
            if (i + 1 < lines.Count && IsTableHeaderSep(lines[i + 1]))
            {
                if (TryPlanTable(lines, i, out var tableSeg, out var tableEnd))
                {
                    segments.Add(tableSeg);
                    i = tableEnd + 1;
                    continue;
                }
            }

            // Block quotes
            if (trimmed.StartsWith(">", StringComparison.Ordinal))
            {
                var end = ConsumeBlockquote(lines, i, out var quoteText);
                segments.Add(new Segment { Kind = SegmentKind.Quote, Text = quoteText, Cost = BlockUnitCost * Math.Max(1, end - i + 1) });
                i = end + 1;
                continue;
            }

            // Unordered lists
            if (TryMatchBullet(trimmed))
            {
                var end = ConsumeList(lines, i, ordered: false, out var items);
                segments.Add(new Segment { Kind = SegmentKind.List, Items = items, Ordered = false, Cost = BlockUnitCost * Math.Max(1, items.Count) });
                i = end + 1;
                continue;
            }

            // Ordered lists
            if (TryMatchNumbered(trimmed))
            {
                var end = ConsumeList(lines, i, ordered: true, out var items);
                segments.Add(new Segment { Kind = SegmentKind.List, Items = items, Ordered = true, Cost = BlockUnitCost * Math.Max(1, items.Count) });
                i = end + 1;
                continue;
            }

            // Indented code blocks (4 spaces / tab)
            if (IsIndentedCode(raw))
            {
                var end = ConsumeIndentedCode(lines, i, out var indentedText);
                segments.Add(new Segment { Kind = SegmentKind.Code, Text = indentedText, Cost = BlockUnitCost * Math.Max(1, end - i + 1) });
                i = end + 1;
                continue;
            }

            // Plain paragraphs
            var pEnd = ConsumeParagraph(lines, i);
            segments.Add(new Segment
            {
                Kind = SegmentKind.Paragraph,
                Lines = lines.GetRange(i, pEnd - i + 1),
                Cost = BlockUnitCost * Math.Max(1, pEnd - i + 1),
            });
            i = pEnd + 1;
        }

        return segments;
    }

    /// <summary>Builds one block from its plan and inserts it into the document — one-to-one with the old Render's builder methods.</summary>
    private static void BuildSegmentInto(FlowDocument doc, Segment s)
    {
        switch (s.Kind)
        {
            case SegmentKind.Paragraph:
                doc.Blocks.Add(ParagraphFromLines(s.Lines));
                return;
            case SegmentKind.Heading:
                doc.Blocks.Add(HeadingParagraph(s.Level, s.Text));
                return;
            case SegmentKind.Code:
                doc.Blocks.Add(CodeParagraph(s.Text));
                return;
            case SegmentKind.Quote:
                doc.Blocks.Add(QuoteParagraph(s.Text));
                return;
            case SegmentKind.List:
                doc.Blocks.Add(ListParagraph(s.Items, s.Ordered));
                return;
            case SegmentKind.HorizontalRule:
                doc.Blocks.Add(HorizontalRuleParagraph());
                return;
            case SegmentKind.Table:
                doc.Blocks.Add(BuildTableBlock(s.Header, s.Body, s.ColumnCount, s.Alignments));
                return;
            default:
                throw new InvalidOperationException($"Unknown segment kind: {s.Kind}");
        }
    }

    // ===== Line helpers =====

    private static List<string> SplitLines(string markdown)
    {
        var normalized = markdown.Replace("\r\n", "\n").Replace('\r', '\n');
        var list = normalized.Split('\n').ToList();
        // Strip trailing blank lines at the very end of the document
        while (list.Count > 0 && list[^1].Trim().Length == 0)
            list.RemoveAt(list.Count - 1);
        return list;
    }

    private static bool TryMatchFence(string trimmed, out char fenceChar)
    {
        fenceChar = '\0';
        if (trimmed.Length < 3)
            return false;
        if (trimmed[0] != '`' && trimmed[0] != '~')
            return false;
        var ch = trimmed[0];
        var count = 0;
        while (count < trimmed.Length && trimmed[count] == ch)
            count++;
        if (count < 3)
            return false;
        fenceChar = ch;
        return true;
    }

    private static bool TryMatchHeading(string trimmed, out int level, out string text)
    {
        level = 0;
        text = string.Empty;
        var i = 0;
        while (i < trimmed.Length && trimmed[i] == '#')
            i++;
        if (i == 0 || i > 6)
            return false;
        level = i;
        if (i == trimmed.Length)
        {
            text = string.Empty;
            return true; // "#": empty heading
        }
        if (trimmed[i] != ' ')
            return false;
        text = trimmed[(i + 1)..].Trim();
        return true;
    }

    private static bool IsHorizontalRule(string trimmed)
    {
        var ch = trimmed[0];
        if (ch != '-' && ch != '*' && ch != '_')
            return false;
        foreach (var c in trimmed)
        {
            if (c != ch)
                return false;
        }
        return trimmed.Length >= 3;
    }

    private static bool IsTableHeaderSep(string line)
    {
        var trimmed = line.Trim();
        if (!trimmed.Contains('|') && !trimmed.StartsWith(new string('-', 3)))
            return false;

        var cells = SplitCells(trimmed);
        if (cells.Count == 0)
            return false;

        foreach (var cell in cells)
        {
            var s = cell.Trim();
            if (s.Length == 0)
                return false;
            foreach (var c in s)
            {
                if (c != '-' && c != ':')
                    return false;
            }
        }
        return true;
    }

    private static List<string> SplitCells(string line)
    {
        var trimmed = line.Trim();
        if (trimmed.StartsWith('|'))
            trimmed = trimmed[1..];
        if (trimmed.EndsWith('|'))
            trimmed = trimmed[..^1];
        return trimmed.Split('|').Select(c => c.Trim()).ToList();
    }

    private static bool TryMatchBullet(string trimmed)
    {
        if (trimmed.Length < 2)
            return false;
        var ch = trimmed[0];
        if (ch != '-' && ch != '*' && ch != '+')
            return false;
        return trimmed[1] == ' ';
    }

    private static bool TryMatchNumbered(string trimmed)
    {
        if (trimmed.Length < 2)
            return false;
        var i = 0;
        while (i < trimmed.Length && char.IsDigit(trimmed[i]))
            i++;
        if (i == 0)
            return false;
        if (i >= trimmed.Length)
            return false;
        if (trimmed[i] != '.' && trimmed[i] != ')')
            return false;
        return i + 1 < trimmed.Length && trimmed[i + 1] == ' ';
    }

    private static bool IsIndentedCode(string raw)
        => raw.Length > 0 && (raw[0] == '\t' || raw.StartsWith("    ", StringComparison.Ordinal));

    // ===== Block consumers (return the index of the block's last line, inclusive) =====

    private static int ConsumeFencedCode(List<string> lines, int start, char fenceChar, out string text)
    {
        var sb = new StringBuilder();
        var i = start + 1;
        for (; i < lines.Count; i++)
        {
            var t = lines[i].Trim();
            if (t.Length >= 3 && t.All(c => c == fenceChar))
                break;
            if (sb.Length > 0) sb.Append('\n');
            sb.Append(lines[i]);
        }
        text = sb.ToString();
        return Math.Min(i, lines.Count - 1);
    }

    private static int ConsumeIndentedCode(List<string> lines, int start, out string text)
    {
        var sb = new StringBuilder();
        var i = start;
        while (i < lines.Count && IsIndentedCode(lines[i]))
        {
            var line = lines[i];
            var content = line.StartsWith("\t", StringComparison.Ordinal)
                ? line[1..]
                : line.Length >= 4 ? line[4..] : line;
            if (sb.Length > 0) sb.Append('\n');
            sb.Append(content);
            i++;
        }
        text = sb.ToString();
        return i - 1;
    }

    /// <summary>
    /// Table parsing — extracts header/body/column count/alignments from lines, fills a Table Segment and returns the last line index.
    /// Building (BuildTableBlock synchronous / incremental row by row) is kept separate from parsing: parsing is cheap, creating TextBoxes is expensive.
    /// </summary>
    private static bool TryPlanTable(List<string> lines, int start, out Segment seg, out int end)
    {
        seg = null!;
        end = -1;
        var header = SplitCells(lines[start]);
        if (header.Count == 0)
            return false;

        var sepCells = SplitCells(lines[start + 1]);

        var body = new List<List<string>>();
        var i = start + 2; // Skip the delimiter row
        for (; i < lines.Count; i++)
        {
            if (lines[i].Trim().Length == 0 || !lines[i].Contains('|'))
                break;
            body.Add(SplitCells(lines[i]));
        }

        // Ragged-table hardening: the total column count is the widest of header, separator and every body row.
        // Rows with fewer cells are padded with empty cells (AddTableRow); rows with more cells widen the table
        // (kept, not truncated — see DONE.md rationale). Alignments must be built for this full width, otherwise
        // AddTableRow indexes alignments[c] past the end and throws IndexOutOfRange (the SkillList.md crash).
        var columnCount = header.Count;
        columnCount = Math.Max(columnCount, sepCells.Count);
        foreach (var row in body)
            columnCount = Math.Max(columnCount, row.Count);

        // GFM alignment marks: each delimiter cell's `:` position decides the column alignment (--- left, ---: right, :---: center).
        // ParseAlignments fills missing (or all-extra) columns with TextAlignment.Left.
        var alignments = ParseAlignments(sepCells, columnCount);

        seg = new Segment
        {
            Kind = SegmentKind.Table,
            Header = header,
            Body = body,
            ColumnCount = columnCount,
            Alignments = alignments,
            Cost = CellUnitCost * columnCount * (1 + body.Count),
        };
        end = i - 1;
        return true;
    }

    private static int ConsumeBlockquote(List<string> lines, int start, out string text)
    {
        var sb = new StringBuilder();
        var i = start;
        while (i < lines.Count)
        {
            var t = lines[i].Trim();
            if (!t.StartsWith(">", StringComparison.Ordinal))
                break;
            var content = t.Length > 1 ? t[1..].TrimStart() : string.Empty;
            if (sb.Length > 0) sb.Append('\n');
            sb.Append(content);
            i++;
        }
        text = sb.ToString();
        return i - 1;
    }

    private static int ConsumeList(List<string> lines, int start, bool ordered, out List<string> items)
    {
        items = new List<string>();
        var i = start;
        while (i < lines.Count)
        {
            var trimmed = lines[i].Trim();
            string? content = null;
            if (!ordered && TryMatchBullet(trimmed))
            {
                content = trimmed[2..].Trim();
            }
            else if (ordered && TryMatchNumbered(trimmed))
            {
                var digitEnd = 0;
                while (digitEnd < trimmed.Length && char.IsDigit(trimmed[digitEnd]))
                    digitEnd++;
                var markerLen = digitEnd + 2; // digit + '.'/')' + space
                content = trimmed[markerLen..].Trim();
            }
            else
            {
                break;
            }
            items.Add(content);
            i++;
        }
        return i - 1;
    }

    /// <summary>Collect a plain paragraph: until a blank line or a line that would start a new block.</summary>
    private static int ConsumeParagraph(List<string> lines, int start)
    {
        var i = start;
        while (i < lines.Count)
        {
            var raw = lines[i];
            var trimmed = raw.Trim();
            if (trimmed.Length == 0)
                break;
            if (i > start && StartsNewBlock(lines, i))
                break;
            i++;
        }
        return i - 1;
    }

    private static bool StartsNewBlock(List<string> lines, int index)
    {
        var raw = lines[index];
        var trimmed = raw.Trim();
        if (trimmed.Length == 0) return true;
        if (TryMatchFence(trimmed, out _)) return true;
        if (TryMatchHeading(trimmed, out _, out _)) return true;
        if (IsHorizontalRule(trimmed)) return true;
        if (trimmed.StartsWith(">", StringComparison.Ordinal)) return true;
        if (TryMatchBullet(trimmed)) return true;
        if (TryMatchNumbered(trimmed)) return true;
        if (IsTableHeaderSep(raw) && index > 0) return true; // Table delimiter row
        // Indented continuation lines stay in the paragraph (Markdown paragraph joining), not a new block
        return false;
    }

    // ===== Block builders =====

    private static Paragraph CodeParagraph(string text)
    {
        return new Paragraph(new Run(string.IsNullOrEmpty(text) ? " " : text))
        {
            FontFamily = CodeFont,
            FontSize = 13,
            Background = CodeBackground,
            Padding = new Thickness(10, 6, 10, 6),
            Margin = new Thickness(0, 4, 0, 4),
        };
    }

    private static Paragraph HeadingParagraph(int level, string text)
    {
        var fontSize = level switch { 1 => 24, 2 => 20, 3 => 17, 4 => 15, _ => 14 };
        var p = new Paragraph
        {
            FontSize = fontSize,
            FontWeight = FontWeights.Bold,
            Margin = new Thickness(0, level <= 2 ? 10 : 8, 0, level <= 2 ? 4 : 2),
        };

        if (level <= 2)
        {
            p.BorderBrush = SubtleBorder;
            p.BorderThickness = new Thickness(0, 0, 0, 1);
            p.Padding = new Thickness(0, 0, 0, 3);
        }

        AddInlines(p.Inlines, text);
        return p;
    }

    private static Paragraph HorizontalRuleParagraph() => new()
    {
        BorderBrush = SubtleBorder,
        BorderThickness = new Thickness(0, 0, 0, 1),
        Margin = new Thickness(0, 6, 0, 6),
        Padding = new Thickness(0),
    };

    private static Paragraph QuoteParagraph(string text)
    {
        var p = new Paragraph
        {
            Background = CodeBackground,
            BorderBrush = QuoteAccent,
            BorderThickness = new Thickness(4, 0, 0, 0),
            Padding = new Thickness(10, 4, 10, 4),
            Margin = new Thickness(0, 4, 0, 4),
        };
        AddInlines(p.Inlines, text);
        return p;
    }

    private static Paragraph ListParagraph(List<string> items, bool ordered)
    {
        var p = new Paragraph
        {
            Margin = new Thickness(0, 2, 0, 2),
        };
        for (var n = 0; n < items.Count; n++)
        {
            if (n > 0)
                p.Inlines.Add(new LineBreak());
            var marker = ordered ? $"{n + 1}. " : "•  ";
            p.Inlines.Add(new Run(marker));
            p.Inlines.Add(new Run(" "));
            AddInlines(p.Inlines, items[n]);
        }
        return p;
    }

    private static Paragraph ParagraphFromLines(List<string> lines)
    {
        var p = new Paragraph { Margin = new Thickness(0, 2, 0, 2) };
        for (var n = 0; n < lines.Count; n++)
        {
            if (n > 0)
                p.Inlines.Add(new LineBreak());
            AddInlines(p.Inlines, lines[n]);
        }
        return p;
    }

    /// <summary>
    /// Parse a GFM delimiter row into per-column text alignment (GFM marks: - left, -: right, :-: center).
    /// </summary>
    private static List<TextAlignment> ParseAlignments(List<string> sepCells, int columnCount)
    {
        var result = new List<TextAlignment>(columnCount);
        for (var c = 0; c < columnCount; c++)
        {
            var s = c < sepCells.Count ? sepCells[c] : string.Empty;
            if (s.EndsWith(":", StringComparison.Ordinal))
                result.Add(s.StartsWith(":", StringComparison.Ordinal) ? TextAlignment.Center : TextAlignment.Right);
            else
                result.Add(TextAlignment.Left);
        }
        return result;
    }

    /// <summary>
    /// v1.2.1: build the visual table with a WPF Grid hosted in a BlockUIContainer (no more FlowDocument.Table —
    /// the latter triggers a non-managed PtsHost native crash (FailFast) during reflow/resize). Every element in the table is limited to
    /// Controls (Border/Grid/readonly TextBox); no FlowDocument element may appear inside the BlockUIContainer.
    /// Alignment (GFM `---:` right-aligns numeric columns), bold headers and grid lines are all done with Grid rows/columns + Borders.
    /// v1.4: per-table horizontal scrolling (see CreateTableFrame). The frame (header row + definitions + ScrollViewer)
    /// is built up front by CreateTableFrame; body rows are then appended one by one by either the sync path here or the
    /// incremental renderer — the finished structure is identical.
    /// </summary>
    private static Block BuildTableBlock(List<string> header, List<List<string>> body, int columnCount, List<TextAlignment> alignments)
    {
        var (grid, container) = CreateTableFrame(header, columnCount, alignments, body.Count);
        for (var r = 0; r < body.Count; r++)
            AddTableRow(grid, r + 1, body[r], alignments, isHeader: false);
        return container;
    }

    /// <summary>
    /// Builds the table frame — column/row definitions + bold header row + per-table ScrollViewer + BlockUIContainer, all at once.
    /// During incremental rendering the box enters the document up front, then body rows are appended one by one — the layout at any moment reflects the rows built so far,
    /// and on completion it is identical to the synchronous version.
    /// </summary>
    private static (Grid Grid, BlockUIContainer Container) CreateTableFrame(List<string> header, int columnCount, List<TextAlignment> alignments, int bodyRowCount)
    {
        var grid = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        // Star column widths are no longer usable: BlockUIContainer measures children with an infinite-width constraint,
        // so Star columns resolve to infinite width and Wrap-mode TextBlocks spiral into an unbounded measure loop → StackOverflow (0xC0000409).
        // Auto column widths + NoWrap: width is purely content-driven, so no unbounded measuring exists.
        for (var c = 0; c < columnCount; c++)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (var r = 0; r < bodyRowCount; r++)
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        AddTableRow(grid, 0, header, alignments, isHeader: true);

        // Each cell Border carries "right + bottom" lines; the outer Border adds "top + left", composing a complete grid (no double lines).
        var host = new Border
        {
            BorderBrush = SubtleBorder,
            BorderThickness = new Thickness(1, 1, 0, 0),
            Child = grid,
        };

        var scrollViewer = new ScrollViewer
        {
            Content = host,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        // Width constraint: bind to the host FlowDocumentScrollViewer's viewport width (see the method-body notes), so that
        // the ScrollViewer shows a horizontal bar only when "content Grid desired width > container width".
        // No approach other than a FindAncestor binding, because the document is not yet in the tree at Render() time; a binding only takes effect once attached to the visual tree.
        scrollViewer.SetBinding(FrameworkElement.WidthProperty,
            new Binding(nameof(FlowDocumentScrollViewer.ActualWidth))
            {
                RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(FlowDocumentScrollViewer), 1),
            });
        // Vertical scrolling stays with the outer document: the table's own ScrollViewer has vertical Disabled, but when wider than the
        // viewport the ScrollViewer swallows the mouse wheel for horizontal scrolling; intercept it in the Preview phase and drive
        // FlowDocumentScrollViewer to scroll vertically, so the wheel never "sticks" over the table.
        scrollViewer.PreviewMouseWheel += OnTableScrollViewerPreviewMouseWheel;

        return (grid, new BlockUIContainer(scrollViewer)
        {
            Margin = new Thickness(0, 6, 0, 6),
            Padding = new Thickness(0),
        });
    }

    /// <summary>
    /// Stop the table ScrollViewer from swallowing the mouse wheel: vertical wheeling returns to the outer document (vertical scroll).
    /// The table ScrollViewer has vertical Disabled, but when it is wider than the viewport its built-in OnMouseWheel
    /// still grabs the wheel for horizontal scrolling; intercept in the Preview phase and directly drive the
    /// inner ScrollViewer in the FlowDocumentScrollViewer template to scroll vertically (FDSV itself exposes no public scrolling method).
    /// </summary>
    private static void OnTableScrollViewerPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Handled)
            return;

        var viewer = FindAncestor<FlowDocumentScrollViewer>(sender as DependencyObject);
        if (viewer is null)
            return; // Document not in the tree (e.g. unit tests): do nothing.

        e.Handled = true;

        var host = FindFirstScrollViewer(viewer);
        if (host is null)
            return; // Theoretically impossible: the FDSV template always has a ScrollViewer content host; if not found, give up.

        var steps = Math.Max(1, Math.Abs(e.Delta) / 120) * 3; // 3 lines per wheel notch — close to the system default feel
        for (var n = 0; n < steps; n++)
        {
            if (e.Delta > 0)
                host.LineUp();
            else
                host.LineDown();
        }
    }

    /// <summary>
    /// Walk up the visual tree safely (content elements Run/Paragraph are not Visuals — VisualTreeHelper would throw
    /// InvalidOperationException; once at a content element, switch to LogicalTreeHelper — the same strategy as MainWindow
    /// GetParentSafe).
    /// </summary>
    private static T? FindAncestor<T>(DependencyObject? current) where T : DependencyObject
    {
        while (current is not null)
        {
            if (current is T target)
                return target;
            current = current is Visual or Visual3D
                ? VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }
        return null;
    }

    /// <summary>
    /// Depth-first search for the first ScrollViewer in the visual tree — starting from FlowDocumentScrollViewer,
    /// the first ScrollViewer hit is guaranteed to be its template content host (the document's ScrollViewer),
    /// never the table's own (which is buried deep inside the document content).
    /// </summary>
    private static ScrollViewer? FindFirstScrollViewer(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is ScrollViewer sv)
                return sv;
            var found = FindFirstScrollViewer(child);
            if (found is not null)
                return found;
        }
        return null;
    }

    private static void AddTableRow(Grid grid, int rowIndex, List<string> cells, List<TextAlignment> alignments, bool isHeader)
    {
        for (var c = 0; c < grid.ColumnDefinitions.Count; c++)
        {
            var cellText = c < cells.Count ? cells[c] : string.Empty;
            var cell = new Border
            {
                BorderBrush = SubtleBorder,
                BorderThickness = new Thickness(0, 0, 1, 1),
                Background = isHeader ? CodeBackground : null,
                Padding = new Thickness(8, 4, 8, 4),
                // Cell text must be selectable + copyable in browse mode. A TextBlock has no text
                // selection at all, so the FlowDocumentScrollViewer's TextEditor (which only drives FlowDocument
                // content) can never select/copy it — the owner reported table text as completely un-copyable.
                // A readonly TextBox is still a plain Control (no FlowDocument element → no PtsHost crash risk),
                // but it carries native mouse selection + Ctrl+C; MainWindow's OnPreviewExecuted already intercepts
                // TextBox copy and routes it through ClipboardWriter (non-blocking, plain text), same as edit mode.
                Child = new TextBox
                {
                    Text = cellText,
                    // Minimal template (see the SlimTextBoxTemplate comment) — eliminates the ~6ms per-cell layout cost of MaterialDesign chrome
                    Template = SlimTextBoxTemplate,
                    FontWeight = isHeader ? FontWeights.Bold : FontWeights.Normal,
                    TextAlignment = alignments[c],
                    TextWrapping = TextWrapping.NoWrap,
                    IsReadOnly = true,
                    IsReadOnlyCaretVisible = false,
                    IsTabStop = false,
                    FocusVisualStyle = null,
                    BorderThickness = new Thickness(0),
                    Background = Brushes.Transparent,
                    Padding = new Thickness(0),
                },
            };
            Grid.SetRow(cell, rowIndex);
            Grid.SetColumn(cell, c);
            grid.Children.Add(cell);
        }
    }

    // ===== Inline parsing =====

    /// <summary>
    /// Maximum recursion depth for inline parsing. AddInlines recurses over nested spans, so pathological
    /// input (thousands of interleaved markers) could in theory recurse to a StackOverflow — which cannot be
    /// caught and kills the process (what the owner saw as the whole window vanishing). Beyond the depth limit
    /// the text is inserted as plain text (no further recursion); 24 levels is already far beyond hand-written Markdown.
    /// </summary>
    private const int MaxInlineDepth = 24;

    /// <summary>Parse inline formatting (`` ` `` code, `**`, `__`, `*`, `_`, `[..](..)` links, `\` escapes) and append to the InlineCollection.</summary>
    private static void AddInlines(InlineCollection target, string s, int depth = 0)
    {
        if (string.IsNullOrEmpty(s))
            return;

        if (depth > MaxInlineDepth)
        {
            target.Add(new Run(s)); // Too deep: degrade to plain text; better ugly than a stack overflow
            return;
        }

        var sb = new StringBuilder();
        var i = 0;
        while (i < s.Length)
        {
            var c = s[i];

            if (c == '\\' && i + 1 < s.Length)
            {
                sb.Append(s[i + 1]);
                i += 2;
                continue;
            }

            if (c == '`')
            {
                var close = s.IndexOf('`', i + 1);
                if (close > i + 1)
                {
                    FlushText(target, sb);
                    target.Add(new Run(s.Substring(i + 1, close - i - 1))
                    {
                        FontFamily = CodeFont,
                        FontSize = 13,
                        Background = CodeBackground,
                    });
                    i = close + 1;
                    continue;
                }
                sb.Append(c);
                i++;
                continue;
            }

            if (c == '[')
            {
                if (TryParseLink(s, i, out var end, out var linkText, out var url))
                {
                    FlushText(target, sb);
                    target.Add(new Run(linkText)
                    {
                        TextDecorations = TextDecorations.Underline,
                        Foreground = LinkColor,
                        ToolTip = url,
                    });
                    i = end + 1;
                    continue;
                }
                sb.Append(c);
                i++;
                continue;
            }

            if (c == '*' || c == '_')
            {
                // Three consecutive characters: bold + italic
                if (i + 2 < s.Length && s[i + 1] == c && s[i + 2] == c)
                {
                    var close = FindClose(s, i + 3, c, 3);
                    if (close > i + 3)
                    {
                        FlushText(target, sb);
                        var span = new Span { FontWeight = FontWeights.Bold, FontStyle = FontStyles.Italic };
                        AddInlines(span.Inlines, s.Substring(i + 3, close - i - 3), depth + 1);
                        target.Add(span);
                        i = close + 3;
                        continue;
                    }
                    sb.Append(c);
                    i++;
                    continue;
                }

                // Two consecutive characters: bold
                if (i + 1 < s.Length && s[i + 1] == c)
                {
                    var close = FindClose(s, i + 2, c, 2);
                    if (close > i + 2)
                    {
                        FlushText(target, sb);
                        var span = new Span { FontWeight = FontWeights.Bold };
                        AddInlines(span.Inlines, s.Substring(i + 2, close - i - 2), depth + 1);
                        target.Add(span);
                        i = close + 2;
                        continue;
                    }
                    sb.Append(c);
                    i++;
                    continue;
                }

                // Single character: italic
                var closeSingle = FindClose(s, i + 1, c, 1);
                if (closeSingle > i + 1)
                {
                    FlushText(target, sb);
                    var span = new Span { FontStyle = FontStyles.Italic };
                    AddInlines(span.Inlines, s.Substring(i + 1, closeSingle - i - 1), depth + 1);
                    target.Add(span);
                    i = closeSingle + 1;
                    continue;
                }
                sb.Append(c);
                i++;
                continue;
            }

            sb.Append(c);
            i++;
        }

        FlushText(target, sb);
    }

    private static void FlushText(InlineCollection target, StringBuilder sb)
    {
        if (sb.Length == 0)
            return;
        target.Add(new Run(sb.ToString()));
        sb.Clear();
    }

    private static int FindClose(string s, int start, char marker, int markerCount)
    {
        var needle = new string(marker, markerCount);
        var idx = s.IndexOf(needle, start, StringComparison.Ordinal);
        return idx;
    }

    private static bool TryParseLink(string s, int at, out int end, out string text, out string url)
    {
        end = -1;
        text = string.Empty;
        url = string.Empty;

        var closeBracket = s.IndexOf(']', at + 1);
        if (closeBracket < 0 || closeBracket + 1 >= s.Length || s[closeBracket + 1] != '(')
            return false;
        var closeParen = s.IndexOf(')', closeBracket + 2);
        if (closeParen < 0)
            return false;

        var urlPart = s.Substring(closeBracket + 2, closeParen - closeBracket - 2).Trim();
        if (urlPart.Length == 0 || urlPart.Contains(' '))
            return false;

        text = s.Substring(at + 1, closeBracket - at - 1);
        url = urlPart;
        end = closeParen;
        return true;
    }
}