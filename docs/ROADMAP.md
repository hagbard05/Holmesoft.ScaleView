# Holmesoft ScaleView Roadmap

This roadmap records the planned delivery sequence. Each phase should preserve the architecture contracts in [ARCHITECTURE.md](ARCHITECTURE.md). Feature implementation is not part of this repository-structure baseline.

## Phase 1: Native C ABI & P/Invoke Bridge

- [ ] Define versioned, fixed-width C ABI structures, status codes, ownership rules, and cancellation contract.
- [ ] Configure the C++20 native DLL for x64 and ARM64.
- [ ] Add Core `[LibraryImport]` declarations and safe managed wrappers.
- [ ] Verify ABI loading and architecture-correct MSIX staging.

## Phase 2: Dual-Mode Scanner & Cloud Size Awareness

- [ ] Implement NTFS MFT scanning through `DeviceIoControl` where supported.
- [ ] Implement bounded multi-threaded `FindFirstFileExW` fallback.
- [ ] Report logical size, physical size on disk, cloud-placeholder state, and unknown values distinctly.
- [ ] Add cancellation, progress, partial/error reporting, and reparse-point safeguards.

## Phase 3: WinUI 3 Proportional Grid & Virtualized Layout

- [ ] Establish MVVM navigation, scan state, and incremental result delivery.
- [ ] Build a virtualized proportional icon grid with the logarithmic 48–256 px sizing rule.
- [ ] Support responsive layout, DPI changes, accessibility, and keyboard navigation.
- [ ] Validate large-directory responsiveness and Free-tier behavior.

## Phase 4: Native Shell Thumbnails & Context Menu

- [ ] Add bounded thumbnail extraction using `IShellItemImageFactory`.
- [ ] Invoke Windows shell verbs through native `IContextMenu` with correct UI-thread and COM ownership.
- [ ] Handle stale selections and native HRESULT/status failures explicitly.

## Phase 5: SQLite + USN Journal Cache & Store IAP

- [ ] Add versioned SQLite schema, WAL mode, transactional scan batches, and migrations.
- [ ] Implement USN Journal checkpoints and full-rescan recovery for gaps or journal changes.
- [ ] Integrate one-time Pro licensing through `Windows.Services.Store`.
- [ ] Gate cache, media composition badges, duplicate insights, and custom scaling curves to Pro.
- [ ] Validate Free-mode fallback when Store or cache services are unavailable.
