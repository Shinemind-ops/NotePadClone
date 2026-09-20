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
/// File-content conflict detection — a separate mechanism from the v1.2.1 sidebar file-tree watcher (do not share or modify that one).
/// Watches open documents that have a path for on-disk changes by external programs (git / other editors / sync, etc.).
///
/// Two safeguards:
/// (1) A per-file FileSystemWatcher catches external changes immediately;
/// (2) Poll() (called by the VM on window Activated) compares against the baseline directly — a fallback for missed watcher events.
///
/// Self-trigger guard (classic pitfall): after this app's own Save/Save-As, OnSelfSaved() must be called — it updates the disk baseline
/// and opens a 1-second ignore window, so our own writes do not trigger our own conflict warning.
///
/// Touch (timestamp-only change, content unchanged): identical hash → silently update the baseline, no dialog.
/// No external change: nothing happens, zero interruption.
/// Duplicate events while a warning is open: coalesced (one file never stacks a second dialog).
///
/// R5/R6 generation guard: one check spans a long time from "queued → background compare → back to the UI thread to decide whether to prompt",
/// during which the user may already have resolved the conflict (OnResolved catches up the baseline). That background conclusion is a "stale conclusion" computed on the old baseline,
/// and on return WarningShowing is already false, so a second warning is wrongly raised (observed: the Activated Poll caused by the Save-As dialog
/// added an extra prompt after every resolution). So each baseline carries a generation number, recorded at the instant before the compare,
/// and a mismatched generation on return means stale — silently discarded (a real conflict is caught again by the next event / Activated Poll).
///
/// Red line: any read/compare/open-watcher exception is caught and degraded to "no dialog"; it must never crash the main flow.
/// </summary>
public sealed class DocumentConflictMonitor
{
    /// <summary>Window after our own Save during which that file's events are ignored — together with the baseline update this forms the double self-trigger guard.</summary>
    private static readonly TimeSpan SelfSaveIgnoreWindow = TimeSpan.FromSeconds(1);

    /// <summary>R6: retry delay for an "inconclusive" result (file unreadable).</summary>
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(250);

    /// <summary>R6: maximum retries for the same run — prevents infinite retries while the file stays unreadable.</summary>
    private const int MaxRetries = 4;

    private sealed class Entry
    {
        public IDocument Document = null!;
        public string FilePath = string.Empty;
        public long Length;
        public DateTime LastWriteUtc;
        public string? Hash;            // Baseline: SHA-256 hex of the on-disk file content
        public bool HasBaseline;        // R1: baseline captured successfully (failure from a locked file at open time → deferred re-capture)
        public FileSystemWatcher? Watcher;
        public bool PendingCheck;       // Event coalescing: at most one check queued per file at a time
        public bool WarningShowing;     // Primary warning is open (a second one must not stack)
        public DateTime IgnoreUntilUtc; // Self-trigger guard ignore window
        public int Generation;          // R5: baseline generation — incremented on every baseline catch-up
        public int RetryCount;          // R6: "inconclusive" retry count (bounded)
        public bool RetryScheduled;     // R6: a delayed retry is already scheduled (avoids stacking several)
    }

    private readonly Dictionary<IDocument, Entry> _entries = new();
    private readonly Dispatcher _dispatcher;

    /// <summary>Raised on the UI thread after a confirmed conflict (on-disk content truly differs); only one file at a time.</summary>
    public event Action<IDocument>? ConflictDetected;

    public DocumentConflictMonitor()
        => _dispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;

    /// <summary>A document with a path starts being monitored (after open / Save-As). Records the disk baseline and attaches a per-file watcher.</summary>
    public void Register(IDocument document)
    {
        if (document is null || _entries.ContainsKey(document))
            return;
        var path = document.Metadata.FilePath;
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
            return;

        var entry = new Entry { Document = document, FilePath = path };
        // R1: do not give up silently — register first; even if baseline capture fails (locked file / IO error) it stays in the monitor table,
        // so a later Activated Poll / OnSelfSaved captures the baseline and detects this registration. The watcher starts only on success.
        _entries[document] = entry;
        if (TryCaptureBaseline(entry))
            StartWatcher(entry);
    }

    /// <summary>Document closed / removed from the window — stop monitoring.</summary>
    public void Unregister(IDocument document)
    {
        if (document is null || !_entries.Remove(document, out var entry))
            return;
        StopWatcher(entry);
    }

    /// <summary>
    /// Must be called after this app's own Save / Save-As: catches the disk baseline up (including path changes) and calibrates the ignore window.
    /// Our own writes trigger watcher events; with this, they are not treated as external conflicts and warned about.
    /// </summary>
    public void OnSelfSaved(IDocument document)
    {
        if (document is null)
            return;
        if (!_entries.TryGetValue(document, out var entry))
        {
            Register(document); // e.g. first Save-As: goes from "untitled" to having a path
            return;
        }

        var path = document.Metadata.FilePath;
        if (string.IsNullOrEmpty(path))
            return;

        var pathChanged = !string.Equals(entry.FilePath, path, StringComparison.OrdinalIgnoreCase);
        entry.FilePath = path;
        entry.IgnoreUntilUtc = DateTime.UtcNow + SelfSaveIgnoreWindow;
        // R5: self-save is a form of baseline catch-up — bump the generation immediately so any in-flight check holding an old conclusion invalidates itself.
        BumpGeneration(entry);
        if (pathChanged)
            StopWatcher(entry); // the old path no longer belongs to this document
        if (TryCaptureBaseline(entry))
        {
            entry.PendingCheck = false; // do not run a check for this, our own write
            if (pathChanged)
                StartWatcher(entry);    // start monitoring the new path
        }
    }

    /// <summary>
    /// Fallback check (window Activated): compares against the baseline directly. Skips the ignore window — the self-trigger guard is already ensured by the baseline update,
    /// so Poll must not miss a real external change because of that 1 second.
    /// </summary>
    public void Poll(IDocument document)
    {
        if (document is null)
            return;
        if (!_entries.TryGetValue(document, out var entry))
        {
            // R1: a file whose registration silently failed at open time (orphan) → re-register via the Activated fallback and check it on the spot.
            Register(document);
            if (!_entries.TryGetValue(document, out entry))
                return; // still cannot register (no path / file does not exist): nothing to do, try again next time
        }
        TriggerCheck(entry, bypassIgnore: true);
    }

    /// <summary>After the conflict is handled (reload / save / Save-As then reload, whichever completes): clear the warning state and catch the baseline up to disk.</summary>
    public void OnResolved(IDocument document)
    {
        if (document is null || !_entries.TryGetValue(document, out var entry))
            return;
        entry.WarningShowing = false;
        entry.PendingCheck = false;
        // R5: the conflict is handled = the world has changed. Bump the generation immediately so checks started during "the warning / the Save-As dialog"
        // and holding an old-baseline conclusion invalidate themselves on return — they must not raise a second warning after this point.
        BumpGeneration(entry);
        var path = document.Metadata.FilePath;
        if (string.IsNullOrEmpty(path))
            return;
        entry.FilePath = path;
        TryCaptureBaseline(entry);
    }

    /// <summary>Window closing: stop all watchers and clear the registrations.</summary>
    public void DisposeAll()
    {
        foreach (var entry in _entries.Values)
            StopWatcher(entry);
        _entries.Clear();
    }

    // ===== Internals =====

    /// <summary>Event-coalescing entry point (always on the UI thread). Watcher events inside the ignore window are dropped; Poll is unaffected.</summary>
    private void TriggerCheck(Entry entry, bool bypassIgnore = false)
    {
        if (!bypassIgnore && entry.IgnoreUntilUtc > DateTime.UtcNow)
            return;
        if (entry.PendingCheck)
            return;
        entry.PendingCheck = true;
        _ = CheckEntryAsync(entry); // fire-and-forget; exception-guarded internally, must never throw out
    }

    private async Task CheckEntryAsync(Entry entry)
    {
        try
        {
            // R5: baseline generation used for this compare (read on the background thread at the instant before comparing — see below).
            var generation = 0;
            var inconclusive = false;
            bool conflict;
            try
            {
                conflict = await Task.Run(() =>
                {
                    // R1: baseline not captured (failed because the file was locked at open) → capture before checking. Comparison is possible only once captured;
                    // capture failure = inconclusive (not "unchanged"), so the caller schedules a retry.
                    if (!entry.HasBaseline && !TryCaptureBaseline(entry))
                    {
                        inconclusive = true;
                        return false;
                    }
                    // R5: the generation must be read at the instant before the compare so the conclusion has the correct generation identity:
                    // any later baseline catch-up (generation bump) then marks this conclusion as stale.
                    generation = Volatile.Read(ref entry.Generation);
                    // R6: file unreadable (an external program still holds it / permissions / being replaced) → inconclusive.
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
                conflict = false; // Red line: no dialog. But it is inconclusive and must not be silently discarded as "no conflict"
            }

            if (inconclusive)
            {
                entry.PendingCheck = false;
                // R6: this result is inconclusive (observed: an external writer still holds the file → IOException).
                // It must not be dismissed as "no conflict" — the remaining watcher events for the same write were already coalesced by PendingCheck,
                // so nobody asks again and detection silently dies (= the R6 "protection lost" symptom). Hence one bounded delayed retry is scheduled.
                ScheduleRetry(entry);
                return;
            }
            entry.RetryCount = 0; // a definite result this time, reset the retry budget
            if (!conflict)
            {
                entry.PendingCheck = false; // R2: the no-conflict exit must reset this, otherwise later real changes are swallowed forever
                return;
            }
            // R5/R6: stale-conclusion exit — between the compare and here the baseline was caught up (OnResolved / OnSelfSaved / re-capture),
            // so this conflict was computed on an old baseline. Discard it silently, no dialog, only reset PendingCheck
            // (the real conflict is still on disk and is caught again by the next watcher event / Activated Poll).
            if (Volatile.Read(ref entry.Generation) != generation)
            {
                entry.PendingCheck = false;
                return;
            }
            if (entry.WarningShowing)
            {
                entry.PendingCheck = false; // coalescing exit: no second dialog stacks, but later events can re-enter the check
                return;
            }
            if (!_entries.ContainsKey(entry.Document))
            {
                entry.PendingCheck = false; // document already unregistered: the entry is about to be invalid, reset to avoid a leftover
                return;
            }
            entry.WarningShowing = true;
            entry.PendingCheck = false;
            ConflictDetected?.Invoke(entry.Document); // the await resumes back on the UI thread
        }
        catch
        {
            entry.PendingCheck = false; // red line: must never crash the main flow
        }
    }

    /// <summary>
    /// Baseline comparison (runs on a background thread, pure file IO):
    /// (1) LastWrite+Length both equal → unchanged;
    /// (2) changed → hash the whole on-disk file; equal to the baseline = touch changed only the timestamp → silently update the baseline (no dialog);
    /// (3) hash differs → real conflict.
    /// Returns false = "inconclusive" (file unreadable), which is distinct from conflict=false (definitely unchanged) — the caller must retry.
    /// </summary>
    private static bool TryCompareWithDisk(Entry entry, out bool conflict)
    {
        conflict = false;
        var path = entry.FilePath;
        if (!File.Exists(path))
            return true; // file deleted: definitely nothing to prompt (baseline kept; detected again naturally when the path reappears)

        try
        {
            var fi = new FileInfo(path);
            fi.Refresh();
            if (fi.LastWriteTimeUtc == entry.LastWriteUtc && fi.Length == entry.Length)
                return true; // fast path: definitely unchanged

            var hash = ComputeFileHash(path);
            if (string.Equals(hash, entry.Hash, StringComparison.Ordinal))
            {
                entry.Length = fi.Length;
                entry.LastWriteUtc = fi.LastWriteTimeUtc;
                return true; // touch (timestamp only, same content): silently catch up the baseline
            }
            conflict = true;
            return true;
        }
        catch
        {
            return false; // unreadable (an external writer holds the file / permissions): inconclusive, hand back to the caller to retry
        }
    }

    /// <summary>
    /// R6: the file must be opened for reading with FileShare.ReadWrite | FileShare.Delete —
    /// the default File.ReadAllBytes requires FileShare.Read (i.e. rejects other writers),
    /// so it throws IOException the moment an external program is writing, making a real conflict pass as "unchanged" and go unreported.
    /// </summary>
    private static string? ComputeFileHash(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                                      FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(fs));
    }

    /// <summary>Records the baseline (LastWrite + Length + content hash). Failure (locked file, permissions, file gone, etc.) → false.</summary>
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
                BumpGeneration(entry); // R5: baseline catch-up = generation bump (in-flight checks invalidate their stale conclusions accordingly)
            return entry.HasBaseline;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// R6: on an inconclusive result (file unreadable) schedule one short-delay retry. Bounded (RetryCount) — if the file stays unreadable, give up
    /// and leave it to watcher events / Activated Poll; never retry forever.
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
                    TriggerCheck(entry, bypassIgnore: true); // retries are unaffected by the self-trigger ignore window (consistent with Poll)
                }));
            }
            catch { /* red line: a background thread must not throw — if the Dispatcher is already shut down, drop it */ }
        });
    }

    /// <summary>R5: baseline generation bump. A check records the generation on start; a mismatch on return means the conclusion is stale and is discarded silently.</summary>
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
            watcher.Created += OnDiskEvent; // external "file replace" = delete + recreate
            watcher.Deleted += OnDiskEvent;
            watcher.Renamed += OnDiskEvent;
            watcher.EnableRaisingEvents = true;
            entry.Watcher = watcher;
        }
        catch
        {
            // watcher start failure (permissions / network drive, etc.) → the Activated fallback check still works, degrade silently.
        }
    }

    private static void StopWatcher(Entry entry)
    {
        if (entry.Watcher is null)
            return;
        try { entry.Watcher.EnableRaisingEvents = false; }
        catch { /* ignore */ }
        entry.Watcher.Dispose();
        entry.Watcher = null;
    }

    /// <summary>watcher thread → marshals the TriggerCheck back onto the UI thread (event coalescing happens there).</summary>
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