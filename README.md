# NotePadClone — Traditional-Chinese Enhanced Fork

A fork of [thomaswening/NotePadClone](https://github.com/thomaswening/NotePadClone) — the modern Windows-11-style Notepad reimagining — taken further for daily professional use: rendered Markdown viewing, a file-explorer sidebar, line numbers, a fully localized Traditional-Chinese UI, and a set of real-world reliability fixes (most notably: **copying never freezes the UI**, even when third-party clipboard software stalls the Windows clipboard chain).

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
| Traditional-Chinese UI | Menus, dialogs, tooltips fully localized | Primary users are TC-Chinese readers |
| New-tab button | A visible [+] button on the tab strip creates a new tab; middle-click still works as before | Discoverability: many users never learn the middle-click gesture |
| Path-bar Enter navigation | Typing a path into the location bar and pressing Enter opens that file; a [Go] button mirrors the gesture | Keyboard-first workflow, no mouse detour |
| Dark-mode accent contrast | Night-mode accent switched to ice-blue (#4FC3F7); day-mode purple kept | Purple-on-dark failed legibility for daily use; blue reads cleanly on dark backgrounds |
| Self-contained build | In-repo shim replaces upstream's external `WpfEssentials` DLL requirement | Upstream needs a companion repo built by hand before compiling; here `dotnet build` just works |
| 渲染防抖（v1.6.4） | 長文打字改為停筆後才重繪一次（400ms 防抖）；打字期間只標記為待更新，並放棄已過時的進行中重繪 | 以往每敲一鍵就同步重新解析、重繪整份 Markdown 預覽，檔案越長越慢，動輒停頓數秒 |
| 草稿自動保存與崩潰後恢復（v1.6.4） | 有未儲存內容的分頁每秒自動寫入磁碟草稿；保存或確認丟棄後即清除；下次啟動掃描草稿並詢問是否恢復 | 崩潰或被強制結束時，未儲存的文字不再全部流失 |
| 崩潰隔離、宿主存活（v1.6.4） | UI 執行緒、非 UI 執行緒、無人等待的工作例外全部納入兜底；渲染類例外降級為清空預覽並記錄，不殺視窗 | 過去一條渲染例外就可能讓整個視窗消失，連帶賠上未儲存的內容 |
| 長檔名分頁關閉鈕修復（v1.6.4） | 分頁標題改以省略號裁切，關閉鈕不再被超長檔名擠出可視範圍 | 檔名過長時分頁關不掉，只能連整個視窗一起關 |

## Building

Prerequisites: .NET 8 SDK only.

```
dotnet build NotePadClone.sln -c Release
dotnet test NotePadClone.sln -c Release        # 47 unit tests
```

Run: `NotePadClone/bin/Release/net8.0-windows/NotePadClone.exe`

## Editions

- **Traditional Chinese** (this branch, `main`) — full TC-Chinese UI.
- **English** — see branch [`english-edition`](/Shinemind-ops/NotePadClone/tree/english-edition), same v1.6.2 feature set with an English UI.
  Prebuilt binaries for both editions are on the [Releases page](/Shinemind-ops/NotePadClone/releases).

## Documentation

- [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) — project layout and key flows
- [CONTRIBUTING.md](CONTRIBUTING.md) — setup, conventions, PR checklist

## License

GPL-3.0 (same as upstream — this fork stays under GPLv3). Original code: Thomas Wening. See [LICENSE.txt](LICENSE.txt).
