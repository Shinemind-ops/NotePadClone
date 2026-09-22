using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

using NotePadClone.DocumentModel;

namespace NotePadClone.Services;

/// <summary>
/// 草稿拯救：磁碟上嘅草稿儲存。
///
/// 位置：<c>%LOCALAPPDATA%\NotePadClone\autosave\&lt;key&gt;.draft</c>。
/// key＝有路徑嘅文檔用「消毒咗嘅全路徑」、未命名新檔用分頁身分（TabId）——未命名嘅內容都要保。
///
/// 每個 .draft 係一個 JSON（原路徑＋最後修改時間 UTC＋全文內容）：
/// 內容同 metadata 綁埋同一個檔、一次原子寫入，唔會出現「metadata 話有嘢、內容未落盤」嘅半成品狀態。
/// JSON 字串轉義保證內容逐字（含換行／引號／反斜線）原樣往返——崩潰恢復要「分毫不差」。
/// </summary>
public sealed class DraftStore
{
    /// <summary>單筆草稿嘅盤上格式（版號留返將來遷移用）。</summary>
    private sealed class Payload
    {
        public int Version { get; set; } = 1;
        public string? OriginalPath { get; set; }
        public DateTime LastModifiedUtc { get; set; }
        public string Content { get; set; } = string.Empty;
    }

    /// <summary>讀返出嚟嘅一筆草稿。</summary>
    public sealed record DraftEntry(string Key, string FilePath, string? OriginalPath, DateTime LastModifiedUtc, string Content);

    /// <summary>正式環境嘅 autosave 目錄。</summary>
    public static string DefaultDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "NotePadClone",
        "autosave");

    private readonly string _directory;

    public DraftStore() : this(DefaultDirectory) { }

    /// <summary>測試／替代目錄（單測指去臨時目錄，唔污染真 %LOCALAPPDATA%）。</summary>
    internal DraftStore(string directory)
    {
        _directory = directory;
    }

    public string DirectoryPath => _directory;

    /// <summary>
    /// 文檔 → 草稿 key。有路徑＝消毒後嘅全路徑；未命名＝tab-&lt;TabId&gt;（分頁一生不變，穩定到分頁消失為止）。
    /// 消毒會截短長路徑，所以尾巴加 8 位穩定雜湊，保證唔同路徑唔會撞同一個檔。
    /// </summary>
    public static string GetKey(IDocument document)
    {
        var path = document.Metadata.FilePath;
        if (!string.IsNullOrEmpty(path))
            return SanitizePath(path);

        var tabId = document is Document doc ? doc.TabId : Guid.Empty;
        return "tab-" + tabId.ToString("N");
    }

    private static string SanitizePath(string path)
    {
        var normalized = path.Replace('\\', '/').ToLowerInvariant();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))[..8].ToLowerInvariant();

        var sb = new StringBuilder(64);
        foreach (var c in normalized)
        {
            if (sb.Length >= 60)
                break;
            sb.Append(char.IsLetterOrDigit(c) || c == '-' ? c : '_');
        }

        return $"{sb}-{hash}";
    }

    /// <summary>
    /// 原子寫一筆草稿：先寫 .tmp、再 move 覆蓋。任何一刻被讀到都係完整 JSON（唔會讀到寫到一半嘅檔）。
    /// 拋出＝寫入失敗，由呼叫方決定重試。
    /// </summary>
    public void Write(string key, string? originalPath, string content, DateTime lastModifiedUtc)
    {
        Directory.CreateDirectory(_directory);

        var payload = new Payload
        {
            OriginalPath = originalPath,
            LastModifiedUtc = lastModifiedUtc,
            Content = content,
        };
        var json = JsonSerializer.Serialize(payload);

        var final = System.IO.Path.Combine(_directory, key + ".draft");
        var tmp = final + ".tmp";
        File.WriteAllText(tmp, json, new UTF8Encoding(false));
        File.Move(tmp, final, overwrite: true);
    }

    /// <summary>刪走一筆草稿（唔存在／刪唔到都唔當錯——保存成功之後殘留一個檔唔係資料問題）。</summary>
    public void Delete(string key)
    {
        try
        {
            File.Delete(System.IO.Path.Combine(_directory, key + ".draft"));
        }
        catch
        {
            // 刪唔到（被鎖等）：靜默。下次保存／關窗會再試。
        }
    }

    /// <summary>列出目錄內所有可讀草稿（壞檔／半寫入嘅 .tmp 一律當唔存在，順手清走）。</summary>
    public IReadOnlyList<DraftEntry> Enumerate()
    {
        var list = new List<DraftEntry>();
        if (!Directory.Exists(_directory))
            return list;

        try
        {
            foreach (var tmp in Directory.EnumerateFiles(_directory, "*.tmp"))
            {
                try { File.Delete(tmp); } catch { /* 殘留 .tmp 清唔到都唔阻事 */ }
            }
        }
        catch
        {
            // 目錄列舉失敗：當冇草稿（唔准因此炸啟動）。
            return list;
        }

        try
        {
            foreach (var file in Directory.EnumerateFiles(_directory, "*.draft"))
            {
                try
                {
                    var payload = JsonSerializer.Deserialize<Payload>(File.ReadAllText(file));
                    if (payload?.Content is null)
                        continue;
                    list.Add(new DraftEntry(
                        System.IO.Path.GetFileNameWithoutExtension(file),
                        file,
                        payload.OriginalPath,
                        payload.LastModifiedUtc,
                        payload.Content));
                }
                catch
                {
                    // 壞檔：當唔存在（唔准因為一個爛草稿而阻住啟動）。
                }
            }
        }
        catch
        {
            // 列舉中途出錯：交返已經讀到嘅部分。
        }

        return list;
    }

    /// <summary>刪走一整批草稿（用戶拒絕恢復時清理，或關窗收尾）。</summary>
    public void DeleteAll(IEnumerable<DraftEntry> entries)
    {
        foreach (var entry in entries)
            Delete(entry.Key);
    }

    /// <summary>目錄入面仲有冇 .draft（後備檢查用）。</summary>
    public bool HasAny()
    {
        try
        {
            return Directory.Exists(_directory) && Directory.EnumerateFiles(_directory, "*.draft").Any();
        }
        catch
        {
            return false;
        }
    }
}