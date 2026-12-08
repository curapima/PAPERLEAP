# Changelog

## 0.3.0 — 2026-12-08

- Overhaul reader interactions: drag-to-pan with inertia coasting, swipe-to-turn-page gestures, cursor-anchored `Ctrl + wheel` zoom, smart scroll-then-turn wheel behavior when zoomed, auto scroll reset on page turn, RTL/LTR edge hover cues, inline retry on failed pages, and toolbar focus hygiene so keyboard reading keys never stall.
- Add three reader backdrop themes (`纸白` / `暖纸` / `暗夜`), persistent user preferences & window bounds (`preferences.json`), upgraded fullscreen chrome with auto-hiding cursor and edge hover reveal, interactive slider hover preview, quick Jump-to-Page (`G`), in-reader directory/queue drawer (`B`), shortcuts cheat-sheet (`?` / `F1`), drag-and-drop overlay, and non-blocking Toast HUD.
- Upgrade local library with clickable breadcrumbs, zero-I/O folder search filter (`Ctrl + F`) & 4 sort modes, top resume banner, rich card context menus, progress bar polish, and fix mojibake in local reading progress labels.
- Upgrade online library with chapter sort order toggle (ascending/descending, persisted), chapter keyword filter, toggleable shelf favorites, smooth cover grid scrolling, and unified rounded styles for inputs, expanders, and context menus.
- Major rendering and browsing performance optimizations: SkiaSharp fast image decoding, zero-copy native bitmap caching, fast header dimension parsing, virtualized wrap panel (`VirtualizingWrapPanel`), persistent disk cover cache, multi-spread prefetch, O(1) online cache budget tracking, and batched PDFium metadata warmup.
- Add native Xbox / XInput controller support with hot-plug detection, bookshelf focus navigation, reading controls, analog scrolling, and a connection indicator.
- Detect supported Xbox Bluetooth HID controllers through the legacy joystick interface when XInput does not enumerate them, including their four-axis sticks, POV directions and digital triggers.
- Ignore controller input while the main window is inactive or a modal dialog is open, and require neutral controls on reconnect or focus/surface changes.

## 0.2.0 — 2026-09-17

- Replace the application and title-bar icons with rounded artwork and a multi-resolution Windows icon.
- Redesign the README with a download entry, interface previews, feature overview and a separate user guide.
- Bring the online cover library into the main window with retained browsing position and unified recent reading.
- Add chapter downloads, resumable offline storage, persistent chapter indexes and Komiic account settings.
- Add Baozimh, Manhuagui, MangaBZ, Manhuaren, DM5, CCC and MangaDex source integrations. Manhuadui remains an unavailable compatibility entry.
- Improve source proxy handling, cache migration and PDFium lifetime synchronization.

## 0.1.0

- First public PAPERLEAP release for Windows 10/11 x64.
- Rename the application, projects, assemblies, namespaces and documentation from ComicAgain to PAPERLEAP.
- Import existing local libraries, reading history, online shelves, covers and encrypted source settings without removing the original data.
- Read PDF, images, image folders and ZIP/CBZ/7Z archives with single-page and double-page layouts, RTL reading, zoom and fullscreen.
- Browse online sources and retain shelf entries and reading progress locally.
- Include a self-contained Windows package, license notices and SHA-256 checksum.

Legacy third-party source plugins need to be rebuilt against PAPERLEAP.Online.
