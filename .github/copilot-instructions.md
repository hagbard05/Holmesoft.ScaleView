# Copilot instructions for Holmesoft ScaleView

Follow the architecture and product boundaries in `docs/ARCHITECTURE.md` and the phase ordering in `docs/ROADMAP.md`. This repository currently establishes project structure and contracts; do not add feature behavior unless the task explicitly asks for it.

## Native C++

- Use C++20 and RAII for all owned resources.
- Use `wil::unique_handle` for Windows handles and `Microsoft::WRL::ComPtr` for COM interfaces.
- Never use raw `new` or `delete`; prefer values, standard smart pointers, WIL, and WRL.
- Keep managed/native interop as a flat `extern "C"` `__stdcall` ABI. Do not expose C++ classes, STL types, exceptions, or COM interfaces across it.
- Validate ABI pointers and lengths and return explicit status codes. Do not swallow errors.

## C# and WinUI

- Enable and maintain C# nullable reference types.
- Use source-generated `[LibraryImport]` for P/Invoke; do not introduce `[DllImport]`.
- Enforce strict MVVM: Views bind to ViewModels and business logic belongs in Core/services or ViewModels, never in `.xaml.cs` code-behind.
- Use `Microsoft.UI.Xaml` namespaces for WinUI 3; never use `Windows.UI.Xaml`.
- Keep scan, filesystem, database, and shell work asynchronous and off the UI thread; honor cancellation and expose failures/progress.

## Project and product boundaries

- Preserve the `ScaleView.App` -> `ScaleView.Core` and `ScaleView.Tests` -> `ScaleView.Core` dependency directions.
- Keep native interop behind Core and preserve x64/ARM64 packaging correctness.
- Free mode includes full navigation, shell menus, live scanning, and default proportional visualization. Gate persistent cache/USN updates, media composition badges, duplicate insights, and custom scaling curves behind Pro licensing.
- Avoid unrelated edits and do not claim planned features are implemented merely because they are documented.
