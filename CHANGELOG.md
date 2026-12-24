# Changelog

## 0.6.3 — 2026-12-24

- Refine the Windows library backdrop with finer vinyl grooves and a frosted finish that lifts dark covers for better text contrast.
- Bring the cover-inspired backdrop and monochrome paper theme to Android, with updated icons, dialogs, and reading controls.

## 0.6.2 — 2026-12-22

- Enable HTTP/2 multiplexing with 1 MiB stream windows, RFC 8305 Happy Eyeballs dual-stack connection racing, and parallel CopyManga chapter directory fetching.
- Speed up Android online reading with non-blocking disk cache hits, write-behind caching, pooled native `DirectByteBuffer` + `ImageDecoder` decoding, background white-edge precomputation, and dynamic 64–192 MiB native bitmap budgets.
- Add 1:1 live adjacent-page drag previews, velocity-aware flick turns, inertial `OverScroller` panning/scrolling, seamless dark-stage chapter transitions, parallel shelf resume, and zero-flicker in-memory cover caching.
- Add symmetric portrait margin control and automatic single-sided white-edge balancing for portrait single pages on Android.

## 0.6.1 — 2026-12-22

- Keep Android pages at the same size and position when showing or hiding the reading toolbars, including with custom margins, zoom and fit-width scrolling.
- Prioritize visible online pages, reuse decoded images when turning back, and prepare nearby pages and chapter transitions in reading order.
- Turn pages on edge-tap release, animate adjacent page turns, and save reading progress without interrupting rapid turns. Double-tap the center to zoom.
- Check for Android updates and download verified APKs from GitHub Releases in the app.

## 0.6.0 — 2026-12-22

- Release the Android reader with local and online libraries, offline downloads and reading progress.
- Update Comic HD to process text, line art, screen tones and backgrounds separately.
- Adjust Windows page transitions to frame timing and limit sudden jumps.

## 0.5.5 — 2026-12-20

- Display cached spreads immediately and skip repeated slide animations when turning pages quickly.
- Keep the progress slider responsive, commit the target on release and adapt inertial panning to the frame interval.
- Speed up JPEG and PNG decoding, resizing, monochrome sharpening and library backgrounds.
- Reduce CPU usage and allocations in Comic HD and AI denoising. Keep the current image visible while refining the same pages.

## 0.5.4 — 2026-12-20

- Check GitHub Releases for stable updates, download in the background and restart to install after verification. Startup checks can be turned off.
- Switch the Windows x64 application to Go and MyGo Native UI, including local browsing, online discovery, downloads, preferences, gamepad input and the reading window.
- Keep the original frameless title bar, cover artwork, chapter browser, reading toolbar, progress slider and full-screen controls. The library keeps the current book open for quick return.
- Preserve existing PAPERLEAP profiles, encrypted chapter indexes and offline pages. External sources now use a [native process protocol](docs/native-sources.md). Compatible v1 .Source.dll plugins can use the optional [.NET 8 adapter](tools/SourceAdapter/README.md).
- Ship one PAPERLEAP.exe with embedded PDFium, DirectML, ONNX models and notices. The separate ReaderCheck launcher is retired.
- Fix washed-out blacks, whites and colors on lossy WebP pages, including cached online chapters.

- Add Comic HD for monochrome and color pages. Press H to compare with the original. Existing quality preferences are preserved.
- Restore soft lettering and lines from source pixels on the local GPU. Limit changes to screentones, sharp edges and color fills, with a lightweight fallback when DirectML is unavailable.
- Match reading pages to the display's pixel grid in every quality mode to reduce blur from repeated scaling.

## 0.5.3 — 2026-12-19

- Keep a 12 DIP gap between facing pages in fullscreen, independent of the outer margin slider. Single pages retain the full available width.

## 0.5.2 — 2026-12-19

- Restore the fullscreen margin slider (0–15% in 0.5 percentage point steps) with live resizing and migration from the three presets.
- Keep the selected margin when switching between original, monochrome sharpening and AI 2× denoising.

## 0.5.1 — 2026-12-19

- Restore reading settings with three saved fullscreen margins alongside AI 2× denoising and monochrome sharpening.
- Preserve the maximized window preference when changing settings in fullscreen.

## 0.5.0 — 2026-12-19

- Add optional SPANV2 2× denoising with local DirectML inference for monochrome comics. Press I to compare with the original.
- Add lightweight monochrome sharpening (E), remember the selected mode, and cache enhanced pages separately for PDF, local and online reading.
- Refresh the library backdrop with a vinyl texture.

## 0.4.0 — 2026-12-12

- Add a paper-textured halftone backdrop to the library. It uses loaded covers and responds to mouse, keyboard, and controller selection.
- Prefetch and decode online pages ahead of the reading direction and warm adjacent chapters. Keep visible-page downloads responsive by reserving capacity and retaining overlapping requests when turning pages.
- Add GoDa, MKZhan, Dongmanmanhua, WeebCentral, and Rawkuma, bringing the built-in source list to 16. Remove the unavailable Manhuadui entry.
- Update CopyManga and Baozimh endpoints, adjust MangaDex requests, and support image CDN redirects while keeping credentials scoped to the original host.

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
