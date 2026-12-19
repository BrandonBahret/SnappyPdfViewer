# Custom Markdown Styles Guide

Snappy Viewer renders Markdown natively in WPF (no browser engine required) using a lightweight CSS parser. You can drop any `.css` file into `%LocalAppData%\SnappyPdfViewer\styles\` or import one from **Settings → Markdown Styling & Custom CSS → Import .css…**.

## Quick workflow

1. Copy or edit `starter-theme.css` (generated from **Settings → Starter CSS + guide**).
2. Rename it to something like `my-theme.css` — the filename becomes the theme name in the dropdown.
3. Import it via **Import .css…** or place it in `%LocalAppData%\SnappyPdfViewer\styles\`.
4. To update an imported theme after editing, re-import the same filename (it overwrites in place).
5. To remove a custom theme, select it in Settings and click **Remove custom**.

> **Dark/Light auto-detection:** Snappy Viewer automatically detects whether your theme is dark or light based on the luminance of the `body` background color (`< 128` = dark).

---

## Supported selectors

| Selector | What it styles |
| :--- | :--- |
| `body`, `html`, `:root`, `.markdown-body`, `main`, `article` | Page background, body text color, base font family, font size, line height, and reading column `max-width` |
| `h1`, `h2`, `h3`, `h4`, `h5`, `h6` | Heading text color; `h1`–`h3` also support relative size scaling |
| `p` | Paragraph text color |
| `a`, `a:link`, `a:hover` | Hyperlink color |
| `code`, `pre`, `pre code` | Inline code and fenced code block background, text color, and monospace font family |
| `blockquote` | Quote background, text color, and left accent border color |
| `table` | Table border color |
| `th`, `thead` | Table header background and border color |
| `td` | Table cell border color |
| `hr` | Horizontal rule color |

Comma-separated selector lists (for example `h4, h5, h6 { ... }`) are supported.

---

## Supported properties

| Property | Where it applies | Notes |
| :--- | :--- | :--- |
| `color` | `body`, `p`, `h1`–`h6`, `a`, `code`, `pre`, `blockquote` | Text foreground color |
| `background`, `background-color` | `body`, `code`, `pre`, `blockquote`, `th`, `thead` | Solid fill color |
| `border-color`, `border-left-color`, `border-bottom-color` | `blockquote`, `table`, `th`, `td`, `hr` | Border/divider color |
| `border`, `border-left`, `border-bottom` | `blockquote`, `table`, `th`, `td`, `hr` | Extracts the first valid color found in the shorthand (e.g. `3px solid #8ab4f8`) |
| `font-family` | `body`, `code`, `pre` | Comma-separated font list; generic CSS keywords (`sans-serif`, `system-ui`, etc.) are filtered out and fall back to `Segoe UI` / `Consolas` |
| `font-size` | `body` (`px`, `pt`, `em`, `rem`), `h1`–`h3` (`em`, `rem`) | `body` clamped to `10–32 px`; headings scaled relative to base size |
| `line-height` | `body` | Unitless multiplier (`1.0–2.6`, e.g. `1.6`) |
| `max-width` | `body` | `px`, `pt`, `em`, `rem`, or `ch` (`400–1800 px`) |

---

## CSS custom properties (`:root` variables)

You can define reusable variables inside `:root` and reference them with `var(--name)` or fallback values `var(--name, #fallback)`:

```css
:root {
  --bg: #1e2127;
  --accent: #8ab4f8;
}

body {
  background-color: var(--bg);
}

a {
  color: var(--accent, #9ab4d6);
}
```

CSS block comments (`/* ... */`) are automatically stripped before parsing.

---

## Accepted color formats

- **Hex**: `#rgb`, `#rrggbb`, `#rrggbbaa` (CSS alpha order)
- **RGB / RGBA**: `rgb(30, 33, 39)`, `rgba(138, 180, 248, 0.8)`
- **Named colors**: standard WPF/CSS names such as `white`, `black`, `ivory`, `slategray`, `cornflowerblue`

---

## Limitations

Because Markdown is rendered as a native WPF `FlowDocument` rather than HTML/Chromium:

- Layout rules (`display`, `flex`, `grid`, `position`, `margin`, `padding`, `box-shadow`, `border-radius`, gradients) and `@media` / `@import` / `@keyframes` rules are ignored.
- Reader sliders (**Base font size**, **Reading column width**, **Line height multiplier**, and **Center content**) can override the theme defaults live at any time without editing your CSS file.
