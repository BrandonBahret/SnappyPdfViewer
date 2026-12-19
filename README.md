# Snappy PDF Viewer

[![.NET 8](https://img.shields.io/badge/.NET-8-blue?logo=dotnet)](https://dotnet.microsoft.com/)
[![WPF](https://img.shields.io/badge/WPF-Desktop-blueviolet?logo=windows)](https://learn.microsoft.com/en-us/dotnet/desktop/wpf/)
[![License: MIT](https://img.shields.io/badge/License-MIT-green.svg)](LICENSE)
[![PDFium / Docnet.Core](https://img.shields.io/badge/PDFium-Docnet.Core-6f42c1)](https://github.com/docnet-io/docnet)
[![Markdig](https://img.shields.io/badge/Markdig-CommonMark%2FGFM-orange)](https://github.com/xoofx/Markdig)

A lightweight, native Windows PDF & Markdown viewer built on **PDFium** (`Docnet.Core`) and a custom virtualized WPF canvas — designed to stay silky-smooth on large documents where browser PDF viewers stutter.

---

<p align="center">
  <img src="docs/screenshots/hero.png" alt="Snappy PDF Viewer — light reading mode with the virtualized thumbnail sidebar" width="860" />
  <br>
  <em>Light reading mode with the virtualized thumbnail sidebar.</em>
</p>

## Screenshots

<table>
  <tr>
    <td width="50%" align="center" valign="top">
      <img src="docs/screenshots/dark.png" alt="Dark Reading Mode" width="100%" />
      <br>
      <sub><b>Dark Reading Mode</b> — soft charcoal paper inversion, easy on the eyes.</sub>
    </td>
    <td width="50%" align="center" valign="top">
      <img src="docs/screenshots/chat.png" alt="Chat with Document" width="100%" />
      <br>
      <sub><b>Chat with Document</b> — questions answered from your PDF, with clickable page citations.</sub>
    </td>
  </tr>
</table>

## Table of Contents

- [Screenshots](#screenshots)
- [Features](#features)
- [How It Stays Snappy](#how-it-stays-snappy)
- [Requirements](#requirements)
- [Run It](#run-it)
- [Keyboard Shortcuts](#keyboard-shortcuts)
- [Semantic Search](#semantic-search)
- [Chat with Document](#chat-with-document)
- [State & Storage](#state--storage)
- [Project Structure](#project-structure)
- [Contributing](#contributing)
- [License](#license)

## Features

- **Drag-and-drop** any PDF onto the window
- **Recent Files & resume state** — remembers last-read page, zoom level, rotation, sidebar state, and dark reading mode per file
- **Dark Reading Mode** — soft charcoal paper inversion without harsh pure-black glare
- **Virtualized Thumbnail Sidebar** — lazy-loaded low-res previews on a separate cache budget
- **Find overlay** — compact top-right search (`Ctrl+F`), literal or Ollama semantic mode, keyboard navigation, and active PDF/Markdown text highlighting
- **Chat with document** — right-side chat panel (`Ctrl+Shift+C`) that answers questions about the open PDF or Markdown file using retrieved passages and a local Ollama chat model, with streaming answers and clickable page citations
- **Browser-style middle-click autoscroll** — drop a scroll anchor, move the pointer away to glide; farther = faster
- **Hand Panning** — hold `Space` + drag (or `Shift` + middle-drag) to pan
- **Double-click** toggles between Fit Width and 135% zoom
- **Performance overlay** — live FPS and frame-time graph, WPF/PDFium render timings, cache and render-queue stats
- **VSync toggle** — smooth vsync'd scrolling vs. decoupled high-res timer for lower latency

## How It Stays Snappy

- **Single-node virtualized viewport (`PdfCanvasControl`)** — draws only the pages intersecting the viewport inside `OnRender()` using `O(log N)` binary search over cumulative page offsets. No massive DOM or WPF `ItemsControl` visual tree.
- **Zero-copy raw BGRA rendering (`PdfDocumentEngine`)** — calls PDFium via `Docnet.Core` and feeds raw `BGRA32` pixels directly into frozen `BitmapSource` instances (no PNG/JPEG encode/decode overhead, safe cross-thread transfer).
- **Memory-bounded LRU cache + velocity-aware prefetching (`PageCacheService`)** — caps RAM at **256 MB** for high-res pages and **32 MB** for thumbnails. Prioritizes visible pages first, prefetches 4 pages ahead in your scroll direction (2 behind), and drops obsolete render jobs on fling-scroll or rapid zoom.
- **Instant cursor-anchored zoom** — `Ctrl + Wheel` immediately scales cached bitmaps via GPU under your cursor, then debounces crisp PDFium re-rasterization by 120 ms once zooming settles.
- **Kinetic scrolling locked to display refresh** — `CompositionTarget.Rendering` eases wheel/key scrolling smoothly and unsubscribes completely at rest (0% idle CPU).

## Keyboard Shortcuts

| Shortcut | Action |
| :--- | :--- |
| `Ctrl+O` | Open PDF |
| `Ctrl+F` | Find in document (`Enter` / `Shift+Enter` for next/prev) |
| `Ctrl+Shift+C` | Toggle the Chat with document panel |
| `Ctrl+Wheel` / `Ctrl++` / `Ctrl+-` | Zoom anchored at cursor |
| `Ctrl+0` / `Ctrl+1` / `Ctrl+2` | Actual size (100%) / Fit Width / Fit Page |
| `Ctrl+R` / `Ctrl+Shift+R` | Rotate clockwise / counter-clockwise |
| `Ctrl+D` | Toggle Dark Reading Mode |
| `Ctrl+B` | Toggle Thumbnail Sidebar |
| `G` | Jump to page number |
| `Space` + Drag / `Shift` + Middle-Drag | Hand pan |
| Middle-click | Start/stop browser-style autoscroll |
| `Shift+Wheel` | Horizontal scroll |
| `PageUp` / `PageDown` / `Home` / `End` | Navigate document |
| `F11` | Toggle Fullscreen |
| `Esc` | Close Find bar, chat panel, or exit Fullscreen |

## Semantic Search

Semantic search uses a local **Ollama** server. Start Ollama, press `Ctrl+F`, switch the search mode with the `Aa` button, enter the Ollama URL, and choose **Load models** to list installed models. Select a model to search; install one first with `ollama pull <model>` if the list is empty.

PDF text is grouped into overlapping, sentence-aware passages and embedded once per file/model. Embeddings are cached in memory and persisted locally per model under `%LocalAppData%\SnappyPdfViewer\embeddings\<model>\`, so they survive restarts; interrupted indexing resumes from the last saved batch. Results combine semantic and exact-term ranking and show up to ten distinct passages.

Literal search works without Ollama. Semantic search currently applies to PDFs; Markdown search remains literal.

## Chat with Document

Chat with document lets you ask natural-language questions about the open file in a chat-style panel. Start Ollama and open a PDF or Markdown file, then toggle the panel from the speech-bubble button on the right of the toolbar or with `Ctrl+Shift+C`.

1. Choose a **Chat** model (any installed Ollama chat model) and an **Index** model (the embedding model used for retrieval). Click **Load** to refresh the list from Ollama.
2. Type a question in the composer and press `Enter` (`Shift+Enter` inserts a newline), or pick one of the starter prompts.
3. Snappy retrieves the most relevant passages from the document, then streams an answer from your chosen chat model. Answers include clickable page chips (`p. N`) that jump to the cited page.

Everything runs locally — nothing leaves your machine. Chat requires a local Ollama server.

<p align="center">
  <img src="docs/screenshots/chat.png" alt="Chat with Document answering a question about the open PDF with clickable page citations" width="820" />
  <br>
  <em>Ask a question and get a grounded answer with clickable page citations.</em>
</p>

## State & Storage

Per-file state (last-read page, zoom, rotation, sidebar state, dark mode) is stored in:

```
%LocalAppData%\SnappyPdfViewer\state.json
```

Crash logs are written to:

```
%LocalAppData%\SnappyPdfViewer\crash.log
```

## Requirements

- **Windows** (x64)
- **.NET 8 SDK**
- **Ollama** (local) — only needed for semantic search and chat with document

## Run It

```bash
# Clone
git clone https://github.com/BrandonBahret/SnappyPdfViewer.git
cd SnappyPdfViewer

# Build & run
dotnet run -c Release

# Or pass a PDF path directly on launch
dotnet run -c Release -- "C:\path\to\document.pdf"
```

## Project Structure

```
SnappyPdfViewer/
├── App.xaml / App.xaml.cs           # App resources, theme, crash handling
├── MainWindow.xaml / MainWindow_xaml.cs  # Main shell & UI logic
├── Controls/                        # PdfCanvasControl, AutoScrollIndicator, FrameTimeGraph
├── Models/                          # PdfModels, ChatModels, DocumentTextSource, PdfNavigationHistory
├── Services/                        # PdfDocumentEngine, PageCacheService, Ollama services, etc.
├── app-icon.ico / app-icon.svg      # Application icon
├── docs/                            # Guides (e.g. CUSTOM_STYLES_GUIDE.md)
└── SnappyPdfViewer.csproj           # .NET 8 WPF project
```

## Contributing

Contributions are welcome! Feel free to open an issue or submit a pull request.

1. Fork the repo
2. Create a feature branch (`git checkout -b feature/your-feature`)
3. Commit your changes (`git commit -m "Add your feature"`)
4. Push to the branch (`git push origin feature/your-feature`)
5. Open a Pull Request

Please make sure the project builds cleanly with `dotnet build -c Release` before submitting.

## License

This project is licensed under the MIT License — see the [LICENSE](LICENSE) file for details.

---

Built with ❤️ and .NET 8 WPF. If you find Snappy useful, give it a ⭐!
