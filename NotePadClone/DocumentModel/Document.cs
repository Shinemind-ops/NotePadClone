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

    /// <summary>分頁身分（未命名文檔嘅草稿檔名靠佢；有路徑就用路徑）。分頁一生不變。</summary>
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
    /// <summary>Whether this document is .md/.markdown — 之後只管「瀏覽態走渲染預覽定係同外觀只讀」（唔再限制開關可用性）。</summary>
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
    /// <summary>Whether this document is currently in browse mode — MD 顯示渲染預覽、非 MD 同外觀只讀。切 tab 唔會影響各文件自己嘅模式。</summary>
    public bool IsBrowseMode
    {
        get => _isBrowseMode;
        set
        {
            // 防重入：渲染進行緊就忽略撥動（右側欄開關同一時間亦已禁用）——等渲染完成，
            // 結果自然現身；中途改狀態會令進度條同文檔錯位。
            if (IsRenderBusy)
                return;
            if (!SetField(ref _isBrowseMode, value))
                return;
            if (value)
                SafeRefreshPreview(); // 撥上瀏覽開關＝用戶明確要求即時睇預覽，立即渲染（唔等防抖）
            OnPropertyChanged(nameof(IsPreviewMode));
            OnPropertyChanged(nameof(IsReadOnly));
        }
    }

    /// <summary>瀏覽態編輯區顯示「渲染預覽」＝瀏覽模式兼 .md（FlowDocumentScrollViewer 顯示、編輯區隱藏、行號收起）。</summary>
    public bool IsPreviewMode => IsBrowseMode && IsMarkdown;

    private bool _isConflictLocked;
    /// <summary>外部改動衝突鎖——偵測到磁碟被外部程式改動後鎖編輯，直到用戶喺一級警告三選一處理完。</summary>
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

    /// <summary>非 MD 瀏覽態＝同外觀只讀——編輯器照常顯示、只係 IsReadOnly（外觀與編輯態完全一致，唯一差異係唔畀打字）。
    /// 衝突鎖同瀏覽態只讀「任一成立即唯讀」；解衝突鎖唔會誤解禁瀏覽態（算式保持兩者 OR）。</summary>
    public bool IsReadOnly => IsConflictLocked || (IsBrowseMode && !IsMarkdown);

    private FlowDocument? _previewDocument;
    /// <summary>Rendered Markdown result for browse mode (non-null only for .md documents).</summary>
    public FlowDocument? PreviewDocument
    {
        get => _previewDocument;
        private set => SetField(ref _previewDocument, value);
    }

    // ===== 分段增量渲染狀態 =====

    private CancellationTokenSource? _renderCts;
    private int _renderGeneration;
    private bool _isRenderBusy;
    private double _renderProgress;

    /// <summary>大檔分段渲染進行緊。右側欄瀏覽開關綁住佢暫停可用；進度條都靠佢顯示同收起。
    /// 必須用 SetField（連同 RenderProgress 一齊響 PropertyChanged）——auto-property 唔通知
    /// 綁定，進度條會停留喺 attach 初值、開關禁制唔會郁（實測就係咁）。</summary>
    public bool IsRenderBusy
    {
        get => _isRenderBusy;
        private set => SetField(ref _isRenderBusy, value);
    }

    /// <summary>渲染進度 0..1（進度條 Value，Maximum=1）。完成／中止後歸零、進度條收埋。</summary>
    public double RenderProgress
    {
        get => _renderProgress;
        private set => SetField(ref _renderProgress, value);
    }

    // ===== 預覽渲染防抖 =====

    /// <summary>打字停筆幾耐先渲染一次。400ms＝「打字期間唔會被渲染打斷」同「停手即刻見到」嘅取捨。</summary>
    internal const int PreviewDebounceMs = 400;

    private DispatcherTimer? _previewDebounceTimer;

    /// <summary>測試接縫——null（預設）＝真 DispatcherTimer 防抖；有值＝單測注入假排程器（唔需要 message pump）。</summary>
    internal Action<TimeSpan, Action>? DebounceScheduler { get; set; }

    /// <summary>渲染管道接縫——null（預設）＝真分段增量管道；
    /// 有值＝單測注入假管道（用嚟模擬渲染異常，驗證窗口唔死、預覽降級清空）。</summary>
    internal Func<FlowDocument, string, Action<double>, CancellationToken, Task>? RenderPipelineOverride { get; set; }

    /// <summary>
    /// 只有「瀏覽態」或者「預覽曾經生成過」先有即時預覽需要。
    /// 純編輯態、從未生成過預覽嘅文檔（例如未命名新檔、剛開嘅 .md 未畫過），
    /// 打字完全唔會觸發渲染——切去瀏覽態時 IsBrowseMode 嘅 setter 自己會畫一次。
    /// </summary>
    private bool NeedsLivePreview => IsMarkdown && (IsBrowseMode || _previewDocument is not null);

    /// <summary>
    /// 打字期間只標記 dirty，停筆 <see cref="PreviewDebounceMs"/> 之後先渲染一次。
    /// 渲染進行中又有新輸入 → 即刻取消當前嗰輪（內容已經過時，唔值得燒 CPU 完成佢），
    /// 再由防抖計時器合併排下一輪——唔會累積排隊、唔會每鍵 cancel+重啟。
    /// </summary>
    private void SchedulePreviewRefresh()
    {
        // 已經開咗嘅渲染，遇到新輸入＝內容已過時——即刻收，唔准燒 CPU 完成佢。
        // 呢一步一定要喺 NeedsLivePreview 早退之前做：就算呢個文檔而家「唔需要即時預覽」，
        // 都唔應該留住一輪用舊內容嘅渲染（佢完成之後貼出嚟嘅係過時預覽）。
        if (IsRenderBusy)
            CancelRendering();

        // NeedsLivePreview 判斷本身唔准炸（IsMarkdown/IsBrowseMode 都係純欄位讀取，安全）。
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
            // 每鍵重設倒數＝真防抖：連續打字嘅話永遠唔會 fire，停手 400ms 先渲染一次。
            _previewDebounceTimer.Stop();
            _previewDebounceTimer.Start();
        }
        catch
        {
            // 排程唔到（極端情況：冇 dispatcher）：編輯區照樣打字，預覽延到切瀏覽態先畫。
        }
    }

    /// <summary>取消未 fire 嘅防抖（切 tab／即時重渲染／撥瀏覽開關時唔好再等）。</summary>
    private void CancelPendingPreviewRefresh()
    {
        try
        {
            _previewDebounceTimer?.Stop();
        }
        catch
        {
            // 唔理——stop 失敗唔影響任何資料。
        }
    }

    /// <summary>渲染路徑任何異常都唔准殺窗口——記錄、清預覽、保編輯區。</summary>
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
    /// 渲染類異常降級——清空預覽（唔留半成品）、寫 errors.log、非致命提示。
    /// 紅線：絕對唔准喺呢度行同步全量渲染做補救——嗰樣正正係「打字卡幾秒」嘅來源。
    /// </summary>
    internal void HandleRenderFailure(Exception exception)
    {
        PreviewDocument = null;
        ErrorLog.Report(exception);
    }

    /// <summary>
    /// 重新渲染預覽（瀏覽開關撥上、外部內容更新時用）——統一入口。
    /// 剁走同步小檔路徑——任何內容規模都一律行非同步分批管道（增量機制），
    /// UI 線程永遠唔會被全量渲染按住。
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

        // 有進行緊嘅渲染就收咗先（內容/狀態已變，舊任務棄置），避免兩批區塊互相踩。
        CancelRendering();

        StartIncrementalRender(content);
    }

    /// <summary>中止進行緊嘅渲染（切 tab／開新檔／內容改動／重新渲染時用）。
    /// 連未 fire 嘅防抖一齊收（切走嘅 tab 唔准再突然渲染）。
    /// 安全：只取消任務，唔郁已掛出嚟嘅文檔；個任務嘅 finally 自己收返 busy 旗。</summary>
    public void CancelRendering()
    {
        CancelPendingPreviewRefresh();

        var cts = _renderCts;
        if (cts is null)
            return;
        _renderCts = null;
        cts.Cancel();
        cts.Dispose(); // 條 Task 仍揸住個 token（struct）；Cancel 已即時生效，Dispose 唔影響佢
    }

    /// <summary>起個空文檔掛畀 viewer（區塊續個插入＝真進度個樣），再用 Dispatcher 分段填。</summary>
    private void StartIncrementalRender(string content)
    {
        _renderGeneration++;
        var generation = _renderGeneration;
        var cts = new CancellationTokenSource();
        _renderCts = cts;

        IsRenderBusy = true;
        RenderProgress = 0;
        var canvas = MarkdownToFlowDocument.CreateDocument();
        // 離樹構建期間就畀 canvas 一致嘅字型（同窗口 TextElement 一致）——
        // FixTableColumnWidths 要喺「離樹」狀態量度每欄闊度，字型唔一致會量錯窄咗；
        // 附接後正常繼承唔受影響（明確設定同繼承所得值一樣，視覺零變化）。
        if (Application.Current?.MainWindow is { } mainWindow && canvas.FontFamily is null)
        {
            canvas.FontFamily = mainWindow.FontFamily;
            canvas.FontWeight = mainWindow.FontWeight;
        }
        // 唔同構築期間掛畀 viewer——實測「每批插入已附接文檔」會令每批觸發成張持續增長嘅 1500 格
        // 表重新 layout（閘道 2-4.5s，UI 照凍）；改為離樹構築（閘道 2-11ms，UI 全呼吸），完成先一次過 attach
        // （一次過 layout ~2.6s，遠細過 v1.4.3 同步路徑嘅建構+顯示成本）。取消即係「唔 attach」，安全。
        // 喺 Loaded 優先級先開火——等開窗初始化 frame 完結、message pump 穩定先起 coroutine，
        // 唔好捲入啱啱完結嘅內嵌 dispatcher frame（實測：開窗期間立即開火，條 coroutine 停死喺第一個閘道）。
        // 冇 Application（單測環境）就唔可以 NRE（原本係 Application.Current!）——直接行管道。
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

    /// <summary>畀 UI 呼吸一個 message loop cycle。冇 Application（單測）＝直接完成，
    /// 原本嘅 Application.Current!.Dispatcher 會 NRE。</summary>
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
            // 管道可注入（單測模擬渲染異常）；預設＝真分段增量管道。
            var render = RenderPipelineOverride
                ?? ((canvasToFill, markdown, progress, cancellation) =>
                        MarkdownToFlowDocument.RenderIncrementalIntoAsync(canvasToFill, markdown, progress, cancellation));
            await render(
                canvas,
                content,
                p => RenderProgress = p,
                token);
            // 離樹構築完成→attach。只有「我仲係最新一輪」先准貼（後到嘅 render 已接管就唔好打擾）；
            // 取消／切走路永遠唔 attach——舊 preview 或者空窗維持原狀，零半成品。
            // 欄寬先行固定（FormattedText 純量度，無 WPF layout——唔再踩每格 ~6ms 嘅 TextBox 模板成本）
            // ＋表體行拆落嚟（DetachTableBodyRowsAsync 內部分批拆、批間閘道——探針實測一次過拆 1500 格
            // 凍 ~530ms 超紅線，拆埋落批就冇事），attach 只掛「表頭+其他區塊」然後分批塞返行（每批 10 行，
            // 每批之間畀 UI 呼吸，進度條一路滿格可見）——一次過 1500 格 layout（探針實測凍 2.5-10s）完全消散。
            if (generation == _renderGeneration && !token.IsCancellationRequested)
            {
                MarkdownToFlowDocument.FixTableColumnWidths(canvas);
                var bodyRows = await MarkdownToFlowDocument.DetachTableBodyRowsAsync(canvas, token);
                await YieldToUiAsync();
                PreviewDocument = canvas;
                // 分批回填表體行——progress 已滿 1.0，busy 唔收起＝進度條滿格可見直至完成
                // 每批 10 行：首批仲要食埋「attach 後第一次 render pass」，實測畀足安全邊（15 行貼住 500ms 線）
                const int RowsPerBatch = 10;
                for (var i = 0; i < bodyRows.Count; i += RowsPerBatch)
                {
                    if (token.IsCancellationRequested)
                        return; // 已切走：唔再掂佢——剩返嘅行唔補，個表頂多係「未添完」，由接手 render 蓋過
                    var end = Math.Min(i + RowsPerBatch, bodyRows.Count);
                    for (var k = i; k < end; k++)
                    {
                        foreach (var cell in bodyRows[k].Cells)
                            bodyRows[k].Grid.Children.Add(cell);
                    }
                    await YieldToUiAsync();
                }
            }
            // generation 唔啱＝舊 render 已接管／已取消——呢輪唔 attach，由接手嗰輪蓋過
            if (token.IsCancellationRequested)
                return; // 已切走／中止：唔再掂佢
        }
        catch (OperationCanceledException)
        {
            // 正常中止路——唔當異常
        }
        catch (Exception ex)
        {
            // 渲染異常降級——清預覽、保編輯區、寫 errors.log、非致命提示。
            // 舊版喺呢度同步重渲染「宁可凍 4 秒，不可白畫」——已廢除：
            // 嗰條路本身就係 UI 凍結來源，而且異常照樣會再拋（等於冇補救）。窗口一定要繼續活。
            if (!token.IsCancellationRequested)
                HandleRenderFailure(ex);
        }
        finally
        {
            // 得返「自己先係最新一輪渲染」至准收旗——俾後到嘅 render 接管就唔好打擾佢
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

            // 呢度以前係「每敲一個鍵就同步全量重解析重渲染整個 Markdown 預覽」（O(n²) 總量，
            // 文件愈長每鍵愈慢＝用戶實測嘅「動不動卡幾秒」）。而家只標記 dirty，
            // 停筆 400ms 先渲染一次（防抖）；渲染一律非同步分批。
            // NeedsLivePreview：未畫過預覽嘅編輯中文檔完全唔會為咗打字而渲染。
            SchedulePreviewRefresh();
        }
    }
}
