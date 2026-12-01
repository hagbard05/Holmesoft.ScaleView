# Holmesoft ScaleView

Holmesoft ScaleView is planned as a native Windows 11 visual file explorer whose folder and file icons scale according to represented disk footprint. This repository currently contains the project baseline and architecture; feature implementation has not started.

## Documentation

- [Software Architecture Document](docs/ARCHITECTURE.md)
- [Roadmap](docs/ROADMAP.md)
- [Copilot instructions](.github/copilot-instructions.md)

## Projects

- `ScaleView.App`: WinUI 3 application
- `ScaleView.Core`: managed domain and service layer
- `ScaleView.Core.Native`: C++20 Windows interop DLL (x64 and ARM64)
- `ScaleView.Tests`: Core test project

