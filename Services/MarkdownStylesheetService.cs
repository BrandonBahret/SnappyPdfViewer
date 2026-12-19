using System.IO;
using System.Text.RegularExpressions;
using System.Windows.Media;

namespace SnappyPdfViewer.Services;

public sealed class MarkdownTheme
{
    public string Id { get; init; } = string.Empty;          // builtin:<slug> or css:<filename>
    public string DisplayName { get; init; } = string.Empty;
    public bool IsCustomCss { get; init; }
    public bool IsDark { get; init; } = true;
    public string? SourcePath { get; init; }

    // Palette
    public Color Background { get; set; } = Color.FromRgb(38, 40, 44);        // #26282C
    public Color PageBackground { get; set; } = Color.FromRgb(38, 40, 44);
    public Color Text { get; set; } = Color.FromRgb(220, 224, 232);           // #DCE0E8
    public Color MutedText { get; set; } = Color.FromRgb(148, 156, 170);      // #949CAA
    public Color Heading { get; set; } = Color.FromRgb(240, 243, 248);        // #F0F3F8
    public Color Link { get; set; } = Color.FromRgb(154, 180, 214);           // #9AB4D6
    public Color CodeBackground { get; set; } = Color.FromRgb(29, 31, 36);    // #1D1F24
    public Color CodeText { get; set; } = Color.FromRgb(212, 224, 238);
    public Color BlockquoteBorder { get; set; } = Color.FromRgb(110, 134, 168);
    public Color BlockquoteBackground { get; set; } = Color.FromRgb(44, 47, 54);
    public Color BlockquoteText { get; set; } = Color.FromRgb(192, 198, 210);
    public Color Border { get; set; } = Color.FromRgb(58, 62, 72);
    public Color TableHeaderBackground { get; set; } = Color.FromRgb(47, 51, 59);
    public Color TableAltRowBackground { get; set; } = Color.FromRgb(41, 44, 50);

    // Typography (optional overrides from CSS)
    public string FontFamily { get; set; } = "Segoe UI";
    public string CodeFontFamily { get; set; } = "Cascadia Code, Consolas, Courier New";
    public double? CssBaseFontSize { get; set; }
    public double? CssLineHeightMultiplier { get; set; }
    public double? CssMaxWidth { get; set; }
    public double H1Scale { get; set; } = 1.95;
    public double H2Scale { get; set; } = 1.50;
    public double H3Scale { get; set; } = 1.25;

    public override string ToString() => DisplayName;
}

/// <summary>
/// Manages built-in Markdown themes and user-imported .css files stored in
/// %LocalAppData%\SnappyPdfViewer\styles\.
/// </summary>
public sealed class MarkdownStylesheetService
{
    public string StylesDirectory { get; }

    public MarkdownStylesheetService()
    {
        StylesDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SnappyPdfViewer",
            "styles");
    }

    public List<MarkdownTheme> GetAvailableThemes()
    {
        var list = new List<MarkdownTheme>
        {
            CreateSlateDark(),
            CreatePaperLight(),
            CreateWarmSepia(),
            CreateNord()
        };

        try
        {
            if (Directory.Exists(StylesDirectory))
            {
                foreach (var file in Directory.GetFiles(StylesDirectory, "*.css").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                {
                    var custom = LoadFromCssFile(file);
                    if (custom is not null)
                        list.Add(custom);
                }
            }
        }
        catch
        {
            // Keep built-in themes available even if styles folder cannot be enumerated.
        }

        return list;
    }

    public MarkdownTheme ResolveTheme(string? themeId)
    {
        var themes = GetAvailableThemes();
        if (!string.IsNullOrWhiteSpace(themeId))
        {
            var match = themes.FirstOrDefault(t => string.Equals(t.Id, themeId, StringComparison.OrdinalIgnoreCase));
            if (match is not null) return match;
        }
        return themes[0];
    }

    public MarkdownTheme ImportCssFile(string sourcePath)
    {
        Directory.CreateDirectory(StylesDirectory);
        string fileName = Path.GetFileName(sourcePath);
        string destPath = Path.Combine(StylesDirectory, fileName);

        // Avoid overwriting an identical filename only if it's from a different folder; updating in place is expected.
        if (!string.Equals(Path.GetFullPath(sourcePath), Path.GetFullPath(destPath), StringComparison.OrdinalIgnoreCase))
        {
            File.Copy(sourcePath, destPath, overwrite: true);
        }

        return LoadFromCssFile(destPath)
               ?? throw new InvalidDataException("Could not parse CSS stylesheet.");
    }

    public bool DeleteCustomTheme(string themeId)
    {
        if (!themeId.StartsWith("css:", StringComparison.OrdinalIgnoreCase))
            return false;

        string fileName = themeId[4..];
        string fullPath = Path.Combine(StylesDirectory, fileName);
        if (!File.Exists(fullPath)) return false;

        File.Delete(fullPath);
        return true;
    }

    public void EnsureStylesDirectoryExists() => Directory.CreateDirectory(StylesDirectory);

    /// <summary>
    /// Writes a ready-to-edit starter CSS theme and Markdown reference guide into the styles folder.
    /// Existing files are left untouched if overwrite is false.
    /// </summary>
    public (string CssPath, string GuidePath) CreateStarterFiles(bool overwrite = false)
    {
        Directory.CreateDirectory(StylesDirectory);
        string cssPath = Path.Combine(StylesDirectory, "starter-theme.css");
        string guidePath = Path.Combine(StylesDirectory, "CUSTOM_STYLES_GUIDE.md");

        if (overwrite || !File.Exists(cssPath))
            File.WriteAllText(cssPath, StarterCssTemplate);

        if (overwrite || !File.Exists(guidePath))
            File.WriteAllText(guidePath, StarterGuideTemplate);

        return (cssPath, guidePath);
    }

    public const string StarterCssTemplate = """"
/* Snappy Viewer — Starter Custom Markdown Theme
 *
 * Edit the colors, fonts, and sizes below, then import or save this file
 * into %LocalAppData%\SnappyPdfViewer\styles\ (or use Settings -> Import .css...).
 * Re-importing the same filename updates it in place.
 *
 * See CUSTOM_STYLES_GUIDE.md for all supported selectors, properties, and units.
 */

:root {
  --bg: #1e2127;
  --text: #dce1ea;
  --heading: #f2f5fa;
  --accent: #8ab4f8;
  --code-bg: #15171c;
  --code-text: #d6e2f0;
  --quote-bg: #252932;
  --border: #363c48;
  --table-head: #2a2f3a;
}

body {
  background-color: var(--bg);
  color: var(--text);
  font-family: "Segoe UI", "Inter", sans-serif;
  font-size: 15px;
  line-height: 1.6;
  max-width: 820px;
}

h1 {
  color: var(--heading);
  font-size: 1.95rem;
}

h2 {
  color: var(--heading);
  font-size: 1.5rem;
}

h3 {
  color: var(--heading);
  font-size: 1.25rem;
}

h4, h5, h6 {
  color: var(--heading);
}

p {
  color: var(--text);
}

a {
  color: var(--accent);
}

code {
  background-color: var(--code-bg);
  color: var(--code-text);
  font-family: "Cascadia Code", "Consolas", monospace;
}

pre {
  background-color: var(--code-bg);
  color: var(--code-text);
  font-family: "Cascadia Code", "Consolas", monospace;
}

blockquote {
  background-color: var(--quote-bg);
  color: #c3cad6;
  border-left-color: var(--accent);
}

table {
  border-color: var(--border);
}

th {
  background-color: var(--table-head);
  border-color: var(--border);
}

td {
  border-color: var(--border);
}

hr {
  border-color: var(--border);
}

"""";

    public const string StarterGuideTemplate = """"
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

"""";

    #region Built-in Themes

    public static MarkdownTheme CreateSlateDark() => new()
    {
        Id = "builtin:slate-dark",
        DisplayName = "Slate Dark",
        IsDark = true,
        Background = ColorFromHex("#26282C"),
        PageBackground = ColorFromHex("#26282C"),
        Text = ColorFromHex("#DCE0E8"),
        MutedText = ColorFromHex("#949CAA"),
        Heading = ColorFromHex("#F1F4F9"),
        Link = ColorFromHex("#9AB4D6"),
        CodeBackground = ColorFromHex("#1C1E23"),
        CodeText = ColorFromHex("#D3DFEE"),
        BlockquoteBorder = ColorFromHex("#6B86AA"),
        BlockquoteBackground = ColorFromHex("#2D3037"),
        BlockquoteText = ColorFromHex("#C2C8D4"),
        Border = ColorFromHex("#3A3F4A"),
        TableHeaderBackground = ColorFromHex("#30343D"),
        TableAltRowBackground = ColorFromHex("#2B2E35"),
        FontFamily = "Segoe UI",
        CodeFontFamily = "Cascadia Code, Consolas, Courier New"
    };

    public static MarkdownTheme CreatePaperLight() => new()
    {
        Id = "builtin:paper-light",
        DisplayName = "Paper Light",
        IsDark = false,
        Background = ColorFromHex("#F4F4F1"),
        PageBackground = ColorFromHex("#FFFFFF"),
        Text = ColorFromHex("#24292F"),
        MutedText = ColorFromHex("#5B636E"),
        Heading = ColorFromHex("#14181E"),
        Link = ColorFromHex("#2563A8"),
        CodeBackground = ColorFromHex("#F1F3F5"),
        CodeText = ColorFromHex("#2B313A"),
        BlockquoteBorder = ColorFromHex("#9AA5B4"),
        BlockquoteBackground = ColorFromHex("#F7F8FA"),
        BlockquoteText = ColorFromHex("#4B5563"),
        Border = ColorFromHex("#D8DEE6"),
        TableHeaderBackground = ColorFromHex("#EFF2F5"),
        TableAltRowBackground = ColorFromHex("#F9FAFB"),
        FontFamily = "Segoe UI",
        CodeFontFamily = "Cascadia Code, Consolas, Courier New"
    };

    public static MarkdownTheme CreateWarmSepia() => new()
    {
        Id = "builtin:warm-sepia",
        DisplayName = "Warm Sepia",
        IsDark = false,
        Background = ColorFromHex("#EFE6D5"),
        PageBackground = ColorFromHex("#F7F1E3"),
        Text = ColorFromHex("#3B3126"),
        MutedText = ColorFromHex("#73624E"),
        Heading = ColorFromHex("#2B2117"),
        Link = ColorFromHex("#8A4E23"),
        CodeBackground = ColorFromHex("#EAE0CC"),
        CodeText = ColorFromHex("#3A2E20"),
        BlockquoteBorder = ColorFromHex("#B59E80"),
        BlockquoteBackground = ColorFromHex("#F0E7D5"),
        BlockquoteText = ColorFromHex("#5B4C3A"),
        Border = ColorFromHex("#D8CCB4"),
        TableHeaderBackground = ColorFromHex("#E6DAC2"),
        TableAltRowBackground = ColorFromHex("#F2EBD9"),
        FontFamily = "Georgia, Cambria, Segoe UI",
        CodeFontFamily = "Cascadia Code, Consolas, Courier New"
    };

    public static MarkdownTheme CreateNord() => new()
    {
        Id = "builtin:nord",
        DisplayName = "Nord",
        IsDark = true,
        Background = ColorFromHex("#2E3440"),
        PageBackground = ColorFromHex("#2E3440"),
        Text = ColorFromHex("#D8DEE9"),
        MutedText = ColorFromHex("#9AA5B8"),
        Heading = ColorFromHex("#ECEFF4"),
        Link = ColorFromHex("#88C0D0"),
        CodeBackground = ColorFromHex("#242933"),
        CodeText = ColorFromHex("#E5E9F0"),
        BlockquoteBorder = ColorFromHex("#5E81AC"),
        BlockquoteBackground = ColorFromHex("#353C4A"),
        BlockquoteText = ColorFromHex("#C5CEDE"),
        Border = ColorFromHex("#434C5E"),
        TableHeaderBackground = ColorFromHex("#3B4252"),
        TableAltRowBackground = ColorFromHex("#333A47"),
        FontFamily = "Segoe UI",
        CodeFontFamily = "Cascadia Code, Consolas, Courier New"
    };

    #endregion

    #region Lightweight CSS Parser

    private static MarkdownTheme? LoadFromCssFile(string filePath)
    {
        try
        {
            string css = File.ReadAllText(filePath);
            string fileName = Path.GetFileName(filePath);
            string baseName = Path.GetFileNameWithoutExtension(filePath);

            var theme = CreateSlateDark();
            var custom = new MarkdownTheme
            {
                Id = $"css:{fileName}",
                DisplayName = $"{baseName} (CSS)",
                IsCustomCss = true,
                SourcePath = filePath,
                Background = theme.Background,
                PageBackground = theme.PageBackground,
                Text = theme.Text,
                MutedText = theme.MutedText,
                Heading = theme.Heading,
                Link = theme.Link,
                CodeBackground = theme.CodeBackground,
                CodeText = theme.CodeText,
                BlockquoteBorder = theme.BlockquoteBorder,
                BlockquoteBackground = theme.BlockquoteBackground,
                BlockquoteText = theme.BlockquoteText,
                Border = theme.Border,
                TableHeaderBackground = theme.TableHeaderBackground,
                TableAltRowBackground = theme.TableAltRowBackground,
                FontFamily = theme.FontFamily,
                CodeFontFamily = theme.CodeFontFamily
            };

            string cleaned = Regex.Replace(css, @"/\*[\s\S]*?\*/", string.Empty);
            var vars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            // First pass: collect CSS custom properties from :root
            foreach (Match block in Regex.Matches(cleaned, @"([^{}]+)\{([^{}]*)\}"))
            {
                string selectorList = block.Groups[1].Value.Trim();
                string body = block.Groups[2].Value;
                if (selectorList.Contains(":root", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var (prop, val) in ParseDeclarations(body))
                    {
                        if (prop.StartsWith("--", StringComparison.Ordinal))
                            vars[prop] = val;
                    }
                }
            }

            // Second pass: apply known selectors
            foreach (Match block in Regex.Matches(cleaned, @"([^{}]+)\{([^{}]*)\}"))
            {
                string[] selectors = block.Groups[1].Value
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                var decls = ParseDeclarations(block.Groups[2].Value)
                    .Select(kv => (kv.Prop, Val: ResolveVars(kv.Val, vars)))
                    .ToList();

                foreach (string rawSel in selectors)
                {
                    string sel = rawSel.Trim().ToLowerInvariant();
                    ApplySelector(custom, sel, decls);
                }
            }

            // Infer dark/light polarity from effective background luminance.
            double lum = 0.2126 * custom.PageBackground.R + 0.7152 * custom.PageBackground.G + 0.0722 * custom.PageBackground.B;
            return new MarkdownTheme
            {
                Id = custom.Id,
                DisplayName = custom.DisplayName,
                IsCustomCss = true,
                IsDark = lum < 128,
                SourcePath = custom.SourcePath,
                Background = custom.Background,
                PageBackground = custom.PageBackground,
                Text = custom.Text,
                MutedText = custom.MutedText,
                Heading = custom.Heading,
                Link = custom.Link,
                CodeBackground = custom.CodeBackground,
                CodeText = custom.CodeText,
                BlockquoteBorder = custom.BlockquoteBorder,
                BlockquoteBackground = custom.BlockquoteBackground,
                BlockquoteText = custom.BlockquoteText,
                Border = custom.Border,
                TableHeaderBackground = custom.TableHeaderBackground,
                TableAltRowBackground = custom.TableAltRowBackground,
                FontFamily = custom.FontFamily,
                CodeFontFamily = custom.CodeFontFamily,
                CssBaseFontSize = custom.CssBaseFontSize,
                CssLineHeightMultiplier = custom.CssLineHeightMultiplier,
                CssMaxWidth = custom.CssMaxWidth,
                H1Scale = custom.H1Scale,
                H2Scale = custom.H2Scale,
                H3Scale = custom.H3Scale
            };
        }
        catch
        {
            return null;
        }
    }

    private static IEnumerable<(string Prop, string Val)> ParseDeclarations(string body)
    {
        foreach (string part in body.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            int idx = part.IndexOf(':');
            if (idx <= 0) continue;
            string prop = part[..idx].Trim().ToLowerInvariant();
            string val = part[(idx + 1)..].Trim();
            if (!string.IsNullOrEmpty(prop) && !string.IsNullOrEmpty(val))
                yield return (prop, val);
        }
    }

    private static string ResolveVars(string val, Dictionary<string, string> vars)
    {
        return Regex.Replace(val, @"var\(\s*(--[a-zA-Z0-9_-]+)(?:\s*,\s*([^)]+))?\s*\)", m =>
        {
            string key = m.Groups[1].Value;
            if (vars.TryGetValue(key, out string? resolved)) return resolved;
            return m.Groups[2].Success ? m.Groups[2].Value.Trim() : m.Value;
        });
    }

    private static void ApplySelector(MarkdownTheme t, string sel, List<(string Prop, string Val)> decls)
    {
        bool isBody = sel is "body" or "html" or ":root" or ".markdown-body" or "main" or "article";
        bool isHeading = sel is "h1" or "h2" or "h3" or "h4" or "h5" or "h6";
        bool isLink = sel is "a" or "a:link" or "a:hover";
        bool isCode = sel is "code" or "pre" or "pre code";
        bool isQuote = sel is "blockquote";
        bool isTableHead = sel is "th" or "thead";
        bool isTableBorder = sel is "table" or "th" or "td" or "hr";
        bool isParagraph = sel is "p";

        foreach (var (prop, val) in decls)
        {
            switch (prop)
            {
                case "background":
                case "background-color":
                    if (TryParseColor(val, out var bg))
                    {
                        if (isBody)
                        {
                            t.Background = bg;
                            t.PageBackground = bg;
                        }
                        else if (isCode) t.CodeBackground = bg;
                        else if (isQuote) t.BlockquoteBackground = bg;
                        else if (isTableHead) t.TableHeaderBackground = bg;
                    }
                    break;

                case "color":
                    if (TryParseColor(val, out var fg))
                    {
                        if (isBody || isParagraph) t.Text = fg;
                        else if (isHeading) t.Heading = fg;
                        else if (isLink) t.Link = fg;
                        else if (isCode) t.CodeText = fg;
                        else if (isQuote) t.BlockquoteText = fg;
                    }
                    break;

                case "border-color":
                case "border-left-color":
                case "border-bottom-color":
                    if (TryParseColor(val, out var bc))
                    {
                        if (isQuote) t.BlockquoteBorder = bc;
                        else if (isTableBorder) t.Border = bc;
                    }
                    break;

                case "border":
                case "border-left":
                case "border-bottom":
                    if (TryExtractColorFromShorthand(val, out var sbc))
                    {
                        if (isQuote) t.BlockquoteBorder = sbc;
                        else if (isTableBorder) t.Border = sbc;
                    }
                    break;

                case "font-family":
                    if (isBody) t.FontFamily = CleanFontList(val);
                    else if (isCode) t.CodeFontFamily = CleanFontList(val);
                    break;

                case "font-size":
                    if (isBody && TryParsePixels(val, 15.0, out double fs))
                        t.CssBaseFontSize = Math.Clamp(fs, 10, 32);
                    else if (sel == "h1" && TryParseRatio(val, out double r1))
                        t.H1Scale = Math.Clamp(r1, 1.2, 3.0);
                    else if (sel == "h2" && TryParseRatio(val, out double r2))
                        t.H2Scale = Math.Clamp(r2, 1.1, 2.5);
                    else if (sel == "h3" && TryParseRatio(val, out double r3))
                        t.H3Scale = Math.Clamp(r3, 1.0, 2.0);
                    break;

                case "line-height":
                    if (isBody && double.TryParse(val, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double lh) && lh >= 1.0 && lh <= 2.6)
                        t.CssLineHeightMultiplier = lh;
                    break;

                case "max-width":
                    if (isBody && TryParsePixels(val, 16.0, out double mw) && mw >= 400 && mw <= 1800)
                        t.CssMaxWidth = mw;
                    break;
            }
        }
    }

    private static string CleanFontList(string raw)
    {
        var names = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(n => n.Trim('"', '\'', ' '))
            .Where(n => !string.IsNullOrWhiteSpace(n) && n.ToLowerInvariant() is not ("sans-serif" or "serif" or "monospace" or "system-ui" or "-apple-system" or "blinkmacsystemfont" or "ui-sans-serif" or "ui-monospace"));
        string joined = string.Join(", ", names);
        return string.IsNullOrWhiteSpace(joined) ? "Segoe UI" : joined;
    }

    private static bool TryParsePixels(string raw, double emBase, out double px)
    {
        px = 0;
        raw = raw.Trim().ToLowerInvariant();
        if (raw.EndsWith("px") && double.TryParse(raw[..^2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double vPx))
        { px = vPx; return true; }
        if (raw.EndsWith("pt") && double.TryParse(raw[..^2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double vPt))
        { px = vPt * (96.0 / 72.0); return true; }
        if ((raw.EndsWith("rem") || raw.EndsWith("em")) && double.TryParse(raw.EndsWith("rem") ? raw[..^3] : raw[..^2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double vEm))
        { px = vEm * emBase; return true; }
        if (raw.EndsWith("ch") && double.TryParse(raw[..^2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double vCh))
        { px = vCh * 9.0; return true; }
        return false;
    }

    private static bool TryParseRatio(string raw, out double ratio)
    {
        ratio = 0;
        raw = raw.Trim().ToLowerInvariant();
        if (raw.EndsWith("rem") && double.TryParse(raw[..^3], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double rem))
        { ratio = rem; return true; }
        if (raw.EndsWith("em") && double.TryParse(raw[..^2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double em))
        { ratio = em; return true; }
        return false;
    }

    private static bool TryExtractColorFromShorthand(string raw, out Color color)
    {
        var hexMatch = Regex.Match(raw, @"#[0-9a-fA-F]{3,8}");
        if (hexMatch.Success && TryParseColor(hexMatch.Value, out color)) return true;

        var rgbMatch = Regex.Match(raw, @"rgba?\([^)]+\)", RegexOptions.IgnoreCase);
        if (rgbMatch.Success && TryParseColor(rgbMatch.Value, out color)) return true;

        color = default;
        return false;
    }

    private static bool TryParseColor(string raw, out Color color)
    {
        color = default;
        raw = raw.Trim();
        if (string.IsNullOrEmpty(raw) || raw.Equals("transparent", StringComparison.OrdinalIgnoreCase) || raw.Equals("inherit", StringComparison.OrdinalIgnoreCase))
            return false;

        try
        {
            if (raw.StartsWith('#'))
            {
                string hex = raw[1..];
                if (hex.Length == 3)
                {
                    byte r = Convert.ToByte(new string(hex[0], 2), 16);
                    byte g = Convert.ToByte(new string(hex[1], 2), 16);
                    byte b = Convert.ToByte(new string(hex[2], 2), 16);
                    color = Color.FromRgb(r, g, b);
                    return true;
                }
                if (hex.Length == 6)
                {
                    byte r = Convert.ToByte(hex[0..2], 16);
                    byte g = Convert.ToByte(hex[2..4], 16);
                    byte b = Convert.ToByte(hex[4..6], 16);
                    color = Color.FromRgb(r, g, b);
                    return true;
                }
                if (hex.Length == 8)
                {
                    // CSS uses #RRGGBBAA
                    byte r = Convert.ToByte(hex[0..2], 16);
                    byte g = Convert.ToByte(hex[2..4], 16);
                    byte b = Convert.ToByte(hex[4..6], 16);
                    byte a = Convert.ToByte(hex[6..8], 16);
                    color = Color.FromArgb(a, r, g, b);
                    return true;
                }
            }

            var rgbMatch = Regex.Match(raw, @"rgba?\(\s*(\d+)\s*,\s*(\d+)\s*,\s*(\d+)(?:\s*,\s*([0-9.]+))?\s*\)", RegexOptions.IgnoreCase);
            if (rgbMatch.Success)
            {
                byte r = (byte)Math.Clamp(int.Parse(rgbMatch.Groups[1].Value), 0, 255);
                byte g = (byte)Math.Clamp(int.Parse(rgbMatch.Groups[2].Value), 0, 255);
                byte b = (byte)Math.Clamp(int.Parse(rgbMatch.Groups[3].Value), 0, 255);
                byte a = 255;
                if (rgbMatch.Groups[4].Success && double.TryParse(rgbMatch.Groups[4].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double af))
                    a = (byte)Math.Clamp((int)Math.Round(af * 255), 0, 255);
                color = Color.FromArgb(a, r, g, b);
                return true;
            }

            object? converted = ColorConverter.ConvertFromString(raw);
            if (converted is Color c)
            {
                color = c;
                return true;
            }
        }
        catch
        {
            return false;
        }

        return false;
    }

    private static Color ColorFromHex(string hex) =>
        (Color)ColorConverter.ConvertFromString(hex);

    #endregion
}
