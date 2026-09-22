# NotePadClone — English Edition

A fork of [thomaswening/NotePadClone](https://github.com/thomaswening/NotePadClone) — the modern Windows-11-style Notepad reimagining — taken further for daily professional use: rendered Markdown viewing, a file-explorer sidebar, line numbers, an English UI (see the `main` branch for the Traditional-Chinese edition), and a set of real-world reliability fixes (most notably: **copying never freezes the UI**, even when third-party clipboard software stalls the Windows clipboard chain).

## Modifications in this fork

| Area | What changed | Why |
|---|---|---|
| Markdown viewing | `.md` files render as formatted documents (headings, tables, code) with a per-document Browse/Edit toggle; tables get their own horizontal scrollbars | Read rendered Markdown without leaving Notepad; wide tables no longer stretch the window |
| Markdown browse: selectable & copyable text | Table cells render as transparent read-only text boxes and the viewer's copy is routed through the non-blocking clipboard worker | Browse mode previously made table text impossible to select or copy, and copying ordinary text could freeze the UI ~0.5s |
| Markdown table: ragged-row hardening | Column count = widest of header / separator / any body row; short rows pad, extra columns keep their content; alignments generated for the full width | A real-world Markdown file with an inconsistent table (rows with 2 vs 9 columns) crashed the renderer and made the whole document un-openable. Data must never be silently dropped |
| File explorer sidebar | Open-folder, right-click menu (set as root / refresh / reveal), `FileSystemWatcher` auto-refresh, remembers last root | Quick navigation between notes in a folder |
| Line numbers | Status-bar toggle; custom virtualized gutter (`GetRectFromCharacterIndex`); auto-widens with digit count; hidden in Markdown browse mode; persisted | Code editing; also fixes stock-gutter offset bugs on wrapped/long documents |
| Clipboard: non-blocking copy | All clipboard writes go through a dedicated STA worker thread with bounded retries and liveness probing; WPF's built-in `Copy` command is routed through it too | Windows requires releasing clipboard ownership before a new write; a third-party clipboard consumer (sync tools, IME cloud clipboard) holding the chain froze the UI ~0.5s per copy. Now the UI never blocks on copy |
| Cut latency | Clipboard write dispatched off the render path | 0.4s visual lag after Ctrl+X |
| Open-with / CLI | Startup reads `e.Args` and opens the file through the live window; a pristine untitled tab auto-closes | "Open with → this editor" from Explorer works |
| Unsaved-changes prompt | Dialog before closing a dirty document; untitled+empty windows close silently | No silent data loss, no nagging |
| Word wrap & path bar | Menu options; path bar with one-click copy of the full path | Daily QoL |
| Status-bar toggle groups | Four toggles (dark / sidebar / browse / line numbers), each label hugging its own switch (4px) with 1px theme-colored dividers between groups | Proximity ambiguity: it was unclear which label belonged to which switch |
| New-tab button | A visible [+] button on the tab strip creates a new tab; middle-click still works as before | Discoverability: many users never learn the middle-click gesture |
| Path-bar Enter navigation | Typing a path into the location bar and pressing Enter opens that file; a [Go] button mirrors the gesture | Keyboard-first workflow, no mouse detour |
| Dark-mode accent contrast | Night-mode accent switched to ice-blue (#4FC3F7); day-mode purple kept | Purple-on-dark failed legibility for daily use; blue reads cleanly on dark backgrounds |
| Self-contained build | In-repo shim replaces upstream's external `WpfEssentials` DLL requirement | Upstream needs a companion repo built by hand before compiling; here `dotnet build` just works |
| Markdown render debounce | Typing in a large Markdown document no longer re-renders the preview on every keystroke: rendering is coalesced and starts only after a short idle pause, and a render already in flight is abandoned the moment new input arrives | Rendering on every keystroke made long documents unusable to type in; the preview now keeps up without fighting the keyboard |
| Draft autosave & crash recovery | A background autosave writes a draft of every dirty document (throttled, off the UI thread, keyed by tab or file path); after an unexpected exit the drafts are listed on the next launch and can be restored as unsaved documents | Nothing typed is lost, even when the process dies or the window is killed |
| Crash-isolated host survival | Unhandled exceptions on the UI thread, on background threads and in fire-and-forget tasks are logged and contained; only a failure that has already destroyed the editor buffer is allowed to exit the process, and all live drafts are flushed first | A single render or binding fault no longer takes the whole window — and the user's unsaved text — down with it |
| Tab close button with long file names | The tab close button sits in its own layout column with ellipsis on the title instead of being pushed out of the tab | With a long file name the close button used to be clipped and effectively unreachable |

## Building

Prerequisites: .NET 8 SDK only.

```
dotnet build NotePadClone.sln -c Release
dotnet test NotePadClone.sln -c Release        # 78 unit tests
```

Run: `NotePadClone/bin/Release/net8.0-windows/NotePadClone.exe`

## Editions

- **Traditional Chinese** (this branch, `main`) — full TC-Chinese UI.
- **English** — see branch [`english-edition`](/Shinemind-ops/NotePadClone/tree/english-edition), same v1.6.4 feature set with an English UI.
  Prebuilt binaries for both editions are on the [Releases page](/Shinemind-ops/NotePadClone/releases).

## Documentation

- [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) — project layout and key flows
- [CONTRIBUTING.md](CONTRIBUTING.md) — setup, conventions, PR checklist

## License

GPL-3.0 (same as upstream — this fork stays under GPLv3). Original code: Thomas Wening. See [LICENSE.txt](LICENSE.txt).
