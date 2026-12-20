# Holmesoft ScaleView — Software Architecture Document

**Version:** 1.0  
**Status:** Architecture baseline with Phases 1–5 implementation and test verification complete; large-directory validation and duplicate insights pending
**Product:** Native Windows 11 visual file explorer

## 1. Purpose and scope

Holmesoft ScaleView presents a filesystem location as a proportional, virtualized grid. Folder and file icons vary in on-screen size according to the total disk footprint represented by each item. Users can navigate the filesystem, inspect storage usage, and invoke familiar Windows shell actions without leaving the application.

This document establishes the v1.0 component boundaries, data flow, platform choices, sizing rules, storage model, and Free/Pro feature split. It is the design baseline for the implemented Phase 1 ABI and Phase 2 scanner, with later-phase capabilities remaining planned. The application targets Windows 11 and is packaged as an MSIX.

## 2. Architectural principles

- Keep filesystem, persistence, licensing, and sizing logic outside the presentation layer.
- Keep high-volume filesystem enumeration and shell integration in native code; expose only a stable, flat C ABI to managed code.
- Keep the UI responsive through asynchronous operations, cancellation, incremental results, and virtualization.
- Distinguish logical file length from allocated physical size, especially for sparse, compressed, and cloud-placeholder files.
- Treat scan access and cache availability as variable: a live scan must work without the Pro cache or elevated privileges.
- Fail explicitly at interop and persistence boundaries; report per-item access failures without silently presenting partial data as complete.

## 3. Technology and component map

```mermaid
flowchart LR
	App[ScaleView.App\nC# / .NET / WinUI 3]
	Core[ScaleView.Core\nC# class library]
	Native[ScaleView.Core.Native\nC++20 DLL]
	Fs[(Windows filesystem\nNTFS / other volumes)]
	Shell[Windows Shell]
	Cache[(SQLite WAL cache\nPro feature)]
	Store[Microsoft Store\nWindows.Services.Store]
	App -->|MVVM bindings and commands| Core
	Core -->|LibraryImport / flat C ABI| Native
	Native --> Fs
	Native --> Shell
	Core --> Cache
	Core --> Store
```

### 3.1 `ScaleView.App`

The app is the WinUI 3 presentation and composition root, built with C# and .NET using Windows App SDK 2.7 or later. CommunityToolkit.Mvvm supplies observable state and command primitives. Views bind to ViewModels; ViewModels coordinate use cases through Core service interfaces. Code-behind is limited to unavoidable view lifecycle or platform glue and contains no business logic.

The main experience consists of a location/navigation surface, a proportional icon grid, scan/progress and access-status indicators, and item actions. Phase 3 provides MVVM navigation/history, a compiled-binding `ItemsRepeater` template, and a custom wrapping layout that caches every item's bounds while measuring only elements intersecting the realization viewport. Directory results stream incrementally; sorting is applied once after enumeration rather than after each item, and size totals and scale recalculation are coalesced during active scans. Collection resets invalidate realized-index state in the custom layout. App UI types use `Microsoft.UI.Xaml` namespaces.

### 3.2 `ScaleView.Core`

Core is a nullable-enabled C# class library and the managed boundary for domain rules and application services. It owns filesystem-item and scan-result models; scan orchestration; icon-sizing policy; cache and licensing abstractions; and P/Invoke declarations. Native entry points are declared with source-generated `[LibraryImport]` methods, not `[DllImport]`.

Core owns the logarithmic, clamped icon scaling rule. For physical item footprint `b` and the minimum and maximum footprints `m` and `M` in the current directory snapshot, normalize the logarithm across the observed range:

`scale = clamp((ln(1 + b) - ln(1 + m)) / (ln(1 + M) - ln(1 + m)), 0, 1)` when `M > m`

`iconSizePx = 48 + scale * (256 - 48)`

An empty snapshot and a directory containing only zero-byte items use the 48 px minimum. When all items have the same positive footprint (`M == m > 0`), they use 256 px because each item is the maximum in that snapshot. Guard invalid numeric input and keep the result within **[48 px, 256 px]**. The observed minimum and maximum provide the logarithmic normalization range; Pro may later offer custom curves. Folder footprint is the recursively aggregated size of descendants, subject to the scan's completeness and reparse-point rules.

The licensing service uses `Windows.Services.Store` to query and purchase the non-expiring Pro add-on; Store failures default safely to Free mode. The packaged app defaults to the Pro add-on Store ID `9N19MPFV8WKQ` (`Large_File_Folder_Finder_Pro`); it can be overridden with the `ScaleViewProStoreId` MSBuild property or `SCALEVIEW_PRO_STORE_ID` at build time. The app's own Store listing ID is not the add-on ID. Active licenses are matched against the add-on product's SKU IDs, including after an already-owned purchase response. Licensing is represented behind an interface, and `DebugForcePro` is available only in debug builds.

### 3.3 `ScaleView.Core.Native`

This Windows-only C++20 dynamic library contains performance-sensitive scanning and Windows Shell integration. It exposes a **flat `extern "C"` `__stdcall` ABI** consisting of versioned, fixed-width structures, explicit buffer lengths, opaque handles where needed, and documented status codes. C++ classes, STL containers, exceptions, and ownership-bearing C++ types never cross the ABI. Every exported operation catches native exceptions and converts failures to stable status values; cancellation and errors are explicit.

Native responsibilities:

1. **Fast NTFS scan:** use `GetVolumeInformationW`, `FSCTL_GET_NTFS_VOLUME_DATA`, and `FSCTL_ENUM_USN_DATA` on a local NTFS drive when the required access is available. Resolve file and parent reference numbers into a flat table, query file metadata by ID, link parent-child relationships, and aggregate requested-subtree totals bottom-up. Access denied, unsupported filesystems, and unavailable MFT operations fall back to the directory walker rather than failing the scan.
2. **Portable fallback:** use `FindFirstFileExW` with `FindExInfoBasic` and `FIND_FIRST_EX_LARGE_FETCH`, with a compatibility retry and extended-length paths. A bounded `std::jthread` pool computes immediate-child subtree totals in parallel and invokes callbacks as children finish. Non-recursive scans emit direct entries without descending into child folders.
3. **Size awareness:** report `LogicalSize` separately from `PhysicalSizeOnDisk`, and report cloud-placeholder/reparse attributes so Core can distinguish hydrated, sparse, compressed, or online-only content. Physical size uses allocated size from `GetCompressedFileSizeW` in the walker and handle allocation information in the MFT engine. Recall-on-open/data-access placeholders report their logical size and known zero local physical size. `SV_FLAG_PHYSICAL_SIZE_UNKNOWN` distinguishes unaggregated or unavailable physical size from known zero; Core exposes this as `FileSystemNode.IsPhysicalSizeKnown`. `SV_FLAG_SCAN_INCOMPLETE` marks entries whose subtree or metadata could not be fully read; inaccessible child subtrees are skipped while other accessible entries are still returned, and the UI warns that totals are partial. Do not persist partial scan results or advance the drive checkpoint.
4. **Cancellation and links:** `SV_SESSION_T` owns a sticky atomic cancellation flag. The scanner checks it during MFT enumeration, directory traversal, worker processing, and callback delivery. Directory reparse points and cloud-placeholder directories are not traversed; cancellation returns `SV_E_CANCELLED`.
5. **Incremental change tracking:** query NTFS USN checkpoints and read journal deltas for Pro cache validation. Persist the journal ID and next USN; detect journal deletion, wrap, gaps, or unsupported volumes and invalidate the drive cache rather than claiming an incremental result is complete. A scan checkpoint is captured before scanning and committed only after successful completion so changes during a scan remain visible to the next delta read.
6. **Thumbnails:** obtain shell images through `IShellItemImageFactory`. For folders, request the icon-only image and retry with the default shell image if that request fails; for files, request the thumbnail first and retry with the high-DPI system icon when no thumbnail exists. If shell extraction still fails, log the failure and display the template's fallback glyph. The app limits concurrent extraction to four workers, converts returned `HBITMAP` data to top-down BGRA pixels, and frees every native bitmap after conversion. A 400-entry path-keyed LRU cache avoids repeated shell work; recycled repeater elements cancel queued requests.
7. **Shell actions:** invoke native `IContextMenu` for the selected shell item(s), preserving Windows shell verbs and ownership rules. Context menus run on a dedicated STA worker with an owned hidden window so shell extensions can pump menu messages without blocking the WinUI dispatcher. Menus and COM interfaces have deterministic cleanup, and raw COM interfaces never cross into managed code. A successful operation refreshes the current listing when the selected path no longer exists.

The ABI is declared in `ScaleViewNative.h` and exported by `ScaleView.Core.Native.dll`. It reports engine version 1.0.0, uses `SV_RESULT` status values, and owns sessions through create/destroy calls. Scan results are delivered through a caller-provided `SV_SCAN_CALLBACK` using the sequential `SV_SCAN_ENTRY` layout; entry strings and structures remain valid only during the callback, and scan cancellation is session-scoped. The directory scan reports immediate entries; recursive mode aggregates each immediate directory's descendants into its logical and physical sizes and direct child count. A separate descendant-file scan streams logical sizes for Pro media composition and marks physical sizes unknown. The Core `DirectoryScannerService` runs these synchronous native operations off the caller's thread and streams callbacks through a bounded channel as `IAsyncEnumerable<FileSystemNode>`; cancellation tokens call `sv_cancel_scan`. Thumbnail extraction returns an opaque bitmap handle paired with `sv_free_bitmap`. Thumbnail and context-menu operations remain `SV_E_NOT_SUPPORTED` contract stubs. All ABI calls return explicit statuses except bitmap release, which is a void cleanup call.

Use WIL `wil::unique_handle` for owned handles and `Microsoft::WRL::ComPtr` for COM interfaces. ABI buffers have explicit ownership and lifetime rules; caller-owned output buffers are never retained after return.

## 4. Core data flow

1. The user selects a folder or volume. The ViewModel requests a scan through a Core service and provides cancellation/progress context.
2. Core displays cached Pro children first when licensed, then verifies their drive journal and runs a live scan; journal changes invalidate cached drive records. Without Pro, a valid journal, or an available cache, it starts a live scan. The native layer selects MFT scanning where available and falls back to directory enumeration.
3. Native results flow to Core in bounded batches. Each item carries its path/name, item kind, logical and physical size (with validity), attributes, and scan status. Core aggregates descendant footprints and computes presentation sizes.
4. The ViewModel publishes incremental results. The virtualized grid realizes only visible items; sorting and navigation remain independent of native allocation lifetimes. The current view provides back/forward/up and breadcrumb navigation, editable path entry, size/name sorting, physical/logical size selection, and refresh/cancel controls.
5. When Pro cache is active, Core commits scan data transactionally and persists a pre-scan USN checkpoint only after a successful scan. Journal gaps invalidate incremental state and trigger a live refresh. Licensing checks gate Pro-only cache, media-composition badges, and custom scaling curves, but never block Free navigation and live scans.
6. Thumbnail requests and shell-menu invocations are explicit native operations for selected items, not implicit side effects of enumeration.

## 5. Size and filesystem semantics

The primary proportional footprint is **physical allocated size on disk**, because the view communicates storage consumption. Logical length remains available for file details and for files whose allocation cannot be determined. Cloud placeholders must not be reported as locally allocated logical content: their state and reported local allocation are surfaced separately. If a volume or entry does not provide a trustworthy physical value, mark it unknown and apply a documented display policy rather than silently treating it as zero.

Folder totals aggregate eligible descendants. By default, do not traverse reparse-point targets; represent inaccessible, skipped, and incomplete subtrees in scan status. Hard links may make per-path totals differ from unique volume usage; v1.0 reports path-based totals and does not promise deduplicated physical allocation. Changes during a scan may produce a non-atomic snapshot; expose scan timestamps/status and reconcile through USN or a later full scan.

## 6. Free and Pro product boundary

| Capability | Free | Pro (one-time in-app purchase) |
|---|---:|---:|
| Full filesystem navigation | Yes | Yes |
| Native Windows shell context menu | Yes | Yes |
| Live directory scan (MFT where available, fallback otherwise) | Yes | Yes |
| Proportional icon view with default scaling | Yes | Yes |
| Persistent SQLite cache and USN Journal drive updates | No | Yes |
| Media composition badges | No | Yes |
| Duplicate insights | No | Yes |
| Custom scaling curves | No | Yes |

Free mode must remain useful offline and without Store sign-in. A failed/unavailable license query is not equivalent to a successful Pro entitlement; it must not prevent Free functionality. Pro entitlements are verified using Store APIs and cached only under platform-appropriate rules.

## 7. Persistence outline

The Pro SQLite database is stored in packaged `ApplicationData.Current.LocalFolder`, with a `%LocalAppData%\Holmesoft\ScaleView\cache.db` fallback for unpackaged/test runs, and uses WAL mode with `synchronous=NORMAL`. Schema version 2 stores `VolumeCheckpoints`, `CachedNodes`, and descendant `MediaFiles`; paths use ordinal case-insensitive indexes. A cancellable native traversal streams file categories and logical sizes into a transaction that replaces the scanned subtree's media snapshot. Journal changes conservatively invalidate media snapshots for the affected drive. The cache is a performance aid, not the sole source of truth. Duplicate insights remain planned and are not implemented in this phase.

## 8. Interop, reliability, and security

- Validate all ABI pointers, lengths, enum values, and output capacities; use UTF-16 paths and fixed-width ABI fields. Avoid passing managed strings as retained native pointers.
- Use safe handles/explicit release functions for opaque native handles. Cancellation, access denied, unsupported operation, partial scan, and I/O failure are distinct outcomes.
- Do not request elevated privileges automatically. Explain when MFT or journal access needs permissions and use the fallback/live scan where possible.
- Avoid following reparse points by default, protect against path cycles, and limit threads, buffers, thumbnail sizes, and outstanding work.
- Keep the cache in the user's app data, do not store file contents, and avoid sending filesystem metadata to external services. Store licensing is the only described network-dependent product capability.
- Do not invoke shell verbs for untrusted or stale selections; resolve and validate the item immediately before invocation and surface shell failures.

## 9. Performance and accessibility goals

Scanning and thumbnail work must be asynchronous, cancellable, and bounded. Large result sets are streamed and virtualized; the UI thread performs no recursive scan, database batch, or blocking native call. Cache refresh should update affected records from USN events and periodically recover from gaps. Icon sizes remain legible across DPI changes by treating the scale output as effective pixels and applying the current display scale in the presentation layer. The UI provides keyboard navigation, accessible item names/size descriptions, visible scan progress, and non-color-only status indicators.

## 10. Build and deployment boundary

`ScaleView.Core.Native` builds as `ScaleView.Core.Native.dll` for x64 and ARM64 with ISO C++20. The matching architecture DLL is staged into the WinUI app's `AppX` package layout on each app build, so the packaged app can load its native dependency. The app references Core; tests reference Core and do not require Windows Shell operations for ordinary unit tests. Architecture-specific builds must not package a mismatched native binary.

## 11. Architectural decisions and deferred implementation

- Use a native C ABI instead of C++/CLI to retain a clear, stable interop boundary and support source-generated P/Invoke.
- Keep MFT and USN optimizations optional; directory enumeration/live scanning remains the compatibility path.
- Cache, custom curves, media/duplicate insights, and persistent drive monitoring are Pro-only; core navigation and proportional visualization remain Free.
- v1.0 does not prescribe a concrete grid control, detailed SQLite DDL, thumbnail codec policy, or duplicate-detection algorithm. Those are implementation decisions that must preserve the contracts above.
