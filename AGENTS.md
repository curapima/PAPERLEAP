# Repository Guidelines

## Project Structure & Module Organization

PAPERLEAP is a Windows x64 comic reader built with .NET 8 and WPF.

- `src/PAPERLEAP/`: XAML UI, view models, local library, online bookshelf, and display adapters.
- `src/PAPERLEAP.Core/`: WPF-independent domain and rendering logic. Its project links files from `src/PAPERLEAP/Domain/` and `Rendering/`; check compile inclusions before moving files.
- `src/PAPERLEAP.Pdfium/`: PDF backend, linking sources from `src/PAPERLEAP/Rendering/Pdfium/`.
- `src/PAPERLEAP.Images/`, `PAPERLEAP.Online/`, and `PAPERLEAP.Sources.Komiic/`: image/archive backends, online contracts and storage, and Komiic integration.
- `tests/PAPERLEAP.Tests/`: automated tests; fixtures are generally generated in code.
- `docs/`: architecture, source-plugin development, and bookshelf design. UI resources live in XAML; generated packages belong in ignored `artifacts/`.

## Build, Test, and Development Commands

Use Windows 10/11 with the .NET 8 SDK. Run commands from the repository root:

- `dotnet restore`: restore NuGet dependencies.
- `dotnet build`: compile for development only.
- `dotnet run --project src/PAPERLEAP/PAPERLEAP.csproj`: launch for debugging.
- `dotnet test`: run the complete test suite.
- `.\package.ps1`: run Release tests and publish the Windows x64 package.

## Fixed Build & Delivery Location

For requests to compile, rebuild, or deliver the application, run `.\package.ps1` unless the user explicitly requests development-only compilation. Always update `artifacts/latest/PAPERLEAP.exe` under this repository; never create dated or alternative delivery folders. The script resolves paths from its own location. Treat `src/**/bin/` and `tests/**/bin/` as temporary development outputs. After packaging, verify success and report the absolute path to the canonical executable.

## Coding Style & Naming Conventions

Follow existing C#: four-space indentation, file-scoped namespaces, and braces on separate lines. Use PascalCase for types and public members, camelCase for parameters and locals, `_camelCase` for private instance fields, and `Async` suffixes for asynchronous methods. Match adjacent XAML formatting.

`Directory.Build.props` enables nullable references, implicit usings, and warnings as errors. No dedicated formatter or linter configuration is checked in. Keep Core independent of WPF and blocking document work off the UI thread.

## Testing Guidelines

Use xUnit `[Fact]` and `[Theory]`. Name files `<Subject>Tests.cs` and methods after observable behavior, such as `LeastRecentlyUsedItem_IsEvictedAtBudget`. Add regression tests for changed behavior; use stub HTTP handlers and temporary fixtures with cleanup. No numeric coverage threshold is configured. Run the suite before submitting; manually check affected reading interactions and capture UI screenshots.

## Commit & Pull Request Guidelines

History uses concise, imperative subjects prefixed with `feat:`, `fix:`, `perf:`, or `chore:`. Keep commits focused. PRs should explain the problem, resulting behavior, and validation performed; link relevant issues and include screenshots for UI changes. Update applicable documentation when behavior or architecture changes.
