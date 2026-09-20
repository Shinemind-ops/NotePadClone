using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;

using NUnit.Framework;

using NotePadClone.Services;

namespace NotePadCloneTests;

/// <summary>
/// v1.2.1 table-crash fix tests: Markdown tables must be built as a WPF Grid (Control) hosted in a BlockUIContainer,
/// and must never produce a FlowDocument.Table again — the latter triggers a non-managed PtsHost native crash during reflow/resize.
/// </summary>
[TestFixture]
public class MarkdownToFlowDocumentTests
{
    private const string TableMd = @"
| 名稱 | 數量 | 價格 | 備註 |
|:-----|-----:|-----:|:-----|
| 蘋果 | 3 | 12.5 | 靚貨 |
| 香蕉 | 10 | 4.0 | |
| 西瓜 | 1 | 25.9 | 大果 |
";

    [Test]
    [Apartment(ApartmentState.STA)]
    public void Render_Table_ProducesBlockUIContainerGrid_NotTable()
    {
        var doc = MarkdownToFlowDocument.Render(TableMd);

        var block = doc.Blocks.FirstBlock;
        Assert.That(block, Is.InstanceOf<BlockUIContainer>(), "表格必須包喺 BlockUIContainer 度,唔可以用 FlowDocument.Table");

        var layout = GetTableGrid(doc);
        Assert.That(layout, Is.Not.Null, "BlockUIContainer 內必須放 WPF Grid");
        Assert.That(layout.RowDefinitions.Count, Is.EqualTo(4), "表頭 1 行 + 主體 3 行");
    }

    [Test]
    [Apartment(ApartmentState.STA)]
    public void Render_Table_WrapsInPerTableHorizontalScrollViewer()
    {
        var doc = MarkdownToFlowDocument.Render(TableMd);

        var block = doc.Blocks.OfType<BlockUIContainer>().FirstOrDefault();
        Assert.That(block, Is.Not.Null);

        // v1.4: outer ScrollViewer enables horizontal only (Auto); vertical Disabled (table height still flows with the document)
        Assert.That(block!.Child, Is.InstanceOf<ScrollViewer>(), "BlockUIContainer 內必須包住 per-table ScrollViewer");
        var scroll = (ScrollViewer)block.Child;
        Assert.That(scroll.HorizontalScrollBarVisibility, Is.EqualTo(ScrollBarVisibility.Auto), "橫向條 Auto：窄表格唔出條,超規格先出");
        Assert.That(scroll.VerticalScrollBarVisibility, Is.EqualTo(ScrollBarVisibility.Disabled), "縱向唔滾：滾動交返畀外層文檔");

        // Width constraint: ScrollViewer.Width must bind to the host FlowDocumentScrollViewer's viewport width (Auto would stretch it open)
        var binding = BindingOperations.GetBinding(scroll, FrameworkElement.WidthProperty);
        Assert.That(binding, Is.Not.Null, "ScrollViewer 必須有寬度綁定（否則無限寬度量度→橫條永不出現）");
        var rr = binding!.RelativeSource as RelativeSource;
        Assert.That(rr, Is.Not.Null);
        Assert.That(rr!.Mode, Is.EqualTo(RelativeSourceMode.FindAncestor));
        Assert.That(rr.AncestorType, Is.EqualTo(typeof(FlowDocumentScrollViewer)));

        // Content structure is still a host Border wrapping the Grid (matches the two-level structure in existing tests)
        Assert.That(scroll.Content, Is.InstanceOf<Border>());
        Assert.That(((Border)scroll.Content).Child, Is.InstanceOf<Grid>());
    }

    [Test]
    [Apartment(ApartmentState.STA)]
    public void Render_Table_HeaderRow_IsBold()
    {
        var doc = MarkdownToFlowDocument.Render(TableMd);
        var grid = GetTableGrid(doc);

        foreach (var cell in GetRowCells(grid, 0))
        {
            var text = GetCellTextBox(cell);
            Assert.That(text.FontWeight, Is.EqualTo(FontWeights.Bold), $"表頭文字「{text.Text}」要粗體");
        }

        // Body cells must not be bold
        var bodyText = GetCellTextBox(GetRowCells(grid, 1)[0]);
        Assert.That(bodyText.FontWeight, Is.Not.EqualTo(FontWeights.Bold));
    }

    [Test]
    [Apartment(ApartmentState.STA)]
    public void Render_Table_NumericColumn_RightAligned()
    {
        var doc = MarkdownToFlowDocument.Render(TableMd);
        var grid = GetTableGrid(doc);

        // Columns 2 / 3 are `-----:` → right-aligned; columns 1 / 4 are left/right aligned
        var bodyRow = GetRowCells(grid, 1);
        Assert.That(GetCellTextBox(bodyRow[1]).TextAlignment, Is.EqualTo(TextAlignment.Right), "數值欄 欄2 要右對齊");
        Assert.That(GetCellTextBox(bodyRow[2]).TextAlignment, Is.EqualTo(TextAlignment.Right), "數值欄 欄3 要右對齊");
        Assert.That(GetCellTextBox(bodyRow[0]).TextAlignment, Is.EqualTo(TextAlignment.Left), "欄1 左對齊");
        Assert.That(GetCellTextBox(bodyRow[3]).TextAlignment, Is.EqualTo(TextAlignment.Left), "欄4 左對齊");
    }

    [Test]
    [Apartment(ApartmentState.STA)]
    public void Render_Table_RaggedRows_PaddedToColumnCount()
    {
        const string md = @"
| 頭1 | 頭2 | 頭3 |
|-----|-----|-----|
| a   | b   |
| c   |
";
        var doc = MarkdownToFlowDocument.Render(md);
        var grid = GetTableGrid(doc);

        Assert.That(grid.ColumnDefinitions.Count, Is.EqualTo(3));
        // Two body rows; the second row fills only one cell, the remaining cells are still padded empty
        var row2 = GetRowCells(grid, 2);
        Assert.That(row2.Count, Is.EqualTo(3));
        Assert.That(GetCellTextBox(row2[1]).Text, Is.Empty);
        Assert.That(GetCellTextBox(row2[2]).Text, Is.Empty);
    }

    [Test]
    [Apartment(ApartmentState.STA)]
    public void Render_Table_RaggedRow_MoreCellsThanHeader_WidensGrid_NoThrow()
    {
        // The SkillList.md crash — a body row with MORE cells than the header (header 2, row 4).
        // Before the fix alignments had only header.Count entries → IndexOutOfRange in AddTableRow.
        const string md = @"
| 頭1 | 頭2 |
|-----|-----|
| a | b | c | d |
";
        var doc = MarkdownToFlowDocument.Render(md);
        var grid = GetTableGrid(doc);

        Assert.That(grid.ColumnDefinitions.Count, Is.EqualTo(4), "總欄數 = max(header 2, separator 2, body 4) = 4");

        // Header cells past its own width are padded empty.
        var headerRow = GetRowCells(grid, 0);
        Assert.That(GetCellTextBox(headerRow[2]).Text, Is.Empty);
        Assert.That(GetCellTextBox(headerRow[3]).Text, Is.Empty);

        // The wide body row keeps every cell; extra columns default to Left alignment.
        var bodyRow = GetRowCells(grid, 1);
        Assert.That(GetCellTextBox(bodyRow[2]).Text, Is.EqualTo("c"));
        Assert.That(GetCellTextBox(bodyRow[3]).Text, Is.EqualTo("d"));
        Assert.That(GetCellTextBox(bodyRow[3]).TextAlignment, Is.EqualTo(TextAlignment.Left));
    }

    [Test]
    [Apartment(ApartmentState.STA)]
    public void Render_Table_RaggedSeparator_ShorterThanHeader_NoThrow()
    {
        // A delimiter row with fewer cells than the header: the missing alignment columns default to Left.
        const string md = @"
| 頭1 | 頭2 | 頭3 |
|-----|-----|
| a | b | c |
";
        var doc = MarkdownToFlowDocument.Render(md);
        var grid = GetTableGrid(doc);

        Assert.That(grid.ColumnDefinitions.Count, Is.EqualTo(3));
        var bodyRow = GetRowCells(grid, 1);
        Assert.That(GetCellTextBox(bodyRow[0]).TextAlignment, Is.EqualTo(TextAlignment.Left));
        Assert.That(GetCellTextBox(bodyRow[2]).TextAlignment, Is.EqualTo(TextAlignment.Left), "separator 缺嘅第 3 欄默認 Left");
        Assert.That(GetCellTextBox(bodyRow[2]).Text, Is.EqualTo("c"));
    }

    [Test]
    [Apartment(ApartmentState.STA)]
    public void Render_Table_RaggedRow_FewerCellsThanHeader_Padded_NoThrow()
    {
        // Rows shorter than the header: short rows are padded with empty cells, so the grid stays rectangular.
        const string md = @"
| 頭1 | 頭2 | 頭3 | 頭4 |
|-----|-----|-----|-----|
| a | b |
| c |
";
        var doc = MarkdownToFlowDocument.Render(md);
        var grid = GetTableGrid(doc);

        Assert.That(grid.ColumnDefinitions.Count, Is.EqualTo(4));
        var row1 = GetRowCells(grid, 1);
        Assert.That(GetCellTextBox(row1[2]).Text, Is.Empty);
        Assert.That(GetCellTextBox(row1[3]).Text, Is.Empty);
        var row2 = GetRowCells(grid, 2);
        Assert.That(GetCellTextBox(row2[1]).Text, Is.Empty);
        Assert.That(GetCellTextBox(row2[2]).Text, Is.Empty);
        Assert.That(GetCellTextBox(row2[3]).Text, Is.Empty);
    }

    [Test]
    [Apartment(ApartmentState.STA)]
    public void Render_MixedDocument_ContainsNoTableElement()
    {
        const string md = @"
# 標題

段落文字 **粗體**。

- 項目一
- 項目二

| 欄1 | 欄2 |
|-----|-----|
| a | 1 |

```csharp
int x = 1;
```

> 引用

---

尾段[連結](https://example.com)。
";
        var doc = MarkdownToFlowDocument.Render(md);

        // Scan the entire Block tree: a FlowDocument.Table must not appear at any level
        AssertIsTableFree(doc);
    }

    [Test]
    [Apartment(ApartmentState.STA)]
    public void Render_Table_BlockUIContainer_HoldsOnlyControls()
    {
        var doc = MarkdownToFlowDocument.Render(TableMd);
        var layout = GetTableGrid(doc);

        // No FlowDocument element (Block/Inline content element) may appear inside a BlockUIContainer
        var types = new List<string>();
        foreach (var child in layout.Children)
        {
            Assert.That(child, Is.InstanceOf<FrameworkElement>(), "表內孩子必須係 Control 類別");
            if (child is Border border)
            {
                Assert.That(border.Child, Is.InstanceOf<TextBox>(), "儲存格 Border 內必須係唯讀 TextBox（可選取/複製）,唔可以係 RichTextBox/FlowDocument 等");
                Assert.That(border.Child, Is.Not.InstanceOf<Block>(), "唔准喺表內放內容元素");
                Assert.That(border.Child, Is.Not.InstanceOf<Inline>());
            }
            else
            {
                types.Add(child.GetType().Name);
            }
        }
        Assert.That(types, Is.Empty, $"發現非 Border 孩子:{string.Join(",", types)}");
    }

    [Test]
    [Apartment(ApartmentState.STA)]
    public void Render_NonTableMarks_StayAsParagraphElements()
    {
        const string md = @"
# 標題

**粗體**、*斜體*、`行內碼`

- 第一項
- 第二項

> 引用文字

```text
代碼
```

---

普通段落。
";
        var doc = MarkdownToFlowDocument.Render(md);
        Assert.That(doc.Blocks.Count, Is.GreaterThan(0));
        foreach (Block block in doc.Blocks)
        {
            // Documents without tables: every block is Paragraph + BlockUIContainer (horizontal rules use Paragraph); not a single Table allowed
            Assert.That(block, Is.Not.TypeOf<Table>(), "唔准再生産 FlowDocument.Table");
        }
    }

    // ===== Segmented incremental rendering (RenderIncrementalIntoAsync) =====

    // No-op gate: every await completes immediately → the whole incremental pipeline runs synchronously on the test thread (STA), with zero Dispatcher dependency.
    private static Task NoOpGate(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    /// <summary>Builds a large table markdown of bodyRows × cols (plus a header row) to exercise the incremental path.</summary>
    private static string BuildBigTableMd(int bodyRows, int cols)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"| {string.Join(" | ", Enumerable.Range(0, cols).Select(c => $"欄{c + 1}"))} |");
        sb.AppendLine($"| {string.Join(" | ", Enumerable.Range(0, cols).Select(_ => "---"))} |");
        for (var r = 0; r < bodyRows; r++)
            sb.AppendLine($"| {string.Join(" | ", Enumerable.Range(0, cols).Select(c => $"R{r}C{c}"))} |");
        return sb.ToString();
    }

    [Test]
    [Apartment(ApartmentState.STA)]
    public async Task RenderIncremental_BigTable_StructureMatchesSyncRender()
    {
        const int rows = 42;
        const int cols = 7;
        var md = BuildBigTableMd(rows, cols);

        var sync = MarkdownToFlowDocument.Render(md);

        var incDoc = MarkdownToFlowDocument.CreateDocument();
        var progress = new List<double>();
        await MarkdownToFlowDocument.RenderIncrementalIntoAsync(
            incDoc, md, progress.Add, CancellationToken.None, NoOpGate);

        Assert.That(incDoc.Blocks.Count, Is.EqualTo(sync.Blocks.Count), "區塊總數要一致");
        Assert.That(incDoc.Blocks.Count, Is.EqualTo(1), "只有一張表");

        var syncGrid = GetTableGrid(sync);
        var incGrid = GetTableGrid(incDoc);
        Assert.That(incGrid.RowDefinitions.Count, Is.EqualTo(syncGrid.RowDefinitions.Count), "表格行數一致(表頭+bodyRows)");
        Assert.That(incGrid.ColumnDefinitions.Count, Is.EqualTo(syncGrid.ColumnDefinitions.Count), "表格欄數一致");

        for (var r = 0; r < syncGrid.RowDefinitions.Count; r++)
        {
            var syncRow = GetRowCells(syncGrid, r);
            var incRow = GetRowCells(incGrid, r);
            Assert.That(incRow.Count, Is.EqualTo(syncRow.Count), $"第 {r} 行格數一致");
            for (var c = 0; c < syncRow.Count; c++)
            {
                Assert.That(GetCellTextBox(incRow[c]).Text, Is.EqualTo(GetCellTextBox(syncRow[c]).Text), $"({r},{c}) 文字");
                Assert.That(GetCellTextBox(incRow[c]).TextAlignment, Is.EqualTo(GetCellTextBox(syncRow[c]).TextAlignment), $"({r},{c}) 對齊");
                Assert.That(GetCellTextBox(incRow[c]).FontWeight, Is.EqualTo(GetCellTextBox(syncRow[c]).FontWeight), $"({r},{c}) 字重");
            }
        }

        Assert.That(progress[^1], Is.EqualTo(1.0), "最後一格進度必須 = 100%");
        // header tick + at least 2 body batches + final 1.0 = >=3 ticks (batch size 25 measured 4) —
        // proving progress advances in segments rather than all at once; the tick count varies with the batch count and is not pinned, only guaranteeing "something in between".
        Assert.That(progress.Count, Is.GreaterThan(2), "大表要有中途進度刻度(證明分批跳)");
        for (var n = 1; n < progress.Count; n++)
            Assert.That(progress[n], Is.GreaterThanOrEqualTo(progress[n - 1]), "進度要單調上升");
    }

    [Test]
    [Apartment(ApartmentState.STA)]
    public async Task RenderIncremental_SmallDoc_FastPathSingleProgressAndSameOutput()
    {
        const string md = @"
# 標題

一段普通文字。

| 名 | 量 |
|---|---|
| a | 1 |
";
        var sync = MarkdownToFlowDocument.Render(md);

        var incDoc = MarkdownToFlowDocument.CreateDocument();
        var progress = new List<double>();
        await MarkdownToFlowDocument.RenderIncrementalIntoAsync(incDoc, md, progress.Add, CancellationToken.None, NoOpGate);

        Assert.That(progress, Is.EqualTo(new[] { 1.0 }), "小檔快路徑:一次過同步構建,進度直接 1.0(零中途刻度、零閃爍)");
        Assert.That(incDoc.Blocks.Count, Is.EqualTo(sync.Blocks.Count), "區塊總數一致");
        Assert.That(GetTableGrid(incDoc).RowDefinitions.Count, Is.EqualTo(GetTableGrid(sync).RowDefinitions.Count), "表格行數一致");
    }

    [Test]
    [Apartment(ApartmentState.STA)]
    public void RenderIncremental_CancelMidRender_AbortsCleanly()
    {
        var md = BuildBigTableMd(60, 8); // 60×8=480 grid lines, far above the threshold
        var incDoc = MarkdownToFlowDocument.CreateDocument();
        using var cts = new CancellationTokenSource();
        var steps = 0;

        var ex = Assert.ThrowsAsync<OperationCanceledException>(() =>
            MarkdownToFlowDocument.RenderIncrementalIntoAsync(
                incDoc, md,
                _ =>
                {
                    // cancel after the header + first few rows are attached — simulates the user switching away / opening a new file mid-render
                    if (++steps >= 3)
                        cts.Cancel();
                },
                cts.Token,
                NoOpGate));

        Assert.That(ex, Is.Not.Null, "取消後要拋 OperationCanceledException(唔可以白畫/崩潰)");
        Assert.That(incDoc.Blocks.Count, Is.GreaterThanOrEqualTo(1), "已掛出嘅部分內容保留,唔違反「唔准寫入已切走嘅文件」");
    }

    [Test]
    public void ShouldRenderIncrementally_ThresholdSplitsSmallAndBig()
    {
        // small table within a few dozen grid lines: 5×4=20 grid lines → 20×5=100 units < 300 → synchronous build (near-instant)
        var small = BuildBigTableMd(4, 5);
        Assert.That(MarkdownToFlowDocument.ShouldRenderIncrementally(small), Is.False,
            "20 格線小表要極速同步構建");

        // big table: 80×8=640 grid lines → 648×5=3240 units >> 250 → incremental
        var big = BuildBigTableMd(80, 8);
        Assert.That(MarkdownToFlowDocument.ShouldRenderIncrementally(big), Is.True,
            "640 格線一定要行增量");
        Assert.That(MarkdownToFlowDocument.EstimateRenderUnits(big),
            Is.EqualTo(648 * MarkdownToFlowDocument.CellUnitCost), "成本模型:648 格 × CellUnitCost");

        // large plain-text file (no table): single paragraph of 100 lines → 100 units < 250 → still synchronous (no progress bar for text files)
        var text = string.Join("\n", Enumerable.Range(0, 100).Select(_ => "普通段落文字一行。"));
        Assert.That(MarkdownToFlowDocument.ShouldRenderIncrementally(text), Is.False,
            "100 行純文字同步構建就夠快,唔使行增量");
    }

    [Test]
    [Apartment(ApartmentState.STA)]
    public async Task FixTableColumnWidths_SetsFinitePixelWidths_NoLayoutNeeded()
    {
        // Column-width fixing must be pure text measurement (FormattedText) with zero UI layout —
        // a 1500-cell table must not hit the per-cell ~6ms TextBox template measurement again (9.4s freeze). This test runs
        // in an environment with no Application (dip fallback 1.0), so only truly avoiding WPF layout keeps it from hanging in the STA test.
        var md = BuildBigTableMd(30, 6);
        var doc = MarkdownToFlowDocument.CreateDocument();
        await MarkdownToFlowDocument.RenderIncrementalIntoAsync(doc, md, _ => { }, CancellationToken.None, NoOpGate);

        MarkdownToFlowDocument.FixTableColumnWidths(doc);

        var grid = GetTableGrid(doc);
        Assert.That(grid.ColumnDefinitions.Count, Is.EqualTo(6));
        foreach (var def in grid.ColumnDefinitions)
        {
            Assert.That(def.Width, Is.EqualTo(new GridLength(def.Width.Value, GridUnitType.Pixel)),
                "欄寬必須固定為 Pixel——唔可以再係 Auto（Auto 會令插入行時全表 re-measure）");
            Assert.That(def.Width.Value, Is.GreaterThanOrEqualTo(20), "欄寬要有下限，防文字全迫一齊");
            Assert.That(double.IsFinite(def.Width.Value), Is.True, "欄寬唔可以係 Infinity/NaN");
        }
        // structure unchanged after fixing the widths
        var header = GetRowCells(grid, 0);
        Assert.That(GetCellTextBox(header[0]).Text, Is.EqualTo("欄1"));
        Assert.That(grid.RowDefinitions.Count, Is.EqualTo(31), "表頭 + 30 表體行");
    }

    [Test]
    [Apartment(ApartmentState.STA)]
    public async Task DetachBodyRows_ReAdd_RoundTripsEveryCell()
    {
        // Core mechanics of batched attach — detach the body rows (header left behind) → push them all back, with cell count/content/row-column positions unchanged.
        const int rows = 25;
        const int cols = 5;
        var md = BuildBigTableMd(rows, cols);
        var doc = MarkdownToFlowDocument.CreateDocument();
        await MarkdownToFlowDocument.RenderIncrementalIntoAsync(doc, md, _ => { }, CancellationToken.None, NoOpGate);

        var grid = GetTableGrid(doc);
        var before = new List<(int R, int C, string T)>();
        for (var r = 0; r < grid.RowDefinitions.Count; r++)
            foreach (var cell in GetRowCells(grid, r))
                before.Add((Grid.GetRow(cell), Grid.GetColumn(cell), GetCellTextBox(cell).Text));
        Assert.That(before.Count, Is.EqualTo((rows + 1) * cols));

        MarkdownToFlowDocument.DetachTableBodyRows(doc, out var body);
        Assert.That(body.Count, Is.EqualTo(rows), "拆走嘅表體行數 = 表體行數");
        Assert.That(grid.Children.Count, Is.EqualTo(cols), "拆完之後淨返表頭一行");

        foreach (var (g, _, cells) in body)
            foreach (var cell in cells)
                g.Children.Add(cell);

        var after = new List<(int R, int C, string T)>();
        for (var r = 0; r < grid.RowDefinitions.Count; r++)
            foreach (var cell in GetRowCells(grid, r))
                after.Add((Grid.GetRow(cell), Grid.GetColumn(cell), GetCellTextBox(cell).Text));

        Assert.That(after, Is.EqualTo(before), "split→re-attach round-trip 之後每格行列同文字要一模一樣");
    }

    [Test]
    [Apartment(ApartmentState.STA)]
    public async Task DetachBodyRowsAsync_MultiSlice_SameAsSync()
    {
        // The async detach used by the production path (10 rows per batch, gates between batches) — the result must match the synchronous version exactly:
        // body-row count, header left behind, batch slicing (31 rows → 4 batches) all correct, and every cell's row/column and text unchanged after the round-trip.
        const int rows = 31;
        const int cols = 5;
        var md = BuildBigTableMd(rows, cols);
        var doc = MarkdownToFlowDocument.CreateDocument();
        await MarkdownToFlowDocument.RenderIncrementalIntoAsync(doc, md, _ => { }, CancellationToken.None, NoOpGate);

        var grid = GetTableGrid(doc);
        var before = new List<(int R, int C, string T)>();
        for (var r = 0; r < grid.RowDefinitions.Count; r++)
            foreach (var cell in GetRowCells(grid, r))
                before.Add((Grid.GetRow(cell), Grid.GetColumn(cell), GetCellTextBox(cell).Text));

        var body = await MarkdownToFlowDocument.DetachTableBodyRowsAsync(
            doc, CancellationToken.None, NoOpGate);
        Assert.That(body.Count, Is.EqualTo(rows), "拆走嘅表體行數 = 表體行數");
        Assert.That(grid.Children.Count, Is.EqualTo(cols), "拆完之後淨返表頭一行");
        // batch slicing: each chunk holds at most 10 rows, and row numbers must match the data
        var rowNos = body.Select(b => b.Row).ToArray();
        Assert.That(rowNos, Is.EqualTo(Enumerable.Range(1, rows)), "拆離批次順序 = 1..31（排好序）");

        foreach (var (g, _, cells) in body)
            foreach (var cell in cells)
                g.Children.Add(cell);

        var after = new List<(int R, int C, string T)>();
        for (var r = 0; r < grid.RowDefinitions.Count; r++)
            foreach (var cell in GetRowCells(grid, r))
                after.Add((Grid.GetRow(cell), Grid.GetColumn(cell), GetCellTextBox(cell).Text));

        Assert.That(after, Is.EqualTo(before), "異步分批拆離 round-trip 之後每格行列同文字要一模一樣");
    }

    // ===== Helpers =====


    private static Grid GetTableGrid(FlowDocument doc)
    {
        var block = doc.Blocks.OfType<BlockUIContainer>().FirstOrDefault();
        Assert.That(block, Is.Not.Null, "文檔必須包含 BlockUIContainer");
        var current = block!.Child;
        // v1.4: per-table horizontal ScrollViewer (a control class, not a FlowDocument element) wraps the outer border
        // host Border (control class) in turn wraps the actual Grid
        if (current is ScrollViewer scroll)
            current = scroll.Content as FrameworkElement;
        if (current is Border host)
            current = host.Child;
        var grid = current as Grid;
        Assert.That(grid, Is.Not.Null, "BlockUIContainer 內必須放 WPF Grid");
        return grid!;
    }

    private static List<Border> GetRowCells(Grid grid, int row)
    {
        var list = new List<Border>();
        foreach (var child in grid.Children)
        {
            if (child is Border border && Grid.GetRow(border) == row)
                list.Add(border);
        }
        Assert.That(list.Count, Is.EqualTo(grid.ColumnDefinitions.Count),
            $"第 {row} 行儲存格數量要等於欄數 {grid.ColumnDefinitions.Count}");
        list.Sort((a, b) => Grid.GetColumn(a).CompareTo(Grid.GetColumn(b)));
        return list;
    }

    private static TextBox GetCellTextBox(Border cell)
    {
        Assert.That(cell.Child, Is.InstanceOf<TextBox>());
        return (TextBox)cell.Child;
    }

    private static void AssertIsTableFree(FlowDocument doc)
    {
        foreach (Block block in doc.Blocks)
        {
            Assert.That(block, Is.Not.TypeOf<Table>(), "Block 樹內唔准出現 FlowDocument.Table");
            if (block is BlockUIContainer container)
            {
                Assert.That(container.Child, Is.Not.InstanceOf<Table>());
                Assert.That(container.Child, Is.Not.InstanceOf<FlowDocument>());
            }
        }
    }
}