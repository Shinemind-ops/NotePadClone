using System;
using System.IO;
using System.Text;

namespace NotePadClone.Services;

/// <summary>
/// Error log shared by the host-survival safety net (%LOCALAPPDATA%\NotePadClone\errors.log).
/// This used to be a private static AppendErrorLog inside App.xaml.cs; it was extracted because the
/// "rendering exception degradation" path (Document) must write to the same log - all three safety-net
/// layers share one reporting outlet.
/// The logging mechanism itself stays silent on any write failure: never create another error while logging an error.
/// </summary>
public static class ErrorLog
{
    private static string _path = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "NotePadClone",
        "errors.log");

    /// <summary>Actual errors.log path. Tests point it at a temp directory (never pollutes the real %LOCALAPPDATA%).</summary>
    public static string Path
    {
        get => _path;
        internal set => _path = value;
    }

    /// <summary>Non-fatal error report - the App subscribes to show the "the app will not close" notice;
    /// tests subscribe to collect them.
    /// No dialog is shown here: the Document rendering-degradation path must not pop modal dialogs while typing.</summary>
    public static event Action<Exception>? Reported;

    /// <summary>Whether the last write succeeded (used by tests to verify that a failed write must not crash).</summary>
    internal static bool LastWriteSucceeded { get; private set; }

    /// <summary>Appends one record to errors.log (silent on failure).</summary>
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
            // Cannot write the log (read-only directory / disk full / locked path): stay silent. Core functionality (the editor) is unaffected.
            LastWriteSucceeded = false;
        }
    }

    /// <summary>Log + non-fatal notification. The App shows one notice on receiving it; the caller keeps running.</summary>
    public static void Report(Exception exception)
    {
        Append(exception);
        try
        {
            Reported?.Invoke(exception);
        }
        catch
        {
            // The notification mechanism blowing up must not affect the main flow.
        }
    }

    /// <summary>
    /// Only exception kinds where the editor data itself is unrecoverable may exit (drafts are still
    /// force-flushed before exiting). Everything else degrades and keeps running. StackOverflowException
    /// cannot be caught in .NET at all; it is listed for semantic completeness (if it really occurs the
    /// process dies immediately and never reaches the code after this check).
    /// </summary>
    public static bool IsUnrecoverable(Exception exception)
        => exception is OutOfMemoryException or AccessViolationException or StackOverflowException;
}