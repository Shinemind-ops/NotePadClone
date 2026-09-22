using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("NotePadCloneTests")]

namespace NotePadClone.Services;

/// <summary>
/// v1.2.1 modded addition: minimal settings persistence (%LOCALAPPDATA%\NotePadClone\settings.json).
/// Currently: the file list's "last root folder" and the v1.3 "line-number toggle" — each flushed to disk immediately.
/// Writes flush to disk immediately (the settings payload is tiny; no debounce needed).
/// </summary>
public sealed class SettingsService
{
    private readonly string _settingsPath;
    private Dictionary<string, string?> _values;

    public SettingsService() : this(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "NotePadClone",
        "settings.json"))
    { }

    /// <summary>v1.3: explicit settings-file path (unit tests use a temp file; never pollutes real %LOCALAPPDATA% settings).</summary>
    internal SettingsService(string settingsPath)
    {
        _settingsPath = settingsPath;
        _values = Load(settingsPath);
    }

    /// <summary>File-list root folder at last startup/shutdown; null if never set.</summary>
    public string? LastExplorerRoot
    {
        get => _values.TryGetValue("LastExplorerRoot", out var v) ? v : null;
        set
        {
            _values["LastExplorerRoot"] = value;
            Save();
        }
    }

    /// <summary>v1.3: line-number display toggle. The persisted value is now the
    /// "new-window default"; runtime toggles in a window no longer write here.</summary>
    public bool ShowLineNumbers
    {
        get => GetBool("ShowLineNumbers", false);
        set => SetBool("ShowLineNumbers", value);
    }

    // ===== per-switch default state for NEW windows.
    // "Current state" (each window) and "new-window default state" are two separate value sets;
    // these are the persisted defaults, written ONLY by the 「新檔默認值設置」 panel. =====

    /// <summary>New-window default theme; true = dark (matches the app's original default).</summary>
    public bool DefaultDarkTheme
    {
        get => GetBool("DefaultDarkTheme", true);
        set => SetBool("DefaultDarkTheme", value);
    }

    /// <summary>New-window default for the left file-tree sidebar (側欄).</summary>
    public bool DefaultShowSidePanel
    {
        get => GetBool("DefaultShowSidePanel", true);
        set => SetBool("DefaultShowSidePanel", value);
    }

    /// <summary>New-window default for Markdown browse mode (瀏覽 / 編輯); only applies to .md/.markdown docs.</summary>
    public bool DefaultBrowseMode
    {
        get => GetBool("DefaultBrowseMode", false);
        set => SetBool("DefaultBrowseMode", value);
    }

    /// <summary>New-window default for auto-wrap (自動換行).</summary>
    public bool DefaultWordWrap
    {
        get => GetBool("DefaultWordWrap", true);
        set => SetBool("DefaultWordWrap", value);
    }

    /// <summary>New-window default for the top file-path bar (顯示文件路徑列).</summary>
    public bool DefaultShowPathBar
    {
        get => GetBool("DefaultShowPathBar", false);
        set => SetBool("DefaultShowPathBar", value);
    }

    /// <summary>New-window default for the right sidebar (右側欄) itself.</summary>
    public bool DefaultShowRightSidebar
    {
        get => GetBool("DefaultShowRightSidebar", true);
        set => SetBool("DefaultShowRightSidebar", value);
    }

    private bool GetBool(string key, bool fallback)
        => _values.TryGetValue(key, out var v) && bool.TryParse(v, out var b) ? b : fallback;

    private void SetBool(string key, bool value)
    {
        _values[key] = value ? "true" : "false";
        Save();
    }

    private static Dictionary<string, string?> Load(string settingsPath)
    {
        try
        {
            if (File.Exists(settingsPath))
            {
                var json = File.ReadAllText(settingsPath);
                var data = JsonSerializer.Deserialize<Dictionary<string, string?>>(json);
                if (data is not null)
                    return data;
            }
        }
        catch (Exception)
        {
            // Corrupt settings file: treated as nonexistent; never blocks app startup.
        }
        return new Dictionary<string, string?>();
    }

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_settingsPath)!);
            var json = JsonSerializer.Serialize(_values);
            var tmp = _settingsPath + ".tmp";
            File.WriteAllText(tmp, json);
            if (File.Exists(_settingsPath))
                File.Delete(_settingsPath);
            File.Move(tmp, _settingsPath);
        }
        catch (Exception)
        {
            // Unwritable settings (read-only directory etc.) do not affect core functionality.
        }
    }
}