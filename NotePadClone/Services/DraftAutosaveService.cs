using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NotePadClone.DocumentModel;

namespace NotePadClone.Services;

/// <summary>
/// 草稿自動拯救嘅協調器。
///
/// 職責：
/// ・每秒節流：把「有髒內容而且內容同上次寫入唔同」嘅文檔寫成 draft（寫盤一律喺 UI 線程外）；
/// ・保存成功／用戶丟棄 → 刪走對應 draft；
/// ・啟動掃描 → 交返可恢復清單（同磁碟一致嘅殘留當過期，直接清走）；
/// ・寫盤失敗靜默重試；重試都唔得就靜默放棄，下一個 tick 自然再試——打字永遠唔受阻。
///
/// 呢個類別完全冇 WPF 依賴（唔掂 Dispatcher）＝可以喺單測直接跑，亦可以喺進程將亡時由任何線程呼叫。
/// </summary>
public sealed class DraftAutosaveService
{
    /// <summary>節流間隔＝1 秒（規格硬性要求）。</summary>
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);

    private const int WriteAttempts = 3;

    /// <summary>進程內所有活躍服務——致命異常／退出前「強制寫一次所有髒文檔 draft」用。</summary>
    private static readonly List<WeakReference<DraftAutosaveService>> Live = new();

    private readonly DraftStore _store;
    private readonly Func<IEnumerable<IDocument>> _documents;
    private readonly object _gate = new();

    /// <summary>每個文檔上次成功寫落盤嘅內容（跳過冇改動嘅文檔＝真節流）。</summary>
    private readonly Dictionary<IDocument, string> _lastWritten = new(ReferenceEqualityComparer.Instance);

    /// <summary>每個文檔上次用嘅 key——未命名文檔另存之後要知舊 key 喺邊，先刪得走嗰筆孤兒草稿。</summary>
    private readonly Dictionary<IDocument, string> _lastKey = new(ReferenceEqualityComparer.Instance);

    public DraftAutosaveService(DraftStore store, Func<IEnumerable<IDocument>> documents)
    {
        _store = store;
        _documents = documents;
        lock (Live)
            Live.Add(new WeakReference<DraftAutosaveService>(this));
    }

    public DraftStore Store => _store;

    /// <summary>測試接縫——每次真正寫盤前回報寫入線程 ID（驗證「寫盤一律喺 UI 線程外」）。</summary>
    internal Action<int>? WriteThreadObserver { get; set; }

    /// <summary>呢個文檔而家有冇「未落盤」嘅草稿（內容有改動而且未寫過）。</summary>
    public bool HasPendingDraft(IDocument document)
    {
        if (!document.IsDirty)
            return false;
        lock (_gate)
            return !_lastWritten.TryGetValue(document, out var last)
                   || !string.Equals(last, document.Content, StringComparison.Ordinal);
    }

    /// <summary>窗口入面仲有冇任何髒文檔（決定節流計時器開唔開）。</summary>
    public bool AnyDirty(IEnumerable<IDocument>? documents = null)
        => (documents ?? _documents()).Any(d => d.IsDirty);

    /// <summary>
    /// 寫所有髒文檔嘅草稿。快照（Content 字串）喺呼叫線程（＝UI 線程）拎，
    /// 真正寫盤喺 Task.Run 度做——UI 線程永遠唔會等 IO。
    /// </summary>
    public async Task FlushAsync(IEnumerable<IDocument>? documents = null)
    {
        var targets = Collect(documents);
        if (targets.Count == 0)
            return;

        // ConfigureAwait(false)：唔好綁返 UI 線程（呢個方法會被 fire-and-forget 呼叫）。
        await Task.Run(() => WriteTargets(targets)).ConfigureAwait(false);
    }

    /// <summary>
    /// 同步版（唔 await、唔 Task.Run）：進程將亡／UI 線程已經唔再轉嘅時候用。
    /// 喺呼叫線程直接寫——致命異常路徑冇「等一等」嘅奢侈，草稿落盤要即時。
    /// </summary>
    public void FlushNow(IEnumerable<IDocument>? documents = null)
        => WriteTargets(Collect(documents));

    /// <summary>保存成功（MarkSaved）／用戶確認丟棄 → 刪走對應草稿（連舊 key 嘅孤兒一齊清）。</summary>
    public void DeleteFor(IDocument document)
    {
        string? previous = null;
        lock (_gate)
        {
            if (_lastKey.TryGetValue(document, out var key))
            {
                previous = key;
                _lastKey.Remove(document);
            }
            _lastWritten.Remove(document);
        }

        if (previous is not null)
            _store.Delete(previous);

        // 現行 key（例如未命名 → Save As 之後嘅路徑 key）：寫過就刪，冇寫過＝無害 no-op。
        _store.Delete(DraftStore.GetKey(document));
    }

    /// <summary>啟動掃描——交返真係要恢復嘅草稿（同磁碟內容一致嘅殘留＝上次其實存過，清走唔問）。</summary>
    public IReadOnlyList<DraftStore.DraftEntry> GetRestorableDrafts()
    {
        var entries = _store.Enumerate();
        if (entries.Count == 0)
            return entries;

        var stale = new List<DraftStore.DraftEntry>();
        var restorable = new List<DraftStore.DraftEntry>();

        foreach (var entry in entries)
        {
            // 空白草稿冇嘢好恢復（例如打過又清空之後 crash）。
            if (string.IsNullOrEmpty(entry.Content))
            {
                stale.Add(entry);
                continue;
            }

            if (!string.IsNullOrEmpty(entry.OriginalPath) && MatchesDisk(entry))
            {
                stale.Add(entry); // 磁碟已經係最新（上次其實存咗／外部程式寫咗同款內容）——唔擾用戶
                continue;
            }

            restorable.Add(entry);
        }

        _store.DeleteAll(stale);
        return restorable;
    }

    /// <summary>草稿內容同原檔磁碟內容一模一樣＝冇未儲存嘅嘢。</summary>
    private static bool MatchesDisk(DraftStore.DraftEntry entry)
    {
        try
        {
            var path = entry.OriginalPath;
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
                return false;
            return string.Equals(File.ReadAllText(path), entry.Content, StringComparison.Ordinal);
        }
        catch
        {
            return false; // 讀唔到（權限／被鎖）＝當唔一致，寧願問一問用戶
        }
    }

    /// <summary>刪走一整批草稿（用戶拒絕恢復／關窗收尾）。</summary>
    public void DiscardAll(IEnumerable<IDocument>? documents = null)
    {
        if (documents is null)
        {
            _store.DeleteAll(_store.Enumerate());
        }
        else
        {
            foreach (var document in documents.ToList())
                DeleteFor(document);
        }

        lock (_gate)
        {
            _lastWritten.Clear();
            _lastKey.Clear();
        }
    }

    public void DiscardDrafts(IEnumerable<DraftStore.DraftEntry> entries)
    {
        _store.DeleteAll(entries);
    }

    public void Dispose()
    {
        lock (Live)
        {
            for (var i = Live.Count - 1; i >= 0; i--)
            {
                if (!Live[i].TryGetTarget(out var target) || ReferenceEquals(target, this))
                    Live.RemoveAt(i);
            }
        }
    }

    /// <summary>
    /// 進程將亡（致命異常／AppDomain 崩潰）時，由任何線程強制寫一次所有活躍窗口嘅髒文檔。
    /// 全程 try/catch：flush 機制自己唔准再拋（呢個時候已經冇人接得住）。
    /// </summary>
    public static void FlushAllNow()
    {
        foreach (var service in Snapshot())
        {
            try
            {
                service.FlushNow();
            }
            catch
            {
                // 個別服務 flush 失敗：繼續試下一個（唔准連累其他窗口嘅草稿）。
            }
        }
    }

    private static List<DraftAutosaveService> Snapshot()
    {
        var result = new List<DraftAutosaveService>();
        lock (Live)
        {
            for (var i = Live.Count - 1; i >= 0; i--)
            {
                if (Live[i].TryGetTarget(out var target))
                    result.Add(target);
                else
                    Live.RemoveAt(i);
            }
        }
        return result;
    }

    /// <summary>喺呼叫線程（UI 線程）快照要做嘅工作——之後寫盤唔再掂 WPF 物件。</summary>
    private List<(IDocument Document, string Content, string Key)> Collect(IEnumerable<IDocument>? documents)
    {
        var targets = new List<(IDocument, string, string)>();
        foreach (var document in (documents ?? _documents()).ToList())
        {
            if (!document.IsDirty)
                continue;

            var content = document.Content ?? string.Empty;
            lock (_gate)
            {
                if (_lastWritten.TryGetValue(document, out var last) && string.Equals(last, content, StringComparison.Ordinal))
                    continue; // 內容冇變＝唔使再寫（節流）
            }

            targets.Add((document, content, DraftStore.GetKey(document)));
        }
        return targets;
    }

    private void WriteTargets(List<(IDocument Document, string Content, string Key)> targets)
    {
        if (targets.Count > 0)
            WriteThreadObserver?.Invoke(Environment.CurrentManagedThreadId);

        foreach (var (document, content, key) in targets)
        {
            if (TryWrite(key, document.Metadata.FilePath, content))
            {
                lock (_gate)
                {
                    _lastWritten[document] = content;
                    _lastKey[document] = key;
                }
            }
            // 寫唔到：靜默。下一個 tick 會再試（內容一樣但未成功過，所以唔會被節流略過）。
        }
    }

    /// <summary>寫盤失敗靜默重試（最多 3 次）。Console 都唔寫——打字嘅人唔應該見到任何嘢。</summary>
    private bool TryWrite(string key, string? originalPath, string content)
    {
        for (var attempt = 0; attempt < WriteAttempts; attempt++)
        {
            try
            {
                _store.Write(key, originalPath, content, DateTime.UtcNow);
                return true;
            }
            catch
            {
                if (attempt < WriteAttempts - 1)
                    Thread.Sleep(20 * (attempt + 1)); // 呢度一定喺 UI 線程外（Task.Run 或將亡路徑）
            }
        }
        return false;
    }
}