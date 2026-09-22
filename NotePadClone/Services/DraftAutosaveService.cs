using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NotePadClone.DocumentModel;

namespace NotePadClone.Services;

/// <summary>
/// Coordinates draft auto-rescue.
///
/// Responsibilities:
/// - one-second throttle: write a draft for documents that have dirty content differing from the last
///   write (all disk I/O happens off the UI thread);
/// - on successful save or user discard: delete the matching draft;
/// - startup scan: hand back the restorable list (leftovers identical to disk are treated as stale and
///   deleted outright);
/// - silent retry on write failure; if the retry fails too, give up silently and let the next tick try
///   again naturally - typing is never blocked.
///
/// This class has no WPF dependency at all (never touches the Dispatcher), so it can run directly in
/// unit tests and can be called from any thread while the process is dying.
/// </summary>
public sealed class DraftAutosaveService
{
    /// <summary>Throttle interval = 1 second (required by the spec).</summary>
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);

    private const int WriteAttempts = 3;

    /// <summary>All live services in the process - used by the fatal-exception and pre-exit paths to force-write every dirty draft.</summary>
    private static readonly List<WeakReference<DraftAutosaveService>> Live = new();

    private readonly DraftStore _store;
    private readonly Func<IEnumerable<IDocument>> _documents;
    private readonly object _gate = new();

    /// <summary>Content last successfully persisted per document (documents with no change are skipped = real throttling).</summary>
    private readonly Dictionary<IDocument, string> _lastWritten = new(ReferenceEqualityComparer.Instance);

    /// <summary>Last key used per document - after an untitled document is saved elsewhere the old key must be known, so the orphaned draft can be deleted.</summary>
    private readonly Dictionary<IDocument, string> _lastKey = new(ReferenceEqualityComparer.Instance);

    public DraftAutosaveService(DraftStore store, Func<IEnumerable<IDocument>> documents)
    {
        _store = store;
        _documents = documents;
        lock (Live)
            Live.Add(new WeakReference<DraftAutosaveService>(this));
    }

    public DraftStore Store => _store;

    /// <summary>Test seam - reports the writing thread ID before every real disk write (verifies that writes always happen off the UI thread).</summary>
    internal Action<int>? WriteThreadObserver { get; set; }

    /// <summary>Whether this document currently has a draft that is not yet on disk (content changed and has not been written).</summary>
    public bool HasPendingDraft(IDocument document)
    {
        if (!document.IsDirty)
            return false;
        lock (_gate)
            return !_lastWritten.TryGetValue(document, out var last)
                   || !string.Equals(last, document.Content, StringComparison.Ordinal);
    }

    /// <summary>Whether the window still holds any dirty document (decides whether the throttle timer runs).</summary>
    public bool AnyDirty(IEnumerable<IDocument>? documents = null)
        => (documents ?? _documents()).Any(d => d.IsDirty);

    /// <summary>
    /// Writes drafts for all dirty documents. The snapshot (Content string) is taken on the calling
    /// thread (= UI thread); the actual disk write happens inside Task.Run - the UI thread never waits on IO.
    /// </summary>
    public async Task FlushAsync(IEnumerable<IDocument>? documents = null)
    {
        var targets = Collect(documents);
        if (targets.Count == 0)
            return;

        // ConfigureAwait(false): do not bind back to the UI thread (this method is called fire-and-forget).
        await Task.Run(() => WriteTargets(targets)).ConfigureAwait(false);
    }

    /// <summary>
    /// Synchronous version (no await, no Task.Run): for when the process is dying or the UI thread has
    /// stopped pumping. Writes directly on the calling thread - a fatal-exception path cannot afford to
    /// "wait a moment"; drafts must reach disk immediately.
    /// </summary>
    public void FlushNow(IEnumerable<IDocument>? documents = null)
        => WriteTargets(Collect(documents));

    /// <summary>Successful save (MarkSaved) or user-confirmed discard -&gt; delete the matching draft (including the orphan under the old key).</summary>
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

        // Current key (e.g. the path key after Save As on an untitled document): delete it if it was written, otherwise it is a harmless no-op.
        _store.Delete(DraftStore.GetKey(document));
    }

    /// <summary>Startup scan - hands back the drafts that genuinely need recovery (leftovers identical to disk content were really saved last time, so delete them without asking).</summary>
    public IReadOnlyList<DraftStore.DraftEntry> GetRestorableDrafts()
    {
        var entries = _store.Enumerate();
        if (entries.Count == 0)
            return entries;

        var stale = new List<DraftStore.DraftEntry>();
        var restorable = new List<DraftStore.DraftEntry>();

        foreach (var entry in entries)
        {
            // An empty draft has nothing to recover (e.g. typed then cleared, then crashed).
            if (string.IsNullOrEmpty(entry.Content))
            {
                stale.Add(entry);
                continue;
            }

            if (!string.IsNullOrEmpty(entry.OriginalPath) && MatchesDisk(entry))
            {
                stale.Add(entry); // Disk is already up to date (really saved last time / an external program wrote the same content) - do not bother the user
                continue;
            }

            restorable.Add(entry);
        }

        _store.DeleteAll(stale);
        return restorable;
    }

    /// <summary>Draft content identical to the original file on disk = nothing unsaved.</summary>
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
            return false; // Unreadable (permissions / locked) = treat as different; better to ask the user once
        }
    }

    /// <summary>Delete a whole batch of drafts (user declined recovery / window-close cleanup).</summary>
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
    /// When the process is dying (fatal exception / AppDomain crash), force-writes every active window's
    /// dirty documents from any thread. Fully wrapped in try/catch: the flush mechanism itself must not
    /// throw again (nobody can catch it at this point).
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
                // An individual service failed to flush: keep going with the next one (must not drag down other windows' drafts).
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

    /// <summary>Snapshots the work on the calling thread (UI thread) - the later disk write never touches WPF objects again.</summary>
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
                    continue; // Content unchanged = no need to write again (throttle)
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
            // Write failed: stay silent. The next tick will retry (the content is the same but never succeeded, so the throttle will not skip it).
        }
    }

    /// <summary>Silent retry on write failure (up to 3 attempts). Not even Console output - whoever is typing should see nothing.</summary>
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
                    Thread.Sleep(20 * (attempt + 1)); // Always off the UI thread here (Task.Run or the dying path)
            }
        }
        return false;
    }
}