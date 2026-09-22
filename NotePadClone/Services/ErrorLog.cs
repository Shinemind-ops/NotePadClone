using System;
using System.IO;
using System.Text;

namespace NotePadClone.Services;

/// <summary>
/// 宿主存活兜底共用嘅錯誤記錄（%LOCALAPPDATA%\NotePadClone\errors.log）。
/// 原本呢支係 App.xaml.cs 內部嘅 private static AppendErrorLog；抽出去，
/// 因為「渲染異常降級」路徑（Document）都要寫同一個 log——三層兜底共用一個記錄出口。
/// 記錄機制本身寫盤失敗一律靜默：唔准為咗記錄錯誤而再製造錯誤。
/// </summary>
public static class ErrorLog
{
    private static string _path = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "NotePadClone",
        "errors.log");

    /// <summary>errors.log 實際路徑。測試會改去臨時目錄（唔准污染真 %LOCALAPPDATA%）。</summary>
    public static string Path
    {
        get => _path;
        internal set => _path = value;
    }

    /// <summary>非致命錯誤上報——App 掛住彈「程式不會關閉」提示；測試掛住收集。
    /// 唔喺呢度直接彈框：Document 嘅渲染降級路徑唔准喺打字期間彈模態框。</summary>
    public static event Action<Exception>? Reported;

    /// <summary>最後一次寫入係唔係成功（測試驗證「寫唔入都唔准炸」時用）。</summary>
    internal static bool LastWriteSucceeded { get; private set; }

    /// <summary>寫一筆記錄落 errors.log（失敗靜默）。</summary>
    public static void Append(Exception exception)
    {
        try
        {
            var dir = System.IO.Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var sb = new StringBuilder();
            sb.Append('[').Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")).Append("] ");
            sb.Append(exception);
            sb.Append("\r\n----\r\n");
            File.AppendAllText(_path, sb.ToString());
            LastWriteSucceeded = true;
        }
        catch
        {
            // 寫唔到 log（目錄唯讀／磁碟滿／路徑被鎖）：靜默。核心功能（編輯區）唔受影響。
            LastWriteSucceeded = false;
        }
    }

    /// <summary>記錄 + 非致命通知。App 收到通知負責彈一次提示，調用方繼續活。</summary>
    public static void Report(Exception exception)
    {
        Append(exception);
        try
        {
            Reported?.Invoke(exception);
        }
        catch
        {
            // 提示機制自己爆都唔准影響主流程。
        }
    }

    /// <summary>
    /// 只有「編輯區數據本身不可救」嘅異常類別先准退出（退出前仍要強制 flush 草稿）。
    /// 其餘一律降級處理、繼續活。StackOverflowException 喺 .NET 度根本攔唔到，
    /// 列喺度係為咗語義完整（真係出現＝進程直接死，唔會行到呢個判斷之後嘅碼）。
    /// </summary>
    public static bool IsUnrecoverable(Exception exception)
        => exception is OutOfMemoryException or AccessViolationException or StackOverflowException;
}