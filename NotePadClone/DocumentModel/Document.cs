using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Threading;

using NotePadClone.Services;

using WpfEssentials.Base;

namespace NotePadClone.DocumentModel;
public class Document : ObservableObject, IDocument
{
    private string _content = string.Empty;
    private string _savedContent = string.Empty;

    public Document()
    {
        Metadata.TitleChanged += OnMetadataTitleChanged;
    }
    public Document(string? filePath, string content)
    {
        Metadata.TitleChanged += OnMetadataTitleChanged;
        Content = content;
        Metadata.FilePath = filePath;
        Metadata.Update(Content);
        _savedContent = content;
    }

    /// <summary>v1.2 mod addition: sync the Markdown flag when the document path or title changes.</summary>
    private void OnMetadataTitleChanged(object? sender, EventArgs e)
    {
        UpdateMarkdownState();
        OnPropertyChanged(nameof(DisplayName));
    }

    // ===== v1.2 mod addition: Markdown browse-mode state (per-document, not lost when switching tabs) =====

    private bool _isMarkdown;
    /// <summary>Whether this document is .md/.markdown — now only decides whether browse mode shows the rendered preview or is plain read-only (it no longer gates toggle availability).</summary>
    public bool IsMarkdown
    {
        get => _isMarkdown;
        private set
        {
            if (!SetField(ref _isMarkdown, value))
                return;
            OnPropertyChanged(nameof(IsMarkdown));
            OnPropertyChanged(nameof(IsPreviewMode));
            OnPropertyChanged(nameof(IsReadOnly));
        }
    }

    private bool _isBrowseMode;
    /// <summary>Whether this document is currently in browse mode — MD shows the rendered preview, non-MD is plain read-only. Switching tabs does not affect each document's own mode.</summary>
    public bool IsBrowseMode
    {
        get => _isBrowseMode;
        set
        {
            // Anti-reentrancy: ignore toggles while rendering (the sidebar toggle is also disabled meanwhile) — wait for the render to finish and the result appears on its own;
            // changing state mid-render would desync the progress bar and the document.
            if (IsRenderBusy)
                return;
            if (!SetField(ref _isBrowseMode, value))
                return;
            if (value)
                RefreshPreview();
            OnPropertyChanged(nameof(IsPreviewMode));
            OnPropertyChanged(nameof(IsReadOnly));
        }
    }

    /// <summary>Browse mode shows the "rendered preview" = browse mode and .md (FlowDocumentScrollViewer visible, editor hidden, line numbers collapsed).</summary>
    public bool IsPreviewMode => IsBrowseMode && IsMarkdown;

    private bool _isConflictLocked;
    /// <summary>External-change conflict lock — after an external disk change is detected, editing is locked until the user picks one of the three options in the primary warning.</summary>
    public bool IsConflictLocked
    {
        get => _isConflictLocked;
        set
        {
            if (!SetField(ref _isConflictLocked, value))
                return;
            OnPropertyChanged(nameof(IsReadOnly));
        }
    }

    /// <summary>Non-MD browse mode = plain read-only — the editor stays visible, only IsReadOnly is set (appearance matches edit mode exactly; the only difference is typing is blocked).
    /// The conflict lock and browse-mode read-only are OR-ed: either one makes it read-only; clearing the conflict lock does not wrongly disable browse-mode read-only (the expression keeps both OR-ed).</summary>
    public bool IsReadOnly => IsConflictLocked || (IsBrowseMode && !IsMarkdown);

    private FlowDocument? _previewDocument;
    /// <summary>Rendered Markdown result for browse mode (non-null only for .md documents).</summary>
    public FlowDocument? PreviewDocument
    {
        get => _previewDocument;
        private set => SetField(ref _previewDocument, value);
    }

    // ===== Incremental segmented rendering state =====

    private CancellationTokenSource? _renderCts;
    private int _renderGeneration;
    private bool _isRenderBusy;
    private double _renderProgress;

    /// <summary>Large-file segmented rendering is in progress. The sidebar browse toggle is bound to it and disabled meanwhile; the progress bar relies on it to show and hide.
    /// Must use SetField (raising PropertyChanged together with RenderProgress) — an auto-property does not notify
    /// bindings, so the progress bar would stay at its attach-time initial value and the toggle disable would not update (confirmed by testing).</summary>
    public bool IsRenderBusy
    {
        get => _isRenderBusy;
        private set => SetField(ref _isRenderBusy, value);
    }

    /// <summary>Render progress 0..1 (progress bar Value, Maximum=1). Reset to zero and the bar hidden after completion/abort.</summary>
    public double RenderProgress
    {
        get => _renderProgress;
        private set => SetField(ref _renderProgress, value);
    }

    /// <summary>
    /// Re-render the preview (used when the browse toggle is turned on or external content updates) — single entry point:
    /// small files still build synchronously in one pass (near-instant, behaviour identical to the old version); large files use segmented incremental rendering (UI stays responsive, progress visible).
    /// </summary>
    public void RefreshPreview()
    {
        if (!IsMarkdown)
        {
            CancelRendering();
            PreviewDocument = null;
            return;
        }

        var content = Content ?? string.Empty;

        // Cancel any in-flight render first (content/state changed, the old task is discarded) to avoid two batches of blocks clobbering each other.
        CancelRendering();

        if (!MarkdownToFlowDocument.ShouldRenderIncrementally(content))
        {
            PreviewDocument = MarkdownToFlowDocument.Render(content);
            return;
        }

        StartIncrementalRender(content);
    }

    /// <summary>Abort the in-flight render (used on tab switch / new file / content change / re-render).
    /// Safe: only cancels the task, leaving the already-attached document untouched; the task's own finally clears the busy flag.</summary>
    public void CancelRendering()
    {
        var cts = _renderCts;
        if (cts is null)
            return;
        _renderCts = null;
        cts.Cancel();
        cts.Dispose(); // The Task still holds the token (struct); Cancel takes effect immediately, Dispose does not affect it
    }

    /// <summary>Attach an empty document to the viewer (blocks inserted one by one give real progress), then fill it in segments via the Dispatcher.</summary>
    private void StartIncrementalRender(string content)
    {
        _renderGeneration++;
        var generation = _renderGeneration;
        var cts = new CancellationTokenSource();
        _renderCts = cts;

        IsRenderBusy = true;
        RenderProgress = 0;
        var canvas = MarkdownToFlowDocument.CreateDocument();
        // Give the canvas a consistent font during off-tree construction (matching the window TextElement) —
        // FixTableColumnWidths measures each column width while off-tree, and a mismatched font would measure too narrow;
        // normal inheritance after attach is unaffected (the explicit value equals the inherited one, so there is zero visual change).
        if (Application.Current?.MainWindow is { } mainWindow && canvas.FontFamily is null)
        {
            canvas.FontFamily = mainWindow.FontFamily;
            canvas.FontWeight = mainWindow.FontWeight;
        }
        // Do not attach to the viewer during construction — measured: "inserting each batch into an already-attached document" re-lays out the entire growing 1500-cell
        // table per batch (gates of 2-4.5s, UI still frozen); off-tree construction instead(gates of 2-11ms, UI fully responsive), attaching all at once when done
        // (a single layout ~2.6s, far cheaper than the build+display cost of the v1.4.3 synchronous path). Cancellation simply means "do not attach", which is safe.
        // Fire at Loaded priority — wait for the window-initialization frame to finish and the message pump to settle before starting the coroutine,
        // so it is not dragged into the just-finished nested dispatcher frame (measured: firing immediately during window creation stalls the coroutine at the first gate).
        Application.Current!.Dispatcher.InvokeAsync(
            () => _ = RunIncrementalRenderAsync(canvas, content, cts, generation),
            DispatcherPriority.Loaded);
    }

    private async Task RunIncrementalRenderAsync(FlowDocument canvas, string content, CancellationTokenSource cts, int generation)
    {
        var token = cts.Token;
        try
        {
            await MarkdownToFlowDocument.RenderIncrementalIntoAsync(
                canvas,
                content,
                p => RenderProgress = p,
                token);
            // Off-tree construction done → attach. Only attach if "this is still the latest round" (do not disturb a later render that has taken over);
            // never attach on cancellation / tab switch — the old preview or blank state stays as-is, with no half-built output.
            // Fix column widths first (pure FormattedText measurement, no WPF layout — no more per-cell ~6ms TextBox template cost)
            // and detach the table body rows (DetachTableBodyRowsAsync detaches in batches with gates between them — probes measured a single 1500-cell detach
            // freezing ~530ms, past the red line, while batching avoids it); attach only "header + other blocks" then push rows back in batches (10 rows per batch,
            // letting the UI breathe between batches, the progress bar staying full and visible) — a single 1500-cell layout (probes measured 2.5-10s of freeze) is eliminated entirely.
            if (generation == _renderGeneration && !token.IsCancellationRequested)
            {
                MarkdownToFlowDocument.FixTableColumnWidths(canvas);
                var bodyRows = await MarkdownToFlowDocument.DetachTableBodyRowsAsync(canvas, token);
                await Application.Current!.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
                PreviewDocument = canvas;
                // Refill the table body rows in batches — progress is already 1.0 and busy stays set = the progress bar remains full and visible until done
                // 10 rows per batch: the first batch also absorbs the "first render pass after attach", so testing shows ample margin (15 rows sit right on the 500ms line)
                const int RowsPerBatch = 10;
                for (var i = 0; i < bodyRows.Count; i += RowsPerBatch)
                {
                    if (token.IsCancellationRequested)
                        return; // Switched away: leave it alone — remaining rows are not refilled, the table is at worst "unfinished" and the taking-over render overwrites it
                    var end = Math.Min(i + RowsPerBatch, bodyRows.Count);
                    for (var k = i; k < end; k++)
                    {
                        foreach (var cell in bodyRows[k].Cells)
                            bodyRows[k].Grid.Children.Add(cell);
                    }
                    await Application.Current!.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
                }
            }
            // Wrong generation = an old render took over / was cancelled — this round does not attach, the taking-over round overwrites it
            if (token.IsCancellationRequested)
                return; // Switched away / aborted: leave it alone
        }
        catch (OperationCanceledException)
        {
            // Normal abort path — not treated as an exception
        }
        catch (Exception)
        {
            // Red line: any exception falls back to the existing synchronous path (better to freeze for 4s than to render nothing)
            if (!token.IsCancellationRequested)
                PreviewDocument = MarkdownToFlowDocument.Render(content);
        }
        finally
        {
            // Only clear the flag if "this is still the latest render round" — do not disturb a later render that has taken over
            if (generation == _renderGeneration)
            {
                _renderCts = null;
                IsRenderBusy = false;
                RenderProgress = 0;
            }
        }
    }

    private void UpdateMarkdownState()
    {
        var isMd = IsMarkdownPath(Metadata.FilePath);
        if (IsMarkdown == isMd)
            return;
        IsMarkdown = isMd;
        if (isMd)
            RefreshPreview();
        else
            PreviewDocument = null;
    }

    private static bool IsMarkdownPath(string? path)
    {
        if (string.IsNullOrEmpty(path))
            return false;
        var ext = Path.GetExtension(path);
        return string.Equals(ext, ".md", StringComparison.OrdinalIgnoreCase)
            || string.Equals(ext, ".markdown", StringComparison.OrdinalIgnoreCase);
    }

    /// <inheritdoc />
    public bool IsDirty => Content != _savedContent;

    /// <inheritdoc />
    public string DisplayName => Metadata.Title + (IsDirty ? " •" : string.Empty);

    /// <inheritdoc />
    public void MarkSaved()
    {
        _savedContent = Content;
        OnPropertyChanged(nameof(IsDirty));
        OnPropertyChanged(nameof(DisplayName));
    }
    public DocumentMetadata Metadata { get; } = new();

    public string Content
    {
        get => _content;
        set
        {
            if (!SetField(ref _content, value))
                return;

            Metadata.Update(Content);
            OnPropertyChanged(nameof(IsDirty));
            OnPropertyChanged(nameof(DisplayName));

            // In browse mode (or once a preview has ever been generated), keep the preview live-updating; never touch Content/dirty flags.
            if (IsMarkdown && _previewDocument is not null)
                RefreshPreview();
        }
    }
}
