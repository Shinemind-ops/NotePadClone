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
/// On-disk draft storage (crash-rescue drafts).
///
/// Location: <c>%LOCALAPPDATA%\NotePadClone\autosave\&lt;key&gt;.draft</c>.
/// key = the sanitized full path for documents that have one, or the tab identity (TabId) for untitled
/// new documents - untitled content must be preserved too.
///
/// Each .draft is one JSON blob (original path + last-modified UTC + full content):
/// content and metadata live in the same file and are written atomically, so there is never a
/// half-finished state where "the metadata says something is there but the content never hit disk".
/// JSON string escaping guarantees the content round-trips character for character (including newlines,
/// quotes and backslashes) - crash recovery has to be exact.
/// </summary>
public sealed class DraftStore
{
    /// <summary>On-disk format of a single draft (the version field is kept for future migration).</summary>
    private sealed class Payload
    {
        public int Version { get; set; } = 1;
        public string? OriginalPath { get; set; }
        public DateTime LastModifiedUtc { get; set; }
        public string Content { get; set; } = string.Empty;
    }

    /// <summary>A single draft read back from disk.</summary>
    public sealed record DraftEntry(string Key, string FilePath, string? OriginalPath, DateTime LastModifiedUtc, string Content);

    /// <summary>The production autosave directory.</summary>
    public static string DefaultDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "NotePadClone",
        "autosave");

    private readonly string _directory;

    public DraftStore() : this(DefaultDirectory) { }

    /// <summary>Test/alternate directory (unit tests point at a temp directory; never pollutes the real %LOCALAPPDATA%).</summary>
    internal DraftStore(string directory)
    {
        _directory = directory;
    }

    public string DirectoryPath => _directory;

    /// <summary>
    /// Document -&gt; draft key. With a path = the sanitized full path; untitled = tab-&lt;TabId&gt; (a tab identity
    /// never changes for the life of the tab, so it is stable until the tab disappears).
    /// Sanitizing truncates long paths, so a stable 8-character hash is appended to the tail to keep
    /// different paths from colliding on the same file.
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
    /// Atomically writes one draft: write the .tmp file first, then move it over the target. A reader sees
    /// complete JSON at every instant (never a half-written file).
    /// Throwing = the write failed; the caller decides whether to retry.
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

    /// <summary>Deletes one draft (missing or undeletable is not treated as an error - a leftover file after a successful save is not a data problem).</summary>
    public void Delete(string key)
    {
        try
        {
            File.Delete(System.IO.Path.Combine(_directory, key + ".draft"));
        }
        catch
        {
            // Could not delete (locked, etc.): stay silent. The next save or window close will try again.
        }
    }

    /// <summary>Lists every readable draft in the directory (corrupt files and half-written .tmp files are treated as nonexistent and cleaned up along the way).</summary>
    public IReadOnlyList<DraftEntry> Enumerate()
    {
        var list = new List<DraftEntry>();
        if (!Directory.Exists(_directory))
            return list;

        try
        {
            foreach (var tmp in Directory.EnumerateFiles(_directory, "*.tmp"))
            {
                try { File.Delete(tmp); } catch { /* a leftover .tmp that cannot be cleaned up is harmless */ }
            }
        }
        catch
        {
            // Directory enumeration failed: treat it as no drafts (must never break startup because of this).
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
                    // Corrupt file: treat as nonexistent (one bad draft must never block startup).
                }
            }
        }
        catch
        {
            // Error mid-enumeration: return the part already read.
        }

        return list;
    }

    /// <summary>Deletes a whole batch of drafts (cleanup when the user declines recovery, or on window close).</summary>
    public void DeleteAll(IEnumerable<DraftEntry> entries)
    {
        foreach (var entry in entries)
            Delete(entry.Key);
    }

    /// <summary>Whether the directory still holds any .draft (used for a fallback check).</summary>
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