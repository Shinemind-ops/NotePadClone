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
| Name | Qty | Price | Note |
|:-----|-----:|-----:|:-----|
| Apple | 3 | 12.5 | Fresh |
| Banana | 10 | 4.0 | |
| Watermelon | 1 | 25.9 | Large |
";

    [Test]
    [Apartment(ApartmentState.STA)]
    public void Render_Table_ProducesBlockUIContainerGrid_NotTable()
    {
        var doc = MarkdownToFlowDocument.Render(TableMd);

        var block = doc.Blocks.FirstBlock;
        Assert.That(block, Is.InstanceOf<BlockUIContainer>(), "The table must be wrapped in a BlockUIContainer; FlowDocument.Table is not allowed");

        var layout = GetTableGrid(doc);
        Assert.That(layout, Is.Not.Null, "The BlockUIContainer must host a WPF Grid");
        Assert.That(layout.RowDefinitions.Count, Is.EqualTo(4), "1 header row + 3 body rows");
    }

    [Test]
    [Apartment(ApartmentState.STA)]
    public void Render_Table_WrapsInPerTableHorizontalScrollViewer()
    {
        var doc = MarkdownToFlowDocument.Render(TableMd);

        var block = doc.Blocks.OfType<BlockUIContainer>().FirstOrDefault();
        Assert.That(block, Is.Not.Null);

        // v1.4: outer ScrollViewer enables horizontal only (Auto); vertical Disabled (table height still flows with the document)
        Assert.That(block!.Child, Is.InstanceOf<ScrollViewer>(), "The BlockUIContainer must wrap a per-table ScrollViewer");
        var scroll = (ScrollViewer)block.Child;
        Assert.That(scroll.HorizontalScrollBarVisibility, Is.EqualTo(ScrollBarVisibility.Auto), "Horizontal bar is Auto: hidden for narrow tables, shown only when over-width");
        Assert.That(scroll.VerticalScrollBarVisibility, Is.EqualTo(ScrollBarVisibility.Disabled), "Vertical scrolling disabled: scrolling is delegated to the outer document");

        // Width constraint: ScrollViewer.Width must bind to the host FlowDocumentScrollViewer's viewport width (Auto would stretch it open)
        var binding = BindingOperations.GetBinding(scroll, FrameworkElement.WidthProperty);
        Assert.That(binding, Is.Not.Null, "The ScrollViewer must have a width binding (otherwise infinite-width measurement means the horizontal bar never appears)");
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
            Assert.That(text.FontWeight, Is.EqualTo(FontWeights.Bold), $"Header text '{text.Text}' must be bold");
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
        Assert.That(GetCellTextBox(bodyRow[1]).TextAlignment, Is.EqualTo(TextAlignment.Right), "Numeric column 2 must be right-aligned");
        Assert.That(GetCellTextBox(bodyRow[2]).TextAlignment, Is.EqualTo(TextAlignment.Right), "Numeric column 3 must be right-aligned");
        Assert.That(GetCellTextBox(bodyRow[0]).TextAlignment, Is.EqualTo(TextAlignment.Left), "Column 1 is left-aligned");
        Assert.That(GetCellTextBox(bodyRow[3]).TextAlignment, Is.EqualTo(TextAlignment.Left), "Column 4 is left-aligned");
    }

    [Test]
    [Apartment(ApartmentState.STA)]
    public void Render_Table_RaggedRows_PaddedToColumnCount()
    {
        const string md = @"
| H1 | H2 | H3 |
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
| H1 | H2 |
|-----|-----|
| a | b | c | d |
";
        var doc = MarkdownToFlowDocument.Render(md);
        var grid = GetTableGrid(doc);

        Assert.That(grid.ColumnDefinitions.Count, Is.EqualTo(4), "Total columns = max(header 2, separator 2, body 4) = 4");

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
| H1 | H2 | H3 |
|-----|-----|
| a | b | c |
";
        var doc = MarkdownToFlowDocument.Render(md);
        var grid = GetTableGrid(doc);

        Assert.That(grid.ColumnDefinitions.Count, Is.EqualTo(3));
        var bodyRow = GetRowCells(grid, 1);
        Assert.That(GetCellTextBox(bodyRow[0]).TextAlignment, Is.EqualTo(TextAlignment.Left));
        Assert.That(GetCellTextBox(bodyRow[2]).TextAlignment, Is.EqualTo(TextAlignment.Left), "The 3rd column missing from the separator defaults to Left");
        Assert.That(GetCellTextBox(bodyRow[2]).Text, Is.EqualTo("c"));
    }

    [Test]
    [Apartment(ApartmentState.STA)]
    public void Render_Table_RaggedRow_FewerCellsThanHeader_Padded_NoThrow()
    {
        // Rows shorter than the header: short rows are padded with empty cells, so the grid stays rectangular.
        const string md = @"
| H1 | H2 | H3 | H4 |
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
# Title

Paragraph text **bold**.

- Item one
- Item two

| Col1 | Col2 |
|-----|-----|
| a | 1 |

```csharp
int x = 1;
```

> Quote

---

Tail paragraph [link](https://example.com).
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
            Assert.That(child, Is.InstanceOf<FrameworkElement>(), "Children inside the table must be Control types");
            if (child is Border border)
            {
                Assert.That(border.Child, Is.InstanceOf<TextBox>(), "A cell Border must contain a read-only TextBox (selectable/copyable); RichTextBox/FlowDocument etc. are not allowed");
                Assert.That(border.Child, Is.Not.InstanceOf<Block>(), "Content elements must not be placed inside a table");
                Assert.That(border.Child, Is.Not.InstanceOf<Inline>());
            }
            else
            {
                types.Add(child.GetType().Name);
            }
        }
        Assert.That(types, Is.Empty, $"Found non-Border children: {string.Join(",", types)}");
    }

    [Test]
    [Apartment(ApartmentState.STA)]
    public void Render_NonTableMarks_StayAsParagraphElements()
    {
        const string md = @"
# Title

**bold**, *italic*, `inline code`

- First item
- Second item

> Quote text

```text
Code
```

---

Plain paragraph.
";
        var doc = MarkdownToFlowDocument.Render(md);
        Assert.That(doc.Blocks.Count, Is.GreaterThan(0));
        foreach (Block block in doc.Blocks)
        {
            // Documents without tables: every block is Paragraph + BlockUIContainer (horizontal rules use Paragraph); not a single Table allowed
            Assert.That(block, Is.Not.TypeOf<Table>(), "FlowDocument.Table must not be produced again");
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
        sb.AppendLine($"| {string.Join(" | ", Enumerable.Range(0, cols).Select(c => $"Col{c + 1}"))} |");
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

        Assert.That(incDoc.Blocks.Count, Is.EqualTo(sync.Blocks.Count), "Total block count must match");
        Assert.That(incDoc.Blocks.Count, Is.EqualTo(1), "Exactly one table");

        var syncGrid = GetTableGrid(sync);
        var incGrid = GetTableGrid(incDoc);
        Assert.That(incGrid.RowDefinitions.Count, Is.EqualTo(syncGrid.RowDefinitions.Count), "Table row count matches (header + bodyRows)");
        Assert.That(incGrid.ColumnDefinitions.Count, Is.EqualTo(syncGrid.ColumnDefinitions.Count), "Table column count matches");

        for (var r = 0; r < syncGrid.RowDefinitions.Count; r++)
        {
            var syncRow = GetRowCells(syncGrid, r);
            var incRow = GetRowCells(incGrid, r);
            Assert.That(incRow.Count, Is.EqualTo(syncRow.Count), $"Row {r} cell count matches");
            for (var c = 0; c < syncRow.Count; c++)
            {
                Assert.That(GetCellTextBox(incRow[c]).Text, Is.EqualTo(GetCellTextBox(syncRow[c]).Text), $"({r},{c}) text");
                Assert.That(GetCellTextBox(incRow[c]).TextAlignment, Is.EqualTo(GetCellTextBox(syncRow[c]).TextAlignment), $"({r},{c}) alignment");
                Assert.That(GetCellTextBox(incRow[c]).FontWeight, Is.EqualTo(GetCellTextBox(syncRow[c]).FontWeight), $"({r},{c}) font weight");
            }
        }

        Assert.That(progress[^1], Is.EqualTo(1.0), "The final progress tick must be 100%");
        // header tick + at least 2 body batches + final 1.0 = >=3 ticks (batch size 25 measured 4) —
        // proving progress advances in segments rather than all at once; the tick count varies with the batch count and is not pinned, only guaranteeing "something in between".
        Assert.That(progress.Count, Is.GreaterThan(2), "A large table must report intermediate progress ticks (proving batched increments)");
        for (var n = 1; n < progress.Count; n++)
            Assert.That(progress[n], Is.GreaterThanOrEqualTo(progress[n - 1]), "Progress must increase monotonically");
    }

    [Test]
    [Apartment(ApartmentState.STA)]
    public async Task RenderIncremental_SmallDoc_FastPathSingleProgressAndSameOutput()
    {
        const string md = @"
# Title

A plain paragraph.

| Name | Qty |
|---|---|
| a | 1 |
";
        var sync = MarkdownToFlowDocument.Render(md);

        var incDoc = MarkdownToFlowDocument.CreateDocument();
        var progress = new List<double>();
        await MarkdownToFlowDocument.RenderIncrementalIntoAsync(incDoc, md, progress.Add, CancellationToken.None, NoOpGate);

        Assert.That(progress, Is.EqualTo(new[] { 1.0 }), "Small-document fast path: built synchronously in one pass, progress goes straight to 1.0 (no intermediate ticks, no flicker)");
        Assert.That(incDoc.Blocks.Count, Is.EqualTo(sync.Blocks.Count), "Total block count matches");
        Assert.That(GetTableGrid(incDoc).RowDefinitions.Count, Is.EqualTo(GetTableGrid(sync).RowDefinitions.Count), "Table row count matches");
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

        Assert.That(ex, Is.Not.Null, "Cancellation must throw OperationCanceledException (no blank render / crash)");
        Assert.That(incDoc.Blocks.Count, Is.GreaterThanOrEqualTo(1), "Partially attached content is retained, without violating the rule never to write to a document that has been switched away from");
    }

    [Test]
    public void ShouldRenderIncrementally_ThresholdSplitsSmallAndBig()
    {
        // small table within a few dozen grid lines: 5×4=20 grid lines → 20×5=100 units < 300 → synchronous build (near-instant)
        var small = BuildBigTableMd(4, 5);
        Assert.That(MarkdownToFlowDocument.ShouldRenderIncrementally(small), Is.False,
            "A small table of 20 grid lines must build synchronously and near-instantly");

        // big table: 80×8=640 grid lines → 648×5=3240 units >> 250 → incremental
        var big = BuildBigTableMd(80, 8);
        Assert.That(MarkdownToFlowDocument.ShouldRenderIncrementally(big), Is.True,
            "640 grid lines must go through the incremental path");
        Assert.That(MarkdownToFlowDocument.EstimateRenderUnits(big),
            Is.EqualTo(648 * MarkdownToFlowDocument.CellUnitCost), "Cost model: 648 cells × CellUnitCost");

        // large plain-text file (no table): single paragraph of 100 lines → 100 units < 250 → still synchronous (no progress bar for text files)
        var text = string.Join("\n", Enumerable.Range(0, 100).Select(_ => "A line of plain paragraph text."));
        Assert.That(MarkdownToFlowDocument.ShouldRenderIncrementally(text), Is.False,
            "100 lines of plain text build fast enough synchronously; the incremental path is unnecessary");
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
                "Column width must be fixed to Pixel — no longer Auto (Auto makes the whole table re-measure when a row is inserted)");
            Assert.That(def.Width.Value, Is.GreaterThanOrEqualTo(20), "Column width must have a lower bound so text is not all crammed together");
            Assert.That(double.IsFinite(def.Width.Value), Is.True, "Column width must not be Infinity/NaN");
        }
        // structure unchanged after fixing the widths
        var header = GetRowCells(grid, 0);
        Assert.That(GetCellTextBox(header[0]).Text, Is.EqualTo("Col1"));
        Assert.That(grid.RowDefinitions.Count, Is.EqualTo(31), "Header + 30 body rows");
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
        Assert.That(body.Count, Is.EqualTo(rows), "Number of detached body rows = number of body rows");
        Assert.That(grid.Children.Count, Is.EqualTo(cols), "Only the header row remains after detaching");

        foreach (var (g, _, cells) in body)
            foreach (var cell in cells)
                g.Children.Add(cell);

        var after = new List<(int R, int C, string T)>();
        for (var r = 0; r < grid.RowDefinitions.Count; r++)
            foreach (var cell in GetRowCells(grid, r))
                after.Add((Grid.GetRow(cell), Grid.GetColumn(cell), GetCellTextBox(cell).Text));

        Assert.That(after, Is.EqualTo(before), "After the split→re-attach round-trip every cell's row/column and text must be identical");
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
        Assert.That(body.Count, Is.EqualTo(rows), "Number of detached body rows = number of body rows");
        Assert.That(grid.Children.Count, Is.EqualTo(cols), "Only the header row remains after detaching");
        // batch slicing: each chunk holds at most 10 rows, and row numbers must match the data
        var rowNos = body.Select(b => b.Row).ToArray();
        Assert.That(rowNos, Is.EqualTo(Enumerable.Range(1, rows)), "Detach batch order = 1..31 (sorted)");

        foreach (var (g, _, cells) in body)
            foreach (var cell in cells)
                g.Children.Add(cell);

        var after = new List<(int R, int C, string T)>();
        for (var r = 0; r < grid.RowDefinitions.Count; r++)
            foreach (var cell in GetRowCells(grid, r))
                after.Add((Grid.GetRow(cell), Grid.GetColumn(cell), GetCellTextBox(cell).Text));

        Assert.That(after, Is.EqualTo(before), "After the async batched-detach round-trip every cell's row/column and text must be identical");
    }

    // ===== Helpers =====


    private static Grid GetTableGrid(FlowDocument doc)
    {
        var block = doc.Blocks.OfType<BlockUIContainer>().FirstOrDefault();
        Assert.That(block, Is.Not.Null, "The document must contain a BlockUIContainer");
        var current = block!.Child;
        // v1.4: per-table horizontal ScrollViewer (a control class, not a FlowDocument element) wraps the outer border
        // host Border (control class) in turn wraps the actual Grid
        if (current is ScrollViewer scroll)
            current = scroll.Content as FrameworkElement;
        if (current is Border host)
            current = host.Child;
        var grid = current as Grid;
        Assert.That(grid, Is.Not.Null, "The BlockUIContainer must host a WPF Grid");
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
            $"Row {row} cell count must equal the column count {grid.ColumnDefinitions.Count}");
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
            Assert.That(block, Is.Not.TypeOf<Table>(), "FlowDocument.Table must not appear anywhere in the Block tree");
            if (block is BlockUIContainer container)
            {
                Assert.That(container.Child, Is.Not.InstanceOf<Table>());
                Assert.That(container.Child, Is.Not.InstanceOf<FlowDocument>());
            }
        }
    }
}