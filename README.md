# Snappy PDF Viewer

[![.NET 8](https://img.shields.io/badge/.NET-8-blue?logo=dotnet)](https://dotnet.microsoft.com/)
[![WPF](https://img.shields.io/badge/WPF-Desktop-blueviolet?logo=windows)](https://learn.microsoft.com/en-us/dotnet/desktop/wpf/)
[![License: MIT](https://img.shields.io/badge/License-MIT-green.svg)](LICENSE)

A fast, lightweight Windows reader for **PDFs and Markdown**: silky-smooth on large documents, with local AI search and chat built in.

<p align="center">
  <img src="docs/screenshots/hero.png" alt="Snappy PDF Viewer: light reading mode with the virtualized thumbnail sidebar" width="860" />
  <br>
  <em>Light reading mode with the virtualized thumbnail sidebar.</em>
</p>

## Screenshots

<table>
  <tr>
    <td width="50%" align="center" valign="top">
      <img src="docs/screenshots/dark.png" alt="Dark Reading Mode" width="100%" />
      <br>
      <sub><b>Dark Reading Mode</b>: soft charcoal paper inversion, easy on the eyes.</sub>
    </td>
    <td width="50%" align="center" valign="top">
      <img src="docs/screenshots/chat.png" alt="Chat with Document" width="100%" />
      <br>
      <sub><b>Chat with Document</b>: questions answered from your PDF, with clickable page citations.</sub>
    </td>
  </tr>
</table>

## Credits

Snappy PDF Viewer builds on these open source projects:

- **[PDFium](https://pdfium.googlesource.com/pdfium/)** (BSD-3-Clause, © The PDFium Authors) — Chromium's native PDF rendering engine.
- **[Docnet.Core](https://github.com/GowenGit/docnet)** by Modestas Petravicius (MIT) — .NET wrapper that bundles PDFium for rendering.
- **[PdfPig](https://github.com/UglyToad/PdfPig)** by UglyToad (Apache-2.0) — PDF structure parsing for table-of-contents / outline extraction and embedded-video annotations.
- **[Markdig](https://github.com/xoofx/Markdig)** by Alexandre Mutel (BSD-2-Clause) — CommonMark / GFM Markdown parsing.
- **[textglide](https://github.com/exezbcz/textglide)** by **[Ondřej Pulc](https://github.com/exezbcz)** (MIT, © 2026 Ondřej Pulc) — geometric PDF text selection, ported to C# in `Services/TextSelection/`.

See [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) for full third-party license notices.

## Highlights

- **Silky-smooth on big documents**: virtualized rendering keeps memory low and scrolling fluid, with no browser.
- **Chat with document**: ask questions about the open PDF or Markdown file and get streamed answers with clickable page citations. Works with local Ollama or your own API provider. Click any answer to inspect the retrieved chunks and exact prompt.
- **Search that understands meaning**: instant literal find, plus optional semantic search.
- **Embedded PDF video**: play videos embedded in PDF pages inline, with seeking, speed, volume, expanded view, and fullscreen.
- **Dark Reading Mode**: soft charcoal paper inversion for long sessions.
- **Thumbnail sidebar**: lazy-loaded page previews that stay quick in long files.
- **Feels native in the hand**: zoom where you point, kinetic scrolling, middle-click autoscroll, hand panning, and fullscreen.
- **Picks up where you left off**: remembers page, zoom, rotation, sidebar, and dark-mode choices per file, plus recent files.
- **Markdown too**: clean GFM rendering with customizable themes.

## Quick Start

You'll need **Windows (x64)** and the **.NET 8 SDK**. Ollama is optional: only needed for semantic search and chat when no official API provider is configured. AI providers can be configured in Settings or via environment variables (`SNAPPY_LLM_*`, `SNAPPY_EMBEDDING_*`, `SNAPPY_DECISION_*`, `OPENAI_API_KEY`, `GEMINI_API_KEY`, `OLLAMA_API_KEY`).

```bash
git clone https://github.com/BrandonBahret/SnappyPdfViewer.git
cd SnappyPdfViewer

dotnet run -c Release

# Or open a file right away
dotnet run -c Release -- "C:\path\to\document.pdf"
```

### Handy shortcuts

| Shortcut | Action |
| :--- | :--- |
| `Ctrl+O` | Open a document |
| `Ctrl+F` | Find in document |
| `Ctrl+D` | Toggle Dark Reading Mode |
| `Ctrl+B` | Toggle the thumbnail sidebar |
| `Ctrl+Shift+C` | Toggle Chat with document |
| `F11` | Toggle fullscreen |
| `Space` / `←` `→` / `↑` `↓` / `M` / `F` / `Esc` | Embedded video: play/pause, seek, volume, mute, expanded fullscreen, close |

## Learn More

- **[Technical Reference](docs/TECHNICAL.md)**: architecture, performance notes, full shortcut list, Ollama setup, storage, and project layout.
- **[Custom Markdown Styles Guide](docs/CUSTOM_STYLES_GUIDE.md)**: theme your Markdown reading experience.
- **[MIT License](LICENSE)**
