# Holmesoft ScaleView Roadmap

This roadmap records the delivery sequence. Phases 1–3 are implemented; large-directory runtime validation remains pending. Phase 4 shell interop is implemented and build verification is underway. Phase 5 remains planned. Each phase should preserve the architecture contracts in [ARCHITECTURE.md](ARCHITECTURE.md).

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

- [x] Add bounded thumbnail extraction using `IShellItemImageFactory`, with thumbnail-to-icon fallback and a managed LRU cache.
- [x] Invoke Windows shell verbs through native `IContextMenu` with RAII COM initialization and menu ownership.
- [x] Handle stale selections and native HRESULT/status failures explicitly.

## Phase 5: SQLite + USN Journal Cache & Store IAP

- [ ] Add versioned SQLite schema, WAL mode, transactional scan batches, and migrations.
- [ ] Implement USN Journal checkpoints and full-rescan recovery for gaps or journal changes.
- [ ] Integrate one-time Pro licensing through `Windows.Services.Store`.
- [ ] Gate cache, media composition badges, duplicate insights, and custom scaling curves to Pro.
- [ ] Validate Free-mode fallback when Store or cache services are unavailable.
