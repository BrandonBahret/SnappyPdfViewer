using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media.Imaging;

namespace SnappyPdfViewer.Models;

/// <summary>
/// Lightweight layout metadata for a single PDF page (known before any rasterization).
/// </summary>
public sealed class PageMetrics
{
    public int Index { get; init; }
    public double WidthPoints { get; init; }
    public double HeightPoints { get; init; }
    public double AspectRatio => HeightPoints > 0 ? WidthPoints / HeightPoints : 0.7727; // US Letter fallback
}

public enum RenderTier
{
    Thumbnail = 0,
    Page = 1
}

/// <summary>
/// User-tunable parameters for Dark Reading Mode pixel filtering.
/// </summary>
public sealed class DarkFilterSettings
{
    public int BackgroundLevel { get; set; } = 24;   // 0 (Black) .. 80 (Soft Slate)
    public int TextLevel { get; set; } = 228;        // 150 (Dim) .. 255 (Bright)
    public double Contrast { get; set; } = 1.0;      // 0.6 .. 1.6
    public double Warmth { get; set; } = 0.25;       // 0.0 (Neutral) .. 1.0 (Warm Amber)
    public bool Grayscale { get; set; }              // False = Keep original colors

    public DarkFilterSettings Clone() => new()
    {
        BackgroundLevel = BackgroundLevel,
        TextLevel = TextLevel,
        Contrast = Contrast,
        Warmth = Warmth,
        Grayscale = Grayscale
    };

    /// <summary>
    /// Quantized integer signature used in PageCacheKey so switching presets/sliders
    /// cleanly isolates cached renders without stale filter leakage.
    /// </summary>
    public int ComputeSignature()
    {
        int bg = Math.Clamp(BackgroundLevel, 0, 80);
        int txt = Math.Clamp(TextLevel, 150, 255);
        int con = (int)Math.Round(Math.Clamp(Contrast, 0.6, 1.6) * 100);
        int warm = (int)Math.Round(Math.Clamp(Warmth, 0.0, 1.0) * 100);
        return HashCode.Combine(bg, txt, con, warm, Grayscale);
    }

    public static DarkFilterSettings PresetBlack() => new()
    {
        BackgroundLevel = 0, TextLevel = 232, Contrast = 1.08, Warmth = 0.0, Grayscale = false
    };

    public static DarkFilterSettings PresetGraphite() => new()
    {
        BackgroundLevel = 24, TextLevel = 228, Contrast = 1.0, Warmth = 0.25, Grayscale = false
    };

    public static DarkFilterSettings PresetSepia() => new()
    {
        BackgroundLevel = 34, TextLevel = 222, Contrast = 0.96, Warmth = 0.78, Grayscale = true
    };

    public static DarkFilterSettings PresetCharcoal() => PresetGraphite();
}

/// <summary>
/// User-tunable parameters for the "Soft Paper" light-mode eye-comfort filter.
/// Light mode only: page rasters are tone-mapped on the background cache worker, just like
/// dark reading mode, so scrolling never depends on a compositor shader pass.
/// </summary>
public sealed class SoftPaperSettings
{
    public const double DefaultFocus = 0.7;

    public bool Enabled { get; set; }
    public double Strength { get; set; } = 1.0;          // 0..1 master blend
    public double Warmth { get; set; } = 0.55;           // 0 = neutral stock, 1 = warm amber
    public int PaperLevelPercent { get; set; } = 91;     // 86..96 peak paper luminance (anti-glare)
    public double Grain { get; set; } = 0.35;            // 0..1 paper grain amplitude
    public bool FocusEnabled { get; set; }               // reading-band dimming toggle
    public double Focus { get; set; } = 0.0;             // 0..1 reading band dim strength (when enabled)

    /// <summary>Dimming strength that should actually be painted (0 when the band is toggled off).</summary>
    public double EffectiveFocus => FocusEnabled ? Math.Clamp(Focus, 0.0, 1.0) : 0.0;

    public SoftPaperSettings Clone() => new()
    {
        Enabled = Enabled,
        Strength = Strength,
        Warmth = Warmth,
        PaperLevelPercent = PaperLevelPercent,
        Grain = Grain,
        FocusEnabled = FocusEnabled,
        Focus = Focus
    };

    public void Normalize()
    {
        Strength = Math.Clamp(Strength, 0.0, 1.0);
        Warmth = Math.Clamp(Warmth, 0.0, 1.0);
        PaperLevelPercent = Math.Clamp(PaperLevelPercent, 86, 96);
        Grain = Math.Clamp(Grain, 0.0, 1.0);
        Focus = Math.Clamp(Focus, 0.0, 1.0);
        if (!FocusEnabled) Focus = 0.0;
    }

    /// <summary>
    /// Quantized page-filter signature used in PageCacheKey so slider ticks isolate cached
    /// rasters cleanly. The focus band is a viewport overlay and intentionally excluded.
    /// </summary>
    public int ComputeSignature()
    {
        if (!Enabled) return 0;
        int strength = (int)Math.Round(Math.Clamp(Strength, 0.0, 1.0) * 100.0);
        int warmth = (int)Math.Round(Math.Clamp(Warmth, 0.0, 1.0) * 100.0);
        int level = Math.Clamp(PaperLevelPercent, 86, 96);
        int grain = (int)Math.Round(Math.Clamp(Grain, 0.0, 1.0) * 100.0);
        int hash = 17;
        hash = hash * 31 + strength;
        hash = hash * 31 + warmth;
        hash = hash * 31 + level;
        hash = hash * 31 + grain;
        return hash == 0 ? 1 : hash;
    }
}

/// <summary>
/// Persisted styling preferences for Markdown documents (theme selection + layout overrides).
/// </summary>
public sealed class MarkdownSettings
{
    public string ActiveThemeId { get; set; } = "builtin:slate-dark"; // builtin:<id> or css:<filename>
    public double FontSize { get; set; } = 15.0;                      // 11 .. 26 px
    public double MaxContentWidth { get; set; } = 820.0;              // 560 .. 1400 px
    public double LineHeightMultiplier { get; set; } = 1.55;          // 1.2 .. 2.0
    public bool CenterContent { get; set; } = true;

    public MarkdownSettings Clone() => (MarkdownSettings)MemberwiseClone();
}

public readonly record struct PageCacheKey(
    int PageIndex,
    int ScaleBucketPercent,
    int RotationDegrees,
    bool InvertColors,
    int FilterSignature,
    int SoftPaperSignature,
    RenderTier Tier);

public sealed class CachedPageBitmap
{
    public PageCacheKey Key { get; init; }
    public BitmapSource Bitmap { get; init; }
    public long EstimatedBytes { get; init; }
    public long LastAccessTick { get; set; }

    public CachedPageBitmap(PageCacheKey key, BitmapSource bitmap, long estimatedBytes, long tick)
    {
        Key = key;
        Bitmap = bitmap;
        EstimatedBytes = estimatedBytes;
        LastAccessTick = tick;
    }
}

public sealed record SearchHit(int PageIndex, int MatchIndexInPage, string Snippet, int CharacterStart = -1, int CharacterLength = 0);

public sealed class ThumbnailItem : INotifyPropertyChanged
{
    private BitmapSource? _image;
    private bool _isCurrent;

    public int PageIndex { get; init; }
    public string Label => (PageIndex + 1).ToString();

    public BitmapSource? Image
    {
        get => _image;
        set
        {
            if (ReferenceEquals(_image, value)) return;
            _image = value;
            OnPropertyChanged();
        }
    }

    public bool IsCurrent
    {
        get => _isCurrent;
        set
        {
            if (_isCurrent == value) return;
            _isCurrent = value;
            OnPropertyChanged();
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>A contiguous page range belonging to one outline entry (including its nested children).</summary>
public sealed record PdfSection(string Title, int StartPageIndex, int EndPageIndex)
{
    public int PageCount => EndPageIndex - StartPageIndex + 1;

    public string PageRangeLabel => StartPageIndex == EndPageIndex
        ? $"page {StartPageIndex + 1}"
        : $"pages {StartPageIndex + 1}–{EndPageIndex + 1}";
}

public sealed class RecentFileEntry
{
    public string FilePath { get; set; } = string.Empty;
    public int LastPageIndex { get; set; }
    public double LastZoom { get; set; } = 1.0;
    public int LastRotation { get; set; }
    public double LastScrollRatio { get; set; } // 0.0 .. 1.0 (used for Markdown scroll restore)
    public DateTime LastOpenedUtc { get; set; } = DateTime.UtcNow;
    public List<int> ExpandedOutlineEntryIndices { get; set; } = new();
}

/// <summary>
/// Fine-grained reader tuning parameters exposed on the full Settings page.
/// </summary>
public sealed class ReaderSettings
{
    // Scrolling & Physics
    public double GlideStiffness { get; set; } = 10.5;        // 4.0 .. 22.0
    public double WheelStepPx { get; set; } = 112.0;          // 40 .. 240 px per 120-delta notch
    public double KeyboardStepPx { get; set; } = 96.0;        // 40 .. 240 px per Up/Down press
    public bool InvertScrollDirection { get; set; }
    public double PageGapPx { get; set; } = 16.0;             // 4 .. 48 px between pages

    // Zooming
    public double WheelZoomFactor { get; set; } = 1.14;       // 1.05 .. 1.40
    public double ButtonZoomFactor { get; set; } = 1.18;      // 1.08 .. 1.50
    public int RenderDebounceMs { get; set; } = 120;          // 40 .. 300 ms
    public string DefaultOpenZoom { get; set; } = "fit-width";// fit-width | fit-page | 1.0 | 1.25
    public bool AnchorZoomToCursor { get; set; } = true;

    // Auto-scroll
    public bool AutoScrollEnabled { get; set; } = false;      // opt-in feature; hides toolbar button when off
    public double AutoScrollSpeedPxPerSec { get; set; } = 48.0; // 10 .. 240 px/s
    public bool PauseAutoScrollOnWheel { get; set; } = true;

    // Performance & Caching
    public int PrefetchAheadPages { get; set; } = 4;          // 1 .. 10 pages
    public int CacheLimitMb { get; set; } = 256;              // 64 .. 1024 MB
    public bool VSyncEnabled { get; set; } = true;            // true = sync animation to CompositionTarget.Rendering; false = high-res timer

    public ReaderSettings Clone() => (ReaderSettings)MemberwiseClone();
}

public sealed class ViewerState
{
    public string OllamaEndpoint { get; set; } = "http://localhost:11434";
    public string EmbeddingModel { get; set; } = "";
    public string ChatModel { get; set; } = ChatModelPresets.RecommendedChatModel;
    public string ChatEmbeddingModel { get; set; } = ChatModelPresets.RecommendedEmbeddingModel;
    // Per-role provider configuration (LLM/chat, embeddings, decision scoring). Empty provider
    // means auto: environment variable first, otherwise local Ollama for backwards compatibility.
    public AiProviderSettings Llm { get; set; } = new();
    public AiProviderSettings Embedding { get; set; } = new();
    public AiProviderSettings Decision { get; set; } = new();
    public AiProviderSettings Fast { get; set; } = new();
    // Provider registry connections (endpoint, encrypted key, visibility/custom model preferences).
    public List<AiProviderConnection> ProviderConnections { get; set; } = new();
    public bool ProviderConnectionsInitialized { get; set; }
    public string FastModel { get; set; } = "";
    // Optional decision-model relevance filter. Kept outside ChatSettings so switching chat
    // models/presets does not silently disable the filter or reset the user's threshold.
    public bool DecisionModelEnabled { get; set; }
    public string ChatDecisionModel { get; set; } = "";
    public double DecisionRelevanceThreshold { get; set; } = ChatModelPresets.DefaultDecisionRelevanceThreshold;
    public ChatSettings Chat { get; set; } = new();
    public int ChatSettingsVersion { get; set; } // 0 = legacy state saved before chat tuning existed; migrated on load
    public bool ChatPanelVisible { get; set; }
    public double ChatPanelWidth { get; set; } = 420;
    public double ChatFontScale { get; set; } = 1.0; // 0.75 .. 2.0 multiplier on chat typography
    public bool SemanticSearch { get; set; }
    public bool DarkReadingMode { get; set; }
    public DarkFilterSettings DarkFilter { get; set; } = DarkFilterSettings.PresetGraphite();
    public SoftPaperSettings SoftPaper { get; set; } = new();
    public ReaderSettings Reader { get; set; } = new();
    public MarkdownSettings Markdown { get; set; } = new();
    public bool SidebarVisible { get; set; }
    public bool SmoothScrolling { get; set; } = true;
    public bool ShowPageShadow { get; set; } = true;
    public bool ShowActiveOutline { get; set; } = true;
    public double ActiveOutlineOpacity { get; set; } = 0.55; // 0.0 .. 1.0
    public bool ShowPerformanceOverlay { get; set; }
    public List<RecentFileEntry> RecentFiles { get; set; } = new();
}
