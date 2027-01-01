<p align="center"><img src="docs/images/banner.svg" width="100%" alt="Rusty Fuzzy Finder: Find a local file with a few letters from its path"></p>
<h1 align="center"><img src="docs/images/icon.svg" width="40" height="40" align="middle" alt=""> Rusty Fuzzy Finder</h1>
<p align="center">
  <a href="https://github.com/rusty-win-tools/FuzzyFinder/actions/workflows/windows.yml"><img src="https://github.com/rusty-win-tools/FuzzyFinder/actions/workflows/windows.yml/badge.svg?branch=main" alt="Windows CI and release"></a>
  <a href="https://github.com/rusty-win-tools/FuzzyFinder/actions/workflows/security.yml"><img src="https://github.com/rusty-win-tools/FuzzyFinder/actions/workflows/security.yml/badge.svg?branch=main" alt="Repository security"></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-MIT-blue" alt="MIT license"></a>
</p>
<p align="center"><a href="#windows-downloads">Install</a> &middot; <a href="#search">Search</a> &middot; <a href="#scope-and-privacy">Privacy</a> &middot; <a href="#build">Build</a> &middot; <a href="https://github.com/rusty-win-tools/FuzzyFinder/blob/main/docs/images/icon.ico?raw=true">Windows icon</a></p>

Search names and relative paths across local folders. Fuzzy Finder is a native, offline Windows tool, not a launcher or a background indexing service.

## Windows downloads

Choose the download that matches **Settings > System > About > System type**. No GitHub account is required.

| Your PC | Installer | Portable |
| --- | --- | --- |
| Intel or AMD (x64) | [Install x64](https://github.com/rusty-win-tools/FuzzyFinder/releases/latest/download/FuzzyFinder-windows-x64.msi) | [x64 ZIP](https://github.com/rusty-win-tools/FuzzyFinder/releases/latest/download/FuzzyFinder-windows-x64.zip) |
| Windows on Arm (ARM64) | [Install ARM64](https://github.com/rusty-win-tools/FuzzyFinder/releases/latest/download/FuzzyFinder-windows-arm64.msi) | [ARM64 ZIP](https://github.com/rusty-win-tools/FuzzyFinder/releases/latest/download/FuzzyFinder-windows-arm64.zip) |

- **Installer:** Close the app before updating. Run the MSI, then open **Rusty Fuzzy Finder** from Start. It installs for your account only. Uninstall in **Settings > Apps** without removing your data or portable copies.
- **Portable:** Extract the **entire ZIP** into a new folder and run `FuzzyFinder.exe`. Keep `rusty-fuzzyfinder-engine.exe`, the runtime, resources and subfolders together.

Both formats contain the WinUI 3 app, its local Rust engine, .NET and the Windows App SDK.
`FuzzyFinder.exe` alone is not a portable copy. To check the download in PowerShell, run
`Get-FileHash .\FuzzyFinder-windows-x64.msi -Algorithm SHA256`, replacing the filename with your MSI or ZIP.
Compare the hash with the entry in [SHA256SUMS.txt](https://github.com/rusty-win-tools/FuzzyFinder/releases/latest/download/SHA256SUMS.txt) from the same release.

Requires Windows 10 or 11 (x64 or ARM64), a graphics driver supporting OpenGL and read access to the chosen folders. No administrator rights required.

## Search

1. Drop folders into the window, or press **Ctrl+O** to pick one or more. Search while the index grows. **Stop** keeps the partial index; **F5** rebuilds it. Open **Folders** to review skipped paths, change ignore rules or remove roots without deleting anything.
2. Press **Ctrl+F** and type letters in order. For example, `rpt` can match `report.txt`. Exact names rank above fuzzy names, followed by matches in the root-relative path. Underlines show the matching characters. `#2` means the second folder in **Folders**. Use **Aa** for case-sensitive matching.
3. Choose files, folders or both. **Include** and **Exclude** accept case-insensitive globs separated by `;`. `*.rs;*.toml` matches names at any depth; `src/**` matches paths under `src`; `**/old/**` excludes contents of nested `old` folders. Exclusion wins. **Esc** resets filters or returns to Find.
4. Select with **Up/Down**, **Page Up/Down** or **Ctrl+Home/End** while searching. **F4** toggles the plain-text preview. **Ctrl+Shift+C** copies the full path to the Windows clipboard. **Enter** or **Reveal in Explorer** selects the item in its parent folder; it does not run or open the file. **Ctrl+B** toggles the sidebar.

## Scope and privacy

- No uploads, cloud search or telemetry. The index, roots and queries live in memory only. Appearance and the running-instance lock use `%LOCALAPPDATA%\Rusty\FuzzyFinder.WinUI`. Windows manages its own file picker, Explorer and clipboard history.
- Pick up to 32 local fixed, removable or RAM-drive roots. UNC and mapped network drives, reparse points (including junctions and symbolic links), offline placeholders, system entries, shell shortcuts, VCS metadata and ambiguous device names are skipped. A nested root is scanned separately. Filesystem changes require a rescan.
- Hidden/dot items and common caches or build directories such as `node_modules`, `target`, `build`, `dist` and `obj` are skipped by default. Local `.gitignore` and `.ignore` rules are read within each root only (UTF-8, up to 64 KiB and 1,024 lines each); no global Git settings are read. A skipped directory is not traversed. Filter globs cannot restore unindexed items.
- The in-memory index stops at 500,000 entries or about 96 MiB of relative names, with a depth limit of 96 folders per root. The best 1,000 matches are shown; narrow the query or choose smaller roots if needed. Queries and glob fields are limited to 256 characters each.
- Preview reads only the selected local file after a short delay, at most 32 KiB plus a truncation check, and displays up to 240 lines of UTF-8 or BOM-marked UTF-16. Binary or unsupported content is not rendered. Disable Preview before adding folders if content is sensitive.

## App updates

**App updates > Check for updates** compares this copy with the latest stable release on GitHub.
Turn on **Check automatically** for daily checks while the app is open and an in-app notice for each new version.
Checks are optional and off by default. They request only this app's public release address, never upload
your files or install anything. Check preferences and results are saved locally.

## Worksets and offline guide

Open **Worksets** from the sidebar or press **Ctrl+Alt+J**. Search page names,
saved worksets and the built-in guide. Press Enter to open the first matching page.
Choose **Build**, add pages in the order you use them, rearrange the steps and
save a named workset. Reopen it under **Saved** and choose a step to go there.
Press **Ctrl+Alt+J** again to pick up at the next step. A step changes the view;
it never automatically runs a command. Up to 24 worksets are stored locally in
`worksets.txt` alongside appearance settings.

To reuse inputs, drop them into the app first. **Attach last drop** adds up to
64 local paths to a draft. Saving records the paths in plain text, not the files
or unsaved changes. Review the list and use **Open inputs in this view** to send
it through the normal drop handler. Existing format and item limits still apply.
Removing a workset never removes source files.

From Hub or a shortcut, `FuzzyFinder.exe --handoff "C:\Example\input"` routes local
paths through the same import flow at startup. Use supported input types only.

## WinUI 3 and local builds

The Windows downloads use WinUI 3 and a local Rust engine. Settings and
Worksets live in `%LOCALAPPDATA%\Rusty\FuzzyFinder.WinUI`, separate from the classic app.

For a framework-dependent build, use the .NET 10 SDK, Windows App Runtime 2, stable Rust
for MSVC, Visual C++ tools and the Windows SDK:

```powershell
dotnet build .\winui\RustyFuzzyFinder.csproj -c Release -r win-x64 -p:Platform=x64
cargo test --locked --release --manifest-path .\winui\engine\Cargo.toml
```

Open `FuzzyFinder.exe` in the build output. Keep `rusty-fuzzyfinder-engine.exe` and
the other output files beside it. Press **Ctrl+Alt+J** for Worksets and help.

For a self-contained build, run `.\release.ps1` from the repository root.
It checks the Rust engine, publishes the WinUI project and verifies the ZIP
under `dist`. The root Cargo project also contains the classic interface.
GitHub Actions builds x64 and ARM64, checks the installers against the ZIPs,
and publishes both formats and checksums only for the PR merge at the tip of `main`.

## Build

Use current stable Rust (MSVC), Visual Studio C++ Build Tools and the Windows SDK including `rc.exe`. From PowerShell in this directory run `cargo test --locked` for synthetic fixture tests, then `.\release.ps1` for the native build and portable archive. For a different target, install its Rust MSVC target and corresponding Visual Studio tools, then pass `-Architecture arm64` or `-Architecture x64` to `.\release.ps1`. Building may require downloading dependencies; running the app does not.

### Build the Windows installer

From the repository root in PowerShell 7.3 or later, with the .NET 10 SDK:

```powershell
.\release.ps1 -Architecture x64
.\installer\build.ps1 -Architecture x64
```

Use `arm64` in both commands for Windows on Arm. The installer script restores WiX 5.0.2
in a temporary folder and checks every installed file against the ZIP before writing
the MSI to `dist`.
