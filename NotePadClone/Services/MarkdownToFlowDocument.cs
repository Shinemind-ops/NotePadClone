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

    // 呢兩支係「線」——表格外框／格線、標題底線、水平分隔線（SubtleBorder）同引用邊框（QuoteAccent）。
    // 原本固定用黑（哪怕帶 alpha）：深色底上黑線＝保護色，即係冇線。改為跟 app 夜間模式開關。
    private static readonly Color SubtleBorderLight = Color.FromArgb(0x33, 0x00, 0x00, 0x00);
    private static readonly Color SubtleBorderDark = Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF);
    private static readonly Color QuoteAccentLight = Color.FromArgb(0x60, 0x95, 0x75, 0xCD); // Theme purple
    private static readonly Color QuoteAccentDark = Color.FromArgb(0xB0, 0xCE, 0x93, 0xD8); // 淺一級，深底先睇得見

    // 共用實例（唔換 identity）：ApplyTheme 直接改 Color，已掛出嘅瀏覽模式文檔即刻變色，
    // 唔使重新渲染（大表重新渲染會撞返非阻塞紅線）。
    // 初值＝深色：App.xaml 開機一定係 Dark，窗口 Loaded 時 ApplyTheme 再按實際開關校正。
    private static readonly SolidColorBrush SubtleBorder = new(SubtleBorderDark);
    private static readonly SolidColorBrush QuoteAccent = new(QuoteAccentDark);

    /// <summary>跟 app 現有夜間模式開關重設「線」嘅色值（深色＝反白）。由窗口嘅主題切換事件呼叫。</summary>
    public static void ApplyTheme(bool isDarkTheme)
    {
        SubtleBorder.Color = isDarkTheme ? SubtleBorderDark : SubtleBorderLight;
        QuoteAccent.Color = isDarkTheme ? QuoteAccentDark : QuoteAccentLight;
    }

    // 儲存格 TextBox 用極簡模板（Border + PART_ContentHost，無 chrome）。
    // App 隱式 MaterialDesign TextBox 樣式嘅完整模板（外框/驗證視覺/動畫）令每格量度要 ~6ms——
    // 1500 格 → 探針實測 FixTableColumnWidths 凍 9.4s + attach 凍 5.5s。呢個模板將每格排版跌到 µs 級。
    // TextBox 型別唔變（單格 Ctrl+C 原生選取照舊）、字形同文字渲染唔變——淨係冇咗外觀 chrome，
    // 而儲存格本身早已 BorderThickness=0/背景透明，視覺零變化。
    private static readonly ControlTemplate SlimTextBoxTemplate = BuildSlimTextBoxTemplate();

    private static ControlTemplate BuildSlimTextBoxTemplate()
    {
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.BorderThicknessProperty, new Thickness(0));
        border.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        var host = new FrameworkElementFactory(typeof(ScrollViewer));
        host.Name = "PART_ContentHost"; // TextBox 靠呢個名搵內容宿主，冇咗就唔會畫文字
        host.SetValue(ScrollViewer.HorizontalScrollBarVisibilityProperty, ScrollBarVisibility.Hidden);
        host.SetValue(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Hidden);
        host.SetValue(ScrollViewer.FocusableProperty, false);
        border.AppendChild(host);
        var template = new ControlTemplate(typeof(TextBox)) { VisualTree = border };
        template.Seal();
        return template;
    }

    // ===== 工作單元成本模型（計渲染進度 + 大細檔分流） =====
    // 表格一格 = CellUnitCost 單元（TextBox 構築係最貴嘅部分——600 格線級別成個 render 要幾秒）;
    // 非表格區塊 = BlockUnitCost × 區塊/行數（段落、標題、代碼等構築平好多）。
    internal const int CellUnitCost = 5;
    internal const int BlockUnitCost = 1;

    /// <summary>總工作單元 ≤ 呢個數就一次過同步構建（近即時、零閃爍、無進度條），唔行分段。
    /// 數值揀法同實測校準（以 CellUnitCost=5 計 = 約 60 格線內同步即時;
    /// 實測 60 格 headless 同步 render ~40-60ms,真窗加排版仍 < 0.3s）;</summary>
    internal const int IncrementalThresholdUnits = 300;

    /// <summary>Render Markdown text into a new FlowDocument (a fresh instance on every call).
    /// 已改為「計劃→構築」兩段式而輸出同以前完全一樣——小檔同步構建、測試同異常降級都行呢個入口。</summary>
    public static FlowDocument Render(string markdown)
    {
        var doc = CreateDocument();
        var segments = Plan(markdown);
        foreach (var s in segments)
            BuildSegmentInto(doc, s);
        return doc;
    }

    /// <summary>建立空文檔骨架（分段增量時個空文檔預先掛畀 viewer，區塊續個插入）。</summary>
    internal static FlowDocument CreateDocument() => new()
    {
        PagePadding = new Thickness(20, 12, 20, 12),
        FontSize = 14,
    };

    /// <summary>預估渲染工作單元總數（純解析，好平）——Document 用嚟決定行唔行分段。</summary>
    internal static int EstimateRenderUnits(string markdown) => Plan(markdown).Sum(s => s.Cost);

    /// <summary>大細檔分流——大過阈值先行分段增量，否則就用舊版同步 Render（即時）。</summary>
    internal static bool ShouldRenderIncrementally(string markdown)
        => EstimateRenderUnits(markdown) > IncrementalThresholdUnits;

    // ===== 分段增量渲染 =====

    /// <summary>
    /// 將同一個 markdown 分段增量構築入一個已有（空）嘅 FlowDocument 畫布。
    /// ・區塊單位：段落/標題/代碼/引用/列表/分隔線逐塊插入；表格「逐行」插入（每行 = columnCount 個 TextBox）；
    /// ・每批之間 await 閘道（生產環境 = Dispatcher.Yield(Background)，畀 UI 呼吸——可滾動、可點擊、進度條識跳；
    ///   測試可注入 no-op 閘道令全程同步行）；
    /// ・進度 = 已完成單元 / 總單元，0→1 單調上升（小檔快路徑直接跳去 1.0）；
    /// ・ct 喺每個區塊／每行表格之間檢查，一取消即刻停（切 tab／開新檔／重新渲染）；
    /// ・構築出嚟嘅結構同同步 Render 100% 一致（v1.4.3 三大表格修復零回歸）。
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

        // 快路徑：小檔一次過同步構建——唔養分段開銷、零閃爍、進度直接滿。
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

            // 表格：先插框（欄/行定義 + 粗體表頭 + per-table ScrollViewer + 容器），表體行「分批」插入——
            // 真進度分批跳。每批之間 await 閘道（UI 呼吸）；每批 10 行係實測 trade-off：
            // 逐行插＝每次插入都令整張 Grid 重新佈局（150 行表→~40s）；批 size 10 將布局次數縮 10 倍，
            // 總時長落返幾秒，同時進度仲係肉眼可見嘅階梯。
            if (s.Kind == SegmentKind.Table)
            {
                const int TableRowsPerBatch = 25;
                var (grid, container) = CreateTableFrame(s.Header, s.ColumnCount, s.Alignments, s.Body.Count);
                doc.Blocks.Add(container);
                done += CellUnitCost * s.ColumnCount; // 表頭行成本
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
    /// 尾段布局凍結解藥——attach 前將全部表格嘅 Auto 欄寬轉成固定 Pixel 寬．
    /// 背景：「離樹構建＋完成一次過 attach」令 1500 格表喺 attach 嗰刻一次過 layout（實測 UI 凍結 ≥2.5s），
    /// 主兇係 Auto 欄寬：Grid 每撞到任何增減都要重頭量度全部格（O(n²)，實驗實測逐批插入 Auto 表 0.4→1.2s/批遞增）。
    /// 離樹量度一次（攞到每欄內容最闊值）→ 轉死做 Pixel：之後任何 layout 都唔再需要跨格重算欄寬。
    /// 附帶效果：attach 後若再改動（resize／重渲染）都唔會再踩 Auto 嘅 O(n²) 路。
    /// 結構不變（格數/文字/對齊/字重一樣），測試比對不受影響。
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

    /// <summary>欄寬由 Auto 轉固定 Pixel，但唔行 WPF 佈局——用 FormattedText 量字寬（純托管，無樣式模板/無 layout frame），
    /// 錙銖必較嘅「每格 TextBox 量度」成本（探針實測 ~6ms/格 → 1500 格凍 9.4s）完全唔沾。字型讀自格内 TextBox 嘅有效值
    /// （繼承後嘅 FontFamily/FontSize/FontWeight，一定同渲染一致），每欄取最闊格 + 邊距 + epsilon。</summary>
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
            // 格内 Border Padding 8+8、離樹/附接量度亞像素差、TextBoxView 尾隨空白等——畀夠鬆動防裁字
            var w = ft.WidthIncludingTrailingWhitespace + 8 + 8 + 3;
            if (w > widths[col])
                widths[col] = w;
        }
        for (var c = 0; c < grid.ColumnDefinitions.Count; c++)
            grid.ColumnDefinitions[c].Width = new GridLength(Math.Max(20, widths[c]), GridUnitType.Pixel);
    }

    /// <summary>
    /// 分批 attach 用——將每張表嘅表體行（row ≥ 1）由離樹 grid 拆出嚟（表頭 row 0 保留），
    /// 排好序連埋 Grid 引用回傳。用意：attach 時淨掛表頭+其他區塊（一次過 layout 夠細），
    /// 表體行再分批塞返入 grid（每批之間畀 UI 呼吸）——唔再有一次過 1500 格嘅 layout 凍結。
    /// Border/TextBox 本身唔變（複製/選取照舊），只係喺 Children 集合出出入入。
    /// 一次過拆晒 = DetachTableBodyRows（測試用）；分批拆 = DetachTableBodyRowsAsync（生產用）。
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
    /// 同 DetachTableBodyRows 一樣嘅結果，但移除動作分「批」行（每批最多 10 行），批間 await 閘道。
    /// 探針實測「1500 格拆離一次過做」凍 ~530ms（令連續凍結讀到 515ms 超 500ms 紅線）；拆開後每批只有幾十
    /// ms、UI 繼續呼吸。前提係离樹 grid（attach 前）——中途狀態無人見到；取消照樣安全（大不了未拆完，
    /// 接手嘅 render 自會蓋過）。產出行資料同同步版一致。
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

    /// <summary>淨係「計算」要拆走邊啲行（唔郁 Children）——同步／異步拆離共用。</summary>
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
                if (r == 0) // 表頭留低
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

    /// <summary>BlockUIContainer → per-table ScrollViewer → host Border → Grid（同測試 GetTableGrid 同一拆法）。</summary>
    private static Grid? GetTableGridFromContainer(BlockUIContainer container)
    {
        var current = container.Child as FrameworkElement;
        if (current is ScrollViewer scroll)
            current = scroll.Content as FrameworkElement;
        if (current is Border host)
            current = host.Child as FrameworkElement;
        return current as Grid;
    }

    /// <summary>生產環境閘道：排一個 Background 優先級嘅 no-op dispatcher 操作再等佢完成——
    /// 讓線程返返去 message loop，UI（滾動／點擊／進度條繪製，Input 優先級 5 高過 Background 4）照樣有空間跑。
    /// 唔用 Dispatcher.Yield(Background)：實測佢喺 .NET 8 WPF 開窗初始化 frame 內首次 await 就死鎖
    /// （進度停死喺第一段、UI 全凍）；InvokeAsync 係正路 queue 操作，一定有人排程、一定識恢復，優先語義亦一致。
    /// 無 Application（單測環境）就即返——測試自己注入 no-op 閘道。</summary>
    private static async Task DefaultYieldAsync(CancellationToken ct)
    {
        if (Application.Current is { } app)
            await app.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
        ct.ThrowIfCancellationRequested();
    }

    // ===== 區塊計劃（Plan）= 一次過解析出嚟嘅「構築藍圖」 =====

    private enum SegmentKind { Paragraph, Heading, Code, Quote, List, HorizontalRule, Table }

    /// <summary>一個構築單位。Plan 階段用舊 Render 同一套解析規則將全文拆成區塊，
    /// 構築階段再逐塊／逐行插入。Cost = 工作單元數（進度用）。</summary>
    private sealed class Segment
    {
        public SegmentKind Kind;
        public string Text = string.Empty;           // heading / quote / code 內容
        public int Level;                            // heading 層級
        public bool Ordered;                         // list 有無編號
        public List<string> Items = [];              // list 項目
        public List<string> Lines = [];              // paragraph 原始行
        public List<string> Header = [];             // table 表頭
        public List<List<string>> Body = [];         // table 表體
        public int ColumnCount;                      // table 總欄數
        public List<TextAlignment> Alignments = [];  // table 對齊
        public int Cost;                             // 進度工作單元
    }

    /// <summary>
    /// 將 markdown 拆成區塊藍圖——完全照搬舊 Render 嘅解析順序同規則
    /// （fence code → heading → hr → table → quote → bullet → numbered → indented code → paragraph），
    /// 保證「構築出嚟係咩」同以前一模一樣，只係改「點樣構築」。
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

    /// <summary>將一個區塊按計劃構築成 Block 並插入文檔——同舊 Render 嘅建構函式一一對應。</summary>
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
                throw new InvalidOperationException($"未知區段類型:{s.Kind}");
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
    /// 表格「解析」——由 lines 抽出表頭/表體/總欄數/對齊，填入一個 Table Segment 並回傳最後一行 index。
    /// 構築（BuildTableBlock 同步／增量逐行）與解析分開做：解析好平，貴係起 TextBox。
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
        // (kept, not truncated). Alignments must be built for this full width, otherwise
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
    /// v1.4: per-table horizontal scrolling (see CreateTableFrame). Frame (header row + definitions + ScrollViewer)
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
    /// 起表格「框」——欄/行定義 + 粗體表頭行 + per-table ScrollViewer + BlockUIContainer，一次過建好。
    /// 增量渲染時個 Box 預先入 document，之後表體行逐行補上——任何一刻嘅版面都係「已建行嘅效果」，
    /// 完成時同同步版一模一樣。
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
                // cell text must be selectable + copyable in browse mode. A TextBlock has no text
                // selection at all, so the FlowDocumentScrollViewer's TextEditor (which only drives FlowDocument
                // content) can never select/copy it — the owner reported table text as completely un-copyable.
                // A readonly TextBox is still a plain Control (no FlowDocument element → no PtsHost crash risk),
                // but it carries native mouse selection + Ctrl+C; MainWindow's OnPreviewExecuted already intercepts
                // TextBox copy and routes it through ClipboardWriter (non-blocking, plain text), same as edit mode.
                Child = new TextBox
                {
                    Text = cellText,
                    // 極簡模板（見 SlimTextBoxTemplate 註）——殺走 MaterialDesign chrome 嘅每格 ~6ms 排版成本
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
    /// inline 解析最大遞迴深度。AddInlines 對嵌套 span 係遞迴嘅，
    /// 病態輸入（幾千個交錯 marker）理論上可以遞迴到 StackOverflow——StackOverflow 攔唔到，
    /// 直接殺進程＝用戶見到嘅「窗口整個消失」。超過深度就當普通文字塞入去（唔再遞迴）。
    /// 24 層嵌套已經遠超任何人手寫得出嘅 Markdown。
    /// </summary>
    private const int MaxInlineDepth = 24;

    /// <summary>Parse inline formatting (`` ` `` code, `**`, `__`, `*`, `_`, `[..](..)` links, `\` escapes) and append to the InlineCollection.</summary>
    private static void AddInlines(InlineCollection target, string s, int depth = 0)
    {
        if (string.IsNullOrEmpty(s))
            return;

        if (depth > MaxInlineDepth)
        {
            target.Add(new Run(s)); // 超深嵌套：降級成純文字，寧願唔靚都唔准爆棧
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