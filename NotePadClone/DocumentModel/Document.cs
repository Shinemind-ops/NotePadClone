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

    /// <summary>Tab identity (drives the draft file name for unnamed documents; the path is used when one exists). Fixed for the life of the tab.</summary>
    public Guid TabId { get; } = Guid.NewGuid();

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
                SafeRefreshPreview(); // Turning browse mode on is an explicit request to see the preview now — render immediately, bypassing the debounce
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

    // ===== Preview-render debounce =====

    /// <summary>How long typing must pause before a render runs. 400ms balances "rendering never interrupts typing" against "stop typing and see the result at once".</summary>
    internal const int PreviewDebounceMs = 400;

    private DispatcherTimer? _previewDebounceTimer;

    /// <summary>Test seam — null (default) uses the real DispatcherTimer debounce; non-null injects a fake scheduler in unit tests (no message pump needed).</summary>
    internal Action<TimeSpan, Action>? DebounceScheduler { get; set; }

    /// <summary>Render-pipeline seam — null (default) uses the real segmented incremental pipeline;
    /// non-null injects a fake pipeline in unit tests (to simulate a render failure and verify the window survives and the preview is degraded to empty).</summary>
    internal Func<FlowDocument, string, Action<double>, CancellationToken, Task>? RenderPipelineOverride { get; set; }

    /// <summary>
    /// Only browse mode, or a preview that has already been generated once, needs a live preview.
    /// A document in plain edit mode that never rendered a preview (an unnamed new file, a freshly opened .md never displayed)
    /// does not render on typing at all — switching to browse mode draws once through the IsBrowseMode setter.
    /// </summary>
    private bool NeedsLivePreview => IsMarkdown && (IsBrowseMode || _previewDocument is not null);

    /// <summary>
    /// While typing, only mark dirty; render once after typing pauses for <see cref="PreviewDebounceMs"/>.
    /// New input during a render cancels that round immediately (the content is stale, not worth burning CPU to finish),
    /// and the debounce timer coalesces the next round — no queue build-up, no cancel+restart on every keystroke.
    /// </summary>
    private void SchedulePreviewRefresh()
    {
        // A render already under way met new input = its content is stale — stop it now, do not burn CPU to finish it.
        // This must happen before the NeedsLivePreview early return: even if this document currently "needs no live preview",
        // it should not keep a render running on old content (what it would post on completion is a stale preview).
        if (IsRenderBusy)
            CancelRendering();

        // The NeedsLivePreview check itself must not throw (IsMarkdown/IsBrowseMode are plain field reads, safe).
        if (!NeedsLivePreview)
            return;

        void Fire()
        {
            _previewDebounceTimer?.Stop();
            SafeRefreshPreview();
        }

        try
        {
            if (DebounceScheduler is not null)
            {
                DebounceScheduler(TimeSpan.FromMilliseconds(PreviewDebounceMs), Fire);
                return;
            }

            if (_previewDebounceTimer is null)
            {
                _previewDebounceTimer = new DispatcherTimer(
                    TimeSpan.FromMilliseconds(PreviewDebounceMs),
                    DispatcherPriority.Background,
                    (_, _) => Fire(),
                    Dispatcher.CurrentDispatcher);
            }
            // Resetting the countdown on every keystroke is a true debounce: continuous typing never fires it, and it renders once 400ms after typing stops.
            _previewDebounceTimer.Stop();
            _previewDebounceTimer.Start();
        }
        catch
        {
            // Scheduling failed (extreme case: no dispatcher): the editor still accepts typing and the preview is deferred until browse mode is entered.
        }
    }

    /// <summary>Cancel a debounce that has not fired yet (tab switch / immediate re-render / browse-toggle flip must not keep waiting).</summary>
    private void CancelPendingPreviewRefresh()
    {
        try
        {
            _previewDebounceTimer?.Stop();
        }
        catch
        {
            // Ignored — a failed stop affects no data.
        }
    }

    /// <summary>No exception on the render path may kill the window — log it, clear the preview, keep the editor alive.</summary>
    private void SafeRefreshPreview()
    {
        try
        {
            RefreshPreview();
        }
        catch (Exception ex)
        {
            HandleRenderFailure(ex);
        }
    }

    /// <summary>
    /// Render-class failure degradation — clear the preview (no half-built output), write errors.log, show a non-fatal notice.
    /// Red line: never fall back to a synchronous full render here — that is exactly what made typing freeze for seconds.
    /// </summary>
    internal void HandleRenderFailure(Exception exception)
    {
        PreviewDocument = null;
        ErrorLog.Report(exception);
    }

    /// <summary>
    /// Re-render the preview (used when the browse toggle is turned on or external content updates) — single entry point.
    /// The synchronous small-file path is gone: every content size goes through the asynchronous batched pipeline,
    /// so the UI thread is never held by a full render.
    /// </summary>
    public void RefreshPreview()
    {
        CancelPendingPreviewRefresh();

        if (!IsMarkdown)
        {
            CancelRendering();
            PreviewDocument = null;
            return;
        }

        var content = Content ?? string.Empty;

        // Cancel any in-flight render first (content/state changed, the old task is discarded) to avoid two batches of blocks clobbering each other.
        CancelRendering();

        StartIncrementalRender(content);
    }

    /// <summary>Abort the in-flight render (used on tab switch / new file / content change / re-render).
    /// Also stops a debounce that has not fired yet (a tab that was switched away from must not suddenly render).
    /// Safe: only cancels the task, leaving the already-attached document untouched; the task's own finally clears the busy flag.</summary>
    public void CancelRendering()
    {
        CancelPendingPreviewRefresh();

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
        // table per batch (gates of 2-4.5s, UI still frozen); off-tree construction instead (gates of 2-11ms, UI fully responsive), attaching all at once when done
        // (a single layout ~2.6s, far cheaper than the build+display cost of the v1.4.3 synchronous path). Cancellation simply means "do not attach", which is safe.
        // Fire at Loaded priority — wait for the window-initialization frame to finish and the message pump to settle before starting the coroutine,
        // so it is not dragged into the just-finished nested dispatcher frame (measured: firing immediately during window creation stalls the coroutine at the first gate).
        // Without an Application (unit-test environment) this must not NRE (it used to be Application.Current!) — just run the pipeline directly.
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            _ = RunIncrementalRenderAsync(canvas, content, cts, generation);
            return;
        }

        dispatcher.InvokeAsync(
            () => _ = RunIncrementalRenderAsync(canvas, content, cts, generation),
            DispatcherPriority.Loaded);
    }

    /// <summary>Let the UI breathe for one message-loop cycle. Without an Application (unit tests) this completes directly,
    /// since the original Application.Current!.Dispatcher would NRE.</summary>
    private static async Task YieldToUiAsync()
    {
        if (Application.Current is { } app)
            await app.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
    }

    private async Task RunIncrementalRenderAsync(FlowDocument canvas, string content, CancellationTokenSource cts, int generation)
    {
        var token = cts.Token;
        try
        {
            // The pipeline is injectable (unit tests simulate a render failure); the default is the real segmented incremental pipeline.
            var render = RenderPipelineOverride
                ?? ((canvasToFill, markdown, progress, cancellation) =>
                        MarkdownToFlowDocument.RenderIncrementalIntoAsync(canvasToFill, markdown, progress, cancellation));
            await render(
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
                await YieldToUiAsync();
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
                    await YieldToUiAsync();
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
        catch (Exception ex)
        {
            // Render failure degradation — clear the preview, keep the editor alive, write errors.log, show a non-fatal notice.
            // The old version re-rendered synchronously here ("better to freeze for 4s than to render nothing") — removed:
            // that path is itself the source of the UI freeze, and the exception would be rethrown anyway (so there was no real recovery). The window must stay alive.
            if (!token.IsCancellationRequested)
                HandleRenderFailure(ex);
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
            SafeRefreshPreview();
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

            // This used to re-parse and re-render the whole Markdown preview synchronously on every keystroke (O(n^2) overall,
            // slower per key the longer the file = the "freezes for seconds at a time" the owner measured). Now it only marks dirty,
            // rendering once 400ms after typing stops (debounce); every render is asynchronous and batched.
            // NeedsLivePreview: an edited document whose preview was never drawn does not render on typing at all.
            SchedulePreviewRefresh();
        }
    }
}
