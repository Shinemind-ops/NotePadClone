using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

using NotePadClone.DocumentModel;

namespace NotePadClone.Services;

/// <summary>
/// 文件內容衝突偵測——獨立於 v1.2.1 側欄檔案樹 watcher 嘅新機制（唔好共用、唔好改側欄嗰個）。
/// 監視已開啟且有路徑嘅文件喺磁碟上被外部程式改動（git / 其他編輯器 / sync 等）。
///
/// 雙保險：
/// ① 每文件 FileSystemWatcher 即時捕捉外來改動；
/// ② Poll()（窗口 Activated 時由 VM 調用）直接比對基線——watcher 事件丟失嘅兜底。
///
/// 自激防護（經典坑）：本 app 自己 Save/另存之後必須調用 OnSelfSaved()——即刻更新磁碟基線
/// ＋開 1 秒忽略窗口，自己嘅寫入唔會彈自己嘅衝突警告。
///
/// 觸摸（touch 只改時間戳、內容唔變）：雜湊相同 → 靜默更新基線，唔彈窗。
/// 冇外部改動：一切照舊，零打擾。
/// 警告開緊期間嘅重複事件：合併（同一文件唔會疊第二個警告窗）。
///
/// 世代防護：一次檢查由「排隊 → 背景比對 → 返 UI 線程決定彈唔彈」跨越大段時間，
/// 期間用戶可能已經解決咗衝突（OnResolved 追平基線）。嗰個背景結論係喺舊基線上算出嚟嘅「過期結論」，
/// 返到嚟嗰陣 WarningShowing 已經係 false，就會誤彈第二個警告（實測：另存對話框引起嘅 Activated Poll
/// 令每次解決之後都多彈一個）。所以基線每次都帶一個世代號，檢查喺比對前一刻記低，
/// 返嚟世代唔啱＝過期，靜默作廢（真衝突下次事件／Activated Poll 會再捉）。
///
/// 紅線：任何讀檔/比對/開 watcher 異常一律捕獲降級為「唔彈窗」，唔准炸主流程。
/// </summary>
public sealed class DocumentConflictMonitor
{
    /// <summary>自己 Save 之後忽略該文件事件嘅窗口——同「更新基線」組成雙重自激防護。</summary>
    private static readonly TimeSpan SelfSaveIgnoreWindow = TimeSpan.FromSeconds(1);

    /// <summary>「結論唔確定」（讀唔到檔）嘅重試延遲。</summary>
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(250);

    /// <summary>同一代價下最多重試幾次——防止檔長期讀唔到時無限重試。</summary>
    private const int MaxRetries = 4;

    private sealed class Entry
    {
        public IDocument Document = null!;
        public string FilePath = string.Empty;
        public long Length;
        public DateTime LastWriteUtc;
        public string? Hash;            // 基線：磁碟檔案內容嘅 SHA-256 hex
        public bool HasBaseline;        // 基線已成功捕獲（開檔時檔被鎖而失敗 → 延後補捕）
        public FileSystemWatcher? Watcher;
        public bool PendingCheck;       // 事件合併：每個文件同時只排一個檢查
        public bool WarningShowing;     // 一級警告已開緊（唔准疊第二個）
        public DateTime IgnoreUntilUtc; // 自激防護忽略窗口
        public int Generation;          // 基線世代——每次追平基線 ++
        public int RetryCount;          // 「結論唔確定」重試次數（有界）
        public bool RetryScheduled;     // 已排緊一次延遲重試（避免疊多個）
    }

    private readonly Dictionary<IDocument, Entry> _entries = new();
    private readonly Dispatcher _dispatcher;

    /// <summary>確認衝突（磁碟內容真係唔同）後喺 UI 線程觸發，一次只會有一個文件。</summary>
    public event Action<IDocument>? ConflictDetected;

    public DocumentConflictMonitor()
        => _dispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;

    /// <summary>一個有路徑嘅文件開始被監視（打開／另存之後）。記低磁碟基線＋掛 per-file watcher。</summary>
    public void Register(IDocument document)
    {
        if (document is null || _entries.ContainsKey(document))
            return;
        var path = document.Metadata.FilePath;
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
            return;

        var entry = new Entry { Document = document, FilePath = path };
        // 唔准靜默放棄——先登記，即使基線捕獲失敗（檔被鎖/IO 異常）都留喺監視表，
        // 之後 Activated Poll／OnSelfSaved 會補捕基線並偵測到呢次註冊。成功先開 watcher。
        _entries[document] = entry;
        if (TryCaptureBaseline(entry))
            StartWatcher(entry);
    }

    /// <summary>文件關閉／移出窗口——停止監視。</summary>
    public void Unregister(IDocument document)
    {
        if (document is null || !_entries.Remove(document, out var entry))
            return;
        StopWatcher(entry);
    }

    /// <summary>
    /// 本 app 自己 Save / 另存之後必須調用：追平磁碟基線（含路徑變更）、校準忽略窗口。
    /// 自己嘅寫入會觸發 watcher 事件；有咗呢個，唔會當外部衝突彈警告。
    /// </summary>
    public void OnSelfSaved(IDocument document)
    {
        if (document is null)
            return;
        if (!_entries.TryGetValue(document, out var entry))
        {
            Register(document); // 例如第一次另存：由「未命名」變成有路徑
            return;
        }

        var path = document.Metadata.FilePath;
        if (string.IsNullOrEmpty(path))
            return;

        var pathChanged = !string.Equals(entry.FilePath, path, StringComparison.OrdinalIgnoreCase);
        entry.FilePath = path;
        entry.IgnoreUntilUtc = DateTime.UtcNow + SelfSaveIgnoreWindow;
        // 自存＝追平基線嘅一種——即刻轉世代，令進行緊、揸住舊結論嘅檢查自行作廢。
        BumpGeneration(entry);
        if (pathChanged)
            StopWatcher(entry); // 舊路徑唔再係呢個文件嘅歸屬
        if (TryCaptureBaseline(entry))
        {
            entry.PendingCheck = false; // 唔好對今次自己寫入做檢查
            if (pathChanged)
                StartWatcher(entry);    // 新路徑開始監視
        }
    }

    /// <summary>
    /// 兜底檢查（窗口 Activated）：直接比對基線。略過忽略窗口——自激防護已經由「更新基線」保證，
    /// Poll 唔應該因為嗰 1 秒而錯過真外來改動。
    /// </summary>
    public void Poll(IDocument document)
    {
        if (document is null)
            return;
        if (!_entries.TryGetValue(document, out var entry))
        {
            // 開檔時登記靜默失敗咗嘅文件（孤魂）→ Activated 兜底補登記，並即場檢查。
            Register(document);
            if (!_entries.TryGetValue(document, out entry))
                return; // 仍然唔可以登記（無路徑/檔案唔存在）：冇嘢可以做，下次再試
        }
        TriggerCheck(entry, bypassIgnore: true);
    }

    /// <summary>衝突處理完（重新整理／儲存／另存新檔並重新整理 任一完成）之後：收返警告狀態、基線追平磁碟。</summary>
    public void OnResolved(IDocument document)
    {
        if (document is null || !_entries.TryGetValue(document, out var entry))
            return;
        entry.WarningShowing = false;
        entry.PendingCheck = false;
        // 衝突已處理完＝世界已變。世代即刻轉，令「警告期間／另存對話框期間」出發、
        // 住舊基線結論嘅檢查返嚟時自動作廢——唔准佢喺呢度之後再彈第二個警告。
        BumpGeneration(entry);
        var path = document.Metadata.FilePath;
        if (string.IsNullOrEmpty(path))
            return;
        entry.FilePath = path;
        TryCaptureBaseline(entry);
    }

    /// <summary>窗口關閉：停止所有 watcher、清空登記。</summary>
    public void DisposeAll()
    {
        foreach (var entry in _entries.Values)
            StopWatcher(entry);
        _entries.Clear();
    }

    // ===== 內部 =====

    /// <summary>事件合併入口（一律 UI 線程）。忽略窗口內嘅 watcher 事件直接丟棄；Poll 唔受影響。</summary>
    private void TriggerCheck(Entry entry, bool bypassIgnore = false)
    {
        if (!bypassIgnore && entry.IgnoreUntilUtc > DateTime.UtcNow)
            return;
        if (entry.PendingCheck)
            return;
        entry.PendingCheck = true;
        _ = CheckEntryAsync(entry); // fire-and-forget；內含異常防護，唔准拋出去
    }

    private async Task CheckEntryAsync(Entry entry)
    {
        try
        {
            // 今次比對用嘅基線世代（喺背景線程、比對前一刻讀——見下面）。
            var generation = 0;
            var inconclusive = false;
            bool conflict;
            try
            {
                conflict = await Task.Run(() =>
                {
                    // 基線未捕（開檔時檔被鎖而失敗）→ 檢查前補捕。補到先有得比對；
                    // 補唔到＝結論唔確定（唔係「冇變」），交返上層安排重試。
                    if (!entry.HasBaseline && !TryCaptureBaseline(entry))
                    {
                        inconclusive = true;
                        return false;
                    }
                    // 世代要喺「比對前一刻」讀，結論先至有正確嘅世代身份：
                    // 之後任何一次追平基線（＋世代）都會令呢個結論被判定為過期。
                    generation = Volatile.Read(ref entry.Generation);
                    // 讀唔到檔（外部程式仲揸住個檔／權限／正被替換）→ 結論唔確定。
                    if (!TryCompareWithDisk(entry, out var rr))
                    {
                        inconclusive = true;
                        return false;
                    }
                    return rr;
                });
            }
            catch
            {
                inconclusive = true;
                conflict = false; // 紅線：唔彈窗。但結論唔確定，唔可以當「冇衝突」咁靜默丟棄
            }

            if (inconclusive)
            {
                entry.PendingCheck = false;
                // 呢次結論唔確定（實測：外部寫入者仍揸住個檔 → IOException）。
                // 唔可以當「冇衝突」就算——同一次寫入嘅其餘 watcher 事件已經畀 PendingCheck 合併掉，
                // 冇人會再嚟問，偵測就咁靜默失效（＝「保護失效」症狀）。所以排一次有界延遲重試。
                ScheduleRetry(entry);
                return;
            }
            entry.RetryCount = 0; // 呢次有確定結論，重試額度歸零
            if (!conflict)
            {
                entry.PendingCheck = false; // 無衝突出口必須復位，否則後續真改動被永久吞掉
                return;
            }
            // 過期結論出口——比對之後、呢度之前，基線畀人追平過（OnResolved／OnSelfSaved／補捕）
            // ＝呢個 conflict 係喺舊基線上算出嚟嘅。靜默作廢，唔准彈窗，只復位 PendingCheck
            // （真衝突仍然喺磁碟度，下一個 watcher 事件／Activated Poll 會再捉到）。
            if (Volatile.Read(ref entry.Generation) != generation)
            {
                entry.PendingCheck = false;
                return;
            }
            if (entry.WarningShowing)
            {
                entry.PendingCheck = false; // 合併出口：唔疊第二個窗，但以後事件仍可重新入檢
                return;
            }
            if (!_entries.ContainsKey(entry.Document))
            {
                entry.PendingCheck = false; // 文件已登出：entry 快將失效，復位以防殘留
                return;
            }
            entry.WarningShowing = true;
            entry.PendingCheck = false;
            ConflictDetected?.Invoke(entry.Document); // await 續上返 UI 線程
        }
        catch
        {
            entry.PendingCheck = false; // 紅線：唔准炸主流程
        }
    }

    /// <summary>
    /// 基線比對（背景線程跑，純檔案 IO）：
    /// ① LastWrite+Length 齊同 → 冇變；
    /// ② 有變 → 計磁碟全檔雜湊；同基線相同＝touch 只改時間戳 → 靜默更新基線（唔彈窗）；
    /// ③ 雜湊唔同 → 真衝突。
    /// 回傳 false＝「結論唔確定」（讀唔到檔），同 conflict=false（確定冇變）係兩件事——呼叫方要重試。
    /// </summary>
    private static bool TryCompareWithDisk(Entry entry, out bool conflict)
    {
        conflict = false;
        var path = entry.FilePath;
        if (!File.Exists(path))
            return true; // 檔案被刪走：確定冇嘢好彈（基線保留，路徑複現時自然再偵測到）

        try
        {
            var fi = new FileInfo(path);
            fi.Refresh();
            if (fi.LastWriteTimeUtc == entry.LastWriteUtc && fi.Length == entry.Length)
                return true; // 快速路徑：確定冇變

            var hash = ComputeFileHash(path);
            if (string.Equals(hash, entry.Hash, StringComparison.Ordinal))
            {
                entry.Length = fi.Length;
                entry.LastWriteUtc = fi.LastWriteTimeUtc;
                return true; // touch（只改時間戳，內容一樣）：靜默追平基線
            }
            conflict = true;
            return true;
        }
        catch
        {
            return false; // 讀唔到（外部寫入者揸住個檔／權限）：唔確定，交返上層重試
        }
    }

    /// <summary>
    /// 一定要用 FileShare.ReadWrite | FileShare.Delete 開檔讀——
    /// 預設 File.ReadAllBytes 要求 FileShare.Read（即係拒收其他寫入者），
    /// 外部程式寫緊檔嗰一刻就會 IOException，令真衝突被當成「冇變」而靜默漏報。
    /// </summary>
    private static string? ComputeFileHash(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                                      FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(fs));
    }

    /// <summary>記低基線（LastWrite + Length + 內容雜湊）。失敗（檔被鎖、權限、檔案消失等）→ false。</summary>
    private static bool TryCaptureBaseline(Entry entry)
    {
        entry.HasBaseline = false;
        try
        {
            if (!File.Exists(entry.FilePath))
                return false;
            var fi = new FileInfo(entry.FilePath);
            fi.Refresh();
            entry.Length = fi.Length;
            entry.LastWriteUtc = fi.LastWriteTimeUtc;
            entry.Hash = ComputeFileHash(entry.FilePath);
            entry.HasBaseline = entry.Hash is not null;
            if (entry.HasBaseline)
                BumpGeneration(entry); // 基線追平＝世代 ++（進行緊嘅檢查據此作廢過期結論）
            return entry.HasBaseline;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 結論唔確定（讀唔到檔）時排一次短延遲重試。有界（RetryCount）——檔長期讀唔到就放手，
    /// 交返 watcher 事件／Activated Poll 兜底，唔會無限重試。
    /// </summary>
    private void ScheduleRetry(Entry entry)
    {
        if (entry.RetryScheduled || entry.RetryCount >= MaxRetries)
            return;
        entry.RetryCount++;
        entry.RetryScheduled = true;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(RetryDelay).ConfigureAwait(false);
                _ = _dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
                {
                    entry.RetryScheduled = false;
                    if (!_entries.ContainsKey(entry.Document))
                        return;
                    TriggerCheck(entry, bypassIgnore: true); // 重試唔受自激忽略窗口影響（同 Poll 一致）
                }));
            }
            catch { /* 紅線：背景線程唔准拋——Dispatcher 已關就當作罷 */ }
        });
    }

    /// <summary>基線世代 ++。檢查出發時記低世代，返嚟唔啱＝結論已過期，靜默作廢。</summary>
    private static void BumpGeneration(Entry entry) => Interlocked.Increment(ref entry.Generation);

    private void StartWatcher(Entry entry)
    {
        try
        {
            var dir = Path.GetDirectoryName(entry.FilePath);
            var fileName = Path.GetFileName(entry.FilePath);
            if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(fileName) || !Directory.Exists(dir))
                return;
            var watcher = new FileSystemWatcher(dir, fileName)
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName | NotifyFilters.CreationTime,
                InternalBufferSize = 64 * 1024,
            };
            watcher.Changed += OnDiskEvent;
            watcher.Created += OnDiskEvent; // 外部「替換檔案」= 刪除＋重建
            watcher.Deleted += OnDiskEvent;
            watcher.Renamed += OnDiskEvent;
            watcher.EnableRaisingEvents = true;
            entry.Watcher = watcher;
        }
        catch
        {
            // 開 watcher 失敗（權限/網絡盤等）→ Activated 兜底檢查仍然有效，靜默降級。
        }
    }

    private static void StopWatcher(Entry entry)
    {
        if (entry.Watcher is null)
            return;
        try { entry.Watcher.EnableRaisingEvents = false; }
        catch { /* 唔理 */ }
        entry.Watcher.Dispose();
        entry.Watcher = null;
    }

    /// <summary>watcher 線程 → 甩返入 UI 線程嘅 TriggerCheck（事件合併喺嗰度做）。</summary>
    private void OnDiskEvent(object sender, FileSystemEventArgs e)
    {
        foreach (var kvp in _entries)
        {
            if (ReferenceEquals(kvp.Value.Watcher, sender))
            {
                _dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => TriggerCheck(kvp.Value)));
                return;
            }
        }
    }
}