# Snappy PDF Viewer

[![.NET 8](https://img.shields.io/badge/.NET-8-blue?logo=dotnet)](https://dotnet.microsoft.com/)
[![WPF](https://img.shields.io/badge/WPF-Desktop-blueviolet?logo=windows)](https://learn.microsoft.com/en-us/dotnet/desktop/wpf/)
[![License: MIT](https://img.shields.io/badge/License-MIT-green.svg)](LICENSE)

A fast, lightweight Windows reader for **PDFs and Markdown**: silky-smooth on large documents where browser viewers stutter, with local AI search and chat built in.

<p align="center">
  <img src="docs/screenshots/hero.png" alt="Snappy PDF Viewer: light reading mode with the virtualized thumbnail sidebar" width="860" />
  <br>
  <em>Light reading mode with the virtualized thumbnail sidebar.</em>
</p>

## Highlights

- **Silky-smooth on big documents**: a virtualized canvas draws only what's on screen, with memory kept in check. No browser, no stutter.
- **Chat with document**: ask questions about the open PDF or Markdown file and get streamed answers with clickable page citations, powered by local Ollama or configured official APIs (Ollama Cloud, OpenAI-compatible, Google Gemini). The chat model has one tool, `get_context_from_document`, so it can retrieve only the passages it needs and answer conversational follow-ups directly; models that cannot call tools fall back to retrieving context with your question. Outlined PDFs can be scoped to the current chapter or section. Click any answer to inspect the retrieved chunks, their retrieval and decision-model scores, and the exact prompt that was sent. Local mode keeps everything on your machine.
- **Search that understands meaning**: instant literal find, plus optional semantic search that ranks passages by meaning, not just keywords.
- **Embedded PDF video**: click videos embedded inside PDF pages (RichMedia, Movie, or Screen annotations) to play them inline right on the page in a built-in flat player, with seeking, volume, playback speed, an expanded view, and fullscreen-no external player required. Inline video follows Dark Reading Mode, Soft Paper, and the focus band so it stays visually consistent with the surrounding page.
- **Dark Reading Mode**: soft charcoal paper inversion, easy on the eyes for long sessions.
- **Thumbnail sidebar**: lazy-loaded page previews that stay quick even in long files.
- **Feels native in the hand**: zoom where you point, kinetic scrolling that glides, optional browser-style middle-click autoscroll, hand panning, and fullscreen.
- **Picks up where you left off**: remembers your page, zoom, rotation, sidebar and dark-mode choices per file, plus recent files.
- **Markdown too**: clean GFM rendering with customizable themes.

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

## Credits

Geometric PDF text selection is ported from **[textglide](https://github.com/exezbcz/textglide)** by **[Ondřej Pulc](https://github.com/exezbcz)**, used under the MIT License (© 2026 Ondřej Pulc). Snappy's C# implementation in `Services/TextSelection/` adapts textglide's layout, caret, highlight silhouette, keyboard and clean-text algorithms to WPF and PDFium.

## Learn More

- **[Technical Reference](docs/TECHNICAL.md)**: architecture, performance notes, full shortcut list, Ollama setup, storage, and project layout.
- **[Custom Markdown Styles Guide](docs/CUSTOM_STYLES_GUIDE.md)**: theme your Markdown reading experience.
- **[MIT License](LICENSE)**
