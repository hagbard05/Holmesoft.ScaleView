# Holmesoft ScaleView Roadmap

This roadmap records the delivery sequence. Phases 1–5 are implemented and build/test verified; large-directory runtime validation and duplicate insights remain pending. Each phase should preserve the architecture contracts in [ARCHITECTURE.md](ARCHITECTURE.md).

## Phase 1: Native C ABI & P/Invoke Bridge

- [x] Define versioned, fixed-width C ABI structures, status codes, ownership rules, and cancellation contract.
- [x] Configure the C++20 native DLL for x64 and ARM64.
- [x] Add Core `[LibraryImport]` declarations and safe managed wrappers.
- [x] Verify ABI loading and architecture-correct MSIX staging.

## Phase 2: Dual-Mode Scanner & Cloud Size Awareness

- [x] Implement NTFS MFT scanning through `DeviceIoControl` where supported.
- [x] Implement bounded multi-threaded `FindFirstFileExW` fallback.
- [x] Report logical size, physical size on disk, cloud-placeholder state, and physical-size uncertainty distinctly.
- [x] Add cancellation, progress, partial/error reporting, and reparse-point safeguards.

## Phase 3: WinUI 3 Proportional Grid & Virtualized Layout

- [x] Establish MVVM navigation, scan state, and incremental result delivery.
- [x] Build a virtualized proportional icon grid with the logarithmic 48–256 px sizing rule.
- [x] Support responsive layout, accessibility labels, and keyboard navigation.
- [ ] Validate large-directory responsiveness and Free-tier behavior.

## Phase 4: Native Shell Thumbnails & Context Menu

- [x] Add bounded file-thumbnail extraction and folder icon retrieval using `IShellItemImageFactory`, with shell-image fallback and a managed LRU cache.
- [x] Invoke Windows shell verbs through native `IContextMenu` with RAII COM initialization and menu ownership.
- [x] Handle stale selections and native HRESULT/status failures explicitly.

## Phase 5: SQLite + USN Journal Cache & Store IAP

- [x] Add versioned SQLite schema, WAL mode, transactional scan batches, and migrations.
- [x] Implement USN Journal checkpoints and full-rescan recovery for gaps or journal changes.
- [x] Integrate one-time Pro licensing through `Windows.Services.Store`.
- [x] Gate cache, media composition badges, and custom scaling curves to Pro.
- [x] Preserve Free-mode navigation and live-scan fallback when Store, USN, or cache services are unavailable.
- [ ] Implement Pro duplicate insights; this remains a separate planned capability.
