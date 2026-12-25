<div align="center">

<a href="https://github.com/hgbulut/dilim/releases/latest">
  <img src="docs/media/hero-banner.png" alt="Dilim — Local File Converter, Radial Menu & Quick Preview for Windows" width="100%" />
</a>

<br />

**Convert, preview, compare and edit files right from File Explorer, Desktop, or RustyFiles — 100% locally, with zero cloud uploads.**

<p>
  <a href="https://github.com/hgbulut/dilim/releases/latest">
    <img src="https://img.shields.io/github/v/release/hgbulut/dilim?style=for-the-badge&color=F35B28&label=Latest" alt="Latest release" />
  </a>
  <a href="https://github.com/hgbulut/dilim/releases">
    <img src="https://img.shields.io/github/downloads/hgbulut/dilim/total?style=for-the-badge&color=282B29&label=Downloads" alt="Total downloads" />
  </a>
  <a href="LICENSE">
    <img src="https://img.shields.io/github/license/hgbulut/dilim?style=for-the-badge&color=0F7A5A" alt="MIT License" />
  </a>
  <img src="https://img.shields.io/badge/Windows-x64-282B29?style=for-the-badge&logo=windows11&logoColor=white" alt="Windows x64" />
  <img src="https://img.shields.io/badge/Offline-100%25%20Local-F35B28?style=for-the-badge" alt="100% Local & Offline" />
</p>

<p>
  <strong>
    <a href="https://github.com/hgbulut/dilim/releases/latest/download/Dilim-Setup.exe">Download Setup (.exe)</a>
    &nbsp;·&nbsp;
    <a href="https://github.com/hgbulut/dilim/releases/latest/download/Dilim-Portable.zip">Download Portable (.zip)</a>
    &nbsp;·&nbsp;
    <a href="https://github.com/hgbulut/dilim/releases">All Releases</a>
    &nbsp;·&nbsp;
    <a href="CHANGELOG.md">Changelog</a>
  </strong>
</p>

<p>
  <strong>English</strong> · <a href="README.tr.md">Türkçe</a> · <a href="README.zh-CN.md">中文</a> · <a href="README.ko.md">한국어</a> · <a href="docs/DILIM-REHBER.md">Türkçe Rehber</a>
</p>

</div>

---

## See It in Action

<table>
  <tr>
    <td width="47%" valign="top">
      <img src="docs/media/demo-pie.gif" alt="Dilim Radial Pie Menu with 3D Tab Flip" width="100%" />
      <p align="center">
        <strong>Tactile Radial Pie Menu (<code>Ctrl + Alt + Space</code>)</strong><br />
        Pick a slice with your mouse or keys <code>1–9</code>. Press <code>Tab</code> (or scroll the wheel) to flip between <strong>Convert</strong> and <strong>Tools</strong>.
      </p>
    </td>
    <td width="53%" valign="top">
      <img src="docs/media/demo-preview.gif" alt="Dilim Instant Space Quick Preview across Photo, CAD, 3D, PDF and Code" width="100%" />
      <p align="center">
        <strong>Instant Quick Preview (<code>Space</code>)</strong><br />
        Press <code>Space</code> on any selected file — photos, AutoCAD <code>.dwg</code>/<code>.dxf</code>, 3D <code>.stl</code>/<code>.skp</code>, Word <code>.doc</code>/<code>.docx</code>, PDFs, media, archives & syntax-highlighted code.
      </p>
    </td>
  </tr>
</table>

---

## Why Dilim?

- **One radial menu for everything** — Select files in Windows Explorer, on the Desktop, or in **RustyFiles** (including RustyFiles' Desktop Cover) and press `Ctrl + Alt + Space`. Nothing selected but an image on your clipboard? Dilim converts or opens a tool on your clipboard image directly into the active folder.
- **Instant `Space` quick preview** — Inspect photos, multi-page PDFs, Word `.doc`/`.docx`, CAD `.dwg`/`.dxf`, SketchUp `.skp`, interactive 3D `.stl`/`.obj`/`.glb`, videos, audio, spreadsheets, archives, and source code without launching heavy apps. Browse adjacent files with arrow keys.
- **Visual studio tools with live preview** — Every built-in tool opens in its own clean window with real-time feedback: Side-by-Side Image Compare, Crop, Edit, Annotate, Face/Text Redact, Collage, Smart/Flatten PDF Size Reducer, PDF Page Organizer, Video Trim/Crop/Speed/Compress, Audio Trim/Normalize/Visualizer, and a persistent Floating Shelf.
- **100% local, private & open source** — Zero cloud uploads, zero accounts, zero telemetry. Optional engines (FFmpeg, 7-Zip) are fetched from checksum-pinned upstream releases, and original files are always preserved by default.

---

## Built-in Visual Tools

<div align="center">
  <img src="docs/media/showcase-tools.png" alt="Dilim Visual Tools — Side-by-Side Image Compare and Crop Image" width="100%" />
</div>

<br />

| Area | Built-in Tools |
| :--- | :--- |
| **Photos & Graphics** | **Compare** (side-by-side, stacked, or layered with synchronized zoom/pan), **Crop**, **Edit**, **Annotate**, **Redact** (auto face/text detection), **Collage**, **Remove background**, **Trace to SVG**, **Metadata** |
| **PDF** | **Reduce size** (Smart or Flatten, 5 levels, real measured size & quality meter, target-MB fitting), **Organize pages**, **Merge**, **Split**, **Long image**, **DOCX / PPTX / EPUB / Markdown**, **Building permit sheets** (Türkiye: one PDF/A file per sheet, named as the regulation asks) |
| **Video & Audio** | H.264 / HEVC / AV1 / VP9 with CRF, FPS, scale, rotation, hardware encoding & custom FFmpeg flags; **Trim**, **Crop**, **Split**, **Join**, **Speed**, **Frames**, **Redact**, **Target-size compress**, **Audio normalize**, **Visualizer**, **Bleep**, independent tempo & pitch |
| **Workflow & Files** | **Floating Shelf** (persists across restarts), **Watch Folders** (automatic background conversion), **Batch Queue & History**, **Editable Pie Profiles**, **FileConverter XML preset import** |

---

## 18 Format Categories · Light & Dark · 9 Languages

<div align="center">
  <img src="docs/media/showcase-app.png" alt="Dilim Main Window in Light and Dark Themes showing 18 Format Categories" width="100%" />
</div>

<br />

| Category | Example Formats |
| :--- | :--- |
| **Images & Vector** | `PNG`, `JPG`, `WEBP`, `AVIF`, `HEIC`, `TIFF`, `BMP`, `ICO`, `GIF`, `JXL`, `SVG`, `EPS`, `PSD`, Camera RAW |
| **CAD & 3D Models** | `DWG`, `DXF`, `SKP` (SketchUp), `STL`, `OBJ`, `GLB`, `GLTF`, `FBX`, `3MF`, `PLY` |
| **Documents & Office** | `PDF`, `DOC`, `DOCX`, `RTF`, `ODT`, `PPTX`, `XLSX`, `CSV`, `HWP`, `HWPX`, `EPUB`, `KEPUB`, `Markdown`, `HTML`, `EML`, `MSG` |
| **Video, Audio & Subtitles** | `MP4`, `MKV`, `MOV`, `WEBM`, `AVI`, `MP3`, `FLAC`, `WAV`, `AAC`, `OGG`, `OPUS`, `M4A`, `SRT`, `ASS`, `VTT` |
| **Archives, Fonts & Data** | `ZIP`, `7Z`, `RAR`, `TAR`, `GZ`, `TTF`, `OTF`, `WOFF2`, `JSON`, `YAML`, `XML`, `GeoJSON`, `Shapefile`, `GPX`, `KML` |

Available in **9 languages**: English, Türkçe, Español, हिन्दी, 日本語, 한국어, Polski, Русский, and 简体中文 — with automatic Light / Dark / Custom theme support.

---

## Shortcuts & File Manager Support

| Shortcut | Action |
| :--- | :--- |
| **`Space`** | Open or close **Quick Preview** on the selected file (hold `Space` to peek; use arrow keys to browse) |
| **`Ctrl + Alt + Space`** | Open the **Convert** radial pie menu (or convert a clipboard image into the open folder) |
| **`Ctrl + Alt + T`** | Open the **Tools** radial pie menu directly |
| **`Ctrl + Alt + A`** | Open **File Actions** (Shelf, Quick Preview, Rename, Copy path, Archive…) |
| **`Tab`** / **Scroll Wheel** | Flip an open pie menu between its **Front** and **Back** faces |
| **`1–9`** / **`Esc`** | Trigger a slice by number / close the pie or preview |

> **Works seamlessly with Windows File Explorer, Windows Desktop, and RustyFiles (both folder tabs and Desktop Cover).**  
> If you use RustyFiles, enable **Settings › Advanced › "Let scripts read the open folders"** and disable RustyFiles' built-in DirectLook if you want Dilim to handle `Space`. Dilim's **Shortcuts › Quick preview** card monitors this automatically and alerts you of any conflicts.

---

## Install & Quick Start

1. Download and run **[`Dilim-Setup.exe`](https://github.com/hgbulut/dilim/releases/latest/download/Dilim-Setup.exe)** (self-contained — no separate `.NET` runtime needed), or extract **[`Dilim-Portable.zip`](https://github.com/hgbulut/dilim/releases/latest/download/Dilim-Portable.zip)** and launch `Dilim Başlat.vbs`.
2. On first run, optionally pick **FFmpeg** (video/audio) and **7-Zip** (archives). Engines are downloaded once from checksum-verified official releases; afterwards all conversions run completely offline.
3. Select any file in Explorer, Desktop, or RustyFiles and press **`Space`** to preview or **`Ctrl + Alt + Space`** to slice.

- **Installed settings:** `%APPDATA%\Dilim` · **Downloaded engines:** `%LOCALAPPDATA%\Dilim\engines` · **Portable data:** local `data\` folder beside the executable.
- **Target platform:** Windows x64 (validated release). Binaries are currently unsigned (Windows SmartScreen may show an initial prompt on first download; verify against `SHA256SUMS.txt` in each release).

---

<details>
<summary><strong>Develop, Test & Package from Source</strong></summary>

<br />

Requires Windows x64, the .NET SDK pinned in `global.json`, Git, and PowerShell 7:

```powershell
./build/fetch-fonts.ps1
dotnet build Dilim.slnx
./build/fetch-engines.ps1 -Only ffmpeg,7zip
./build/build-dilim-release.ps1 -RepositoryUrl https://github.com/hgbulut/dilim
./build/check-dilim-installer.ps1
```

`Releases/` receives Setup, Portable ZIP, application source ZIP, and `SHA256SUMS.txt`. User settings, logs, caches, and generated test media are excluded. The default public build fetches optional engines separately; before redistributing an offline `-BundleEngines` bundle, satisfy the exact corresponding-source/license obligations in [OPEN-SOURCE.md](OPEN-SOURCE.md).

See also: [Release & Build Guide](docs/DILIM-RELEASE.md) · [Validation Notes](docs/DILIM-VALIDATION.md) · [Architecture](docs/ARCHITECTURE.md) · [Contributing](CONTRIBUTING.md)

</details>

---

## License & Attribution

Dilim is open-source software licensed under the **[MIT License](LICENSE)**.  
See [OPEN-SOURCE.md](OPEN-SOURCE.md) and [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) for dependency and optional engine licenses. FileConverter's XML preset format is supported as a compatibility reference; its GPL source code is not incorporated into Dilim.
