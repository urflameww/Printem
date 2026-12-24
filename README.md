# Printem

![Printem Hero](docs/printem-banner.png)

Open-source .NET 8 WPF print & imposition utility for Windows (`https://github.com/urflameww/Printem.git`).

Printem prepares slides, documents, images, and source files for clean physical printing or PDF export—featuring live before/after split preview, dark-slide ink cleanup, N-up imposition, prepress marks, preflight checks, and reusable presets.

---

## Preview & Demo

![Printem Live Demo](docs/printem-demo.gif)

<details>
<summary>Static UI screenshot (Before / After split preview)</summary>

![Printem Split Preview](docs/printem-ui.png)

</details>

---

## Download

| Build | Platform | Size | Requirements | Download |
|-------|----------|------|--------------|----------|
| **Standalone (`v1.0.1`)** | Windows x64 | `66.3 MB` | None (includes .NET 8 Runtime + PDFium) | [**Download `Printem.exe`**](https://github.com/urflameww/Printem/releases/latest/download/Printem.exe) |
| **Framework-Dependent** | Windows x64 | `7.2 MB` | [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/en-us/download/dotnet/8.0) | [Build from source](#build--publish) / [All Releases](https://github.com/urflameww/Printem/releases/latest) |

<details>
<summary>Release verification & why the standalone EXE is 66.3 MB</summary>

- **Latest Release:** [`v1.0.1`](https://github.com/urflameww/Printem/releases/tag/v1.0.1)
- **SHA-256 (`Printem.exe` standalone):** `4f5b190ae9e9ccfd161837e845e2a0b080fc1f5ce64578920eabe492644a2bcc`
- **Why 66.3 MB?** The standalone single-file build bundles the full .NET 8 CLR (`coreclr.dll` + base libraries), WPF (`PresentationFramework.dll`, `PresentationCore.dll`, DirectX shaders), Windows Forms tray support, and native `pdfium.dll` (`4.74 MB`) so it runs offline with zero setup. Building with `--self-contained false` produces a **`7.2 MB`** EXE if `.NET 8 Desktop Runtime` is already installed.

</details>

## Features

- **Dark-first, quiet workspace** — High-contrast `#0f0f0f` dark theme and matching `#f4f5f7` light theme with instant runtime switching.
- **Multi-format input** — Open or drag-and-drop PDFs, raster images, text/code/markdown files, and optional Office/HTML/XPS documents.
- **N-up imposition & scaling** — 1-up, 2-up, or 4-up per sheet with Fit to Paper, Fit to Printable Area, or Actual Size (100%), plus duplex long/short-edge support.
- **Raster & dark-slide cleanup** — Invert dark-background slides with configurable white-clip threshold, contrast, brightness, and grayscale conversion to save ink.
- **Prepress & guides** — Optional slide borders, crop marks, bleed marks, fold marks, bleed width, and duplex gutter offset, plus printable-margin and bleed overlays in the preview.
- **Before / After split preview** — Toggle split mode and drag the divider across the live sheet preview; zoom to fit, 100%, or pan freely.
- **Batch queue & presets** — Queue multiple files with virtualized sheet thumbnails, save/load/rename/overwrite/delete print presets, and run preflight warnings before printing.
- **Command palette & tray integration** — Searchable `Ctrl+K` command palette, optional close-to-tray behavior, and `--tray` startup flag.

---

## Supported Inputs

| Category | Extensions / Notes |
|----------|--------------------|
| **PDF** | `.pdf` (rendered locally via PDFium / Docnet, exported with PDFsharp) |
| **Images** | `.png`, `.jpg`, `.jpeg`, `.bmp`, `.tif`, `.tiff`, `.webp` |
| **Text / Code / Markdown** | `.txt`, `.md`, `.cs`, `.py`, `.js`, `.ts`, `.json`, `.xml`, `.yaml`, `.yml`, `.css`, `.html`, `.csv`, and common source files |
| **Optional Adapters** | **Office** (`.pptx`, `.docx`, etc. when Microsoft Office / LibreOffice adapter is available), **HTML** (`.html`, `.htm` via WebView2/browser adapter), **XPS** (`.xps`, `.oxps` on Windows) |

---

## Build & Publish

Requires **.NET 8 SDK** (`net8.0-windows`) on Windows.

```powershell
# Build Release
dotnet build -c Release

# Smallest single-file EXE (~7.2 MB, requires .NET 8 Desktop Runtime on target PC)
dotnet publish Printem.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true

# Self-contained single-file EXE (~66.3 MB, no .NET runtime required)
dotnet publish Printem.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true
```

Optional CLI arguments:
- `Printem.exe <file-path>` — Open a file directly on launch (or forward it to an already running tray instance).
- `Printem.exe --tray` — Start lazily in the Windows system tray with minimal background memory until a PDF is opened.

### Windows Integration (Optional, Per-User)
Under **App / Tray / Startup** (or `Ctrl+K` Command Palette):
- **Set Default PDF...** / **Register**: Registers `Printem.exe` under `HKCU` for `.pdf` (`Open with`, `App Paths`, and Windows Default Apps) and opens Windows Settings so you can set Printem as your default PDF opener without admin rights.
- **Launch at Windows startup** + **Start minimized in tray (lightweight)**: Opt-in startup via `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`. When hidden to tray, cached preview bitmaps are released and the process working set is trimmed.

---

## Keyboard Shortcuts

| Shortcut | Action |
|----------|--------|
| `Ctrl+O` | Open file(s) |
| `Ctrl+S` | Export imposed PDF |
| `Ctrl+P` | Print |
| `Ctrl+K` | Open command palette |
| `Ctrl+W` | Close active document / clear queue |
| `Ctrl+Q` | Quit Printem |
| `Esc` | Cancel active print or export job |
| `Left` / `Right` | Previous / Next preview sheet |

---

## Local Data & Configuration

All application settings, presets, and logs are stored locally under:

```text
%AppData%\Printem\
├── settings.json    # Window bounds, theme, last printer & job settings
├── presets.json     # Saved print presets
└── logs\            # Rolling diagnostic logs
```
