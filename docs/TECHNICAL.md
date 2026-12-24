# Snappy PDF Viewer: Technical Reference

The deep dive behind [Snappy PDF Viewer](../README.md): how it stays fast, full feature details, the complete shortcut list, and the project layout.

## Table of Contents

- [How It Stays Snappy](#how-it-stays-snappy)
- [AI Providers](#ai-providers)
- [Find & Semantic Search](#find--semantic-search)
- [Chat with Document](#chat-with-document)
- [Embedded PDF Video](#embedded-pdf-video)
- [Keyboard Shortcuts](#keyboard-shortcuts)
- [State & Storage](#state--storage)
- [Requirements & Build](#requirements--build)
- [Project Structure](#project-structure)
- [Contributing](#contributing)
- [Dependencies & Credits](#dependencies--credits)

## How It Stays Snappy

- **Single-node virtualized viewport (`PdfCanvasControl`)**: draws only the pages intersecting the viewport inside `OnRender()` using `O(log N)` binary search over cumulative page offsets. No massive DOM or WPF `ItemsControl` visual tree.
- **Zero-copy raw BGRA rendering (`PdfDocumentEngine`)**: calls PDFium via `Docnet.Core` and feeds raw `BGRA32` pixels directly into frozen `BitmapSource` instances (no PNG/JPEG encode/decode overhead, safe cross-thread transfer).
- **Memory-bounded LRU cache + velocity-aware prefetching (`PageCacheService`)**: caps RAM at **256 MB** for high-res pages and **32 MB** for thumbnails. Prioritizes visible pages first, prefetches 4 pages ahead in your scroll direction (2 behind), and drops obsolete render jobs on fling-scroll or rapid zoom.
- **Live dark-mode slider previews (`DarkFilterProcessor`, `PdfDocumentEngine`)**: while dark mode is active an unfiltered raw page raster is kept alongside the filtered bitmap (half the page-cache budget, capped at 128 MB). Moving a brightness, text or warmth slider re-tones those cached pixels with an AVX2/table-driven transform immediately instead of re-rasterizing through PDFium; obsolete filter variants are pruned, and state writes plus thumbnail refreshes are debounced until the drag settles.
- **Instant cursor-anchored zoom**: `Ctrl + Wheel` immediately scales cached bitmaps via GPU under your cursor, then debounces crisp PDFium re-rasterization by 120 ms once zooming settles.
- **Kinetic scrolling locked to display refresh**: `CompositionTarget.Rendering` eases wheel/key scrolling smoothly and unsubscribes completely at rest (0% idle CPU).
- **Performance overlay**: optional live FPS and frame-time graph, WPF/PDFium render timings, cache and render-queue stats, plus scroll state and velocity. Enable it in **Settings → Performance & Cache** (or the quick settings popover).
- **VSync toggle**: **Settings → Performance & Cache** (or the quick settings popover). On (default): smooth spring scrolling and auto-scroll tick on WPF's vsync'd `CompositionTarget.Rendering` clock. Off: PDF canvas animation runs on a 1 ms high-resolution waitable timer, decoupled from the composition clock so WPF can render as fast as it is able (lower latency, higher frame rate, may tear). Markdown rendering always stays on the vsync'd clock because `FlowDocumentScrollViewer` can only lay out once per WPF frame. The overlay header shows `VSYNC ON` / `VSYNC OFF`.

## AI Providers

Each model role is configured independently in **Settings → Chat → AI providers**:

| Role | Used by | Providers |
| :--- | :--- | :--- |
| **LLM / Chat** | streamed chat answers | Ollama local, Ollama Cloud, OpenAI-compatible, Google Gemini |
| **Embedding** | semantic search and chat retrieval | Ollama local, Ollama Cloud, OpenAI-compatible, Google Gemini |
| **Decision** | optional relevance filtering | Ollama local/cloud System One (`/v1/systemone`), Gemini Decisions API (`/v1beta/decisions`, `gemini-decision-*`), OpenAI-compatible JSON scored by a chat model |

- **Ollama** remains the default and needs no API key. **Ollama Cloud** uses the same native `/api/chat`, `/api/embed`, `/api/tags` endpoints at `https://ollama.com` with a bearer `OLLAMA_API_KEY`, and System One at `https://ollama.com/v1/systemone`.
- **OpenAI-compatible** uses a base URL ending in `/v1` (for example `https://api.openai.com/v1`) with `/chat/completions` SSE streaming, `/embeddings`, and `/models`. Decision scoring asks the configured chat model for a JSON `{"scores":[...]}` response, retrying without `response_format` on providers that reject it.
- **Google Gemini** uses `x-goog-api-key` with `/v1beta/models/{model}:streamGenerateContent?alt=sse`, `/v1beta/models/{model}:batchEmbedContents`, and `/v1beta/decisions`. The default decision model is `gemini-decision-2`.
- Saved API keys are encrypted with Windows DPAPI (current-user scope) before being written to `state.json`. Keys are never committed to source control.
- Optional environment fallbacks are checked when the matching Settings field is blank. Per-role variables use the prefixes `SNAPPY_LLM_`, `SNAPPY_EMBEDDING_`, and `SNAPPY_DECISION_` with suffixes `PROVIDER`, `ENDPOINT` (or `BASE_URL`), `API_KEY`, `MODEL`, and `DIMENSIONS` (embedding). Provider-standard fallbacks are `OPENAI_API_KEY`, `OPENAI_BASE_URL`, `GEMINI_API_KEY` / `GOOGLE_API_KEY`, `GEMINI_BASE_URL`, and `OLLAMA_API_KEY`.
- Example: `SNAPPY_LLM_PROVIDER=google`, `SNAPPY_LLM_MODEL=gemini-2.5-flash`, `GEMINI_API_KEY=...` configures chat while embeddings and decision scoring can stay on local Ollama.

## Find & Semantic Search

Semantic search uses the configured **Embedding** provider. With local **Ollama**, start Ollama, press `Ctrl+F`, switch the search mode with the `Aa` button, enter the Ollama URL, and choose **Load models** to list installed models. Select a model to search; install one first with `ollama pull <model>` if the list is empty. For cloud providers, configure the provider, endpoint, API key, and model in **Settings → Chat → AI providers**, then choose **Load models**.

PDF text is grouped into overlapping, sentence-aware passages and embedded once per file/model. Embeddings are cached in memory for repeat queries and persisted locally per model under `%LocalAppData%\SnappyPdfViewer\embeddings\<model>\`, so they survive restarts; interrupted indexing resumes from the last saved batch. Passages are embedded as plain text; EmbeddingGemma's published prompt prefixes were benchmarked and lowered retrieval accuracy once dense and exact-term scores are fused, so they are not applied. Results combine semantic and exact-term ranking and show up to ten distinct passages; their order is relative relevance, not a confidence score. With Ollama, only models whose capability list includes `embedding` are offered for indexing; cloud provider lists are filtered by capabilities or model name and can always be entered manually in Settings.

Literal search works without Ollama. Semantic search currently applies to PDFs; Markdown search remains literal.

## Chat with Document

Chat with document lets you ask natural-language questions about the open file in a chat-style panel. Start Ollama and open a PDF or Markdown file, then toggle the panel from the speech-bubble button on the right of the toolbar or with `Ctrl+Shift+C`.

1. Choose a **Chat** model and an **Index** model (the embedding model used for retrieval). Both can be changed from the chat panel or from **Settings → Chat**; the picker defaults to the benchmark-recommended `gemma4:e2b` chat model and `embeddinggemma-2:740m` index model. The lists are filtered by Ollama's reported capabilities: only chat-capable (`completion`) models appear as chat models and only `embedding` models appear as index models. Click **Load** to refresh the list from Ollama.
2. Type a question in the composer and press `Enter` (`Shift+Enter` inserts a newline), or pick one of the starter prompts.
3. Snappy offers the chat model a single tool, `get_context_from_document`. The model decides whether it needs the document, searches with a focused query when it does, and can answer greetings, follow-ups, or conversational asides directly without retrieving anything. When the model requests context, Snappy retrieves the most relevant passages with the same chunking, embedding cache, and hybrid ranking used by semantic search, then feeds the excerpts back to the model. Models that cannot call tools (or endpoints that reject tool definitions) automatically fall back to retrieving context with the user's question, which is the classic grounded prompt. For Markdown files, fenced and indented code blocks are skipped during indexing so source listings are not retrieved as prose (inline code stays). While a large document is being indexed for the first time, a progress card shows the current stage. Chat requests send `think: false` by default so thinking-capable models answer directly instead of spending tens of seconds (or their whole token budget) on a reasoning trace. When a PDF has an outline, the chat panel asks whether to consider the **entire PDF** or just the **current outline section**; the active section runs from its bookmark to the next bookmark at the same or a higher level (so a chapter includes its subsections). The **Scope** selector in the chat panel settings switches between them at any time for subsequent questions, indexing and caching each section range separately while keeping original PDF page citations.
4. Answers are grounded in the retrieved excerpts. PDF answers include clickable page chips (`p. N`) that jump to the cited page; Markdown documents show a `Document` chip. Use **Stop** to cancel at any time.
5. Click an assistant response (or its **Inspect** link) to open an inline breakdown of what went into the answer: which tool queries the model ran (or why it fell back to question-based retrieval), every retrieved chunk with its dense, BM25 lexical, and fused retrieval scores; the decision model's relevance score and approval verdict against the active threshold (or why filtering was skipped/failed); whether the chunk was sent, truncated by the context budget, filtered out, or dropped; the context-budget usage; and the full prompt messages sent to the chat model, including tool calls and tool results.

**Settings → Chat** exposes the benchmarked tuning. The defaults mirror the measured production configuration: thinking off, temperature `0.8` (Ollama's default), 6 retrieved excerpts, a 9,000-character context budget, 8 conversation-history messages, excerpt titles not prepended, and no extra instructions. Selecting a chat model in the chat panel applies that model's preset automatically: standard models use the benchmark defaults, while small `granite4:350m` gets guardrails derived from its observed benchmark failure modes (temperature `0.2`, 4 excerpts within 6,000 chars, 4 history messages, and strict citation/refusal instructions for its 4K context). The small-model preset is a heuristic guardrail rather than a separately measured sweep; the defaults above are the measured configuration. Every value remains editable, **Apply recommended settings for this model** reapplies the selected model's preset, and **Return to Chat defaults** restores the global benchmark defaults. Chat tuning and the selected models are persisted in `state.json`; state from older versions is migrated to the preset for the saved model.

The panel remembers separate conversations per open document for the current session, keeps the selected models, provider settings, open/closed state, width, and chat tuning in `state.json`. The chat panel is resizable from 320 DIPs up to 50% of the window width so the document always keeps half the window, and bubbles plus message, inspector, and composer typography scale smoothly with the panel width so wider layouts use their space while line lengths stay readable. Embeddings are reused from the semantic-search cache, so a document already indexed for search answers immediately. Local Ollama keeps everything on your machine; cloud providers send retrieval and chat requests to the provider you configured.

Model and retrieval benchmarks behind these choices are summarized in [model-benchmark.html](benchmark/model-benchmark.html).

<p align="center">
  <img src="screenshots/chat.png" alt="Chat with Document answering a question about the open PDF with clickable page citations" width="820" />
  <br>
  <em>Ask a question and get a grounded answer with clickable page citations.</em>
</p>

## Embedded PDF Video

PDFs can carry video inside page annotations. Snappy detects `RichMedia`, `Movie`, and `Screen` annotations by walking the page tree's `/Annots` dictionaries with **PdfPig** while `PdfDocumentEngine` handles rendering via PDFium. On document open, annotations are scanned asynchronously; visible video regions get a flat play badge drawn directly in `PdfCanvasControl`, and clicking one plays the video **inline, directly over the annotation rectangle on the page**.

- **Inline by default**: the `VideoPlayerControl` is hosted in a clipped overlay layer above `PdfCanvasControl` and follows the page rect through scroll, zoom, rotation, and window resize (using a render transform while scrolling so the PDF viewport stays smooth). Its controls are responsive: secondary buttons collapse when the annotation rect is small. Scrolling the video completely off-screen pauses playback so audio does not continue from an off-screen page.
- **Expanded view**: the inline player's expand button (or double-click) opens the same player in a centered modal at the current position; the fullscreen button or `F` opens it fullscreen. Closing the expanded view returns to the inline player at the same position and play/pause state.
- **Extraction and caching**: the annotation's media stream is decoded through its PDF filters (for example `FlateDecode`) on a background thread and written to `%LocalAppData%\SnappyPdfViewer\embedded-videos\<hash>.<ext>`, keyed by the PDF path, size, modification time, and annotation identity. Subsequent clicks reuse the cached file instantly.
- **Playback**: WPF's `MediaElement` (Windows Media Foundation) handles H.264/MP4 and other codecs supported by Windows. The player includes a thin seek bar, 10-second skip buttons, play/pause, playback speed, volume/mute, expand, fullscreen, retry, and an **Open in default player** fallback if Windows cannot decode the stream.
- **Reading-filter parity**: embedded video frames are toned by a pixel shader (`ReadingFilterEffect` / `Controls/ReadingFilter.hlsl`) that mirrors the CPU page transforms in `DarkFilterProcessor` and `SoftPaperProcessor`, including the deterministic 256×256 Soft Paper grain tile. Dark Reading Mode presets/sliders and Soft Paper strength, warmth, paper level, and grain update the video live, and the Soft Paper focus band is composited over the inline player rect so the video and its controls receive the same reading-band dimming as the page. The filter is disabled automatically in plain light mode.
- **Integrated into the reading flow**: `Esc` closes the inline player (or exits fullscreen / closes the expanded view), media handles are released when switching documents or closing the window, and focus returns to the PDF canvas. A decode/extraction failure shows a clear inline error instead of failing silently.
- **Scope**: only videos embedded in an open PDF are played; standalone video files are not opened as documents.

## Keyboard Shortcuts

| Shortcut | Action |
| :--- | :--- |
| `Ctrl+O` | Open PDF |
| `Ctrl+F` | Find in document (`Enter` / `Shift+Enter` for next/prev) |
| `Ctrl+Shift+C` | Toggle the Chat with document panel |
| `Enter` / `Shift+Enter` | In the chat composer: send / insert a new line |
| `Ctrl+Wheel` / `Ctrl++` / `Ctrl+-` | Zoom anchored at cursor |
| `Ctrl+0` / `Ctrl+1` / `Ctrl+2` | Actual size (100%) / Fit Width / Fit Page |
| `Ctrl+R` / `Ctrl+Shift+R` | Rotate clockwise / counter-clockwise |
| `Ctrl+D` | Toggle Dark Reading Mode |
| `Ctrl+B` | Toggle Thumbnail Sidebar |
| `G` | Jump to page number |
| `Space` + Drag | Hand pan |
| Middle-drag | Grab the page and pan (works at any zoom; flick to glide like touch scrolling) |
| Middle-click (Markdown) | Start/stop browser-style autoscroll (only when enabled in Settings) |
| `Shift+Wheel` | Horizontal scroll |
| `PageUp` / `PageDown` / `Home` / `End` | Navigate document |
| `F11` | Toggle Fullscreen |
| `Esc` | Close Find bar, chat panel, inline/expanded embedded video (or exit video fullscreen), or app Fullscreen |
| `Space` / `K` | While an embedded video is focused/open: play or pause |
| `←` / `→` | While an embedded video is focused/open: seek back / forward 10 seconds |
| `↑` / `↓` | While an embedded video is focused/open: volume up / down |
| `M` / `F` | While an embedded video is focused/open: mute / open expanded fullscreen (or toggle fullscreen in expanded view) |

### Other interactions

- **Drag-and-drop** any PDF onto the window
- **Double-click** toggles between Fit Width and 135% zoom
- **Grab panning (PDF)**: press and hold the middle mouse button to grab the page and drag it directly, at any zoom level, like a touch screen; releasing while moving glides to a stop. `Space` + left drag does the same.
- **Browser-style middle-click autoscroll (Markdown)**: middle-click in a Markdown document to drop a scroll anchor, then move the pointer away from it to scroll in that direction; the farther you move, the faster it glides. Click again, scroll the wheel, or press `Esc` to stop. Auto-scroll is opt-in: enable it in **Settings → Auto-Scroll** to show the toolbar button and activate the `A` shortcut and middle-click gesture.
- **Embedded video**: click a video embedded in a PDF page to play it inline over the annotation rectangle. The play badge becomes a hand cursor on hover; the filename appears in a small chip while hovering. Use the expand button or double-click for the expanded view, or the fullscreen button/`F` for fullscreen.
- **Resume state**: remembers last-read page, zoom level, rotation, sidebar state, and dark reading mode per file.

## State & Storage

Per-file state, chat tuning, provider settings, and DPAPI-encrypted API keys are stored in:

```
%LocalAppData%\SnappyPdfViewer\state.json
```

Crash logs are written to:

```
%LocalAppData%\SnappyPdfViewer\crash.log
```

Semantic-search / chat embeddings are persisted per model under:

```
%LocalAppData%\SnappyPdfViewer\embeddings\<model>\
```

Embedded PDF videos are extracted to a local playback cache:

```
%LocalAppData%\SnappyPdfViewer\embedded-videos\<hash>.<ext>
```

## Requirements & Build

- **Windows** (x64)
- **.NET 8 SDK**
- **Ollama** (local) or a configured cloud provider (Ollama Cloud, OpenAI-compatible, Google Gemini): only needed for semantic search, embedding, decision filtering, and chat with document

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
├── Controls/                        # PdfCanvasControl, VideoPlayerControl, AutoScrollIndicator, FrameTimeGraph
├── Models/                          # PdfModels, ChatModels, DocumentTextSource, PdfNavigationHistory
├── Services/                        # PDF engine, embedded-video extraction, AI providers, Ollama/OpenAI/Gemini services, etc.
├── app-icon.ico / app-icon.svg      # Application icon
├── docs/                            # Guides and technical reference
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

## Dependencies & Credits

- **[PDFium](https://pdfium.googlesource.com/pdfium/)** via **[Docnet.Core](https://github.com/docnet-io/docnet)**: native PDF rendering with raw BGRA output
- **[PdfPig](https://github.com/UglyToad/PdfPig)**: spec-compliant PDF structure parsing for Table of Contents / outline extraction
- **[Markdig](https://github.com/xoofx/Markdig)**: fast CommonMark / GFM Markdown parsing
- **[textglide](https://github.com/exezbcz/textglide)** by **[Ondřej Pulc](https://github.com/exezbcz)**: geometric PDF text selection, caret, highlight silhouette, keyboard and clean-text algorithms, ported to C# in `Services/TextSelection/` (MIT License, © 2026 Ondřej Pulc; see [THIRD-PARTY-NOTICES.md](../THIRD-PARTY-NOTICES.md))

## License

This project is licensed under the MIT License: see the [LICENSE](../LICENSE) file for details.
