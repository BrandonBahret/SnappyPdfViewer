using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using SnappyPdfViewer.Models;
using SnappyPdfViewer.Services;

namespace SnappyPdfViewer;

public partial class MainWindow : Window
{
    private readonly PdfDocumentEngine _engine = new();
    private readonly PageCacheService _cache;
    private readonly RecentFilesService _recentFiles = new();
    private readonly PdfNavigationHistory _pdfNavigationHistory = new();
    private readonly MarkdownStylesheetService _mdStyles = new();
    private readonly AiEmbeddingService _aiEmbeddings = new();
    private readonly AiChatService _aiChat = new();
    private const string DecisionFilterOff = "Off";
    private readonly AiDecisionService _aiDecision = new();
    private readonly Dictionary<string, ChatSession> _chatSessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly DispatcherTimer _chatScrollTimer;
    private readonly ObservableCollection<ThumbnailItem> _thumbnails = new();
    private readonly ObservableCollection<OutlineEntry> _outlineEntries = new();
    private readonly ObservableCollection<OutlineEntry> _visibleOutlineEntries = new();

    private bool _suppressScrollEvents;
    private bool _suppressThumbSelection;
    private bool _suppressOutlineSelection;
    private bool _suppressFilterEvents;
    private bool _suppressSoftPaperEvents;
    private bool _suppressReaderSettingsEvents;
    private bool _suppressMdSettingsEvents;
    private bool _suppressChatSettingsEvents;
    private bool _suppressChatModelPresetApply;
    private bool _suppressChatScopeEvents;
    private bool _suppressOutlineStateSave;

    // Filter drags update the preview live, but persist state and refresh the
    // thumbnail strip only after the drag settles so disk I/O and thumbnail jobs never
    // compete with the live updates.
    private readonly DispatcherTimer _filterSaveTimer;
    private readonly DispatcherTimer _thumbnailRefreshTimer;
    private bool _presetBlackActive;
    private bool _presetGraphiteActive;
    private bool _presetSepiaActive;
    private Brush? _presetActiveBackground;
    private Brush? _presetAccentBorder;

    private bool _isMarkdownOpen;
    private string? _currentMarkdownPath;
    private string _currentMarkdownText = string.Empty;
    private Dictionary<string, Block> _markdownAnchors = new();
    private List<Image> _markdownImages = new();
    private List<TextRange> _mdSearchHits = new();
    private string _lastDarkMdThemeId = "builtin:slate-dark";
    private string _mdActiveThemeName = "Slate Dark";

    // Settings drawer state.
    private string _activeSettingsTab = "Reading";
    private (Button Button, Slider Slider)[] _sliderResetPairs = Array.Empty<(Button, Slider)>();

    // Markdown smooth glide scrolling, auto-scroll, and active outline tracking
    private ScrollViewer? _mdScrollViewer;
    private double _mdScrollY;
    private double _mdAppliedScrollY;
    private double _mdTargetScrollY;
    private double _mdVelocityY;
    private bool _mdSpringActive;
    private const double MarkdownStopEpsilonPx = 0.15;
    private const double MarkdownStopVelocityPx = 4.0;
    private bool _mdAutoScrolling;
    private bool _mdMiddleAutoScrolling;
    private Point _mdMiddleAnchor;
    private Point _mdMiddlePointer;
    private double _mdMiddleVelocityX;
    private double _mdMiddleVelocityY;
    private bool _mdRenderingHooked;
    private bool _mdFitWidthActive;
    private double _mdSavedColumnWidth = 820;
    private long _mdLastFrameTicks;
    private FrameClock? _mdFrameClock;
    private bool _isFullscreen;
    private WindowState _savedWindowStateBeforeFullscreen = WindowState.Normal;
    private Rect _savedBoundsBeforeFullscreen;
    private bool _savedSidebarBeforeFullscreen;
    private bool _isTogglingFullscreen;

    // Embedded PDF video state.
    private static readonly Brush EmbeddedVideoScrimBrush =
        CreateFrozenSolidBrush(Color.FromArgb(0xCC, 0x10, 0x11, 0x14));
    private CancellationTokenSource? _embeddedVideoScanCts;
    private CancellationTokenSource? _inlineVideoOpenCts;
    private EmbeddedVideoAnnotation? _inlineVideoAnnotation;
    private string? _inlineVideoPdfPath;
    private string? _inlineVideoExtractedPath;
    private bool _inlineVideoError;
    private bool _inlineVideoStatusCompact;
    private Rect _inlineVideoLastRect = Rect.Empty;
    private readonly TranslateTransform _inlinePlayerTranslate = new();
    private readonly TranslateTransform _inlineStatusTranslate = new();
    private bool _expandedVideoFromInline;
    private bool _embeddedVideoFullscreen;

    private static Brush CreateFrozenSolidBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private CancellationTokenSource? _searchCts;
    private CancellationTokenSource? _liveSearchDebounceCts;
    private List<SearchHit> _searchHits = new();
    private int _currentHitIndex = -1;
    private string _lastQuery = string.Empty;

    // Document chat state.
    private const double ChatPanelMinWidth = 320;
    private const double ChatPanelDefaultWidth = 420;
    private const double ChatPanelMaxWindowFraction = 0.90;
    private const double ChatPanelResponsiveReferenceWidth = 680;
    private const double ChatBubbleMaxWidthCap = 620;
    private ChatSession? _activeChatSession;
    private CancellationTokenSource? _chatCts;
    private bool _chatBusy;
    private bool _chatModelsLoaded;
    private bool _chatModelsLoading;
    private readonly Dictionary<string, IReadOnlyList<string>> _chatModelCapabilities = new(StringComparer.OrdinalIgnoreCase);
    private bool _chatDocumentIsMarkdown;
    private string? _chatDocumentPath;
    private double _lastChatResponsiveWidth = -1;
    private double _lastChatFontScale = 1.0;
    private const double ChatFontScaleMin = 0.75;
    private const double ChatFontScaleMax = 2.0;
    private const double ChatFontScaleStep = 1.1;

    // Optional performance HUD state.
    private readonly FrameMetricsMonitor _frameMonitor = new();
    private DispatcherTimer? _perfOverlayTimer;
    private double[] _perfGraphSamples = Array.Empty<double>();
    private bool _perfOverlayEnabled;
    private bool _perfOverlayActive;
    private long _perfLastMdTick;
    private double _perfLastMdOffset;
    private bool? _perfVsyncShown;

    public MainWindow(string? initialFile = null)
    {
        InitializeComponent();

        InlineVideoPlayer.SetInlineMode(true);
        EmbeddedVideoPlayer.SetInlineMode(false);
        InlineVideoPlayer.RenderTransform = _inlinePlayerTranslate;
        InlineVideoStatus.RenderTransform = _inlineStatusTranslate;

        _filterSaveTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(250)
        };
        _filterSaveTimer.Tick += (_, _) =>
        {
            _filterSaveTimer.Stop();
            _recentFiles.Save();
        };
        _thumbnailRefreshTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(140)
        };
        _thumbnailRefreshTimer.Tick += (_, _) =>
        {
            _thumbnailRefreshTimer.Stop();
            RefreshThumbnailImages();
        };

        _sliderResetPairs = new (Button Button, Slider Slider)[]
        {
            (SetPageGapReset, SetPageGapSlider),
            (SetWheelStepReset, SetWheelStepSlider),
            (SetKeyStepReset, SetKeyStepSlider),
            (SetAutoSpeedReset, SetAutoSpeedSlider),
            (SetStiffnessReset, SetStiffnessSlider),
            (SetWheelZoomReset, SetWheelZoomSlider),
            (SetButtonZoomReset, SetButtonZoomSlider),
            (SetMdFontReset, SetMdFontSlider),
            (SetMdWidthReset, SetMdWidthSlider),
            (SetMdLineHeightReset, SetMdLineHeightSlider),
            (SetPrefetchReset, SetPrefetchSlider),
            (SetCacheMbReset, SetCacheMbSlider),
            (SetDebounceReset, SetDebounceSlider),
            (SetChatTempReset, SetChatTempSlider),
            (SetChatPassagesReset, SetChatPassagesSlider),
            (SetChatContextReset, SetChatContextSlider),
            (SetChatHistoryReset, SetChatHistorySlider),
            (SetChatDecisionThresholdReset, SetChatDecisionThresholdSlider),
            (SetSoftPaperStrengthReset, SetSoftPaperStrengthSlider),
            (SetSoftPaperWarmthReset, SetSoftPaperWarmthSlider),
            (SetSoftPaperLevelReset, SetSoftPaperLevelSlider),
            (SetSoftPaperGrainReset, SetSoftPaperGrainSlider),
            (SetSoftPaperFocusReset, SetSoftPaperFocusSlider)
        };
        SizeChanged += (_, _) =>
        {
            UpdateSettingsDrawerWidth();
            ChatColumn.MaxWidth = GetMaxChatPanelWidth();
            UpdateChatPanelWidthForWindow();
        };
        ApplyChatResponsiveLayout(ChatPanelDefaultWidth);

        var initialEmbedding = AiConfiguration.Resolve(_recentFiles.State, AiRole.Embedding);
        OllamaEndpointBox.Text = initialEmbedding.Provider == AiProviders.Ollama
            ? initialEmbedding.Endpoint
            : _recentFiles.State.OllamaEndpoint;
        SemanticSettingsPanel.Visibility = _recentFiles.State.SemanticSearch ? Visibility.Visible : Visibility.Collapsed;
        ApplySearchModeVisual(_recentFiles.State.SemanticSearch);
        SyncAiProviderSettingsPage();

        // Unified pickers are populated from connected providers and their enabled models.
        var initialLlm = AiConfiguration.Resolve(_recentFiles.State, AiRole.Llm);
        ChatEndpointBox.Text = initialLlm.Provider == AiProviders.Ollama
            ? initialLlm.Endpoint
            : _recentFiles.State.OllamaEndpoint;
        if (!string.IsNullOrWhiteSpace(initialLlm.Model))
        {
            ChatSetupPanel.Visibility = Visibility.Collapsed;
            ChatSettingsToggle.IsChecked = false;
        }
        _chatScrollTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(120)
        };
        _chatScrollTimer.Tick += (_, _) => ScrollChatToEnd();
        UpdateChatComposerState();
        SyncChatSettingsPage(_recentFiles.State.Chat ??= new ChatSettings());

        _cache = new PageCacheService(_engine);
        _cache.PageRendered += OnCachePageRendered;

        PdfCanvas.Attach(_engine, _cache);
        PdfCanvas.CurrentPageChanged += OnCurrentPageChanged;
        PdfCanvas.ZoomChanged += OnZoomChanged;
        PdfCanvas.ScrollChanged += OnCanvasScrollChanged;
        PdfCanvas.SizeChanged += (_, _) =>
        {
            UpdateInlineVideoLayout();
            UpdateReadingAppearance();
        };
        PdfCanvas.ReadingAppearanceChanged += UpdateReadingAppearance;
        PdfCanvas.AutoScrollChanged += OnAutoScrollChanged;
        PdfCanvas.InternalLinkNavigationRequested += link => NavigatePdfToTarget(
            new PdfNavigationTarget(link.DestinationPageIndex, link.DestinationPoint), immediate: true);
        PdfCanvas.HistoryNavigationRequested += goBack => NavigatePdfHistory(goBack);
        PdfCanvas.TextSelected += (text, pageIndex) => AttachSelectedText(text, pageIndex, isMarkdown: false);
        PdfCanvas.EmbeddedVideoActivated += OnEmbeddedVideoActivated;

        ThumbnailList.ItemsSource = _thumbnails;
        OutlineList.ItemsSource = _visibleOutlineEntries;

        // Restore persisted preferences.
        bool darkMode = _recentFiles.State.DarkReadingMode;
        var savedFilter = _recentFiles.State.DarkFilter ?? DarkFilterSettings.PresetGraphite();
        var savedReader = _recentFiles.State.Reader ?? new ReaderSettings();

        DarkReadingToggle.IsChecked = darkMode;
        SyncFilterControls(savedFilter);
        PdfCanvas.SetDarkFilter(savedFilter, immediate: true);
        PdfCanvas.SetInvertColors(darkMode);

        var savedSoftPaper = _recentFiles.State.SoftPaper ??= new SoftPaperSettings();
        SyncSoftPaperControls(savedSoftPaper);
        PdfCanvas.SetSoftPaper(savedSoftPaper);
        SyncQuickSettingsForMode();

        PdfCanvas.SetSmoothScrolling(_recentFiles.State.SmoothScrolling);
        PdfCanvas.SetShowPageShadow(_recentFiles.State.ShowPageShadow);
        PdfCanvas.SetShowActiveOutline(_recentFiles.State.ShowActiveOutline);
        PdfCanvas.SetActiveOutlineOpacity(_recentFiles.State.ActiveOutlineOpacity);

        SyncReaderSettingsPage(savedReader);
        SyncMarkdownStyleControls();
        PdfCanvas.ApplyReaderSettings(savedReader);
        ApplyAutoScrollAvailability(savedReader.AutoScrollEnabled);
        _cache.Configure(savedReader.CacheLimitMb, savedReader.PrefetchAheadPages);
        SyncPerformanceOverlayControls();
        ApplyPerformanceOverlay(_recentFiles.State.ShowPerformanceOverlay);

        SetSidebarVisible(false); // Never show an empty sidebar before a document is loaded.
        PopulateEmptyRecentList();

        SourceInitialized += Window_SourceInitialized;

        Loaded += (_, _) =>
        {
            UpdateMaximizeBorder();
            UpdatePerformanceOverlayActivity();
            if (!string.IsNullOrEmpty(initialFile))
            {
                OpenDocument(initialFile);
            }
        };
    }

    #region Frameless Window Chrome Controls

    private void MinimizeButton_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState.Minimized;

    private void MaximizeButton_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private const int WmGetMinMaxInfo = 0x0024;
    private const uint MonitorDefaultToNearest = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X, Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public NativePoint Reserved;
        public NativePoint MaxSize;
        public NativePoint MaxPosition;
        public NativePoint MinTrackSize;
        public NativePoint MaxTrackSize;
    }

    private void Window_SourceInitialized(object? sender, EventArgs e)
    {
        if (PresentationSource.FromVisual(this) is HwndSource source)
        {
            source.AddHook(WindowProc);
        }
    }

    private IntPtr WindowProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        // Borderless/WindowChrome windows are maximized by Win32 to the full monitor bounds
        // (plus the invisible resize border), not the work area. WPF then lays the content
        // out at that full width while WindowChrome clips it to the work area, so with a
        // side-docked taskbar the right edge of the UI (close button, panels) is cut off.
        // Clamp the maximized bounds to the monitor's work area so layout and taskbar agree.
        if (msg == WmGetMinMaxInfo && lParam != IntPtr.Zero && !_isFullscreen)
        {
            var monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref info))
            {
                var mmi = Marshal.PtrToStructure<MinMaxInfo>(lParam);
                mmi.MaxPosition.X = info.Work.Left - info.Monitor.Left;
                mmi.MaxPosition.Y = info.Work.Top - info.Monitor.Top;
                mmi.MaxSize.X = info.Work.Right - info.Work.Left;
                mmi.MaxSize.Y = info.Work.Bottom - info.Work.Top;
                Marshal.StructureToPtr(mmi, lParam, false);
            }
        }
        return IntPtr.Zero;
    }

    private void Window_StateChanged(object sender, EventArgs e)
    {
        if (!_isTogglingFullscreen) UpdateMaximizeBorder();
        UpdatePerformanceOverlayActivity();
    }

    private void UpdateMaximizeBorder()
    {
        if (_isFullscreen)
        {
            RootBorder.BorderThickness = new Thickness(0);
            RootBorder.Margin = new Thickness(0);
            MaximizeButton.ToolTip = "Restore";
        }
        else if (WindowState == WindowState.Maximized)
        {
            // The maximized bounds are clamped to the monitor work area (see WindowProc),
            // so there is no hidden resize-border overflow to compensate for. Any margin
            // here would push the right/bottom edge back under a side/docked taskbar.
            RootBorder.BorderThickness = new Thickness(0);
            RootBorder.Margin = new Thickness(0);
            MaximizeButton.ToolTip = "Restore";
        }
        else
        {
            RootBorder.BorderThickness = new Thickness(1);
            RootBorder.Margin = new Thickness(0);
            MaximizeButton.ToolTip = "Maximize";
        }
    }

    private void AppMenuButton_Click(object sender, RoutedEventArgs e)
    {
        AppContextMenu.Items.Clear();

        var openItem = new MenuItem { Header = "Open PDF or Markdown...  (Ctrl+O)" };
        openItem.Click += OpenButton_Click;
        AppContextMenu.Items.Add(openItem);

        var sidebarItem = new MenuItem
        {
            Header = SidebarPanel.Visibility == Visibility.Visible
                ? "Hide Sidebar  (Ctrl+B)"
                : "Show Sidebar  (Ctrl+B)",
            IsEnabled = HasActiveDocument
        };
        sidebarItem.Click += (_, _) => ToggleSidebar();
        AppContextMenu.Items.Add(sidebarItem);

        var settingsItem = new MenuItem { Header = "Settings...  (Ctrl+Shift+,)" };
        settingsItem.Click += (_, _) => OpenSettingsPage();
        AppContextMenu.Items.Add(settingsItem);

        if (HasActiveDocument)
        {
            var fsItem = new MenuItem { Header = "Fullscreen  (F11)" };
            fsItem.Click += (_, _) => ToggleFullscreen();
            AppContextMenu.Items.Add(fsItem);
        }

        if (_recentFiles.State.RecentFiles.Count > 0)
        {
            AppContextMenu.Items.Add(new Separator());
            foreach (var entry in _recentFiles.State.RecentFiles.Take(8))
            {
                var path = entry.FilePath;
                var item = new MenuItem
                {
                    Header = IsMarkdownFile(path)
                        ? $"{Path.GetFileName(path)}  (MD)"
                        : $"{Path.GetFileName(path)}  (p. {entry.LastPageIndex + 1})",
                    ToolTip = path,
                    IsEnabled = File.Exists(path)
                };
                item.Click += (_, _) => OpenDocument(path);
                AppContextMenu.Items.Add(item);
            }
        }

        AppContextMenu.PlacementTarget = AppMenuButton;
        AppContextMenu.IsOpen = true;
    }

    #endregion

    #region Document Lifecycle

    private bool HasActiveDocument => _engine.IsOpen || _isMarkdownOpen;

    private static bool IsMarkdownFile(string filePath)
    {
        string ext = Path.GetExtension(filePath).ToLowerInvariant();
        return ext is ".md" or ".markdown" or ".mdown" or ".mkd" or ".txt";
    }

    private void PopulateEmptyRecentList()
    {
        var items = _recentFiles.State.RecentFiles
            .Where(r => File.Exists(r.FilePath))
            .Take(6)
            .Select(r => new EmptyRecentDisplay(
                r.FilePath,
                Path.GetFileName(r.FilePath),
                IsMarkdownFile(r.FilePath) ? "Markdown" : $"page {r.LastPageIndex + 1}"))
            .ToList();

        EmptyRecentList.ItemsSource = items;
        EmptyRecentSection.Visibility = items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RemoveRecentButton_Click(object sender, RoutedEventArgs e)
    {
        // Stop the click from bubbling up to the row button (which opens the file).
        e.Handled = true;
        if (sender is Button { Tag: string path })
        {
            _recentFiles.RemoveRecentFile(path);
            PopulateEmptyRecentList();
        }
    }

    private void RecentEntryButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string path })
        {
            OpenDocument(path);
        }
    }

    private void OpenDocument(string filePath)
    {
        if (IsMarkdownFile(filePath))
            OpenMarkdown(filePath);
        else
            OpenPdf(filePath);
    }

    private void OpenMarkdown(string filePath)
    {
        if (!File.Exists(filePath))
        {
            MessageBox.Show(this, $"File not found:\n{filePath}", "Snappy Viewer",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            CloseEmbeddedVideo(focusCanvas: false);
            CancelEmbeddedVideoScan();
            PdfCanvas.SetEmbeddedVideos(null);
            SaveCurrentFileProgress();
            CancelSearch();
            CancelChat();
            ClearMarkdownSearchHighlights();
            StopMarkdownMiddleAutoScroll();

            _currentMarkdownText = File.ReadAllText(filePath);
            _currentMarkdownPath = filePath;
            _isMarkdownOpen = true;

            // Hide PDF canvas and switch UI into clean Markdown reading mode.
            PdfCanvas.SetAutoScroll(false);
            PdfCanvas.Visibility = Visibility.Collapsed;
            VerticalScrollBar.Visibility = Visibility.Collapsed;
            HorizontalScrollBar.Visibility = Visibility.Collapsed;
            MarkdownContainer.Visibility = Visibility.Visible;

            PdfPageNavPanel.Visibility = Visibility.Collapsed;
            PdfFitPanel.Visibility = Visibility.Visible;
            FitPageButton.Visibility = Visibility.Collapsed;
            RotateButton.Visibility = Visibility.Collapsed;
            UpdateAutoScrollToggleVisibility();

            PdfQuickDarkSection.Visibility = Visibility.Collapsed;
            MdQuickStyleSection.Visibility = Visibility.Visible;
            UpdateSettingsContextNotes();

            PagesTabRadio.Visibility = Visibility.Collapsed;
            OutlineTabRadio.IsChecked = true;
            ThumbnailList.Visibility = Visibility.Collapsed;
            OutlinePanel.Visibility = Visibility.Visible;

            var previous = _recentFiles.GetEntry(filePath);
            double startZoomPct = previous is not null ? Math.Clamp(previous.LastZoom * 100.0, 50.0, 300.0) : 100.0;
            MarkdownViewer.Zoom = startZoomPct;
            ZoomPercentText.Text = $"{(int)Math.Round(startZoomPct)}%";

            string fileName = Path.GetFileName(filePath);
            Title = $"{fileName} — Snappy Viewer";
            TitleFileNameText.Text = fileName;

            EmptyStateOverlay.Visibility = Visibility.Collapsed;
            SidebarToggleButton.Visibility = Visibility.Visible;
            CenterControlsPanel.Visibility = Visibility.Visible;
            RightReaderToolsPanel.Visibility = Visibility.Visible;
            SetSidebarVisible(_recentFiles.State.SidebarVisible);

            EnterChatDocument(filePath, isMarkdown: true);
            SetChatPanelVisible(_recentFiles.State.ChatPanelVisible, save: false, focusInput: false);

            double savedRatio = previous?.LastScrollRatio ?? 0.0;
            _mdFitWidthActive = false;
            RenderCurrentMarkdown(restoreScrollRatio: savedRatio);
            _recentFiles.RecordFileProgress(filePath, 0, startZoomPct / 100.0, 0, savedRatio);
            PopulateEmptyRecentList();
            MarkdownViewer.Focus();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not open Markdown file:\n{ex.Message}", "Snappy Viewer",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void RenderCurrentMarkdown(double? restoreScrollRatio = null)
    {
        if (!_isMarkdownOpen) return;
        StopMarkdownMiddleAutoScroll();

        double targetRatio = restoreScrollRatio ?? GetMarkdownScrollRatio();

        var mdSettings = _recentFiles.State.Markdown ?? new MarkdownSettings();
        var effectiveSettings = mdSettings.Clone();
        if (_mdFitWidthActive && MarkdownViewer.ActualWidth > 160)
        {
            effectiveSettings.MaxContentWidth = Math.Clamp(MarkdownViewer.ActualWidth - 48, 560, 2400);
        }

        var theme = _mdStyles.ResolveTheme(effectiveSettings.ActiveThemeId);
        if (theme.IsDark) _lastDarkMdThemeId = theme.Id;

        DarkReadingToggle.IsChecked = theme.IsDark;
        MarkdownContainer.Background = new SolidColorBrush(theme.Background);

        string? baseDirectory = _currentMarkdownPath is null ? null : Path.GetDirectoryName(_currentMarkdownPath);
        var result = MarkdownDocumentBuilder.Build(_currentMarkdownText, theme, effectiveSettings, baseDirectory);
        _markdownAnchors = result.Anchors;
        _markdownImages = result.Images;
        MarkdownViewer.Document = result.Document;
        ApplyMarkdownLayoutPadding();

        _outlineEntries.Clear();
        _visibleOutlineEntries.Clear();
        foreach (var entry in result.Outline)
            _outlineEntries.Add(entry);
        PrepareOutlineEntries();
        EmptyOutlineText.Visibility = _outlineEntries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        _mdSearchHits.Clear();

        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            AttachMarkdownScrollViewer();
            if (_mdScrollViewer is not null && targetRatio > 0.001)
            {
                double maxOff = _mdScrollViewer.ScrollableHeight;
                if (maxOff > 0)
                {
                    StopMarkdownSpring();
                    ApplyMarkdownScrollOffset(Math.Clamp(targetRatio, 0, 1) * maxOff);
                }
            }
            UpdateMarkdownActiveOutline();
        });
    }

    private void AttachMarkdownScrollViewer()
    {
        var sv = FindDescendant<ScrollViewer>(MarkdownViewer);
        if (ReferenceEquals(sv, _mdScrollViewer)) return;

        StopMarkdownMiddleAutoScroll();
        if (_mdScrollViewer is not null)
        {
            _mdScrollViewer.ScrollChanged -= MarkdownScrollViewer_ScrollChanged;
        }
        _mdScrollViewer = sv;
        StopMarkdownSpring();
        _mdScrollY = sv?.VerticalOffset ?? 0;
        _mdTargetScrollY = _mdScrollY;
        _mdAppliedScrollY = _mdScrollY;
        if (_mdScrollViewer is not null)
        {
            _mdScrollViewer.ScrollChanged += MarkdownScrollViewer_ScrollChanged;
        }
    }

    private void MarkdownScrollViewer_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (_mdScrollViewer is not null)
        {
            double offset = _mdScrollViewer.VerticalOffset;
            if (_mdSpringActive || _mdAutoScrolling || _mdMiddleAutoScrolling)
            {
                // An offset that doesn't match what our animation last applied means the user
                // grabbed the scrollbar (or something else navigated): hand control back to them.
                if (Math.Abs(offset - _mdAppliedScrollY) > 1.0)
                {
                    if (_mdMiddleAutoScrolling) StopMarkdownMiddleAutoScroll();
                    else StopMarkdownSpring();
                    _mdScrollY = offset;
                    _mdTargetScrollY = offset;
                    _mdAppliedScrollY = offset;
                }
            }
            else
            {
                // Idle: adopt any external navigation (scrollbar drag, outline click, search hit).
                _mdScrollY = offset;
                _mdTargetScrollY = offset;
                _mdAppliedScrollY = offset;
            }
        }

        if (_isMarkdownOpen)
        {
            UpdateMarkdownActiveOutline();
        }
    }

    /// <summary>
    /// Applies a Markdown scroll offset from our own tracked position. FlowDocumentScrollViewer
    /// only refreshes <see cref="ScrollViewer.VerticalOffset"/> after layout, so reading it back
    /// mid-animation stalls the spring on stale values; we keep the authoritative position here.
    /// </summary>
    private void ApplyMarkdownScrollOffset(double offset)
    {
        if (_mdScrollViewer is null) return;
        double clamped = Math.Clamp(offset, 0, Math.Max(0, _mdScrollViewer.ScrollableHeight));
        _mdScrollY = clamped;
        _mdAppliedScrollY = clamped;
        _mdScrollViewer.ScrollToVerticalOffset(clamped);
    }

    private double GetMarkdownScrollRatio()
    {
        if (_mdScrollViewer is null || _mdScrollViewer.ScrollableHeight <= 0.5) return 0;
        return Math.Clamp(_mdScrollViewer.VerticalOffset / _mdScrollViewer.ScrollableHeight, 0.0, 1.0);
    }

    private void UpdateMarkdownActiveOutline()
    {
        if (!_isMarkdownOpen ||
            SidebarPanel.Visibility != Visibility.Visible ||
            OutlineTabRadio.IsChecked != true ||
            _outlineEntries.Count == 0 ||
            _mdScrollViewer is null)
            return;

        double viewportMid = 90; // Near top of reading pane feels most natural
        int activeIdx = 0;

        for (int i = 0; i < _outlineEntries.Count; i++)
        {
            var entry = _outlineEntries[i];
            if (entry.AnchorId is null || !_markdownAnchors.TryGetValue(entry.AnchorId, out var block))
                continue;

            try
            {
                var rect = block.ContentStart.GetCharacterRect(LogicalDirection.Forward);
                if (rect.Top <= viewportMid)
                    activeIdx = i;
                else
                    break;
            }
            catch
            {
                break;
            }
        }

        if (OutlineList.SelectedIndex != activeIdx)
        {
            _suppressOutlineSelection = true;
            OutlineList.SelectedIndex = activeIdx;
            OutlineList.ScrollIntoView(_outlineEntries[activeIdx]);
            _suppressOutlineSelection = false;
        }
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            var nested = FindDescendant<T>(child);
            if (nested is not null) return nested;
        }
        return null;
    }

    private static T? FindAncestor<T>(DependencyObject? node) where T : DependencyObject
    {
        while (node is not null)
        {
            if (node is T match) return match;
            node = node is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(node)
                : LogicalTreeHelper.GetParent(node);
        }
        return null;
    }

    private void OpenPdf(string filePath)
    {
        if (!File.Exists(filePath))
        {
            MessageBox.Show(this, $"File not found:\n{filePath}", "Snappy PDF Viewer",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            CloseEmbeddedVideo(focusCanvas: false);
            CancelEmbeddedVideoScan();
            SaveCurrentFileProgress();
            CancelSearch();
            CancelChat();

            _cache.Reset();
            _engine.Open(filePath);

            var previous = _recentFiles.GetEntry(filePath);
            int startPage = previous is not null
                ? Math.Clamp(previous.LastPageIndex, 0, Math.Max(0, _engine.PageCount - 1))
                : 0;
            double startZoom = previous?.LastZoom ?? 1.0;
            int startRotation = previous?.LastRotation ?? 0;

            _thumbnails.Clear();
            for (int i = 0; i < _engine.PageCount; i++)
            {
                _thumbnails.Add(new ThumbnailItem
                {
                    PageIndex = i,
                    IsCurrent = i == startPage
                });
            }

            // Extract PDF Outline / Table of Contents asynchronously so opening stays instant.
            _outlineEntries.Clear();
            EmptyOutlineText.Visibility = Visibility.Collapsed;
            _ = LoadOutlineAsync(filePath);

            string fileName = Path.GetFileName(filePath);
            Title = $"{fileName} — Snappy PDF Viewer";
            TitleFileNameText.Text = fileName;
            PageCountLabel.Text = $"of {_engine.PageCount}";
            PageInputBox.Text = (startPage + 1).ToString();

            _isMarkdownOpen = false;
            _currentMarkdownPath = null;
            _markdownAnchors.Clear();
            _markdownImages.Clear();
            _mdSearchHits.Clear();

            MarkdownContainer.Visibility = Visibility.Collapsed;
            PdfCanvas.Visibility = Visibility.Visible;
            VerticalScrollBar.Visibility = Visibility.Visible;

            StopMarkdownAutoScroll();
            StopMarkdownMiddleAutoScroll();
            StopMarkdownSpring();
            PdfPageNavPanel.Visibility = Visibility.Visible;
            PdfFitPanel.Visibility = Visibility.Visible;
            FitPageButton.Visibility = Visibility.Visible;
            RotateButton.Visibility = Visibility.Visible;
            UpdateAutoScrollToggleVisibility();

            PdfQuickDarkSection.Visibility = Visibility.Visible;
            MdQuickStyleSection.Visibility = Visibility.Collapsed;
            PagesTabRadio.Visibility = Visibility.Visible;
            UpdateSettingsContextNotes();

            DarkReadingToggle.IsChecked = _recentFiles.State.DarkReadingMode;

            EmptyStateOverlay.Visibility = Visibility.Collapsed;
            SidebarToggleButton.Visibility = Visibility.Visible;
            CenterControlsPanel.Visibility = Visibility.Visible;
            RightReaderToolsPanel.Visibility = Visibility.Visible;
            SetSidebarVisible(_recentFiles.State.SidebarVisible);

            EnterChatDocument(filePath, isMarkdown: false);
            SetChatPanelVisible(_recentFiles.State.ChatPanelVisible, save: false, focusInput: false);

            PdfCanvas.DocumentLoaded(startPage, startZoom, startRotation);
            StartEmbeddedVideoScan(filePath);
            _pdfNavigationHistory.Reset(startPage);

            if (previous is null)
            {
                string defaultZoom = _recentFiles.State.Reader?.DefaultOpenZoom ?? "fit-width";
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => ApplyDefaultZoom(defaultZoom));
            }

            _recentFiles.RecordFileProgress(filePath, startPage, startZoom, startRotation);
            PopulateEmptyRecentList();
            PdfCanvas.Focus();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not open PDF:\n{ex.Message}", "Snappy PDF Viewer",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async Task LoadOutlineAsync(string filePath)
    {
        try
        {
            var entries = await Task.Run(() => PdfOutlineReader.ReadOutline(filePath)).ConfigureAwait(false);
            await Dispatcher.InvokeAsync(() =>
            {
                if (!string.Equals(_engine.FilePath, filePath, StringComparison.OrdinalIgnoreCase)) return;

                _outlineEntries.Clear();
                _visibleOutlineEntries.Clear();
                foreach (var e in entries)
                    _outlineEntries.Add(e);
                PrepareOutlineEntries();
                EmptyOutlineText.Visibility = _outlineEntries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                RefreshChatScopeUi(askIfNeeded: ChatPanel.Visibility == Visibility.Visible);
            });
        }
        catch
        {
            // Non-fatal: PDF viewing continues normally even if bookmark parsing fails.
            await Dispatcher.InvokeAsync(() =>
            {
                if (string.Equals(_engine.FilePath, filePath, StringComparison.OrdinalIgnoreCase))
                {
                    EmptyOutlineText.Visibility = Visibility.Visible;
                    RefreshChatScopeUi(askIfNeeded: false);
                }
            });
        }
    }

    #region Embedded PDF video

    private void StartEmbeddedVideoScan(string filePath)
    {
        CancelEmbeddedVideoScan();
        var cts = new CancellationTokenSource();
        _embeddedVideoScanCts = cts;
        _ = LoadEmbeddedVideosAsync(filePath, cts);
    }

    private void CancelEmbeddedVideoScan()
    {
        if (_embeddedVideoScanCts is null) return;
        var cts = _embeddedVideoScanCts;
        _embeddedVideoScanCts = null;
        try { cts.Cancel(); } catch { }
        // LoadEmbeddedVideosAsync disposes its token source once its background scan returns.
    }

    private async Task LoadEmbeddedVideosAsync(string filePath, CancellationTokenSource cts)
    {
        try
        {
            var videos = await Task.Run(() => PdfEmbeddedVideoService.Scan(filePath), cts.Token);
            if (cts.IsCancellationRequested || !ReferenceEquals(_embeddedVideoScanCts, cts)) return;
            if (_isMarkdownOpen || !string.Equals(_engine.FilePath, filePath, StringComparison.OrdinalIgnoreCase))
                return;
            PdfCanvas.SetEmbeddedVideos(videos);
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            // Best-effort discovery: malformed annotation trees must not affect normal reading.
        }
        finally
        {
            if (ReferenceEquals(_embeddedVideoScanCts, cts)) _embeddedVideoScanCts = null;
            cts.Dispose();
        }
    }

    /// <summary>
    /// Keeps embedded video playback aligned with the reader's active page filters: the
    /// pixel-shader toning (Dark Reading Mode / Soft Paper) for the video frames, and the
    /// Soft Paper focus band for the inline player area.
    /// </summary>
    private void UpdateReadingAppearance()
    {
        bool darkMode = PdfCanvas.InvertColors;
        var darkFilter = PdfCanvas.DarkFilter;
        var softPaper = PdfCanvas.SoftPaper;
        InlineVideoPlayer.SetReadingAppearance(darkMode, darkFilter, softPaper);
        EmbeddedVideoPlayer.SetReadingAppearance(darkMode, darkFilter, softPaper);
        UpdateInlineFocusBandOverlay();
    }

    private void UpdateInlineFocusBandOverlay()
    {
        if (InlineFocusBandOverlay is null) return;
        bool inlineVisible = InlineVideoLayer.Visibility == Visibility.Visible;
        Brush? focusBrush = inlineVisible ? PdfCanvas.FocusOverlayBrush : null;
        if (focusBrush is null || _inlineVideoLastRect.IsEmpty)
        {
            InlineFocusBandOverlay.Visibility = Visibility.Collapsed;
            InlineFocusBandOverlay.Fill = null;
            return;
        }

        InlineFocusBandOverlay.Fill = focusBrush;
        InlineFocusBandOverlay.Clip = new RectangleGeometry(_inlineVideoLastRect);
        InlineFocusBandOverlay.Visibility = Visibility.Visible;
    }

    private void OnEmbeddedVideoActivated(EmbeddedVideoAnnotation annotation)
    {
        if (_isMarkdownOpen || !_engine.IsOpen || string.IsNullOrEmpty(_engine.FilePath)) return;
        if (EmbeddedVideoOverlay.Visibility == Visibility.Visible) return;
        string pdfPath = _engine.FilePath;

        CloseInlineVideo(focusCanvas: false);
        StartInlineVideo(annotation, pdfPath);
    }

    private void StartInlineVideo(EmbeddedVideoAnnotation annotation, string pdfPath)
    {
        _inlineVideoAnnotation = annotation;
        _inlineVideoPdfPath = pdfPath;
        _inlineVideoExtractedPath = null;
        _inlineVideoError = false;
        _inlineVideoLastRect = Rect.Empty;

        InlineVideoPlayer.Close();
        InlineVideoPlayer.Visibility = Visibility.Collapsed;
        InlineVideoStatus.Visibility = Visibility.Visible;
        InlineVideoSpinner.Visibility = Visibility.Visible;
        InlineVideoStatusTitle.Text = "Preparing video…";
        InlineVideoStatusDetail.Text = "Extracting embedded video";
        InlineVideoStatusDetail.ClearValue(ToolTipProperty);
        InlineVideoStatusClose.Visibility = Visibility.Visible;
        InlineVideoLayer.Visibility = Visibility.Visible;
        StartInlineVideoSpinner();
        UpdateInlineVideoLayout();
        UpdateReadingAppearance();

        var cts = new CancellationTokenSource();
        _inlineVideoOpenCts = cts;
        _ = ExtractInlineVideoAsync(pdfPath, annotation, cts);
    }

    private async Task ExtractInlineVideoAsync(string pdfPath, EmbeddedVideoAnnotation annotation, CancellationTokenSource cts)
    {
        try
        {
            string extractedPath = await Task.Run(
                () => PdfEmbeddedVideoService.Extract(pdfPath, annotation, cts.Token),
                cts.Token);

            if (cts.IsCancellationRequested || !ReferenceEquals(_inlineVideoOpenCts, cts)) return;
            if (!Equals(_inlineVideoAnnotation, annotation)) return;
            if (_isMarkdownOpen || !string.Equals(_engine.FilePath, pdfPath, StringComparison.OrdinalIgnoreCase))
                return;

            _inlineVideoExtractedPath = extractedPath;
            _inlineVideoError = false;
            StopInlineVideoSpinner();
            InlineVideoStatus.Visibility = Visibility.Collapsed;
            InlineVideoPlayer.Visibility = Visibility.Visible;
            UpdateInlineVideoLayout();
            InlineVideoPlayer.Open(extractedPath);
            if (InlineVideoLayer.Visibility == Visibility.Visible)
                InlineVideoPlayer.Focus();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_inlineVideoOpenCts, cts) &&
                Equals(_inlineVideoAnnotation, annotation) &&
                InlineVideoLayer.Visibility == Visibility.Visible)
            {
                ShowInlineVideoError(ex);
            }
        }
        finally
        {
            if (ReferenceEquals(_inlineVideoOpenCts, cts)) _inlineVideoOpenCts = null;
            cts.Dispose();
        }
    }

    private void ShowInlineVideoError(Exception exception)
    {
        _inlineVideoError = true;
        StopInlineVideoSpinner();
        InlineVideoPlayer.Close();
        InlineVideoPlayer.Visibility = Visibility.Collapsed;
        InlineVideoStatus.Visibility = Visibility.Visible;
        InlineVideoSpinner.Visibility = Visibility.Collapsed;
        InlineVideoStatusTitle.Text = "Couldn't open embedded video";
        InlineVideoStatusDetail.Text = string.IsNullOrWhiteSpace(exception.Message)
            ? "This PDF's embedded video stream could not be extracted."
            : exception.Message;
        InlineVideoStatusDetail.ToolTip = exception.ToString();
        InlineVideoStatusClose.Visibility = Visibility.Visible;
        UpdateInlineVideoLayout();
    }

    private void UpdateInlineVideoLayout()
    {
        if (_inlineVideoAnnotation is null || InlineVideoLayer.Visibility != Visibility.Visible) return;
        if (!PdfCanvas.TryGetEmbeddedVideoScreenRect(_inlineVideoAnnotation, out Rect rect)) return;

        double left = rect.X;
        double top = rect.Y;
        double width = Math.Max(1.0, rect.Width);
        double height = Math.Max(1.0, rect.Height);

        if (Math.Abs(left - _inlineVideoLastRect.X) > 0.1 ||
            Math.Abs(top - _inlineVideoLastRect.Y) > 0.1 ||
            Math.Abs(width - _inlineVideoLastRect.Width) > 0.1 ||
            Math.Abs(height - _inlineVideoLastRect.Height) > 0.1)
        {
            _inlineVideoLastRect = new Rect(left, top, width, height);
            // Translate instead of Canvas.Left/Top so scrolling only updates a render
            // transform rather than forcing a layout pass for the video every frame.
            _inlinePlayerTranslate.X = left;
            _inlinePlayerTranslate.Y = top;
            InlineVideoPlayer.Width = width;
            InlineVideoPlayer.Height = height;
            _inlineStatusTranslate.X = left;
            _inlineStatusTranslate.Y = top;
            InlineVideoStatus.Width = width;
            InlineVideoStatus.Height = height;

            bool compact = width < 360 || height < 96;
            if (_inlineVideoStatusCompact != compact)
            {
                _inlineVideoStatusCompact = compact;
                InlineVideoStatusDetail.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
                InlineVideoStatusContent.Margin = compact ? new Thickness(6, 4, 6, 4) : new Thickness(10, 8, 10, 8);
                InlineVideoStatusTitle.FontSize = compact ? 11.5 : 12.5;
            }
            UpdateInlineFocusBandOverlay();
        }

        // Pause when the video scrolls completely out of view so audio doesn't keep
        // playing from an off-screen page region.
        if (!_inlineVideoError && InlineVideoPlayer.IsMediaLoaded && InlineVideoPlayer.IsPlaying)
        {
            var viewport = new Rect(0, 0, PdfCanvas.ActualWidth, PdfCanvas.ActualHeight);
            if (!rect.IntersectsWith(viewport))
                InlineVideoPlayer.Pause();
        }
    }

    private void OpenExpandedVideo(bool fullscreen)
    {
        if (_inlineVideoAnnotation is null || _inlineVideoExtractedPath is null) return;
        if (EmbeddedVideoOverlay.Visibility == Visibility.Visible) return;

        double ratio = InlineVideoPlayer.PositionRatio;
        bool wasPlaying = InlineVideoPlayer.IsPlaying;
        bool hadMedia = InlineVideoPlayer.IsMediaLoaded;
        var annotation = _inlineVideoAnnotation;
        string extractedPath = _inlineVideoExtractedPath;

        InlineVideoPlayer.Close();
        InlineVideoPlayer.Visibility = Visibility.Collapsed;
        InlineVideoLayer.Visibility = Visibility.Collapsed;
        UpdateInlineFocusBandOverlay();

        _expandedVideoFromInline = true;
        ShowExpandedVideoModal(annotation, extractedPath, ratio, autoPlay: hadMedia ? wasPlaying : true, fullscreen);
    }

    private void ShowExpandedVideoModal(EmbeddedVideoAnnotation annotation, string extractedPath, double startRatio, bool autoPlay, bool fullscreen)
    {
        _embeddedVideoFullscreen = false;
        EmbeddedVideoHeader.Visibility = Visibility.Visible;
        EmbeddedVideoModal.Margin = new Thickness(28, 22, 28, 22);
        EmbeddedVideoOverlay.Background = EmbeddedVideoScrimBrush;
        EmbeddedVideoTitleText.Text = string.IsNullOrWhiteSpace(annotation.DisplayName)
            ? "Embedded video"
            : annotation.DisplayName;
        EmbeddedVideoSubtitleText.Text = $"Embedded in PDF · Page {annotation.PageIndex + 1}";
        StopEmbeddedVideoSpinner();
        EmbeddedVideoStatusPanel.Visibility = Visibility.Collapsed;
        EmbeddedVideoPlayer.Close();
        EmbeddedVideoPlayer.SetInlineMode(false);
        EmbeddedVideoPlayer.Visibility = Visibility.Visible;
        EmbeddedVideoOverlay.Visibility = Visibility.Visible;
        EmbeddedVideoPlayer.UpdateLayout();
        EmbeddedVideoPlayer.Open(extractedPath, startRatio, autoPlay);
        if (fullscreen) SetEmbeddedVideoFullscreen(true);
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (EmbeddedVideoOverlay.Visibility == Visibility.Visible)
                EmbeddedVideoOverlay.Focus();
        });
    }

    private void SetEmbeddedVideoFullscreen(bool fullscreen)
    {
        if (_embeddedVideoFullscreen == fullscreen) return;
        _embeddedVideoFullscreen = fullscreen;
        EmbeddedVideoPlayer.SetFullscreen(fullscreen);
        if (fullscreen)
        {
            EmbeddedVideoHeader.Visibility = Visibility.Collapsed;
            EmbeddedVideoModal.Margin = new Thickness(0);
            EmbeddedVideoOverlay.Background = Brushes.Black;
        }
        else
        {
            EmbeddedVideoHeader.Visibility = Visibility.Visible;
            EmbeddedVideoModal.Margin = new Thickness(28, 22, 28, 22);
            EmbeddedVideoOverlay.Background = EmbeddedVideoScrimBrush;
        }
    }

    private void CloseExpandedVideo(bool restoreInline, bool focusCanvas)
    {
        double ratio = EmbeddedVideoPlayer.PositionRatio;
        bool wasPlaying = EmbeddedVideoPlayer.IsPlaying;
        bool hadMedia = EmbeddedVideoPlayer.IsMediaLoaded;

        if (_embeddedVideoFullscreen)
        {
            _embeddedVideoFullscreen = false;
            EmbeddedVideoPlayer.SetFullscreen(false);
        }
        EmbeddedVideoHeader.Visibility = Visibility.Visible;
        EmbeddedVideoModal.Margin = new Thickness(28, 22, 28, 22);
        EmbeddedVideoOverlay.Background = EmbeddedVideoScrimBrush;
        EmbeddedVideoPlayer.Close();
        EmbeddedVideoPlayer.Visibility = Visibility.Collapsed;
        EmbeddedVideoStatusPanel.Visibility = Visibility.Collapsed;
        EmbeddedVideoOverlay.Visibility = Visibility.Collapsed;

        bool restore = restoreInline &&
                       _expandedVideoFromInline &&
                       _inlineVideoAnnotation is not null &&
                       _inlineVideoExtractedPath is not null &&
                       !_isMarkdownOpen &&
                       _engine.IsOpen &&
                       string.Equals(_engine.FilePath, _inlineVideoPdfPath, StringComparison.OrdinalIgnoreCase);
        _expandedVideoFromInline = false;

        if (restore)
        {
            RestoreInlineVideo(ratio, hadMedia && wasPlaying);
        }
        else if (focusCanvas && !_isMarkdownOpen && _engine.IsOpen)
        {
            PdfCanvas.Focus();
        }
    }

    private void RestoreInlineVideo(double ratio, bool autoPlay)
    {
        if (_inlineVideoAnnotation is null || _inlineVideoExtractedPath is null) return;
        _inlineVideoLastRect = Rect.Empty;
        InlineVideoStatus.Visibility = Visibility.Collapsed;
        InlineVideoPlayer.Visibility = Visibility.Visible;
        InlineVideoLayer.Visibility = Visibility.Visible;
        UpdateInlineVideoLayout();
        UpdateReadingAppearance();
        InlineVideoPlayer.Open(_inlineVideoExtractedPath, ratio, autoPlay);
        InlineVideoPlayer.Focus();
    }

    private void CloseInlineVideo(bool focusCanvas = true)
    {
        if (_inlineVideoOpenCts is not null)
        {
            var cts = _inlineVideoOpenCts;
            _inlineVideoOpenCts = null;
            try { cts.Cancel(); } catch { }
            // ExtractInlineVideoAsync disposes its token source when extraction finishes.
        }

        StopInlineVideoSpinner();
        InlineVideoPlayer.Close();
        InlineVideoPlayer.Visibility = Visibility.Collapsed;
        InlineVideoStatus.Visibility = Visibility.Collapsed;
        InlineVideoLayer.Visibility = Visibility.Collapsed;
        UpdateInlineFocusBandOverlay();
        _inlineVideoAnnotation = null;
        _inlineVideoPdfPath = null;
        _inlineVideoExtractedPath = null;
        _inlineVideoError = false;
        _inlineVideoLastRect = Rect.Empty;

        if (focusCanvas && !_isMarkdownOpen && _engine.IsOpen)
            PdfCanvas.Focus();
    }

    private void CloseEmbeddedVideo(bool focusCanvas = true)
    {
        CloseExpandedVideo(restoreInline: false, focusCanvas: false);
        CloseInlineVideo(focusCanvas: false);
        if (focusCanvas && !_isMarkdownOpen && _engine.IsOpen)
            PdfCanvas.Focus();
    }

    private void StartInlineVideoSpinner()
    {
        var animation = new DoubleAnimation(0, 360, TimeSpan.FromSeconds(0.9))
        {
            RepeatBehavior = RepeatBehavior.Forever
        };
        InlineVideoSpinnerRotate.BeginAnimation(RotateTransform.AngleProperty, animation);
    }

    private void StopInlineVideoSpinner()
    {
        InlineVideoSpinnerRotate.BeginAnimation(RotateTransform.AngleProperty, null);
        InlineVideoSpinnerRotate.Angle = 0;
    }

    private void StartEmbeddedVideoSpinner()
    {
        var animation = new DoubleAnimation(0, 360, TimeSpan.FromSeconds(0.9))
        {
            RepeatBehavior = RepeatBehavior.Forever
        };
        EmbeddedVideoSpinnerRotate.BeginAnimation(RotateTransform.AngleProperty, animation);
    }

    private void StopEmbeddedVideoSpinner()
    {
        EmbeddedVideoSpinnerRotate.BeginAnimation(RotateTransform.AngleProperty, null);
        EmbeddedVideoSpinnerRotate.Angle = 0;
    }

    private void CloseInlineVideo_Click(object sender, RoutedEventArgs e) =>
        CloseInlineVideo();

    private void InlineVideoPlayer_ExpandRequested(object? sender, EventArgs e) =>
        OpenExpandedVideo(fullscreen: false);

    private void InlineVideoPlayer_FullscreenRequested(object? sender, EventArgs e) =>
        OpenExpandedVideo(fullscreen: true);

    private void InlineVideoPlayer_CloseRequested(object? sender, EventArgs e) =>
        CloseInlineVideo();

    private void CloseEmbeddedVideo_Click(object sender, RoutedEventArgs e) =>
        CloseExpandedVideo(restoreInline: true, focusCanvas: true);

    private void EmbeddedVideoOverlay_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        CloseExpandedVideo(restoreInline: true, focusCanvas: true);
        e.Handled = true;
    }

    private void EmbeddedVideoModal_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // Keep clicks inside the card from closing the modal; child controls still see them first.
        e.Handled = true;
    }

    private void EmbeddedVideoPlayer_FullscreenRequested(object? sender, EventArgs e)
    {
        if (EmbeddedVideoOverlay.Visibility != Visibility.Visible) return;
        if (!EmbeddedVideoPlayer.IsMediaLoaded && !_embeddedVideoFullscreen) return;
        SetEmbeddedVideoFullscreen(!_embeddedVideoFullscreen);
    }

    private void HandleInlineVideoKeyDown(KeyEventArgs e)
    {
        var mods = Keyboard.Modifiers;
        if ((mods == ModifierKeys.Alt && e.Key == Key.F4) ||
            (e.Key == Key.System && e.SystemKey == Key.F4))
        {
            return;
        }
        if ((mods & (ModifierKeys.Control | ModifierKeys.Alt)) != 0)
        {
            return;
        }
        if (Keyboard.FocusedElement is Button && e.Key is Key.Enter or Key.Space)
        {
            return;
        }

        switch (e.Key)
        {
            case Key.Escape:
                if (InlineVideoPlayer.DismissSpeedMenu())
                {
                    e.Handled = true;
                    break;
                }
                CloseInlineVideo();
                e.Handled = true;
                break;
            case Key.F:
            case Key.F11:
                if (e.IsRepeat)
                {
                    e.Handled = true;
                    break;
                }
                if (InlineVideoPlayer.IsMediaLoaded)
                    OpenExpandedVideo(fullscreen: true);
                e.Handled = true;
                break;
            case Key.Space:
            case Key.K:
                if (e.IsRepeat)
                {
                    e.Handled = true;
                    break;
                }
                if (mods == ModifierKeys.None)
                    InlineVideoPlayer.TogglePlayPause();
                e.Handled = true;
                break;
            case Key.Left:
                InlineVideoPlayer.SeekBy(TimeSpan.FromSeconds(-10));
                e.Handled = true;
                break;
            case Key.Right:
                InlineVideoPlayer.SeekBy(TimeSpan.FromSeconds(10));
                e.Handled = true;
                break;
            case Key.Up:
                InlineVideoPlayer.AdjustVolume(0.05);
                e.Handled = true;
                break;
            case Key.Down:
                InlineVideoPlayer.AdjustVolume(-0.05);
                e.Handled = true;
                break;
            case Key.M:
                InlineVideoPlayer.ToggleMute();
                e.Handled = true;
                break;
            case Key.Home:
                InlineVideoPlayer.SeekToStart();
                e.Handled = true;
                break;
            case Key.End:
                InlineVideoPlayer.SeekToEnd();
                e.Handled = true;
                break;
            case Key.Tab:
                break;
            default:
                e.Handled = true;
                break;
        }
    }

    private void HandleEmbeddedVideoKeyDown(KeyEventArgs e)
    {
        var mods = Keyboard.Modifiers;
        if ((mods == ModifierKeys.Alt && e.Key == Key.F4) ||
            (e.Key == Key.System && e.SystemKey == Key.F4))
        {
            return;
        }
        if (Keyboard.FocusedElement is Button && e.Key is Key.Enter or Key.Space)
        {
            return;
        }

        switch (e.Key)
        {
            case Key.Escape:
                if (EmbeddedVideoPlayer.DismissSpeedMenu())
                {
                    e.Handled = true;
                    break;
                }
                if (_embeddedVideoFullscreen)
                {
                    SetEmbeddedVideoFullscreen(false);
                }
                else
                {
                    CloseExpandedVideo(restoreInline: true, focusCanvas: true);
                }
                e.Handled = true;
                break;
            case Key.F:
            case Key.F11:
                if (e.IsRepeat)
                {
                    e.Handled = true;
                    break;
                }
                if (EmbeddedVideoPlayer.IsMediaLoaded)
                    SetEmbeddedVideoFullscreen(!_embeddedVideoFullscreen);
                e.Handled = true;
                break;
            case Key.Space:
            case Key.K:
                if (e.IsRepeat)
                {
                    e.Handled = true;
                    break;
                }
                if (mods == ModifierKeys.None)
                    EmbeddedVideoPlayer.TogglePlayPause();
                e.Handled = true;
                break;
            case Key.Left:
                EmbeddedVideoPlayer.SeekBy(TimeSpan.FromSeconds(-10));
                e.Handled = true;
                break;
            case Key.Right:
                EmbeddedVideoPlayer.SeekBy(TimeSpan.FromSeconds(10));
                e.Handled = true;
                break;
            case Key.Up:
                EmbeddedVideoPlayer.AdjustVolume(0.05);
                e.Handled = true;
                break;
            case Key.Down:
                EmbeddedVideoPlayer.AdjustVolume(-0.05);
                e.Handled = true;
                break;
            case Key.M:
                EmbeddedVideoPlayer.ToggleMute();
                e.Handled = true;
                break;
            case Key.Home:
                EmbeddedVideoPlayer.SeekToStart();
                e.Handled = true;
                break;
            case Key.End:
                EmbeddedVideoPlayer.SeekToEnd();
                e.Handled = true;
                break;
            case Key.Tab:
                break;
            default:
                e.Handled = true;
                break;
        }
    }

    #endregion

    private void ApplyDefaultZoom(string mode)
    {
        switch (mode)
        {
            case "fit-page": PdfCanvas.FitPage(); break;
            case "1.0": PdfCanvas.SetZoom(1.0); break;
            case "1.25": PdfCanvas.SetZoom(1.25); break;
            default: PdfCanvas.FitWidth(); break;
        }
    }

    private void SaveCurrentFileProgress()
    {
        if (_isMarkdownOpen && _currentMarkdownPath is not null)
        {
            _recentFiles.RecordFileProgress(_currentMarkdownPath, 0, MarkdownViewer.Zoom / 100.0, 0, GetMarkdownScrollRatio());
        }
        else if (_engine.IsOpen && _engine.FilePath is not null)
        {
            _recentFiles.RecordFileProgress(
                _engine.FilePath,
                PdfCanvas.CurrentPageIndex,
                PdfCanvas.Zoom,
                PdfCanvas.RotationDegrees);
        }
    }

    private void OnCurrentPageChanged(int pageIndex)
    {
        PageInputBox.Text = (pageIndex + 1).ToString();
        if (ChatPanel.Visibility == Visibility.Visible)
            RefreshChatScopeUi(askIfNeeded: true);

        for (int i = 0; i < _thumbnails.Count; i++)
        {
            _thumbnails[i].IsCurrent = i == pageIndex;
        }

        if (SidebarPanel.Visibility == Visibility.Visible &&
            PagesTabRadio.IsChecked == true &&
            pageIndex >= 0 && pageIndex < _thumbnails.Count)
        {
            _suppressThumbSelection = true;
            ThumbnailList.SelectedIndex = pageIndex;
            ThumbnailList.ScrollIntoView(_thumbnails[pageIndex]);
            _suppressThumbSelection = false;
        }
        else if (SidebarPanel.Visibility == Visibility.Visible &&
                 OutlineTabRadio.IsChecked == true &&
                 _outlineEntries.Count > 0)
        {
            int activeOutlineIdx = -1;
            for (int i = 0; i < _outlineEntries.Count; i++)
            {
                if (_outlineEntries[i].PageIndex <= pageIndex)
                    activeOutlineIdx = i;
                else
                    break;
            }

            if (activeOutlineIdx >= 0 && OutlineList.SelectedIndex != activeOutlineIdx)
            {
                _suppressOutlineSelection = true;
                OutlineList.SelectedIndex = activeOutlineIdx;
                OutlineList.ScrollIntoView(_outlineEntries[activeOutlineIdx]);
                _suppressOutlineSelection = false;
            }
        }
    }

    private void NavigatePdfToPage(int pageIndex, bool immediate)
    {
        if (!_engine.IsOpen || _isMarkdownOpen) return;
        NavigatePdfToTarget(new PdfNavigationTarget(pageIndex), immediate);
    }

    private void NavigatePdfToTarget(PdfNavigationTarget target, bool immediate)
    {
        if (!_engine.IsOpen || _isMarkdownOpen) return;
        _pdfNavigationHistory.Record(PdfCanvas.GetCurrentNavigationTarget());
        _pdfNavigationHistory.Record(target with { PageIndex = Math.Clamp(target.PageIndex, 0, _engine.PageCount - 1) });
        PdfCanvas.NavigateToTarget(target, immediate);
    }

    private void NavigatePdfHistory(bool goBack)
    {
        PdfNavigationTarget? target = goBack ? _pdfNavigationHistory.GoBack() : _pdfNavigationHistory.GoForward();
        if (target is PdfNavigationTarget navigationTarget) PdfCanvas.NavigateToTarget(navigationTarget, immediate: false);
    }

    private void OnZoomChanged(double zoom)
    {
        ZoomPercentText.Text = $"{(int)Math.Round(zoom * 100)}%";
        UpdateInlineVideoLayout();
    }

    private void OnAutoScrollChanged(bool active)
    {
        AutoScrollToggle.IsChecked = active;
        AutoScrollPill.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        if (active)
        {
            double speed = _recentFiles.State.Reader?.AutoScrollSpeedPxPerSec ?? 48;
            AutoScrollPillText.Text = $"Auto-scroll • {Math.Round(speed)} px/s";
        }
    }

    private void OnCanvasScrollChanged(double scrollY, double maxScrollY, double scrollX, double maxScrollX)
    {
        _suppressScrollEvents = true;

        // Only touch scrollbar properties that actually changed: assigning identical values
        // every animation frame still invalidates measure/arrange in WPF's ScrollBar template.
        double maximumY = Math.Max(0, maxScrollY);
        double viewportH = Math.Max(1, PdfCanvas.ActualHeight);
        if (VerticalScrollBar.Minimum != 0) VerticalScrollBar.Minimum = 0;
        if (VerticalScrollBar.Maximum != maximumY) VerticalScrollBar.Maximum = maximumY;
        if (VerticalScrollBar.ViewportSize != viewportH) VerticalScrollBar.ViewportSize = viewportH;
        double valueY = Math.Clamp(scrollY, 0, maximumY);
        if (VerticalScrollBar.Value != valueY) VerticalScrollBar.Value = valueY;
        bool verticalEnabled = maximumY > 0.5;
        if (VerticalScrollBar.IsEnabled != verticalEnabled) VerticalScrollBar.IsEnabled = verticalEnabled;

        bool needHoriz = maxScrollX > 2;
        var horizVisibility = needHoriz ? Visibility.Visible : Visibility.Collapsed;
        if (HorizontalScrollBar.Visibility != horizVisibility) HorizontalScrollBar.Visibility = horizVisibility;
        if (needHoriz)
        {
            if (HorizontalScrollBar.Minimum != 0) HorizontalScrollBar.Minimum = 0;
            if (HorizontalScrollBar.Maximum != maxScrollX) HorizontalScrollBar.Maximum = maxScrollX;
            double viewportW = Math.Max(1, PdfCanvas.ActualWidth);
            if (HorizontalScrollBar.ViewportSize != viewportW) HorizontalScrollBar.ViewportSize = viewportW;
            double valueX = Math.Clamp(scrollX, 0, maxScrollX);
            if (HorizontalScrollBar.Value != valueX) HorizontalScrollBar.Value = valueX;
        }

        _suppressScrollEvents = false;
        UpdateInlineVideoLayout();
    }

    private void OnCachePageRendered(PageCacheKey key, BitmapSource bitmap)
    {
        if (key.Tier != RenderTier.Thumbnail) return;
        int activeSig = PdfCanvas.InvertColors ? PdfCanvas.DarkFilter.ComputeSignature() : 0;
        if (key.RotationDegrees != PdfCanvas.RotationDegrees ||
            key.InvertColors != PdfCanvas.InvertColors ||
            key.FilterSignature != activeSig)
            return;

        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            if (key.PageIndex >= 0 && key.PageIndex < _thumbnails.Count)
            {
                _thumbnails[key.PageIndex].Image = bitmap;
            }
        });
    }

    #endregion

    #region Quick Settings Popover & Full Settings Page

    private void SyncFilterControls(DarkFilterSettings filter)
    {
        _suppressFilterEvents = true;
        BgLevelSlider.Value = Math.Clamp(filter.BackgroundLevel, 0, 80);
        TextLevelSlider.Value = Math.Clamp(filter.TextLevel, 150, 255);
        WarmthSlider.Value = Math.Clamp(filter.Warmth, 0.0, 1.0);
        KeepColorsCheckBox.IsChecked = !filter.Grayscale;
        _suppressFilterEvents = false;
        UpdateDarkValueLabels(filter);
        UpdatePresetHighlight(filter);
    }

    private void UpdateDarkValueLabels(DarkFilterSettings filter)
    {
        SetTextIfChanged(BgLevelValue, Math.Clamp(filter.BackgroundLevel, 0, 80).ToString());
        SetTextIfChanged(TextLevelValue, Math.Clamp(filter.TextLevel, 150, 255).ToString());
        SetTextIfChanged(WarmthValue, $"{(int)Math.Round(Math.Clamp(filter.Warmth, 0.0, 1.0) * 100)}%");
    }

    private static void SetTextIfChanged(TextBlock target, string text)
    {
        if (!string.Equals(target.Text, text, StringComparison.Ordinal))
            target.Text = text;
    }

    private void UpdatePresetHighlight(DarkFilterSettings filter)
    {
        SetPresetActive(PresetBlackButton, MatchesPreset(filter, 0, 232, 0.0, false), ref _presetBlackActive);
        SetPresetActive(PresetGraphiteButton, MatchesPreset(filter, 24, 228, 0.25, false), ref _presetGraphiteActive);
        SetPresetActive(PresetSepiaButton, MatchesPreset(filter, 34, 222, 0.78, true), ref _presetSepiaActive);
    }

    private static bool MatchesPreset(DarkFilterSettings actual, int backgroundLevel, int textLevel, double warmth, bool grayscale) =>
        actual.BackgroundLevel == backgroundLevel &&
        actual.TextLevel == textLevel &&
        Math.Abs(actual.Warmth - warmth) < 0.005 &&
        actual.Grayscale == grayscale;

    private void SetPresetActive(Button button, bool active, ref bool current)
    {
        if (current == active) return;
        current = active;
        if (active)
        {
            _presetActiveBackground ??= (Brush)FindResource("ActiveBgBrush");
            _presetAccentBorder ??= (Brush)FindResource("AccentBrush");
        }
        button.Background = active ? _presetActiveBackground : Brushes.Transparent;
        button.BorderBrush = active ? _presetAccentBorder : Brushes.Transparent;
        button.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
    }

    private DarkFilterSettings ReadFilterFromControls() => new()
    {
        BackgroundLevel = (int)Math.Round(BgLevelSlider.Value),
        TextLevel = (int)Math.Round(TextLevelSlider.Value),
        Contrast = _recentFiles.State.DarkFilter?.Contrast ?? 1.0,
        Warmth = Math.Round(WarmthSlider.Value, 2),
        Grayscale = KeepColorsCheckBox.IsChecked != true
    };

    private void ApplyDarkFilter(DarkFilterSettings filter, bool immediate)
    {
        _recentFiles.State.DarkFilter = filter.Clone();
        PdfCanvas.SetDarkFilter(filter, immediate);

        if (immediate)
        {
            _filterSaveTimer.Stop();
            _recentFiles.Save();
        }
        else
        {
            _filterSaveTimer.Stop();
            _filterSaveTimer.Start();
        }

        if (PdfCanvas.InvertColors)
        {
            if (immediate)
            {
                _thumbnailRefreshTimer.Stop();
                RefreshThumbnailImages();
            }
            else
            {
                // Thumbnails trail the live page preview and update once the drag settles.
                _thumbnailRefreshTimer.Stop();
                _thumbnailRefreshTimer.Start();
            }
        }
    }

    private void DarkSettingsToggle_Click(object sender, RoutedEventArgs e)
    {
        DarkSettingsPopup.IsOpen = DarkSettingsToggle.IsChecked == true;
    }

    private void DarkSettingsPopup_Opened(object? sender, EventArgs e) => SyncQuickSettingsForMode();

    private void DarkSettingsPopup_Closed(object? sender, EventArgs e)
    {
        DarkSettingsToggle.IsChecked = false;
    }

    private void DarkFilterSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressFilterEvents || !IsLoaded) return;
        var filter = ReadFilterFromControls();
        UpdateDarkValueLabels(filter);
        UpdatePresetHighlight(filter);
        ApplyDarkFilter(filter, immediate: false);
    }

    private void KeepColorsCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressFilterEvents) return;
        var filter = ReadFilterFromControls();
        UpdatePresetHighlight(filter);
        ApplyDarkFilter(filter, immediate: true);
    }

    private void PresetBlack_Click(object sender, RoutedEventArgs e) =>
        ApplyPreset(DarkFilterSettings.PresetBlack());

    private void PresetGraphite_Click(object sender, RoutedEventArgs e) =>
        ApplyPreset(DarkFilterSettings.PresetGraphite());

    private void PresetSepia_Click(object sender, RoutedEventArgs e) =>
        ApplyPreset(DarkFilterSettings.PresetSepia());

    private void ApplyPreset(DarkFilterSettings preset)
    {
        SyncFilterControls(preset);
        ApplyDarkFilter(preset, immediate: true);
    }

    /// <summary>
    /// Quick settings adapt to the active reading mode: dark mode exposes the dark-filter
    /// sliders, while light mode exposes the Soft Paper sliders and its on/off toggle.
    /// </summary>
    private void SyncQuickSettingsForMode()
    {
        if (QuickDarkModePanel is null || QuickSoftPaperPanel is null) return;

        bool darkMode = PdfCanvas.InvertColors;
        QuickDarkModePanel.Visibility = darkMode ? Visibility.Visible : Visibility.Collapsed;
        QuickSoftPaperPanel.Visibility = darkMode ? Visibility.Collapsed : Visibility.Visible;

        if (darkMode)
        {
            SyncFilterControls(_recentFiles.State.DarkFilter ?? DarkFilterSettings.PresetGraphite());
        }
        else
        {
            SyncQuickSoftPaperControls(_recentFiles.State.SoftPaper ??= new SoftPaperSettings());
        }
    }

    private void SyncQuickSoftPaperControls(SoftPaperSettings settings)
    {
        _suppressFilterEvents = true;
        QuickSoftPaperEnabledCheck.IsChecked = settings.Enabled;
        QuickSoftPaperLevelSlider.Value = Math.Clamp(settings.PaperLevelPercent, 86, 96);
        QuickSoftPaperGrainSlider.Value = Math.Round(Math.Clamp(settings.Grain, 0.0, 1.0) * 100.0);
        QuickSoftPaperWarmthSlider.Value = Math.Round(Math.Clamp(settings.Warmth, 0.0, 1.0) * 100.0);
        _suppressFilterEvents = false;

        UpdateQuickSoftPaperValueLabels(settings);
        UpdateQuickSoftPaperAvailability();
    }

    private void UpdateQuickSoftPaperValueLabels(SoftPaperSettings settings)
    {
        SetTextIfChanged(QuickSoftPaperLevelValue, $"{Math.Clamp(settings.PaperLevelPercent, 86, 96)}%");
        SetTextIfChanged(QuickSoftPaperGrainValue, $"{(int)Math.Round(Math.Clamp(settings.Grain, 0.0, 1.0) * 100)}%");
        SetTextIfChanged(QuickSoftPaperWarmthValue, $"{(int)Math.Round(Math.Clamp(settings.Warmth, 0.0, 1.0) * 100)}%");
    }

    private void UpdateQuickSoftPaperAvailability()
    {
        // Soft Paper is a cached CPU page filter now, so it is available on every display.
        QuickSoftPaperEnabledCheck.IsEnabled = true;
        QuickSoftPaperLevelSlider.IsEnabled = true;
        QuickSoftPaperGrainSlider.IsEnabled = true;
        QuickSoftPaperWarmthSlider.IsEnabled = true;
        QuickSoftPaperUnavailableNote.Visibility = Visibility.Collapsed;
    }

    private SoftPaperSettings ReadQuickSoftPaperFromControls()
    {
        var stored = (_recentFiles.State.SoftPaper ?? new SoftPaperSettings()).Clone();
        return new SoftPaperSettings
        {
            Enabled = QuickSoftPaperEnabledCheck.IsChecked == true,
            Strength = stored.Strength,
            Warmth = Math.Round(QuickSoftPaperWarmthSlider.Value / 100.0, 2),
            PaperLevelPercent = (int)Math.Round(QuickSoftPaperLevelSlider.Value),
            Grain = Math.Round(QuickSoftPaperGrainSlider.Value / 100.0, 2),
            FocusEnabled = stored.FocusEnabled,
            Focus = stored.Focus
        };
    }

    private void ApplyQuickSoftPaper(SoftPaperSettings settings, bool immediate)
    {
        _recentFiles.State.SoftPaper = settings.Clone();
        PdfCanvas.SetSoftPaper(settings);
        // Keep the full Settings page and the quick toggle/labels in sync (e.g. after a
        // slider drag auto-enables the filter).
        SyncQuickSoftPaperControls(settings);
        SyncSoftPaperControls(settings);

        if (immediate)
        {
            _filterSaveTimer.Stop();
            _recentFiles.Save();
        }
        else
        {
            _filterSaveTimer.Stop();
            _filterSaveTimer.Start();
        }
    }

    private void QuickSoftPaperSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressFilterEvents || !IsLoaded || PdfCanvas.InvertColors) return;
        var settings = ReadQuickSoftPaperFromControls();
        settings.Enabled = true; // touching a light-mode quick slider turns Soft Paper on
        UpdateQuickSoftPaperValueLabels(settings);
        ApplyQuickSoftPaper(settings, immediate: false);
    }

    private void QuickSoftPaperEnabledCheck_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressFilterEvents || !IsLoaded) return;
        ApplyQuickSoftPaper(ReadQuickSoftPaperFromControls(), immediate: true);
    }

    private void OpenFullSettings_Click(object sender, RoutedEventArgs e) => OpenSettingsPage();

    private void OpenSettingsPage()
    {
        DarkSettingsPopup.IsOpen = false;
        SyncReaderSettingsPage(_recentFiles.State.Reader ?? new ReaderSettings());
        SyncSoftPaperControls(_recentFiles.State.SoftPaper ??= new SoftPaperSettings());
        SyncMarkdownStyleControls();
        SyncPerformanceOverlayControls();
        SyncAiProviderSettingsPage();
        SyncChatSettingsPage(_recentFiles.State.Chat ??= new ChatSettings());

        SettingsOverlay.Visibility = Visibility.Visible;
        UpdateSettingsDrawerWidth();
        ApplySettingsTab(_activeSettingsTab);
    }

    private static bool IsAiSettingsTab(string tab) =>
        tab is "Providers" or "Models" or "Prompts" or "Structured";

    private void UpdateSettingsDrawerWidth()
    {
        if (SettingsOverlay.Visibility != Visibility.Visible) return;
        bool aiTab = IsAiSettingsTab(_activeSettingsTab);
        double fraction = aiTab ? 0.78 : 0.52;
        double min = aiTab ? 720 : 560;
        double max = aiTab ? 1180 : 720;
        SettingsColumn.Width = new GridLength(Math.Clamp(
            ActualWidth > 0 ? ActualWidth * fraction : (aiTab ? 860 : 660),
            min,
            max));
    }

    private void CloseSettingsDrawer()
    {
        if (ProviderSetupOverlay is not null) ProviderSetupOverlay.Visibility = Visibility.Collapsed;
        SettingsOverlay.Visibility = Visibility.Collapsed;
        SettingsColumn.Width = new GridLength(0);
    }

    private void CloseSettingsPage_Click(object sender, RoutedEventArgs e)
    {
        CloseSettingsDrawer();
        if (_isMarkdownOpen) MarkdownViewer.Focus(); else PdfCanvas.Focus();
    }

    private void SettingsTab_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || SettingsPanelReading is null) return;
        string tab = ReferenceEquals(sender, SettingsTabNavigation) ? "Navigation"
            : ReferenceEquals(sender, SettingsTabMarkdown) ? "Markdown"
            : ReferenceEquals(sender, SettingsTabProviders) ? "Providers"
            : ReferenceEquals(sender, SettingsTabModels) ? "Models"
            : ReferenceEquals(sender, SettingsTabPrompts) ? "Prompts"
            : ReferenceEquals(sender, SettingsTabStructured) ? "Structured"
            : ReferenceEquals(sender, SettingsTabAdvanced) ? "Advanced"
            : "Reading";
        ApplySettingsTab(tab);
    }

    private void ApplySettingsTab(string tab)
    {
        _activeSettingsTab = tab;
        SettingsPanelReading.Visibility = tab == "Reading" ? Visibility.Visible : Visibility.Collapsed;
        SettingsPanelNavigation.Visibility = tab == "Navigation" ? Visibility.Visible : Visibility.Collapsed;
        SettingsPanelMarkdown.Visibility = tab == "Markdown" ? Visibility.Visible : Visibility.Collapsed;
        SettingsPanelProviders.Visibility = tab == "Providers" ? Visibility.Visible : Visibility.Collapsed;
        SettingsPanelModels.Visibility = tab == "Models" ? Visibility.Visible : Visibility.Collapsed;
        SettingsPanelPrompts.Visibility = tab == "Prompts" ? Visibility.Visible : Visibility.Collapsed;
        SettingsPanelStructured.Visibility = tab == "Structured" ? Visibility.Visible : Visibility.Collapsed;
        SettingsPanelAdvanced.Visibility = tab == "Advanced" ? Visibility.Visible : Visibility.Collapsed;
        if (IsAiSettingsTab(tab))
        {
            if (tab is "Providers" or "Models") SyncAiProviderSettingsPage();
            UpdateSettingsDrawerWidth();
        }
        else UpdateSettingsDrawerWidth();
        SettingsPaneScroll?.ScrollToTop();
        UpdateSettingsContextNotes();
    }

    private void OpenMarkdownSettingsTab_Click(object sender, RoutedEventArgs e)
    {
        SettingsTabMarkdown.IsChecked = true;
    }

    private void OpenChatSettingsTab_Click(object sender, RoutedEventArgs e)
    {
        _activeSettingsTab = "Prompts";
        OpenSettingsPage();
        SettingsTabPrompts.IsChecked = true;
    }

    private void NavAdvancedToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (NavAdvancedPanel is null || NavAdvancedToggle is null) return;
        NavAdvancedPanel.Visibility = NavAdvancedToggle.IsChecked == true
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void UpdateSettingsContextNotes()
    {
        if (MdPdfNote is null) return;
        MdPdfNote.Visibility = _isMarkdownOpen ? Visibility.Collapsed : Visibility.Visible;
        var md = _recentFiles.State.Markdown ?? new MarkdownSettings();
        SetReadingMdThemeSummary.Text =
            $"{_mdActiveThemeName} · {Math.Round(md.FontSize)} px · {Math.Round(md.MaxContentWidth)} px column";
    }

    private void SyncSoftPaperControls(SoftPaperSettings settings)
    {
        settings.Normalize();
        _suppressSoftPaperEvents = true;
        SetSoftPaperEnabledCheck.IsChecked = settings.Enabled;
        SetSoftPaperStrengthSlider.Value = Math.Clamp(settings.Strength, 0.0, 1.0) * 100.0;
        SetSoftPaperWarmthSlider.Value = Math.Clamp(settings.Warmth, 0.0, 1.0) * 100.0;
        SetSoftPaperLevelSlider.Value = Math.Clamp(settings.PaperLevelPercent, 86, 96);
        SetSoftPaperGrainSlider.Value = Math.Clamp(settings.Grain, 0.0, 1.0) * 100.0;
        SetSoftPaperFocusEnabledCheck.IsChecked = settings.FocusEnabled;
        SetSoftPaperFocusSlider.Value = (settings.FocusEnabled
            ? Math.Clamp(settings.Focus, 0.0, 1.0)
            : SoftPaperSettings.DefaultFocus) * 100.0;
        _suppressSoftPaperEvents = false;

        UpdateSoftPaperLabels(settings);
        UpdateSoftPaperAvailability();
        UpdateSliderResetButtons();
        UpdateSectionResetStates();
    }

    private void UpdateSoftPaperLabels(SoftPaperSettings s)
    {
        SetSoftPaperStrengthVal.Text = $"{Math.Round(Math.Clamp(s.Strength, 0.0, 1.0) * 100)}%";
        SetSoftPaperWarmthVal.Text = $"{Math.Round(Math.Clamp(s.Warmth, 0.0, 1.0) * 100)}%";
        SetSoftPaperLevelVal.Text = $"{Math.Clamp(s.PaperLevelPercent, 86, 96)}%";
        SetSoftPaperGrainVal.Text = $"{Math.Round(Math.Clamp(s.Grain, 0.0, 1.0) * 100)}%";
        SetSoftPaperFocusVal.Text = $"{Math.Round((s.FocusEnabled ? Math.Clamp(s.Focus, 0.0, 1.0) : SoftPaperSettings.DefaultFocus) * 100)}%";
        SetSoftPaperOptionsPanel.IsEnabled = s.Enabled;
        SetSoftPaperOptionsPanel.Opacity = s.Enabled ? 1.0 : 0.45;
        bool focusOn = s.Enabled && s.FocusEnabled;
        SetSoftPaperFocusOptionsPanel.IsEnabled = focusOn;
        SetSoftPaperFocusOptionsPanel.Opacity = focusOn ? 1.0 : 0.45;
    }

    private void UpdateSoftPaperAvailability()
    {
        SetSoftPaperEnabledCheck.IsEnabled = true;
        SetSoftPaperUnavailableNote.Visibility = Visibility.Collapsed;
    }

    private SoftPaperSettings ReadSoftPaperFromControls()
    {
        bool focusEnabled = SetSoftPaperFocusEnabledCheck.IsChecked == true;
        return new SoftPaperSettings
        {
            Enabled = SetSoftPaperEnabledCheck.IsChecked == true,
            Strength = Math.Round(SetSoftPaperStrengthSlider.Value / 100.0, 2),
            Warmth = Math.Round(SetSoftPaperWarmthSlider.Value / 100.0, 2),
            PaperLevelPercent = (int)Math.Round(SetSoftPaperLevelSlider.Value),
            Grain = Math.Round(SetSoftPaperGrainSlider.Value / 100.0, 2),
            FocusEnabled = focusEnabled,
            Focus = focusEnabled ? Math.Round(SetSoftPaperFocusSlider.Value / 100.0, 2) : 0.0
        };
    }

    private void CommitSoftPaperSettings(bool save)
    {
        var settings = ReadSoftPaperFromControls();
        _recentFiles.State.SoftPaper = settings.Clone();
        if (save) _recentFiles.Save();
        PdfCanvas.SetSoftPaper(settings);
        UpdateSoftPaperLabels(settings);
        UpdateSoftPaperAvailability();
        UpdateSliderResetButtons();
        UpdateSectionResetStates();
    }

    private void SoftPaperSettingsChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressSoftPaperEvents || !IsLoaded) return;
        CommitSoftPaperSettings(save: true);
    }

    private void SoftPaperCheck_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressSoftPaperEvents || !IsLoaded) return;
        CommitSoftPaperSettings(save: true);
    }

    private void SoftPaperFocusEnabledCheck_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressSoftPaperEvents || !IsLoaded) return;
        bool focusOn = SetSoftPaperFocusEnabledCheck.IsChecked == true;
        // Keep the hidden slider in step with the value shown in the label while the band is
        // off: enabling starts at the 70% default instead of a stale zero/invisible value.
        if (!focusOn || SetSoftPaperFocusSlider.Value < 1.0)
        {
            _suppressSoftPaperEvents = true;
            SetSoftPaperFocusSlider.Value = SoftPaperSettings.DefaultFocus * 100.0;
            _suppressSoftPaperEvents = false;
        }
        CommitSoftPaperSettings(save: true);
    }

    private static bool IsSoftPaperDefault(SoftPaperSettings s) =>
        !s.Enabled
        && Math.Abs(s.Strength - 1.0) < 1e-6
        && Math.Abs(s.Warmth - 0.55) < 1e-6
        && s.PaperLevelPercent == 91
        && Math.Abs(s.Grain - 0.35) < 1e-6
        && !s.FocusEnabled
        && Math.Abs(s.Focus - 0.0) < 1e-6;

    private void SyncReaderSettingsPage(ReaderSettings r)
    {
        _suppressReaderSettingsEvents = true;

        SetStiffnessSlider.Value = Math.Clamp(r.GlideStiffness, 4.0, 22.0);
        SetWheelStepSlider.Value = Math.Clamp(r.WheelStepPx, 40, 240);
        SetKeyStepSlider.Value = Math.Clamp(r.KeyboardStepPx, 40, 240);
        SetPageGapSlider.Value = Math.Clamp(r.PageGapPx, 4, 48);
        SetInvertScrollCheck.IsChecked = r.InvertScrollDirection;

        SetWheelZoomSlider.Value = Math.Clamp(r.WheelZoomFactor, 1.05, 1.40);
        SetButtonZoomSlider.Value = Math.Clamp(r.ButtonZoomFactor, 1.08, 1.50);
        SetDebounceSlider.Value = Math.Clamp(r.RenderDebounceMs, 40, 300);
        SetAnchorCursorCheck.IsChecked = r.AnchorZoomToCursor;

        foreach (ComboBoxItem item in SetDefaultZoomCombo.Items)
        {
            if (string.Equals(item.Tag?.ToString(), r.DefaultOpenZoom, StringComparison.OrdinalIgnoreCase))
            {
                SetDefaultZoomCombo.SelectedItem = item;
                break;
            }
        }

        SetAutoScrollEnabledCheck.IsChecked = r.AutoScrollEnabled;
        SetAutoSpeedSlider.Value = Math.Clamp(r.AutoScrollSpeedPxPerSec, 10, 240);
        SetPauseAutoWheelCheck.IsChecked = r.PauseAutoScrollOnWheel;

        SetPrefetchSlider.Value = Math.Clamp(r.PrefetchAheadPages, 1, 10);
        SetCacheMbSlider.Value = Math.Clamp(r.CacheLimitMb, 64, 1024);
        SetVSyncCheck.IsChecked = r.VSyncEnabled;

        UpdateReaderSettingsLabels(r);
        _suppressReaderSettingsEvents = false;
    }

    private void UpdateReaderSettingsLabels(ReaderSettings r)
    {
        SetStiffnessVal.Text = r.GlideStiffness.ToString("0.0");
        SetWheelStepVal.Text = $"{Math.Round(r.WheelStepPx)} px";
        SetKeyStepVal.Text = $"{Math.Round(r.KeyboardStepPx)} px";
        SetPageGapVal.Text = $"{Math.Round(r.PageGapPx)} px";
        SetWheelZoomVal.Text = $"{r.WheelZoomFactor:0.00}×";
        SetButtonZoomVal.Text = $"{r.ButtonZoomFactor:0.00}×";
        SetDebounceVal.Text = $"{r.RenderDebounceMs} ms";
        SetAutoSpeedVal.Text = $"{Math.Round(r.AutoScrollSpeedPxPerSec)} px/s";
        SetAutoScrollOptionsPanel.IsEnabled = r.AutoScrollEnabled;
        SetAutoScrollOptionsPanel.Opacity = r.AutoScrollEnabled ? 1.0 : 0.45;
        SetPrefetchVal.Text = $"{r.PrefetchAheadPages} page{(r.PrefetchAheadPages == 1 ? "" : "s")}";
        SetCacheMbVal.Text = $"{r.CacheLimitMb} MB";

        if (PdfCanvas.IsAutoScrolling || _mdAutoScrolling)
        {
            AutoScrollPillText.Text = $"Auto-scroll • {Math.Round(r.AutoScrollSpeedPxPerSec)} px/s";
        }

        UpdateSliderResetButtons();
        UpdateSectionResetStates();
    }

    private ReaderSettings ReadReaderSettingsFromPage()
    {
        string defaultZoom = (SetDefaultZoomCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "fit-width";
        return new ReaderSettings
        {
            GlideStiffness = Math.Round(SetStiffnessSlider.Value, 1),
            WheelStepPx = Math.Round(SetWheelStepSlider.Value),
            KeyboardStepPx = Math.Round(SetKeyStepSlider.Value),
            PageGapPx = Math.Round(SetPageGapSlider.Value),
            InvertScrollDirection = SetInvertScrollCheck.IsChecked == true,
            WheelZoomFactor = Math.Round(SetWheelZoomSlider.Value, 2),
            ButtonZoomFactor = Math.Round(SetButtonZoomSlider.Value, 2),
            RenderDebounceMs = (int)Math.Round(SetDebounceSlider.Value),
            DefaultOpenZoom = defaultZoom,
            AnchorZoomToCursor = SetAnchorCursorCheck.IsChecked == true,
            AutoScrollEnabled = SetAutoScrollEnabledCheck.IsChecked == true,
            AutoScrollSpeedPxPerSec = Math.Round(SetAutoSpeedSlider.Value),
            PauseAutoScrollOnWheel = SetPauseAutoWheelCheck.IsChecked == true,
            PrefetchAheadPages = (int)Math.Round(SetPrefetchSlider.Value),
            CacheLimitMb = (int)Math.Round(SetCacheMbSlider.Value),
            VSyncEnabled = SetVSyncCheck.IsChecked != false
        };
    }

    private void VSyncCheck_Click(object sender, RoutedEventArgs e)
    {
        bool enabled = sender is CheckBox check && check.IsChecked == true;
        _suppressReaderSettingsEvents = true;
        SetVSyncCheck.IsChecked = enabled;
        _suppressReaderSettingsEvents = false;
        CommitReaderSettings();
        if (_mdFrameClock is not null)
        {
            _mdLastFrameTicks = Stopwatch.GetTimestamp();
            // Markdown stays on the composition-synced clock regardless of the VSync toggle.
            _mdFrameClock.VSync = true;
        }
        UpdatePerformanceOverlay();
    }

    private void CommitReaderSettings()
    {
        var r = ReadReaderSettingsFromPage();
        _recentFiles.State.Reader = r.Clone();
        _recentFiles.Save();
        UpdateReaderSettingsLabels(r);
        PdfCanvas.ApplyReaderSettings(r);
        ApplyAutoScrollAvailability(r.AutoScrollEnabled);
        _cache.Configure(r.CacheLimitMb, r.PrefetchAheadPages);
    }

    private bool IsAutoScrollEnabled => _recentFiles.State.Reader?.AutoScrollEnabled == true;

    private void UpdateAutoScrollToggleVisibility()
    {
        AutoScrollToggle.Visibility = IsAutoScrollEnabled && HasActiveDocument
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void ApplyAutoScrollAvailability(bool enabled)
    {
        if (!enabled)
        {
            if (_mdAutoScrolling) SetMarkdownAutoScroll(false);
            if (_mdMiddleAutoScrolling) StopMarkdownMiddleAutoScroll();
            if (PdfCanvas.IsAutoScrolling) PdfCanvas.SetAutoScroll(false);
        }
        UpdateAutoScrollToggleVisibility();
    }

    private void ReaderSettingsChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressReaderSettingsEvents || !IsLoaded) return;
        CommitReaderSettings();
    }

    private void ReaderSettingsCheckChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressReaderSettingsEvents || !IsLoaded) return;
        CommitReaderSettings();
    }

    private void SetDefaultZoomCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressReaderSettingsEvents || !IsLoaded) return;
        CommitReaderSettings();
    }

    private void ResetAllSettings_Click(object sender, RoutedEventArgs e)
    {
        var confirm = MessageBox.Show(this,
            "Reset all settings to their defaults?\n\nReading, navigation, Markdown, chat, and advanced preferences return to their defaults. Imported CSS files are kept.",
            "Reset settings", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;

        var defaults = new ReaderSettings();
        _recentFiles.State.Reader = defaults.Clone();
        var softPaperDefaults = new SoftPaperSettings();
        _recentFiles.State.SoftPaper = softPaperDefaults;
        _recentFiles.State.ShowPerformanceOverlay = false;

        var md = _recentFiles.State.Markdown ??= new MarkdownSettings();
        var mdDefaults = new MarkdownSettings();
        md.ActiveThemeId = mdDefaults.ActiveThemeId;
        md.FontSize = mdDefaults.FontSize;
        md.MaxContentWidth = mdDefaults.MaxContentWidth;
        md.LineHeightMultiplier = mdDefaults.LineHeightMultiplier;
        md.CenterContent = mdDefaults.CenterContent;

        var chatDefaults = ChatModelPresets.DefaultSettings();
        _recentFiles.State.Chat = chatDefaults.Clone();
        _recentFiles.State.ChatSettingsVersion = ChatModelPresets.CurrentSettingsVersion;
        ResetAiRolesToDefaults();
        _recentFiles.State.ChatModel = ChatModelPresets.RecommendedChatModel;
        _recentFiles.State.ChatEmbeddingModel = ChatModelPresets.RecommendedEmbeddingModel;
        _recentFiles.State.ChatDecisionModel = string.Empty;
        _recentFiles.State.DecisionModelEnabled = false;
        OllamaEndpointBox.Text = _recentFiles.State.OllamaEndpoint;
        ChatEndpointBox.Text = _recentFiles.State.OllamaEndpoint;
        SyncAiProviderSettingsPage();
        _recentFiles.Save();

        SyncReaderSettingsPage(defaults);
        CommitReaderSettings();
        SyncSoftPaperControls(softPaperDefaults);
        PdfCanvas.SetSoftPaper(softPaperDefaults);
        SyncPerformanceOverlayControls();
        ApplyPerformanceOverlay(false);
        SyncMarkdownStyleControls();
        RenderCurrentMarkdown();
        SyncChatSettingsPage(chatDefaults);
    }

    private void ResetSection_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string section }) return;

        if (section == "Chat")
        {
            ApplyChatSettings(ChatModelPresets.DefaultSettings());
            return;
        }

        if (section is "MarkdownTheme" or "MarkdownLayout")
        {
            var md = _recentFiles.State.Markdown ??= new MarkdownSettings();
            var mdDefaults = new MarkdownSettings();
            if (section == "MarkdownTheme")
            {
                md.ActiveThemeId = mdDefaults.ActiveThemeId;
            }
            else
            {
                md.FontSize = mdDefaults.FontSize;
                md.MaxContentWidth = mdDefaults.MaxContentWidth;
                md.LineHeightMultiplier = mdDefaults.LineHeightMultiplier;
                md.CenterContent = mdDefaults.CenterContent;
            }
            _recentFiles.Save();
            SyncMarkdownStyleControls();
            RenderCurrentMarkdown();
            return;
        }

        if (section == "SoftPaper")
        {
            var softPaperDefaults = new SoftPaperSettings();
            _recentFiles.State.SoftPaper = softPaperDefaults;
            _recentFiles.Save();
            SyncSoftPaperControls(softPaperDefaults);
            PdfCanvas.SetSoftPaper(softPaperDefaults);
            return;
        }

        var current = _recentFiles.State.Reader ??= new ReaderSettings();
        var def = new ReaderSettings();
        switch (section)
        {
            case "Reading":
                current.PageGapPx = def.PageGapPx;
                current.DefaultOpenZoom = def.DefaultOpenZoom;
                break;
            case "Scrolling":
                current.WheelStepPx = def.WheelStepPx;
                current.KeyboardStepPx = def.KeyboardStepPx;
                current.InvertScrollDirection = def.InvertScrollDirection;
                break;
            case "AutoScroll":
                current.AutoScrollEnabled = def.AutoScrollEnabled;
                current.AutoScrollSpeedPxPerSec = def.AutoScrollSpeedPxPerSec;
                current.PauseAutoScrollOnWheel = def.PauseAutoScrollOnWheel;
                break;
            case "Zooming":
                current.AnchorZoomToCursor = def.AnchorZoomToCursor;
                current.GlideStiffness = def.GlideStiffness;
                current.WheelZoomFactor = def.WheelZoomFactor;
                current.ButtonZoomFactor = def.ButtonZoomFactor;
                break;
            case "Advanced":
                current.PrefetchAheadPages = def.PrefetchAheadPages;
                current.CacheLimitMb = def.CacheLimitMb;
                current.RenderDebounceMs = def.RenderDebounceMs;
                current.VSyncEnabled = def.VSyncEnabled;
                _recentFiles.State.ShowPerformanceOverlay = false;
                SyncPerformanceOverlayControls();
                ApplyPerformanceOverlay(false);
                break;
            default:
                return;
        }

        SyncReaderSettingsPage(current);
        CommitReaderSettings();
    }

    private void SliderReset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: Slider slider }
            && slider.Tag is string defText
            && double.TryParse(defText, NumberStyles.Float, CultureInfo.InvariantCulture, out double def))
        {
            slider.Value = Math.Clamp(def, slider.Minimum, slider.Maximum);
        }
    }

    private void SliderValueBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || sender is not TextBox box) return;
        CommitSliderValueBox(box);
        box.SelectAll();
        e.Handled = true;
    }

    private void SliderValueBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is TextBox box) CommitSliderValueBox(box);
    }

    private void CommitSliderValueBox(TextBox box)
    {
        if (box.Tag is not Slider slider) return;
        bool isMdSlider = ReferenceEquals(slider, SetMdFontSlider)
                          || ReferenceEquals(slider, SetMdWidthSlider)
                          || ReferenceEquals(slider, SetMdLineHeightSlider);
        bool isChatSlider = ReferenceEquals(slider, SetChatTempSlider)
                            || ReferenceEquals(slider, SetChatPassagesSlider)
                            || ReferenceEquals(slider, SetChatContextSlider)
                            || ReferenceEquals(slider, SetChatHistorySlider);
        bool isSoftPaperSlider = ReferenceEquals(slider, SetSoftPaperStrengthSlider)
                                 || ReferenceEquals(slider, SetSoftPaperWarmthSlider)
                                 || ReferenceEquals(slider, SetSoftPaperLevelSlider)
                                 || ReferenceEquals(slider, SetSoftPaperGrainSlider)
                                 || ReferenceEquals(slider, SetSoftPaperFocusSlider);
        if (isChatSlider ? _suppressChatSettingsEvents
            : isMdSlider ? _suppressMdSettingsEvents
            : isSoftPaperSlider ? _suppressSoftPaperEvents
            : _suppressReaderSettingsEvents) return;

        if (TryParseLeadingNumber(box.Text, out double parsed))
        {
            double value = Math.Clamp(parsed, slider.Minimum, slider.Maximum);
            if (slider.IsSnapToTickEnabled && slider.TickFrequency > 0)
            {
                value = slider.Minimum + Math.Round((value - slider.Minimum) / slider.TickFrequency) * slider.TickFrequency;
                value = Math.Clamp(value, slider.Minimum, slider.Maximum);
            }
            value = Math.Round(value, 4);
            if (Math.Abs(slider.Value - value) > 1e-9)
            {
                slider.Value = value; // ValueChanged commits the setting and refreshes labels.
            }
        }

        // Re-format the box from the canonical (clamped, snapped) value.
        if (isChatSlider)
        {
            UpdateChatSettingsLabels(ReadChatSettingsFromPage());
        }
        else if (isMdSlider)
        {
            var md = _recentFiles.State.Markdown ?? new MarkdownSettings();
            UpdateMarkdownStyleLabels(md.FontSize, md.MaxContentWidth, md.LineHeightMultiplier);
        }
        else if (isSoftPaperSlider)
        {
            UpdateSoftPaperLabels(ReadSoftPaperFromControls());
        }
        else
        {
            UpdateReaderSettingsLabels(ReadReaderSettingsFromPage());
        }
    }

    private static bool TryParseLeadingNumber(string? text, out double value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var match = System.Text.RegularExpressions.Regex.Match(text, @"[-+]?\d+(?:[.,]\d+)?");
        if (!match.Success) return false;
        return double.TryParse(match.Value.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }

    private void UpdateSliderResetButtons()
    {
        foreach (var (button, slider) in _sliderResetPairs)
        {
            bool modified = slider.Tag is string defText
                            && double.TryParse(defText, NumberStyles.Float, CultureInfo.InvariantCulture, out double def)
                            && Math.Abs(slider.Value - def) > 1e-6;
            button.IsEnabled = modified;
        }
    }

    private bool IsReaderSectionDefault(ReaderSettings r, string section) => section switch
    {
        "Reading" => Math.Abs(r.PageGapPx - 16.0) < 1e-6
                     && string.Equals(r.DefaultOpenZoom, "fit-width", StringComparison.OrdinalIgnoreCase),
        "Scrolling" => Math.Abs(r.WheelStepPx - 112.0) < 1e-6
                       && Math.Abs(r.KeyboardStepPx - 96.0) < 1e-6
                       && !r.InvertScrollDirection,
        "AutoScroll" => !r.AutoScrollEnabled
                        && Math.Abs(r.AutoScrollSpeedPxPerSec - 48.0) < 1e-6
                        && r.PauseAutoScrollOnWheel,
        "Zooming" => r.AnchorZoomToCursor
                     && Math.Abs(r.GlideStiffness - 10.5) < 1e-6
                     && Math.Abs(r.WheelZoomFactor - 1.14) < 1e-6
                     && Math.Abs(r.ButtonZoomFactor - 1.18) < 1e-6,
        "Advanced" => r.PrefetchAheadPages == 4
                      && r.CacheLimitMb == 256
                      && r.RenderDebounceMs == 120
                      && r.VSyncEnabled
                      && !_recentFiles.State.ShowPerformanceOverlay,
        _ => true
    };

    private void UpdateSectionResetStates()
    {
        if (ResetReadingButton is null) return;
        var r = _recentFiles.State.Reader ?? new ReaderSettings();
        ResetReadingButton.IsEnabled = !IsReaderSectionDefault(r, "Reading");
        ResetScrollingButton.IsEnabled = !IsReaderSectionDefault(r, "Scrolling");
        ResetAutoScrollButton.IsEnabled = !IsReaderSectionDefault(r, "AutoScroll");
        ResetZoomingButton.IsEnabled = !IsReaderSectionDefault(r, "Zooming");
        ResetAdvancedButton.IsEnabled = !IsReaderSectionDefault(r, "Advanced");

        if (ResetSoftPaperButton is not null)
        {
            ResetSoftPaperButton.IsEnabled = !IsSoftPaperDefault(
                _recentFiles.State.SoftPaper ?? new SoftPaperSettings());
        }

        var md = _recentFiles.State.Markdown ?? new MarkdownSettings();
        ResetMdThemeButton.IsEnabled =
            !string.Equals(md.ActiveThemeId, "builtin:slate-dark", StringComparison.OrdinalIgnoreCase);
        ResetMdLayoutButton.IsEnabled = Math.Abs(md.FontSize - 15.0) > 1e-6
                                        || Math.Abs(md.MaxContentWidth - 820.0) > 1e-6
                                        || Math.Abs(md.LineHeightMultiplier - 1.55) > 1e-6
                                        || !md.CenterContent;

        if (ResetChatButton is not null)
        {
            var chat = _recentFiles.State.Chat ?? new ChatSettings();
            ResetChatButton.IsEnabled = !ChatModelPresets.SettingsEqual(chat, ChatModelPresets.DefaultSettings());
            SetChatApplyPresetButton.IsEnabled =
                !ChatModelPresets.SettingsEqual(chat, ChatModelPresets.ForModel(_recentFiles.State.ChatModel));
        }
    }

    private void SyncChatSettingsPage(ChatSettings settings)
    {
        settings.Normalize();
        _suppressChatSettingsEvents = true;
        SetChatThinkingCheck.IsChecked = settings.ThinkingEnabled;
        SetChatExcerptTitleCheck.IsChecked = settings.PrefixExcerptTitles;
        SetChatTempSlider.Value = Math.Clamp(settings.Temperature, SetChatTempSlider.Minimum, SetChatTempSlider.Maximum);
        SetChatPassagesSlider.Value = Math.Clamp(settings.RetrievedPassages, SetChatPassagesSlider.Minimum, SetChatPassagesSlider.Maximum);
        SetChatContextSlider.Value = Math.Clamp(settings.ContextChars, SetChatContextSlider.Minimum, SetChatContextSlider.Maximum);
        SetChatHistorySlider.Value = Math.Clamp(settings.HistoryMessages, SetChatHistorySlider.Minimum, SetChatHistorySlider.Maximum);
        SetChatInstructionsBox.Text = settings.ExtraInstructions ?? string.Empty;
        SetChatDecisionThresholdSlider.Value = Math.Clamp(
            _recentFiles.State.DecisionRelevanceThreshold,
            SetChatDecisionThresholdSlider.Minimum,
            SetChatDecisionThresholdSlider.Maximum);
        var decisionConfig = AiConfiguration.Resolve(_recentFiles.State, AiRole.Decision);
        string decisionSelection = _recentFiles.State.DecisionModelEnabled && !string.IsNullOrWhiteSpace(decisionConfig.Model)
            ? decisionConfig.Model
            : DecisionFilterOff;
        SelectDecisionModelOption(decisionSelection);
        _suppressChatSettingsEvents = false;
        UpdateChatSettingsLabels(settings);
    }

    private void UpdateChatSettingsLabels(ChatSettings s)
    {
        SetChatTempVal.Text = s.Temperature.ToString("0.00", CultureInfo.InvariantCulture);
        SetChatPassagesVal.Text = $"{s.RetrievedPassages} excerpt{(s.RetrievedPassages == 1 ? string.Empty : "s")}";
        SetChatContextVal.Text = $"{s.ContextChars} chars";
        SetChatHistoryVal.Text = $"{s.HistoryMessages} message{(s.HistoryMessages == 1 ? string.Empty : "s")}";
        SetChatDecisionThresholdVal.Text = Math.Round(_recentFiles.State.DecisionRelevanceThreshold, 2)
            .ToString("0.00", CultureInfo.InvariantCulture);
        UpdateSliderResetButtons();
        UpdateChatModelSummary();
        UpdateSectionResetStates();
    }

    private ChatSettings ReadChatSettingsFromPage()
    {
        var settings = new ChatSettings
        {
            ThinkingEnabled = SetChatThinkingCheck.IsChecked == true,
            Temperature = Math.Round(SetChatTempSlider.Value, 2),
            RetrievedPassages = (int)Math.Round(SetChatPassagesSlider.Value),
            ContextChars = (int)Math.Round(SetChatContextSlider.Value),
            HistoryMessages = (int)Math.Round(SetChatHistorySlider.Value),
            ExtraInstructions = SetChatInstructionsBox.Text ?? string.Empty,
            PrefixExcerptTitles = SetChatExcerptTitleCheck.IsChecked == true
        };
        settings.Normalize();
        return settings;
    }

    private void CommitChatSettings()
    {
        var settings = ReadChatSettingsFromPage();
        if (!string.Equals(SetChatInstructionsBox.Text, settings.ExtraInstructions, StringComparison.Ordinal))
        {
            _suppressChatSettingsEvents = true;
            SetChatInstructionsBox.Text = settings.ExtraInstructions;
            _suppressChatSettingsEvents = false;
        }
        _recentFiles.State.Chat = settings.Clone();
        _recentFiles.State.ChatSettingsVersion = ChatModelPresets.CurrentSettingsVersion;
        string decisionSelection = _recentFiles.State.DecisionModelEnabled
            ? AiConfiguration.Resolve(_recentFiles.State, AiRole.Decision).Model
            : DecisionFilterOff;
        if (string.IsNullOrWhiteSpace(decisionSelection)) decisionSelection = DecisionFilterOff;
        SyncQuickDecisionCombo(decisionSelection);
        _recentFiles.State.DecisionRelevanceThreshold = Math.Round(Math.Clamp(
            SetChatDecisionThresholdSlider.Value,
            ChatModelPresets.MinDecisionRelevanceThreshold,
            ChatModelPresets.MaxDecisionRelevanceThreshold), 2);
        _recentFiles.Save();
        UpdateChatSettingsLabels(settings);
    }

    private void ApplyChatSettings(ChatSettings settings)
    {
        settings.Normalize();
        _recentFiles.State.Chat = settings.Clone();
        _recentFiles.State.ChatSettingsVersion = ChatModelPresets.CurrentSettingsVersion;
        _recentFiles.Save();
        SyncChatSettingsPage(settings);
    }

    private void UpdateChatModelSummary()
    {
        if (SetChatPresetSummary is null) return;
        var chat = _recentFiles.State.Chat ?? new ChatSettings();
        chat.Normalize();
        string model = !string.IsNullOrWhiteSpace(_recentFiles.State.Llm?.Model)
            ? _recentFiles.State.Llm.Model
            : !string.IsNullOrWhiteSpace(_recentFiles.State.ChatModel)
                ? _recentFiles.State.ChatModel
                : AiConfiguration.Resolve(_recentFiles.State, AiRole.Llm).Model;
        if (string.IsNullOrWhiteSpace(model)) model = ChatModelPresets.RecommendedChatModel;
        bool atPreset = ChatModelPresets.SettingsEqual(chat, ChatModelPresets.ForModel(model));
        bool atDefault = ChatModelPresets.SettingsEqual(chat, ChatModelPresets.DefaultSettings());

        SetChatPresetSummary.Text = atPreset
            ? $"Active preset: {ChatModelPresets.PresetName(model)}"
            : atDefault
                ? "Active preset: Custom (standard benchmark defaults)"
                : "Active preset: Custom (modified)";
        SetChatPresetHint.Text = ChatModelPresets.DescribeForModel(model);
        if (ChatPresetSummaryText is not null)
        {
            ChatPresetSummaryText.Text = $"Preset: {(atPreset ? ChatModelPresets.PresetName(model) : atDefault ? "Benchmark defaults (custom)" : "Custom")}";
            ChatPresetSummaryText.ToolTip = ChatModelPresets.DescribeForModel(model);
        }
    }

    private void ChatSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressChatSettingsEvents || !IsLoaded) return;
        CommitChatSettings();
    }

    private void ChatSettingsCheck_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressChatSettingsEvents) return;
        CommitChatSettings();
    }

    private void ChatInstructionsBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressChatSettingsEvents || !IsLoaded) return;
        CommitChatSettings();
    }

    private string GetSelectedChatModel() =>
        ChatModelPicker?.SelectedModel
        ?? (string.IsNullOrWhiteSpace(_recentFiles.State.Llm?.Model) ? null : _recentFiles.State.Llm.Model)
        ?? AiConfiguration.Resolve(_recentFiles.State, AiRole.Llm).Model;

    private string GetSelectedChatEmbeddingModel() =>
        ChatEmbeddingPicker?.SelectedModel
        ?? EmbeddingModelPicker?.SelectedModel
        ?? (string.IsNullOrWhiteSpace(_recentFiles.State.Embedding?.Model) ? null : _recentFiles.State.Embedding.Model)
        ?? AiConfiguration.Resolve(_recentFiles.State, AiRole.Embedding).Model;

    private void ApplyChatModelPreset_Click(object sender, RoutedEventArgs e)
    {
        string model = GetSelectedChatModel();
        ApplyChatSettings(ChatModelPresets.ForModel(model));
    }
    private void SyncMarkdownStyleControls()
    {
        _suppressMdSettingsEvents = true;
        var md = _recentFiles.State.Markdown ?? new MarkdownSettings();
        var themes = _mdStyles.GetAvailableThemes();

        QuickMdThemeCombo.ItemsSource = themes;
        SetMdThemeCombo.ItemsSource = themes;

        var selected = themes.FirstOrDefault(t => string.Equals(t.Id, md.ActiveThemeId, StringComparison.OrdinalIgnoreCase))
                       ?? themes[0];
        QuickMdThemeCombo.SelectedItem = selected;
        SetMdThemeCombo.SelectedItem = selected;
        RemoveCssButton.IsEnabled = selected.IsCustomCss;
        _mdActiveThemeName = selected.DisplayName;

        double fs = Math.Clamp(md.FontSize, 11, 26);
        double mw = Math.Clamp(md.MaxContentWidth, 560, 1400);
        double lh = Math.Clamp(md.LineHeightMultiplier, 1.2, 2.0);

        QuickMdFontSlider.Value = fs;
        QuickMdWidthSlider.Value = mw;
        SetMdFontSlider.Value = fs;
        SetMdWidthSlider.Value = mw;
        SetMdLineHeightSlider.Value = lh;
        QuickMdCenterCheck.IsChecked = md.CenterContent;
        SetMdCenterCheck.IsChecked = md.CenterContent;

        UpdateMarkdownStyleLabels(fs, mw, lh);
        _suppressMdSettingsEvents = false;
    }

    private void UpdateMarkdownStyleLabels(double fs, double mw, double lh)
    {
        string fsLabel = $"{Math.Round(fs)} px";
        string mwLabel = $"{Math.Round(mw)} px";
        QuickMdFontVal.Text = fsLabel;
        QuickMdWidthVal.Text = mwLabel;
        SetMdFontVal.Text = fsLabel;
        SetMdWidthVal.Text = mwLabel;
        SetMdLineHeightVal.Text = $"{lh:0.00}×";
        SetReadingMdThemeSummary.Text = $"{_mdActiveThemeName} · {Math.Round(fs)} px · {Math.Round(mw)} px column";
        UpdateSliderResetButtons();
        UpdateSectionResetStates();
    }

    private void ApplyMarkdownThemeSelection(MarkdownTheme theme)
    {
        _recentFiles.State.Markdown ??= new MarkdownSettings();
        _recentFiles.State.Markdown.ActiveThemeId = theme.Id;
        if (theme.CssBaseFontSize.HasValue)
            _recentFiles.State.Markdown.FontSize = Math.Clamp(theme.CssBaseFontSize.Value, 11, 26);
        if (theme.CssMaxWidth.HasValue)
            _recentFiles.State.Markdown.MaxContentWidth = Math.Clamp(theme.CssMaxWidth.Value, 560, 1400);
        if (theme.CssLineHeightMultiplier.HasValue)
            _recentFiles.State.Markdown.LineHeightMultiplier = Math.Clamp(theme.CssLineHeightMultiplier.Value, 1.2, 2.0);

        _recentFiles.Save();
        SyncMarkdownStyleControls();
        RenderCurrentMarkdown();
    }

    private void QuickMdThemeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressMdSettingsEvents || !IsLoaded) return;
        if (QuickMdThemeCombo.SelectedItem is MarkdownTheme theme)
            ApplyMarkdownThemeSelection(theme);
    }

    private void SetMdThemeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressMdSettingsEvents || !IsLoaded) return;
        if (SetMdThemeCombo.SelectedItem is MarkdownTheme theme)
            ApplyMarkdownThemeSelection(theme);
    }

    private void QuickMdSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressMdSettingsEvents || !IsLoaded) return;
        var md = _recentFiles.State.Markdown ??= new MarkdownSettings();
        md.FontSize = Math.Round(QuickMdFontSlider.Value);
        md.MaxContentWidth = Math.Round(QuickMdWidthSlider.Value);
        _recentFiles.Save();
        _suppressMdSettingsEvents = true;
        SetMdFontSlider.Value = md.FontSize;
        SetMdWidthSlider.Value = md.MaxContentWidth;
        _suppressMdSettingsEvents = false;
        UpdateMarkdownStyleLabels(md.FontSize, md.MaxContentWidth, md.LineHeightMultiplier);
        RenderCurrentMarkdown();
    }

    private void MdSettingsSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressMdSettingsEvents || !IsLoaded) return;
        var md = _recentFiles.State.Markdown ??= new MarkdownSettings();
        md.FontSize = Math.Round(SetMdFontSlider.Value);
        md.MaxContentWidth = Math.Round(SetMdWidthSlider.Value);
        md.LineHeightMultiplier = Math.Round(SetMdLineHeightSlider.Value, 2);
        _recentFiles.Save();
        _suppressMdSettingsEvents = true;
        QuickMdFontSlider.Value = md.FontSize;
        QuickMdWidthSlider.Value = md.MaxContentWidth;
        _suppressMdSettingsEvents = false;
        UpdateMarkdownStyleLabels(md.FontSize, md.MaxContentWidth, md.LineHeightMultiplier);
        RenderCurrentMarkdown();
    }

    private void ImportCss_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Filter = "CSS Stylesheets (*.css)|*.css|All Files (*.*)|*.*",
            Title = "Import Markdown CSS Stylesheet"
        };
        if (dlg.ShowDialog(this) != true) return;

        try
        {
            var imported = _mdStyles.ImportCssFile(dlg.FileName);
            ApplyMarkdownThemeSelection(imported);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not import CSS file:\n{ex.Message}", "Snappy Viewer",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void RemoveCss_Click(object sender, RoutedEventArgs e)
    {
        if (SetMdThemeCombo.SelectedItem is not MarkdownTheme { IsCustomCss: true } theme) return;
        if (_mdStyles.DeleteCustomTheme(theme.Id))
        {
            _recentFiles.State.Markdown ??= new MarkdownSettings();
            _recentFiles.State.Markdown.ActiveThemeId = "builtin:slate-dark";
            _recentFiles.Save();
            SyncMarkdownStyleControls();
            RenderCurrentMarkdown();
        }
    }

    private void CreateStarterStyle_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var (cssPath, guidePath) = _mdStyles.CreateStarterFiles(overwrite: false);
            SyncMarkdownStyleControls();
            CloseSettingsDrawer();
            OpenMarkdown(guidePath);
            Process.Start(new ProcessStartInfo(_mdStyles.StylesDirectory) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not create starter style files:\n{ex.Message}", "Snappy Viewer",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OpenStylesFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            _mdStyles.EnsureStylesDirectoryExists();
            Process.Start(new ProcessStartInfo(_mdStyles.StylesDirectory) { UseShellExecute = true });
        }
        catch
        {
            // Ignore shell launch errors.
        }
    }

    private void MdCenterCheck_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressMdSettingsEvents) return;
        bool center = sender == QuickMdCenterCheck
            ? QuickMdCenterCheck.IsChecked == true
            : SetMdCenterCheck.IsChecked == true;

        var md = _recentFiles.State.Markdown ??= new MarkdownSettings();
        md.CenterContent = center;
        _recentFiles.Save();

        _suppressMdSettingsEvents = true;
        QuickMdCenterCheck.IsChecked = center;
        SetMdCenterCheck.IsChecked = center;
        _suppressMdSettingsEvents = false;

        ApplyMarkdownLayoutPadding();
        UpdateSectionResetStates();
    }

    private void MarkdownViewer_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_isMarkdownOpen)
            ApplyMarkdownLayoutPadding();
    }

    private void ApplyMarkdownLayoutPadding()
    {
        var doc = MarkdownViewer.Document;
        if (doc is null) return;

        var md = _recentFiles.State.Markdown ?? new MarkdownSettings();
        double zoomScale = Math.Max(0.25, MarkdownViewer.Zoom / 100.0);
        // FlowDocument PagePadding is in unzoomed document DIPs.
        double viewportW = Math.Max(400, (MarkdownViewer.ActualWidth - 20) / zoomScale);
        double minSide = 40.0;

        if (_mdFitWidthActive)
        {
            doc.PagePadding = new Thickness(minSide, 34, minSide, 56);
            MarkdownDocumentBuilder.UpdateImageSizing(_markdownImages, viewportW - minSide * 2);
            return;
        }

        double maxW = Math.Clamp(md.MaxContentWidth, 560, 1400);
        double extra = Math.Max(0, viewportW - maxW);
        if (md.CenterContent)
        {
            double side = Math.Max(minSide, extra * 0.5);
            doc.PagePadding = new Thickness(side, 34, side, 56);
        }
        else
        {
            doc.PagePadding = new Thickness(minSide, 34, Math.Max(minSide, extra), 56);
        }

        MarkdownDocumentBuilder.UpdateImageSizing(
            _markdownImages,
            viewportW - doc.PagePadding.Left - doc.PagePadding.Right);
    }

    private void MarkdownViewer_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        // Any wheel input ends the middle-click gesture before normal wheel/zoom behavior resumes.
        StopMarkdownMiddleAutoScroll();

        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            double factor = _recentFiles.State.Reader?.WheelZoomFactor ?? 1.14;
            double next = e.Delta > 0 ? MarkdownViewer.Zoom * factor : MarkdownViewer.Zoom / factor;
            SetMarkdownZoom(next, e.GetPosition(MarkdownViewer));
            e.Handled = true;
            return;
        }

        if (_mdAutoScrolling && _recentFiles.State.Reader?.PauseAutoScrollOnWheel != false)
        {
            StopMarkdownAutoScroll();
        }

        double wheelStep = _recentFiles.State.Reader?.WheelStepPx ?? 112.0;
        double deltaY = -e.Delta / 120.0 * wheelStep;
        bool isTouchpad = Math.Abs(e.Delta) < 120;
        ScrollMarkdownBy(deltaY, smooth: !isTouchpad);
        e.Handled = true;
    }

    #region Markdown Middle-Click Autoscroll

    private void MarkdownViewer_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        // While autoscroll is active, any further click dismisses it (middle-click toggles too).
        if (_mdMiddleAutoScrolling)
        {
            StopMarkdownMiddleAutoScroll();
            if (e.ChangedButton != MouseButton.Right) e.Handled = true;
            return;
        }

        if (e.ChangedButton != MouseButton.Middle) return;
        if (_recentFiles.State.Reader?.AutoScrollEnabled != true) return;
        e.Handled = true;

        if (!_isMarkdownOpen) return;
        AttachMarkdownScrollViewer();
        if (_mdScrollViewer is null) return;
        if (_mdScrollViewer.ScrollableHeight <= 0.5 && _mdScrollViewer.ScrollableWidth <= 0.5) return;

        // The toolbar auto-scroll and the middle-click gesture are mutually exclusive.
        StopMarkdownAutoScroll();
        StopMarkdownSpring();

        if (!MarkdownViewer.CaptureMouse()) return;
        MarkdownViewer.Focus();

        _mdScrollY = _mdScrollViewer.VerticalOffset;
        _mdTargetScrollY = _mdScrollY;
        _mdAppliedScrollY = _mdScrollY;
        _mdMiddleAutoScrolling = true;
        _mdMiddleAnchor = e.GetPosition(AutoScrollOverlay);
        _mdMiddlePointer = _mdMiddleAnchor;
        _mdMiddleVelocityX = 0;
        _mdMiddleVelocityY = 0;

        AutoScrollOverlay.Show(_mdMiddleAnchor, _mdMiddlePointer);
        Mouse.OverrideCursor = Cursors.None;
    }

    private void MarkdownViewer_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_mdMiddleAutoScrolling) return;

        _mdMiddlePointer = e.GetPosition(AutoScrollOverlay);
        AutoScrollOverlay.UpdatePointer(_mdMiddlePointer);
        var (vx, vy) = GetMarkdownMiddleVelocity();
        _mdMiddleVelocityX = vx;
        _mdMiddleVelocityY = vy;

        if (vx != 0 || vy != 0)
        {
            EnsureMarkdownRenderingHook();
        }
        else if (!_mdSpringActive && !_mdAutoScrolling)
        {
            // Idle inside the dead zone or at a document edge: release the frame clock.
            _mdFrameClock?.Stop();
            _mdRenderingHooked = false;
        }

        e.Handled = true;
    }

    private void MarkdownViewer_PreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        // Releasing the middle button must not cancel autoscroll; a later click does that.
        if (_mdMiddleAutoScrolling && e.ChangedButton == MouseButton.Middle)
        {
            e.Handled = true;
            return;
        }

        if (e.ChangedButton == MouseButton.Left && _isMarkdownOpen)
        {
            // Let the viewer finish updating its TextSelection before reading it.
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                if (!_isMarkdownOpen) return;
                var selection = MarkdownViewer.Selection;
                if (selection is null || selection.IsEmpty) return;
                string selected = selection.Text;
                if (!string.IsNullOrWhiteSpace(selected))
                    AttachSelectedText(selected, pageIndex: null, isMarkdown: true);
            });
        }
    }

    private void MarkdownViewer_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_mdMiddleAutoScrolling) StopMarkdownMiddleAutoScroll();
    }

    private (double X, double Y) GetMarkdownMiddleVelocity()
    {
        if (!_mdMiddleAutoScrolling || _mdScrollViewer is null) return (0, 0);

        double viewportW = AutoScrollOverlay.ActualWidth > 1 ? AutoScrollOverlay.ActualWidth : MarkdownViewer.ActualWidth;
        double viewportH = AutoScrollOverlay.ActualHeight > 1 ? AutoScrollOverlay.ActualHeight : MarkdownViewer.ActualHeight;
        var (vx, vy) = AutoScrollPhysics.ComputeVelocity(_mdMiddleAnchor, _mdMiddlePointer, viewportW, viewportH);

        double maxX = _mdScrollViewer.ScrollableWidth;
        double maxY = _mdScrollViewer.ScrollableHeight;
        double currentX = _mdScrollViewer.HorizontalOffset;
        if ((vx < 0 && currentX <= 0.001) || (vx > 0 && currentX >= maxX - 0.001)) vx = 0;
        if ((vy < 0 && _mdScrollY <= 0.001) || (vy > 0 && _mdScrollY >= maxY - 0.001)) vy = 0;
        return (vx, vy);
    }

    private bool AdvanceMarkdownMiddleAutoScroll(double dt)
    {
        if (_mdScrollViewer is null) return false;

        var (vx, vy) = GetMarkdownMiddleVelocity();
        _mdMiddleVelocityX = vx;
        _mdMiddleVelocityY = vy;
        if (vx == 0 && vy == 0) return false;

        if (vx != 0)
        {
            double nextX = Math.Clamp(_mdScrollViewer.HorizontalOffset + vx * dt, 0, _mdScrollViewer.ScrollableWidth);
            _mdScrollViewer.ScrollToHorizontalOffset(nextX);
        }
        if (vy != 0)
        {
            ApplyMarkdownScrollOffset(_mdScrollY + vy * dt);
            _mdTargetScrollY = _mdScrollY;
        }
        return true;
    }

    private void StopMarkdownMiddleAutoScroll()
    {
        if (!_mdMiddleAutoScrolling) return;

        _mdMiddleAutoScrolling = false;
        _mdMiddleVelocityX = 0;
        _mdMiddleVelocityY = 0;
        _mdTargetScrollY = _mdScrollY;
        AutoScrollOverlay.Hide();

        if (MarkdownViewer.IsMouseCaptured) MarkdownViewer.ReleaseMouseCapture();
        if (Mouse.OverrideCursor is not null) Mouse.OverrideCursor = null;

        if (!_mdSpringActive && !_mdAutoScrolling)
        {
            _mdFrameClock?.Stop();
            _mdRenderingHooked = false;
        }
    }

    #endregion

    private void SetMarkdownZoom(double zoomPercent, Point? anchorInViewer = null)
    {
        StopMarkdownMiddleAutoScroll();
        double clamped = Math.Clamp(zoomPercent, 50.0, 300.0);
        double oldZoom = MarkdownViewer.Zoom;
        if (Math.Abs(clamped - oldZoom) < 0.01) return;

        AttachMarkdownScrollViewer();
        var scrollViewer = _mdScrollViewer;
        double anchorX = scrollViewer is null ? MarkdownViewer.ActualWidth * 0.5 : scrollViewer.ViewportWidth * 0.5;
        double anchorY = scrollViewer is null ? MarkdownViewer.ActualHeight * 0.5 : scrollViewer.ViewportHeight * 0.5;
        bool anchorToCursor = _recentFiles.State.Reader?.AnchorZoomToCursor != false;
        if (anchorToCursor && anchorInViewer.HasValue && scrollViewer is not null)
        {
            Point point = MarkdownViewer.TranslatePoint(anchorInViewer.Value, scrollViewer);
            anchorX = point.X;
            anchorY = point.Y;
        }

        double ratio = clamped / oldZoom;
        double contentX = (scrollViewer?.HorizontalOffset ?? 0) + anchorX;
        double contentY = (scrollViewer?.VerticalOffset ?? 0) + anchorY;
        MarkdownViewer.Zoom = clamped;
        ZoomPercentText.Text = $"{(int)Math.Round(clamped)}%";
        ApplyMarkdownLayoutPadding();

        // FlowDocumentScrollViewer lays out the new zoom on the next dispatcher pass.
        // Restore the same document point beneath the cursor (or viewport center).
        if (scrollViewer is not null)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                if (!ReferenceEquals(scrollViewer, _mdScrollViewer)) return;
                StopMarkdownSpring();
                scrollViewer.ScrollToHorizontalOffset(Math.Max(0, contentX * ratio - anchorX));
                ApplyMarkdownScrollOffset(Math.Max(0, contentY * ratio - anchorY));
            });
        }
    }

    #endregion

    #region Sidebar, Reader Toolbar & Auto-Scroll

    private void OpenButton_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Filter = "Supported Documents (*.pdf;*.md;*.markdown;*.txt)|*.pdf;*.md;*.markdown;*.mdown;*.mkd;*.txt|PDF Documents (*.pdf)|*.pdf|Markdown Files (*.md;*.markdown;*.mdown;*.mkd)|*.md;*.markdown;*.mdown;*.mkd|Text Files (*.txt)|*.txt|All Files (*.*)|*.*",
            Title = "Open PDF or Markdown"
        };
        if (dlg.ShowDialog(this) == true)
        {
            OpenDocument(dlg.FileName);
        }
    }

    private void SidebarToggleButton_Click(object sender, RoutedEventArgs e) => ToggleSidebar();

    private void ToggleSidebar()
    {
        bool next = SidebarPanel.Visibility != Visibility.Visible;
        SetSidebarVisible(next);
        _recentFiles.State.SidebarVisible = next;
        _recentFiles.Save();
    }

    private void SetSidebarVisible(bool visible)
    {
        SidebarPanel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        SidebarSplitter.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        SidebarColumn.Width = visible ? new GridLength(204) : new GridLength(0);
        SidebarToggleButton.IsChecked = visible;
    }

    private void SidebarTab_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        bool showPages = PagesTabRadio.IsChecked == true;
        ThumbnailList.Visibility = showPages ? Visibility.Visible : Visibility.Collapsed;
        OutlinePanel.Visibility = showPages ? Visibility.Collapsed : Visibility.Visible;
    }

    private void PrepareOutlineEntries()
    {
        var savedExpandedEntries = _engine.FilePath is not null
            ? _recentFiles.GetEntry(_engine.FilePath)?.ExpandedOutlineEntryIndices.ToHashSet()
            : null;
        _suppressOutlineStateSave = true;
        for (int i = 0; i < _outlineEntries.Count; i++)
        {
            var entry = _outlineEntries[i];
            entry.HasChildren = i + 1 < _outlineEntries.Count && _outlineEntries[i + 1].Level > entry.Level;
            entry.IsExpanded = entry.HasChildren && savedExpandedEntries?.Contains(entry.OutlineIndex) == true;
        }
        _suppressOutlineStateSave = false;
        RebuildVisibleOutline();
    }

    private void RebuildVisibleOutline()
    {
        _visibleOutlineEntries.Clear();
        var collapsedLevels = new Stack<int>();
        foreach (var entry in _outlineEntries)
        {
            while (collapsedLevels.Count > 0 && entry.Level <= collapsedLevels.Peek())
                collapsedLevels.Pop();
            if (collapsedLevels.Count > 0) continue;
            _visibleOutlineEntries.Add(entry);
            if (entry.HasChildren && !entry.IsExpanded) collapsedLevels.Push(entry.Level);
        }
    }

    private void OutlineExpandButton_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not OutlineEntry entry || !entry.HasChildren) return;
        entry.IsExpanded = !entry.IsExpanded;
        RebuildVisibleOutline();
        SaveOutlineState();
        e.Handled = true;
    }

    private void SaveOutlineState()
    {
        if (_suppressOutlineStateSave || _engine.FilePath is null) return;
        var recentEntry = _recentFiles.GetEntry(_engine.FilePath);
        if (recentEntry is null) return;
        recentEntry.ExpandedOutlineEntryIndices = _outlineEntries
            .Where(entry => entry.HasChildren && entry.IsExpanded)
            .Select(entry => entry.OutlineIndex)
            .ToList();
        _recentFiles.Save();
    }

    private void OutlineList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressOutlineSelection) return;
        if (OutlineList.SelectedItem is OutlineEntry entry)
        {
            if (_isMarkdownOpen && entry.AnchorId is not null &&
                _markdownAnchors.TryGetValue(entry.AnchorId, out var targetBlock))
            {
                targetBlock.BringIntoView();
            }
            else if (!_isMarkdownOpen)
            {
                NavigatePdfToPage(entry.PageIndex, immediate: false);
            }
        }
    }

    private void AutoScrollToggle_Click(object sender, RoutedEventArgs e)
    {
        if (!IsAutoScrollEnabled)
        {
            AutoScrollToggle.IsChecked = false;
            return;
        }
        if (_isMarkdownOpen) SetMarkdownAutoScroll(!_mdAutoScrolling);
        else PdfCanvas.ToggleAutoScroll();
    }

    private void StopAutoScroll_Click(object sender, RoutedEventArgs e)
    {
        if (_isMarkdownOpen) SetMarkdownAutoScroll(false);
        else PdfCanvas.SetAutoScroll(false);
    }

    private void SetMarkdownAutoScroll(bool active)
    {
        if (active && !IsAutoScrollEnabled)
        {
            active = false;
        }
        if (active) StopMarkdownMiddleAutoScroll();
        AttachMarkdownScrollViewer();
        _mdAutoScrolling = active;
        if (active)
        {
            StopMarkdownSpring();
            _mdScrollY = _mdScrollViewer?.VerticalOffset ?? _mdScrollY;
        }
        OnAutoScrollChanged(active);
        EnsureMarkdownRenderingHook();
    }

    private void StopMarkdownAutoScroll()
    {
        if (!_mdAutoScrolling) return;
        _mdAutoScrolling = false;
        OnAutoScrollChanged(false);
    }

    private void StopMarkdownSpring()
    {
        _mdSpringActive = false;
        _mdVelocityY = 0;
    }

    private void ScrollMarkdownBy(double deltaY, bool smooth)
    {
        StopMarkdownMiddleAutoScroll();
        AttachMarkdownScrollViewer();
        if (_mdScrollViewer is null) return;

        bool invert = _recentFiles.State.Reader?.InvertScrollDirection == true;
        double d = invert ? -deltaY : deltaY;

        if (!smooth || _recentFiles.State.SmoothScrolling != true)
        {
            StopMarkdownSpring();
            double baseOffset = _mdScrollViewer.VerticalOffset;
            _mdScrollY = baseOffset;
            _mdTargetScrollY = baseOffset;
            ApplyMarkdownScrollOffset(baseOffset + d);
            return;
        }

        if (!_mdSpringActive)
        {
            // Sync to the real scrollbar position in case of external navigation since last glide.
            _mdScrollY = _mdScrollViewer.VerticalOffset;
            _mdTargetScrollY = _mdScrollY;
            _mdVelocityY = 0;
        }

        // Reversing direction mid-glide: stop dead instantly instead of bleeding momentum
        // (matches PDF canvas). Zero the velocity and discard the pending glide so the new
        // delta applies from the current position and motion reverses on the very next frame.
        // Pending travel is checked alongside velocity so a reversal arriving before the
        // first frame has built up speed still stops instantly.
        if (_mdSpringActive && d != 0)
        {
            double direction = d > 0 ? 1.0 : -1.0;
            double pending = _mdTargetScrollY - _mdScrollY;
            if (direction * pending < -MarkdownStopEpsilonPx || direction * _mdVelocityY < -MarkdownStopVelocityPx)
            {
                _mdVelocityY = 0;
                _mdTargetScrollY = _mdScrollY;
            }
        }

        double nextTarget = Math.Clamp(_mdTargetScrollY + d, 0, _mdScrollViewer.ScrollableHeight);
        _mdTargetScrollY = nextTarget;
        _mdSpringActive = true;
        EnsureMarkdownRenderingHook();
    }

    private void EnsureMarkdownRenderingHook()
    {
        if (_mdRenderingHooked) return;
        _mdRenderingHooked = true;
        _mdLastFrameTicks = 0;
        _mdFrameClock ??= new FrameClock(Dispatcher, OnMarkdownFrame);
        // FlowDocumentScrollViewer can only lay out and compose on WPF's frame clock. Driving it
        // from the uncapped 1 ms timer floods the dispatcher with scroll/layout work, which makes
        // Markdown glides drag on and feel laggy, so Markdown always uses the composition-synced clock.
        _mdFrameClock.VSync = true;
        _mdFrameClock.Start();
    }

    private void OnMarkdownFrame()
    {
        if (!_isMarkdownOpen || (!_mdSpringActive && !_mdAutoScrolling && !_mdMiddleAutoScrolling) || _mdScrollViewer is null)
        {
            _mdFrameClock?.Stop();
            _mdRenderingHooked = false;
            return;
        }

        long now = Stopwatch.GetTimestamp();
        double dt = _mdLastFrameTicks == 0
            ? 1.0 / 60.0
            : Math.Clamp((now - _mdLastFrameTicks) / (double)Stopwatch.Frequency, 0.001, 0.05);
        _mdLastFrameTicks = now;

        if (_mdMiddleAutoScrolling)
        {
            if (!AdvanceMarkdownMiddleAutoScroll(dt))
            {
                // Idle inside the dead zone or at a document edge: release the frame clock.
                _mdFrameClock?.Stop();
                _mdRenderingHooked = false;
            }
            return;
        }

        if (_mdAutoScrolling)
        {
            double speed = _recentFiles.State.Reader?.AutoScrollSpeedPxPerSec ?? 48.0;
            double next = _mdScrollY + speed * dt;
            if (next >= _mdScrollViewer.ScrollableHeight)
            {
                ApplyMarkdownScrollOffset(_mdScrollViewer.ScrollableHeight);
                StopMarkdownAutoScroll();
            }
            else
            {
                ApplyMarkdownScrollOffset(next);
            }
            return;
        }

        if (_mdSpringActive)
        {
            double omega = Math.Clamp(_recentFiles.State.Reader?.GlideStiffness ?? 10.5, 4.0, 22.0);
            double maxY = _mdScrollViewer.ScrollableHeight;

            // Exact analytical critically damped spring, stepped from our own tracked position
            // so animation speed is independent of when WPF finishes the layout pass.
            double x0 = _mdScrollY - _mdTargetScrollY;
            double c = _mdVelocityY + omega * x0;
            double exp = Math.Exp(-omega * dt);
            double newX = (x0 + c * dt) * exp;
            double newV = (_mdVelocityY - c * omega * dt) * exp;
            double newY = _mdTargetScrollY + newX;

            if (newY < 0) { newY = 0; newV = 0; }
            else if (newY > maxY) { newY = maxY; newV = 0; }

            if (Math.Abs(newY - _mdTargetScrollY) < MarkdownStopEpsilonPx && Math.Abs(newV) < MarkdownStopVelocityPx)
            {
                ApplyMarkdownScrollOffset(_mdTargetScrollY);
                StopMarkdownSpring();
            }
            else
            {
                _mdVelocityY = newV;
                ApplyMarkdownScrollOffset(newY);
            }
        }
    }

    private void PageInputBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        if (int.TryParse(PageInputBox.Text.Trim(), out int pageNum))
        {
            NavigatePdfToPage(pageNum - 1, immediate: true);
        }
        PdfCanvas.Focus();
        e.Handled = true;
    }

    private void ZoomIn_Click(object sender, RoutedEventArgs e)
    {
        double factor = _recentFiles.State.Reader?.ButtonZoomFactor ?? 1.18;
        if (_isMarkdownOpen) SetMarkdownZoom(MarkdownViewer.Zoom * factor);
        else PdfCanvas.SetZoom(PdfCanvas.Zoom * factor, notifyFitInvalidated: true);
    }

    private void ZoomOut_Click(object sender, RoutedEventArgs e)
    {
        double factor = _recentFiles.State.Reader?.ButtonZoomFactor ?? 1.18;
        if (_isMarkdownOpen) SetMarkdownZoom(MarkdownViewer.Zoom / factor);
        else PdfCanvas.SetZoom(PdfCanvas.Zoom / factor, notifyFitInvalidated: true);
    }

    private void ZoomPercentText_Click(object sender, MouseButtonEventArgs e)
    {
        if (_isMarkdownOpen) SetMarkdownZoom(100.0);
        else PdfCanvas.SetZoom(1.0, notifyFitInvalidated: true);
    }

    private void FitWidth_Click(object sender, RoutedEventArgs e)
    {
        if (_isMarkdownOpen)
        {
            _mdFitWidthActive = !_mdFitWidthActive;
            if (_mdFitWidthActive)
                _mdSavedColumnWidth = _recentFiles.State.Markdown?.MaxContentWidth ?? 820;
            RenderCurrentMarkdown();
            return;
        }
        PdfCanvas.FitWidth();
    }
    private void FitPage_Click(object sender, RoutedEventArgs e) => PdfCanvas.FitPage();

    private void TwoPageModeToggle_Click(object sender, RoutedEventArgs e)
    {
        PdfCanvas.SetTwoPageMode(TwoPageModeToggle.IsChecked == true);
    }

    private void RotateRight_Click(object sender, RoutedEventArgs e)
    {
        PdfCanvas.RotateBy(90);
        RefreshThumbnailImages();
    }

    private void DarkReadingToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_isMarkdownOpen)
        {
            bool wantDark = DarkReadingToggle.IsChecked == true;
            string nextThemeId = wantDark ? _lastDarkMdThemeId : "builtin:paper-light";
            ApplyMarkdownThemeSelection(_mdStyles.ResolveTheme(nextThemeId));
            return;
        }

        bool invert = DarkReadingToggle.IsChecked == true;
        PdfCanvas.SetInvertColors(invert);
        _recentFiles.State.DarkReadingMode = invert;
        _recentFiles.Save();
        // Quick settings follow the active mode, so swap between dark-filter and Soft Paper.
        SyncQuickSettingsForMode();

        RefreshThumbnailImages();
    }

    private void ToggleFullscreen()
    {
        if (_isTogglingFullscreen) return;
        _isTogglingFullscreen = true;
        try
        {
            if (!_isFullscreen)
            {
                _savedWindowStateBeforeFullscreen = WindowState;
                _savedBoundsBeforeFullscreen = WindowState == WindowState.Normal
                    ? new Rect(Left, Top, Width, Height)
                    : RestoreBounds;
                _savedSidebarBeforeFullscreen = SidebarPanel.Visibility == Visibility.Visible;

                _isFullscreen = true;
                DarkSettingsPopup.IsOpen = false;
                TitleBarBorder.Visibility = Visibility.Collapsed;
                TitleBarRow.Height = new GridLength(0);
                SetSidebarVisible(false);

                // Detach custom chrome resize/caption hit regions so true fullscreen covers the taskbar deterministically.
                AppWindowChrome.CaptionHeight = 0;
                AppWindowChrome.ResizeBorderThickness = new Thickness(0);
                ResizeMode = ResizeMode.NoResize;

                // WPF's Maximized state sizes borderless windows to the work area, which
                // leaves the taskbar visible. Use the full monitor bounds instead.
                WindowState = WindowState.Normal;
                var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
                var monitor = MonitorFromWindow(hwnd, 2);
                var monitorInfo = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
                GetMonitorInfo(monitor, ref monitorInfo);
                var source = PresentationSource.FromVisual(this);
                var transform = source?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
                var topLeft = transform.Transform(new Point(monitorInfo.Monitor.Left, monitorInfo.Monitor.Top));
                var bottomRight = transform.Transform(new Point(monitorInfo.Monitor.Right, monitorInfo.Monitor.Bottom));
                Left = topLeft.X;
                Top = topLeft.Y;
                Width = bottomRight.X - topLeft.X;
                Height = bottomRight.Y - topLeft.Y;
                UpdateMaximizeBorder();
            }
            else
            {
                _isFullscreen = false;
                TitleBarRow.Height = new GridLength(44);
                TitleBarBorder.Visibility = Visibility.Visible;
                SetSidebarVisible(_savedSidebarBeforeFullscreen);

                WindowState = WindowState.Normal;
                ResizeMode = ResizeMode.CanResize;
                AppWindowChrome.CaptionHeight = 44;
                AppWindowChrome.ResizeBorderThickness = new Thickness(6);

                if (_savedBoundsBeforeFullscreen.Width > 100 && _savedBoundsBeforeFullscreen.Height > 100)
                {
                    Left = _savedBoundsBeforeFullscreen.Left;
                    Top = _savedBoundsBeforeFullscreen.Top;
                    Width = _savedBoundsBeforeFullscreen.Width;
                    Height = _savedBoundsBeforeFullscreen.Height;
                }

                if (_savedWindowStateBeforeFullscreen == WindowState.Maximized)
                {
                    WindowState = WindowState.Maximized;
                }
                UpdateMaximizeBorder();
            }
        }
        finally
        {
            _isTogglingFullscreen = false;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    private void ThumbItem_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ThumbnailItem item })
        {
            int filterSig = PdfCanvas.InvertColors ? PdfCanvas.DarkFilter.ComputeSignature() : 0;
            var key = new PageCacheKey(item.PageIndex, 25, PdfCanvas.RotationDegrees, PdfCanvas.InvertColors, filterSig, 0, RenderTier.Thumbnail);
            var cached = _cache.TryGetExact(key);
            if (cached is not null)
            {
                item.Image = cached;
            }
            else
            {
                _cache.RequestThumbnail(item.PageIndex, PdfCanvas.RotationDegrees, PdfCanvas.InvertColors, PdfCanvas.DarkFilter);
            }
        }
    }

    private void RefreshThumbnailImages()
    {
        int filterSig = PdfCanvas.InvertColors ? PdfCanvas.DarkFilter.ComputeSignature() : 0;
        for (int i = 0; i < _thumbnails.Count; i++)
        {
            var key = new PageCacheKey(i, 25, PdfCanvas.RotationDegrees, PdfCanvas.InvertColors, filterSig, 0, RenderTier.Thumbnail);
            _thumbnails[i].Image = _cache.TryGetExact(key);
            if (_thumbnails[i].Image is null && i < 20)
            {
                _cache.RequestThumbnail(i, PdfCanvas.RotationDegrees, PdfCanvas.InvertColors, PdfCanvas.DarkFilter);
            }
        }
    }

    private void ThumbnailList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressThumbSelection) return;
        if (ThumbnailList.SelectedItem is ThumbnailItem item)
        {
            NavigatePdfToPage(item.PageIndex, immediate: true);
        }
    }

    private void VerticalScrollBar_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressScrollEvents) return;
        PdfCanvas.SetScrollPosition(PdfCanvas.ScrollX, e.NewValue, immediate: true);
    }

    private void HorizontalScrollBar_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressScrollEvents) return;
        PdfCanvas.SetScrollPosition(e.NewValue, PdfCanvas.ScrollY, immediate: true);
    }

    #endregion

    #region Inline Search

    private void FindTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        bool empty = string.IsNullOrEmpty(FindTextBox.Text);
        FindPlaceholderText.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        _liveSearchDebounceCts?.Cancel();
        if (empty)
        {
            _liveSearchDebounceCts?.Dispose();
            _liveSearchDebounceCts = null;
            CancelSearch();
            ClearMarkdownSearchHighlights();
            PdfCanvas.SetSearchHighlight(null);
            _searchHits.Clear();
            _mdSearchHits.Clear();
            _currentHitIndex = -1;
            FindCountBadge.Text = string.Empty;
        }
        else if (!_recentFiles.State.SemanticSearch)
        {
            CancelSearch();
            _liveSearchDebounceCts?.Dispose();
            _liveSearchDebounceCts = new CancellationTokenSource();
            _ = ExecuteLiteralSearchAfterDelayAsync(FindTextBox.Text.Trim(), _liveSearchDebounceCts.Token);
        }
    }

    private async Task ExecuteLiteralSearchAfterDelayAsync(string query, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(180, cancellationToken);
            if (!cancellationToken.IsCancellationRequested &&
                !_recentFiles.State.SemanticSearch &&
                string.Equals(query, FindTextBox.Text.Trim(), StringComparison.Ordinal))
                await ExecuteSearchAsync();
        }
        catch (OperationCanceledException) { }
    }

    private void FindTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            int hitCount = _isMarkdownOpen ? _mdSearchHits.Count : _searchHits.Count;
            if (hitCount > 0 && string.Equals(FindTextBox.Text.Trim(), _lastQuery, StringComparison.OrdinalIgnoreCase))
            {
                NavigateHit((Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? -1 : 1);
            }
            else
            {
                _ = ExecuteSearchAsync();
            }
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            if (_isMarkdownOpen) MarkdownViewer.Focus(); else PdfCanvas.Focus();
            e.Handled = true;
        }
    }

    private void FindPrev_Click(object sender, RoutedEventArgs e) => NavigateHit(-1);
    private void FindNext_Click(object sender, RoutedEventArgs e) => NavigateHit(1);

    private AiRuntimeConfig ResolveEffectiveConfig(AiRole role, string? ollamaEndpointOverride = null)
    {
        var config = AiConfiguration.Resolve(_recentFiles.State, role);
        if (config.Provider == AiProviders.Ollama && !string.IsNullOrWhiteSpace(ollamaEndpointOverride))
        {
            string endpoint = ollamaEndpointOverride.Trim().TrimEnd('/');
            if (endpoint.Length > 0) config = config with { Endpoint = endpoint };
        }
        return config;
    }

    private async void LoadOllamaModels_Click(object sender, RoutedEventArgs e)
    {
        OllamaModelsStatus.Text = "Loading models…";
        try
        {
            await EnsureChatModelsLoadedAsync(force: true);
            var config = ResolveEffectiveConfig(AiRole.Embedding, OllamaEndpointBox.Text);
            string? selected = EmbeddingModelPicker?.SelectedModel ?? config.Model;
            string provider = config.ProviderDisplayName;
            OllamaModelsStatus.Text = string.IsNullOrWhiteSpace(selected)
                ? $"No embedding model selected from {provider}. Connect or configure a provider in Settings → Models."
                : $"{provider}: choose an embedding model in the Provider / Model picker.";
        }
        catch (Exception ex)
        {
            OllamaModelsStatus.Text = ex is HttpRequestException
                ? "Could not reach the embedding provider. Check the endpoint, network, and API key."
                : ex.Message;
        }
    }

    private async Task ExecuteSearchAsync()
    {
        CancelSearch();
        if (!_isMarkdownOpen) PdfCanvas.SetSearchHighlight(null);
        string query = FindTextBox.Text.Trim();
        _lastQuery = query;

        if (_isMarkdownOpen)
        {
            ExecuteMarkdownSearch(query);
            return;
        }

        if (!_engine.IsOpen || string.IsNullOrEmpty(query))
        {
            FindCountBadge.Text = string.Empty;
            _searchHits.Clear();
            _currentHitIndex = -1;
            return;
        }

        _searchCts = new CancellationTokenSource();
        var progress = new Progress<int>(p => FindCountBadge.Text = $"{p}…");
        EmbeddingProgressPanel.Visibility = Visibility.Collapsed;
        AiRuntimeConfig? searchConfig = null;

        try
        {
            FindCountBadge.Text = "…";
            List<SearchHit> hits;
            if (_recentFiles.State.SemanticSearch)
            {
                var embeddingConfig = ResolveEffectiveConfig(AiRole.Embedding, OllamaEndpointBox.Text);
                searchConfig = embeddingConfig;
                string model = EmbeddingModelPicker?.SelectedModel ?? embeddingConfig.Model;
                if (string.IsNullOrWhiteSpace(model))
                {
                    FindCountBadge.Text = "Choose model";
                    OllamaModelsStatus.Text = "Choose an embedding model in Settings → Models or click Refresh.";
                    return;
                }
                embeddingConfig = embeddingConfig with { Model = model.Trim() };
                searchConfig = embeddingConfig;
                string? validation = AiConfiguration.Validate(embeddingConfig);
                if (validation is not null)
                {
                    FindCountBadge.Text = "Check settings";
                    OllamaModelsStatus.Text = validation;
                    return;
                }
                if (embeddingConfig.Provider == AiProviders.Ollama)
                {
                    _recentFiles.State.OllamaEndpoint = embeddingConfig.Endpoint;
                    OllamaEndpointBox.Text = embeddingConfig.Endpoint;
                }
                _recentFiles.State.Embedding.Model = embeddingConfig.Model;
                _recentFiles.State.EmbeddingModel = embeddingConfig.Model;
                _recentFiles.State.ChatEmbeddingModel = embeddingConfig.Model;
                _recentFiles.Save();
                FindCountBadge.Text = "Embedding…";
                EmbeddingProgressPanel.Visibility = Visibility.Visible;
                var embeddingProgress = new Progress<EmbeddingProgress>(p =>
                {
                    EmbeddingProgressTitle.Text = p.Stage;
                    EmbeddingProgressText.Text = p.Message;
                    EmbeddingProgressBar.IsIndeterminate = p.Total <= 0;
                    if (p.Total > 0)
                    {
                        EmbeddingProgressBar.Maximum = p.Total;
                        EmbeddingProgressBar.Value = Math.Min(p.Completed, p.Total);
                    }
                });
                hits = await _aiEmbeddings.SearchAsync(_engine, query, embeddingConfig, _searchCts.Token, embeddingProgress);
            }
            else hits = await _engine.SearchAsync(query, _searchCts.Token, progress);

            _searchHits = hits;
            if (hits.Count == 0)
            {
                _currentHitIndex = -1;
                PdfCanvas.SetSearchHighlight(null);
                FindCountBadge.Text = "0";
                return;
            }

            int firstIdx = hits.FindIndex(h => h.PageIndex >= PdfCanvas.CurrentPageIndex);
            _currentHitIndex = firstIdx >= 0 ? firstIdx : 0;
            ShowCurrentHit();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            FindCountBadge.Text = ex is HttpRequestException
                ? $"{searchConfig?.ProviderDisplayName ?? "Provider"} unavailable"
                : ex.Message.Length > 38 ? ex.Message[..38] + "…" : ex.Message;
        }
        finally
        {
            EmbeddingProgressPanel.Visibility = Visibility.Collapsed;
        }
    }

    private void ExecuteMarkdownSearch(string query)
    {
        ClearMarkdownSearchHighlights();
        _mdSearchHits.Clear();
        _currentHitIndex = -1;

        if (string.IsNullOrEmpty(query) || MarkdownViewer.Document is null)
        {
            FindCountBadge.Text = string.Empty;
            return;
        }

        var highlightBrush = new SolidColorBrush(Color.FromArgb(110, 154, 180, 214));
        var ptr = MarkdownViewer.Document.ContentStart;
        while (ptr is not null)
        {
            if (ptr.GetPointerContext(LogicalDirection.Forward) == TextPointerContext.Text)
            {
                string text = ptr.GetTextInRun(LogicalDirection.Forward);
                int idx = 0;
                while ((idx = text.IndexOf(query, idx, StringComparison.OrdinalIgnoreCase)) >= 0)
                {
                    var start = ptr.GetPositionAtOffset(idx);
                    var end = start?.GetPositionAtOffset(query.Length);
                    if (start is not null && end is not null)
                    {
                        var range = new TextRange(start, end);
                        range.ApplyPropertyValue(TextElement.BackgroundProperty, highlightBrush);
                        _mdSearchHits.Add(range);
                    }
                    idx += Math.Max(1, query.Length);
                }
            }
            ptr = ptr.GetNextContextPosition(LogicalDirection.Forward);
        }

        if (_mdSearchHits.Count == 0)
        {
            FindCountBadge.Text = "0";
            return;
        }

        _currentHitIndex = 0;
        ShowCurrentMarkdownHit();
    }

    private void ClearMarkdownSearchHighlights()
    {
        foreach (var range in _mdSearchHits)
        {
            try { range.ApplyPropertyValue(TextElement.BackgroundProperty, null); }
            catch { /* Ignore invalidated pointers after re-render. */ }
        }
    }

    private void ShowCurrentMarkdownHit()
    {
        if (_currentHitIndex < 0 || _currentHitIndex >= _mdSearchHits.Count) return;
        FindCountBadge.Text = $"{_currentHitIndex + 1}/{_mdSearchHits.Count}";
        var active = _mdSearchHits[_currentHitIndex];
        try
        {
            (active.Start.Parent as FrameworkContentElement)?.BringIntoView();
        }
        catch { }
    }

    private void NavigateHit(int delta)
    {
        if (_isMarkdownOpen)
        {
            if (_mdSearchHits.Count == 0) return;
            _currentHitIndex = (_currentHitIndex + delta + _mdSearchHits.Count) % _mdSearchHits.Count;
            ShowCurrentMarkdownHit();
            return;
        }

        if (_searchHits.Count == 0) return;
        _currentHitIndex = (_currentHitIndex + delta + _searchHits.Count) % _searchHits.Count;
        ShowCurrentHit();
    }

    private void ShowCurrentHit()
    {
        if (_currentHitIndex < 0 || _currentHitIndex >= _searchHits.Count) return;
        var hit = _searchHits[_currentHitIndex];
        FindCountBadge.Text = $"{_currentHitIndex + 1}/{_searchHits.Count}";
        FindCountBadge.ToolTip = _recentFiles.State.SemanticSearch
            ? "Top passages ranked by meaning and matching terms. The rank is not a confidence score."
            : "Current match / total matches";
        FindTextBox.ToolTip = $"Page {hit.PageIndex + 1}: …{hit.Snippet}…";
        PdfCanvas.SetSearchHighlight(hit);
        NavigatePdfToPage(hit.PageIndex, immediate: false);
    }

    private void CloseFind_Click(object sender, RoutedEventArgs e)
    {
        FindOverlay.Visibility = Visibility.Collapsed;
        if (_isMarkdownOpen) MarkdownViewer.Focus(); else PdfCanvas.Focus();
    }

    private void ToggleSearchMode_Click(object sender, RoutedEventArgs e)
    {
        bool semantic = !_recentFiles.State.SemanticSearch;
        _recentFiles.State.SemanticSearch = semantic;
        ApplySearchModeVisual(semantic);
        SemanticSettingsPanel.Visibility = semantic ? Visibility.Visible : Visibility.Collapsed;
        _recentFiles.Save();
        FindCountBadge.Text = string.Empty;
        _lastQuery = string.Empty;
        if (!string.IsNullOrWhiteSpace(FindTextBox.Text)) _ = ExecuteSearchAsync();
    }

    private void ApplySearchModeVisual(bool semantic)
    {
        SearchModeIcon.Text = semantic ? "✳" : "Aa";
        SearchModeTint.Opacity = semantic ? 0.22 : 0;
        if (semantic) SearchModeIcon.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
        else SearchModeIcon.ClearValue(TextBlock.ForegroundProperty);
        SearchModeButton.ToolTip = semantic
            ? "Semantic search (by meaning). Click for literal search"
            : "Literal search. Click for semantic search";
    }

    private void CancelSearch()
    {
        _searchCts?.Cancel();
        _searchCts?.Dispose();
        _searchCts = null;
    }

    #endregion

    #region Document Chat

    private sealed class ChatSession
    {
        public ObservableCollection<ChatMessageItem> Messages { get; } = new();
        public ChatScopeMode ScopeMode { get; set; } = ChatScopeMode.EntirePdf;
        public bool ScopeChosen { get; set; }
        public ChatSelectedContext? PendingContext { get; set; }
    }

    private const string ChatScopeEntirePdfLabel = "Entire PDF";
    private const string ChatScopeCurrentSectionPrefix = "Current section: ";
    private const string ChatScopeUnavailableLabel = "Current section (not available on this page)";

    private bool TryGetCurrentPdfSection(out PdfSection section)
    {
        section = null!;
        if (_isMarkdownOpen || !_engine.IsOpen || _engine.PageCount <= 0) return false;
        if (_outlineEntries.Count == 0) return false;
        var resolved = PdfOutlineReader.ResolveSection(_outlineEntries, PdfCanvas.CurrentPageIndex, _engine.PageCount);
        if (resolved is null) return false;
        section = resolved;
        return true;
    }

    private static string TruncateScopeTitle(string title, int maxLength = 44)
    {
        string clean = string.Join(' ', (title ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (clean.Length == 0) clean = "(Untitled)";
        return clean.Length <= maxLength ? clean : clean[..(maxLength - 1)].TrimEnd() + "…";
    }

    private void RefreshChatScopeUi(bool askIfNeeded = false)
    {
        if (ChatScopeBox is null || ChatScopeRow is null || ChatScopePrompt is null) return;

        bool isPdfDocument = HasActiveDocument && !_isMarkdownOpen && _engine.IsOpen && _chatDocumentPath is not null;
        ChatScopeRow.Visibility = isPdfDocument ? Visibility.Visible : Visibility.Collapsed;

        var session = _activeChatSession;
        PdfSection? section = isPdfDocument && TryGetCurrentPdfSection(out var currentSection) ? currentSection : null;
        ChatScopeMode mode = session?.ScopeMode ?? ChatScopeMode.EntirePdf;

        var options = new List<string> { ChatScopeEntirePdfLabel };
        if (section is not null)
            options.Add(ChatScopeCurrentSectionPrefix + TruncateScopeTitle(section.Title));
        else if (mode == ChatScopeMode.CurrentSection)
            options.Add(ChatScopeUnavailableLabel);

        _suppressChatScopeEvents = true;
        try
        {
            ChatScopeBox.ItemsSource = options;
            string selected = mode == ChatScopeMode.CurrentSection ? options[^1] : ChatScopeEntirePdfLabel;
            ChatScopeBox.SelectedItem = selected;
            ChatScopeBox.IsEnabled = isPdfDocument && (section is not null || mode == ChatScopeMode.CurrentSection);
        }
        finally
        {
            _suppressChatScopeEvents = false;
        }

        string scopeTooltip = section is not null
            ? $"Entire PDF ({_engine.PageCount} page{(_engine.PageCount == 1 ? string.Empty : "s")}) or current section: “{section.Title}” ({section.PageRangeLabel}). Applies to your next question."
            : mode == ChatScopeMode.CurrentSection
                ? "No outlined section contains the current page. Choose Entire PDF or navigate into a section."
                : _outlineEntries.Count == 0
                    ? "This PDF has no outline, so chat considers the entire document."
                    : "This PDF has an outline. Navigate into a section to chat about just that section.";
        ChatScopeBox.ToolTip = scopeTooltip;

        bool hasOutline = isPdfDocument && _outlineEntries.Count > 0;
        bool showPrompt = askIfNeeded
                          && ChatPanel.Visibility == Visibility.Visible
                          && hasOutline
                          && session is not null
                          && !session.ScopeChosen;
        ChatScopePrompt.Visibility = showPrompt ? Visibility.Visible : Visibility.Collapsed;
        if (section is not null)
        {
            ChatScopePromptHint.Text =
                $"This PDF has an outline. Consider the entire document, or only “{section.Title}” ({section.PageRangeLabel}) where you are reading now.";
            ChatScopeWholeButton.Content = $"Entire PDF ({_engine.PageCount} page{(_engine.PageCount == 1 ? string.Empty : "s")})";
            ChatScopeSectionButton.Content = $"Current section ({section.PageRangeLabel})";
            ChatScopeSectionButton.ToolTip = section.Title;
            ChatScopeSectionButton.Visibility = Visibility.Visible;
        }
        else if (hasOutline)
        {
            ChatScopePromptHint.Text =
                $"This PDF has an outline, but page {PdfCanvas.CurrentPageIndex + 1} isn't inside an outlined section. Chat will consider the entire PDF.";
            ChatScopeWholeButton.Content = $"Entire PDF ({_engine.PageCount} page{(_engine.PageCount == 1 ? string.Empty : "s")})";
            ChatScopeSectionButton.Visibility = Visibility.Collapsed;
        }
        else
        {
            ChatScopePromptHint.Text = string.Empty;
            ChatScopeSectionButton.Visibility = Visibility.Collapsed;
        }

        if (ChatPanel.Visibility == Visibility.Visible) UpdateChatEmptyState();
    }

    private void SetChatScope(ChatScopeMode mode, bool chosenByUser)
    {
        if (_activeChatSession is null) return;
        _activeChatSession.ScopeMode = mode;
        if (chosenByUser) _activeChatSession.ScopeChosen = true;
        RefreshChatScopeUi(askIfNeeded: false);
    }

    private void ChatScopeBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressChatScopeEvents || !IsLoaded) return;
        if (ChatScopeBox.SelectedIndex < 0) return;
        SetChatScope(ChatScopeBox.SelectedIndex == 0 ? ChatScopeMode.EntirePdf : ChatScopeMode.CurrentSection, chosenByUser: true);
    }

    private void ChatScopeWholeButton_Click(object sender, RoutedEventArgs e) =>
        SetChatScope(ChatScopeMode.EntirePdf, chosenByUser: true);

    private void ChatScopeSectionButton_Click(object sender, RoutedEventArgs e) =>
        SetChatScope(ChatScopeMode.CurrentSection, chosenByUser: true);

    private void ChatToggleButton_Click(object sender, RoutedEventArgs e)
    {
        SetChatPanelVisible(ChatToggleButton.IsChecked == true);
    }

    private void CloseChat_Click(object sender, RoutedEventArgs e) => SetChatPanelVisible(false);

    private void ChatSettingsToggle_Click(object sender, RoutedEventArgs e)
    {
        ChatSetupPanel.Visibility = ChatSettingsToggle.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ChatSplitter_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (ChatPanel.Visibility == Visibility.Visible && ChatColumn.Width.IsAbsolute && ChatColumn.Width.Value > 0)
        {
            double clamped = ClampChatPanelWidth(ChatColumn.Width.Value);
            ChatColumn.Width = new GridLength(clamped);
            ApplyChatResponsiveLayout(clamped);
            _recentFiles.State.ChatPanelWidth = clamped;
            _recentFiles.Save();
        }
    }

    private void ChatPanel_SizeChanged(object sender, SizeChangedEventArgs e) =>
        ApplyChatResponsiveLayout(e.NewSize.Width);

    private double GetMaxChatPanelWidth()
    {
        double windowWidth = ActualWidth > 0 ? ActualWidth : Width;
        if (windowWidth <= 0) return ChatPanelResponsiveReferenceWidth;
        return Math.Max(ChatPanelMinWidth, windowWidth * ChatPanelMaxWindowFraction);
    }

    private double ClampChatPanelWidth(double width)
    {
        if (double.IsNaN(width) || width <= 0) width = ChatPanelDefaultWidth;
        return Math.Clamp(width, ChatPanelMinWidth, GetMaxChatPanelWidth());
    }

    private void UpdateChatPanelWidthForWindow()
    {
        if (ChatPanel.Visibility != Visibility.Visible || !ChatColumn.Width.IsAbsolute) return;
        double clamped = ClampChatPanelWidth(ChatColumn.Width.Value);
        if (Math.Abs(clamped - ChatColumn.Width.Value) > 0.5)
        {
            ChatColumn.Width = new GridLength(clamped);
            ApplyChatResponsiveLayout(clamped);
        }
    }

    /// <summary>
    /// Sizes chat bubbles and typography from the panel's current width: compact when narrow,
    /// roomy when dragged wider, with caps so line lengths stay readable.
    /// </summary>
    private void ApplyChatResponsiveLayout(double panelWidth, bool force = false)
    {
        if (double.IsNaN(panelWidth) || panelWidth <= 0) panelWidth = ChatPanelDefaultWidth;
        double fontScale = Math.Clamp(_recentFiles.State.ChatFontScale, ChatFontScaleMin, ChatFontScaleMax);
        if (!force
            && Math.Abs(panelWidth - _lastChatResponsiveWidth) < 0.5
            && Math.Abs(fontScale - _lastChatFontScale) < 0.0005) return;
        _lastChatResponsiveWidth = panelWidth;
        _lastChatFontScale = fontScale;

        double t = Math.Clamp((panelWidth - ChatPanelMinWidth) / (ChatPanelResponsiveReferenceWidth - ChatPanelMinWidth), 0, 1);

        // Base typography at 100% chat zoom. Hierarchy is intentionally preserved when scaled:
        // message body > headings/suggestions > inline meta/chips > chrome labels.
        double messageBase = 13.5 + t * 2.5;
        double inspectBase = Math.Clamp(messageBase - 2.0, 11.2, 14.0);
        double metaBase = Math.Clamp(messageBase - 2.4, 11.2, 13.0);
        double headingBase = Math.Clamp(inspectBase + 0.6, 12.5, 15.0);
        double inputBase = Math.Clamp(messageBase + 0.5, 14.0, 16.5);
        double suggestionBase = 13.5 + t * 0.5;

        double s = fontScale;
        double F(double baseSize) => Math.Round(baseSize * s, 1);
        double L(double baseSize) => Math.Round(baseSize * s, 1);
        Thickness T(double left, double top, double right, double bottom) =>
            new(Math.Round(left * s, 1), Math.Round(top * s, 1), Math.Round(right * s, 1), Math.Round(bottom * s, 1));

        var resources = ChatPanel.Resources;

        // Content typography.
        resources["ChatMessageFontSize"] = F(messageBase);
        resources["ChatMessageLineHeight"] = Math.Round(messageBase * 1.45 * s, 1);
        resources["ChatInspectFontSize"] = F(inspectBase);
        resources["ChatInspectLineHeight"] = Math.Round(inspectBase * 1.45 * s, 1);
        resources["ChatInspectHeadingFontSize"] = F(headingBase);
        resources["ChatMetaFontSize"] = F(metaBase);
        resources["ChatInputFontSize"] = F(inputBase);
        resources["ChatSuggestionFontSize"] = F(suggestionBase);
        resources["ChatEmptyTitleFontSize"] = F(18.0);

        // Chat chrome typography (header, scope prompt, setup controls) scales with the content.
        resources["ChatHeaderTitleFontSize"] = F(15.0);
        resources["ChatHeaderMetaFontSize"] = F(12.0);
        resources["ChatHeaderIconFontSize"] = F(16.0);
        resources["ChatScopeTitleFontSize"] = F(14.0);
        resources["ChatScopeHintFontSize"] = F(12.0);
        resources["ChatScopeHintLineHeight"] = Math.Round(12.0 * 1.5 * s, 1);
        resources["ChatScopeButtonFontSize"] = F(12.5);
        resources["ChatSetupLabelFontSize"] = F(12.0);
        resources["ChatSetupControlFontSize"] = F(12.5);
        resources["ChatSetupSmallFontSize"] = F(11.5);
        resources["ChatSetupLinkFontSize"] = F(12.0);

        // Layout measures scale alongside type so hierarchy, line length, and balance stay intact.
        resources["ChatBubbleMaxWidth"] = Math.Round(Math.Clamp(panelWidth - 24, 260, ChatBubbleMaxWidthCap * s), 1);
        ChatEmptyState.MaxWidth = Math.Round(380 * s, 1);

        // Header spacing and glyphs.
        resources["ChatHeaderPadding"] = T(14, 12, 12, 12);
        resources["ChatHeaderIconSize"] = L(32);
        resources["ChatHeaderIconMargin"] = T(0, 0, 11, 0);
        resources["ChatHeaderDocMargin"] = T(0, 3, 0, 0);
        resources["ChatHeaderButtonSize"] = L(30);
        resources["ChatHeaderButtonMargin"] = T(4, 0, 0, 0);
        resources["ChatClearGlyphSize"] = L(13);
        resources["ChatSettingsGlyphSize"] = L(14);
        resources["ChatCloseGlyphSize"] = L(11);

        // Setup panel spacing.
        resources["ChatSetupPadding"] = T(14, 12, 14, 11);
        resources["ChatSetupLabelMargin"] = T(0, 0, 12, 0);
        resources["ChatSetupRowLabelMargin"] = T(0, 8, 12, 0);
        resources["ChatSetupRowControlMargin"] = T(0, 8, 0, 0);
        resources["ChatSetupModelMargin"] = T(0, 8, 8, 0);
        resources["ChatSetupControlHeight"] = L(30);
        resources["ChatSetupInputPadding"] = T(9, 3, 9, 3);
        resources["ChatSetupLoadButtonPadding"] = T(11, 3, 11, 3);
        resources["ChatSetupSummaryMargin"] = T(0, 9, 0, 0);
        resources["ChatSetupFooterMargin"] = T(0, 5, 0, 0);
        resources["ChatSetupLinkPadding"] = T(6, 1, 6, 1);
        resources["ChatSetupLinkMargin"] = T(6, 0, 0, 0);

        // Scope prompt spacing.
        resources["ChatScopePadding"] = T(14, 12, 14, 13);
        resources["ChatScopeHintMargin"] = T(0, 4, 0, 0);
        resources["ChatScopeActionsMargin"] = T(0, 11, 0, 0);
        resources["ChatScopeButtonPadding"] = T(12, 6, 12, 6);
        resources["ChatScopeButtonMargin"] = T(0, 0, 8, 0);

        // Transcript spacing.
        resources["ChatMessagesListPadding"] = T(8, 10, 8, 10);
        resources["ChatBubbleRowMargin"] = T(2, 4, 2, 4);
        resources["ChatBubblePadding"] = T(12, 10, 12, 10);
        resources["ChatBubbleHeaderMargin"] = T(0, 0, 0, 5);
        resources["ChatInspectLinkPadding"] = T(5, 0, 5, 0);
        resources["ChatInspectLinkMargin"] = T(0, -2, -2, 0);
        resources["ChatChipPadding"] = T(9, 4, 9, 4);
        resources["ChatChipMargin"] = T(0, 0, 6, 6);
        resources["ChatSourcesMargin"] = T(0, 7, 0, 0);
        resources["ChatInspectPanelMargin"] = T(0, 8, 0, 0);
        resources["ChatInspectPanelPadding"] = T(9, 8, 9, 8);
        resources["ChatInspectCardPadding"] = T(8, 7, 8, 7);
        resources["ChatInspectCardMargin"] = T(0, 0, 0, 7);

        // Empty state spacing.
        resources["ChatEmptyIconSize"] = L(48);
        resources["ChatEmptyIconRadius"] = new CornerRadius(Math.Round(13 * s, 1));
        resources["ChatEmptyIconMargin"] = T(0, 0, 0, 14);
        resources["ChatEmptyIconFontSize"] = F(21.0);
        resources["ChatEmptySubtitleMargin"] = T(0, 8, 0, 0);
        resources["ChatEmptyActionsMargin"] = T(0, 18, 0, 0);
        resources["ChatSuggestionPadding"] = T(12, 7, 12, 7);
        resources["ChatSuggestionMargin"] = T(0, 0, 8, 8);

        // Index progress spacing.
        resources["ChatIndexProgressMargin"] = T(11, 0, 11, 10);
        resources["ChatIndexProgressPadding"] = T(11, 9, 11, 10);
        resources["ChatIndexProgressTextMargin"] = T(0, 3, 0, 6);

        // Composer spacing.
        resources["ChatComposerPadding"] = T(12, 10, 12, 11);
        resources["ChatComposerBoxRadius"] = new CornerRadius(Math.Round(10 * s, 1));
        resources["ChatComposerBoxPadding"] = T(5, 5, 5, 5);
        resources["ChatInputMaxHeight"] = L(150);
        resources["ChatInputMinHeight"] = L(42);
        resources["ChatInputPadding"] = T(7, 9, 7, 9);
        resources["ChatPlaceholderMargin"] = T(9, 10, 0, 0);
        resources["ChatSelectionChipMargin"] = T(0, 0, 0, 6);
        resources["ChatSelectionChipPadding"] = T(8, 5, 4, 5);
        resources["ChatSelectionRemoveButtonSize"] = L(20);
        resources["ChatSelectionRemoveGlyphSize"] = L(8);
        resources["ChatSendButtonSize"] = L(36);
        resources["ChatSendButtonMargin"] = T(6, 0, 0, 0);
        resources["ChatSendGlyphSize"] = L(14);
        resources["ChatComposerHintMargin"] = T(3, 8, 3, 0);
        resources["ChatStopButtonPadding"] = T(10, 3, 10, 3);
    }

    private void ChatPanel_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) == 0 || e.Delta == 0) return;
        double current = _recentFiles.State.ChatFontScale;
        double next = e.Delta > 0 ? current * ChatFontScaleStep : current / ChatFontScaleStep;
        SetChatFontScale(next);
        e.Handled = true;
    }

    /// <summary>
    /// Scales chat typography (messages, metadata, inspector, composer) with Ctrl+scroll or
    /// Ctrl+Shift+plus/minus. Returns true when the scale changed.
    /// </summary>
    private bool SetChatFontScale(double scale)
    {
        double clamped = Math.Round(Math.Clamp(scale, ChatFontScaleMin, ChatFontScaleMax), 3);
        if (Math.Abs(clamped - _recentFiles.State.ChatFontScale) < 0.0005) return false;
        _recentFiles.State.ChatFontScale = clamped;
        double width = ChatPanel.ActualWidth > 0 ? ChatPanel.ActualWidth : ChatColumn.Width.Value;
        ApplyChatResponsiveLayout(width, force: true);
        _recentFiles.Save();
        return true;
    }

    private void AdjustChatFontScale(double factor)
    {
        _recentFiles.State.ChatFontScale = Math.Clamp(_recentFiles.State.ChatFontScale, ChatFontScaleMin, ChatFontScaleMax);
        SetChatFontScale(_recentFiles.State.ChatFontScale * factor);
    }

    private void SetChatPanelVisible(bool visible, bool save = true, bool focusInput = true)
    {
        if (ChatToggleButton.IsChecked != visible) ChatToggleButton.IsChecked = visible;
        ChatPanel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        ChatSplitter.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        ChatColumn.MaxWidth = GetMaxChatPanelWidth();
        double chatWidth = ClampChatPanelWidth(_recentFiles.State.ChatPanelWidth);
        ChatColumn.Width = visible
            ? new GridLength(chatWidth)
            : new GridLength(0);
        if (visible) ApplyChatResponsiveLayout(chatWidth);

        if (save)
        {
            _recentFiles.State.ChatPanelVisible = visible;
            _recentFiles.Save();
        }

        if (visible)
        {
            UpdateChatForDocument();
            RefreshChatScopeUi(askIfNeeded: true);
            _ = EnsureChatModelsLoadedAsync();
            if (focusInput) ChatInputBox.Focus();
        }
        else
        {
            ChatScopePrompt.Visibility = Visibility.Collapsed;
            CancelChat();
        }
    }

    private void EnterChatDocument(string filePath, bool isMarkdown)
    {
        _chatDocumentPath = filePath;
        _chatDocumentIsMarkdown = isMarkdown;

        if (!_chatSessions.TryGetValue(filePath, out var session))
        {
            session = new ChatSession();
            var created = session;
            created.Messages.CollectionChanged += (_, _) =>
            {
                if (ReferenceEquals(created, _activeChatSession))
                {
                    UpdateChatEmptyState();
                    UpdateChatComposerState();
                }
            };
            _chatSessions[filePath] = session;
        }

        _activeChatSession = session;
        ChatMessagesList.ItemsSource = session.Messages;
        ChatDocumentNameText.Text = Path.GetFileName(filePath);
        RefreshChatScopeUi(askIfNeeded: false);
        if (ChatPanel.Visibility == Visibility.Visible) _ = EnsureChatModelsLoadedAsync();
        UpdateChatEmptyState();
        UpdateChatComposerState();
        UpdateChatSelectionChip();
    }

    private void UpdateChatForDocument()
    {
        if (!HasActiveDocument)
        {
            _chatDocumentPath = null;
            _activeChatSession = null;
            ChatMessagesList.ItemsSource = null;
            ChatDocumentNameText.Text = "No document open";
        }
        else
        {
            string? path = _isMarkdownOpen ? _currentMarkdownPath : _engine.FilePath;
            if (path is not null &&
                (!string.Equals(_chatDocumentPath, path, StringComparison.OrdinalIgnoreCase) || _activeChatSession is null))
            {
                EnterChatDocument(path, _isMarkdownOpen);
            }
        }
        UpdateChatEmptyState();
        UpdateChatComposerState();
        UpdateChatSelectionChip();
    }

    /// <summary>
    /// Captures text the user selected in the open document and attaches it to the chat composer
    /// as context for the next question.
    /// </summary>
    private void AttachSelectedText(string text, int? pageIndex, bool isMarkdown)
    {
        if (!HasActiveDocument || _activeChatSession is null) return;
        string normalized = NormalizeSelectionText(text);
        if (normalized.Length == 0) return;

        _activeChatSession.PendingContext = new ChatSelectedContext(normalized, pageIndex, isMarkdown);
        UpdateChatSelectionChip();
        UpdateChatComposerState();
    }

    private static string NormalizeSelectionText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        return text.Replace("\r\n", "\n").Replace('\r', '\n').Trim();
    }

    private void RemoveChatSelection_Click(object sender, RoutedEventArgs e)
    {
        if (_activeChatSession is not null) _activeChatSession.PendingContext = null;
        UpdateChatSelectionChip();
        UpdateChatComposerState();
        if (ChatPanel.Visibility == Visibility.Visible && HasActiveDocument)
            ChatInputBox.Focus();
    }

    private void UpdateChatSelectionChip()
    {
        if (ChatSelectionChip is null || ChatSelectionChipText is null) return;
        var context = HasActiveDocument ? _activeChatSession?.PendingContext : null;
        if (context is null)
        {
            ChatSelectionChip.Visibility = Visibility.Collapsed;
            ChatSelectionChipText.Text = string.Empty;
            if (ChatSelectionTooltipText is not null) ChatSelectionTooltipText.Text = string.Empty;
            return;
        }

        string preview = string.Join(' ', context.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (preview.Length > 70) preview = preview[..70].TrimEnd() + "…";
        ChatSelectionChipText.Text = $"{context.LocationLabel}  “{preview}”";
        if (ChatSelectionTooltipText is not null)
        {
            string tooltipText = context.Text.Length <= 1200
                ? context.Text
                : context.Text[..1200].TrimEnd() + "…";
            ChatSelectionTooltipText.Text = $"{context.LocationLabel}\n\n{tooltipText}";
        }
        ChatSelectionChip.Visibility = Visibility.Visible;
    }

    private void UpdateChatEmptyState()
    {
        bool hasMessages = _activeChatSession is { Messages.Count: > 0 };
        ChatEmptyState.Visibility = hasMessages ? Visibility.Collapsed : Visibility.Visible;
        ChatMessagesList.Visibility = hasMessages ? Visibility.Visible : Visibility.Collapsed;

        if (!HasActiveDocument)
        {
            ChatEmptyTitle.Text = "Open a document to start chatting";
            ChatEmptySubtitle.Text = "Chat works with PDF and Markdown files. Open one from the toolbar or drop it on the window.";
        }
        else
        {
            ChatEmptyTitle.Text = "Ask this document anything";
            var llmConfig = AiConfiguration.Resolve(_recentFiles.State, AiRole.Llm);
            var embeddingConfig = AiConfiguration.Resolve(_recentFiles.State, AiRole.Embedding);
            string embeddingSource = $"{embeddingConfig.ProviderDisplayName} embeddings";
            string privacy = llmConfig.Provider == AiProviders.Ollama && embeddingConfig.Provider == AiProviders.Ollama
                ? "Nothing leaves your machine."
                : "Cloud requests go to the providers assigned in Settings → Models.";
            if (_chatDocumentIsMarkdown)
            {
                ChatEmptySubtitle.Text = $"Answers are grounded in this Markdown file using {embeddingSource}. {privacy}";
            }
            else if ((_activeChatSession?.ScopeMode ?? ChatScopeMode.EntirePdf) == ChatScopeMode.CurrentSection &&
                     TryGetCurrentPdfSection(out var section))
            {
                ChatEmptySubtitle.Text = $"Answers are grounded in the current section, “{section.Title}” ({section.PageRangeLabel}), using {embeddingSource}. {privacy}";
            }
            else
            {
                ChatEmptySubtitle.Text = $"Answers are grounded in the PDF's text using {embeddingSource}. {privacy}";
            }
        }
    }

    private void UpdateChatComposerState()
    {
        if (ChatSendButton is null) return;

        bool hasDocument = HasActiveDocument;
        bool canSend = hasDocument && !_chatBusy && !string.IsNullOrWhiteSpace(ChatInputBox.Text);
        // Keep the composer enabled while an answer streams so it never loses keyboard focus (and
        // the user can start typing the next question); only the send button is gated on _chatBusy.
        ChatInputBox.IsEnabled = hasDocument;
        ChatSendButton.IsEnabled = canSend;
        ChatSendButton.Opacity = canSend ? 1.0 : 0.4;
        ChatStopButton.Visibility = _chatBusy ? Visibility.Visible : Visibility.Collapsed;
        ChatClearButton.IsEnabled = _activeChatSession is { Messages.Count: > 0 };

        bool hasContext = _activeChatSession?.PendingContext is not null;
        ChatPlaceholderText.Text = !hasDocument
            ? "Open a document to ask questions…"
            : _chatBusy
                ? "Snappy is answering…"
                : hasContext
                    ? "Ask about the selected text…"
                    : "Ask a question about this document…";
        ChatPlaceholderText.Visibility = string.IsNullOrEmpty(ChatInputBox.Text) ? Visibility.Visible : Visibility.Collapsed;

        ChatComposerHint.Text = _chatBusy
            ? "Snappy is searching the document and writing an answer…"
            : "Enter to send · Shift+Enter for a new line";
    }

    private void ShowChatModelsStatus(string text)
    {
        if (ChatModelsStatus is not null) ChatModelsStatus.Text = text;
        if (SetChatModelsStatus is not null) SetChatModelsStatus.Text = text;
    }

    private async Task EnsureChatModelsLoadedAsync(bool force = false)
    {
        if (_chatModelsLoading || (_chatModelsLoaded && !force)) return;
        _chatModelsLoading = true;
        ShowChatModelsStatus(force ? "Refreshing provider models…" : "Loading models…");
        var errors = new List<string>();
        try
        {
            if (force)
                errors = await RefreshAllProvidersInternalAsync();
            var state = _recentFiles.State;
            _chatModelCapabilities.Clear();
            foreach (var pair in AiProviderManagement.GetCapabilityMap(state))
                _chatModelCapabilities[pair.Key] = pair.Value;
            var chatOptions = AiProviderManagement.GetPickerOptions(state, AiRole.Llm);
            var embeddingOptions = AiProviderManagement.GetPickerOptions(state, AiRole.Embedding);
            var decisionOptions = AiProviderManagement.GetPickerOptions(state, AiRole.Decision);
            RefreshProviderManagementUi();
            int totalModels = chatOptions.Count + embeddingOptions.Count + decisionOptions.Count;
            if (errors.Count > 0)
            {
                ShowChatModelsStatus($"{chatOptions.Count} chat · {embeddingOptions.Count} embedding · {decisionOptions.Count} decision models available. {string.Join(" · ", errors)}");
                _chatModelsLoaded = false;
            }
            else
            {
                ShowChatModelsStatus(totalModels == 0
                    ? "No models found. Connect a provider or add a model in Settings → Models."
                    : $"{chatOptions.Count} chat model{(chatOptions.Count == 1 ? string.Empty : "s")} · {embeddingOptions.Count} embedding model{(embeddingOptions.Count == 1 ? string.Empty : "s")} · {decisionOptions.Count} decision model{(decisionOptions.Count == 1 ? string.Empty : "s")} available. Pick a chat model and an index model; decision relevance filtering is optional.");
                _chatModelsLoaded = true;
            }
        }
        catch (Exception ex)
        {
            _chatModelsLoaded = false;
            ShowChatModelsStatus(ex is HttpRequestException
                ? "Could not reach a connected provider. Check the endpoint, network, and API key in Settings → Providers."
                : ex.Message);
        }
        finally
        {
            _chatModelsLoading = false;
        }
    }
    /// <summary>
    /// Ollama reports a "tools" capability for tool-capable models. Unknown capabilities are
    /// treated as tool-capable so the runtime fallback can decide; other providers are attempted
    /// directly and fall back if their endpoint rejects tools.
    /// </summary>
    private bool SupportsToolCalling(string model, AiRuntimeConfig config)
    {
        if (config.Provider is not (AiProviders.Ollama or AiProviders.OllamaCloud)) return true;
        if (_chatModelCapabilities.TryGetValue(model, out var capabilities) && capabilities.Count > 0)
            return capabilities.Any(capability =>
                string.Equals(capability, "tools", StringComparison.OrdinalIgnoreCase));
        return true;
    }

    private async void LoadChatModels_Click(object sender, RoutedEventArgs e)
    {
        _chatModelsLoaded = false;
        await EnsureChatModelsLoadedAsync(force: true);
    }

    private void ChatInput_TextChanged(object sender, TextChangedEventArgs e) => UpdateChatComposerState();

    private void ChatInputBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == 0)
        {
            e.Handled = true;
            _ = SendChatMessageAsync();
        }
        else if (e.Key == Key.Escape)
        {
            if (_isMarkdownOpen) MarkdownViewer.Focus(); else PdfCanvas.Focus();
            e.Handled = true;
        }
    }

    private void ClearChat_Click(object sender, RoutedEventArgs e)
    {
        CancelChat();
        _activeChatSession?.Messages.Clear();
        if (_activeChatSession is not null) _activeChatSession.PendingContext = null;
        UpdateChatSelectionChip();
        UpdateChatComposerState();
    }

    private void StopChat_Click(object sender, RoutedEventArgs e) => CancelChat();

    private void ChatSuggestion_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string prompt })
        {
            ChatInputBox.Text = prompt;
            _ = SendChatMessageAsync();
        }
    }

    private void ChatSource_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: int pageIndex }) return;
        if (_chatDocumentIsMarkdown) return;
        if (_engine.IsOpen && !_isMarkdownOpen)
            NavigatePdfToPage(pageIndex, immediate: false);
    }

    private void ChatInspect_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ChatMessageItem message })
            message.IsInspectionExpanded = !message.IsInspectionExpanded;
        e.Handled = true;
    }

    private void ChatBubble_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ChatMessageItem { HasInspection: true } message }) return;
        if (e.OriginalSource is not DependencyObject origin ||
            FindAncestor<TextBox>(origin) is not null ||
            FindAncestor<Button>(origin) is not null ||
            FindAncestor<ToggleButton>(origin) is not null ||
            IsInsideNamedElement(origin, "InspectPanel"))
            return;
        message.IsInspectionExpanded = !message.IsInspectionExpanded;
        e.Handled = true;
    }

    private static bool IsInsideNamedElement(DependencyObject? node, string name)
    {
        while (node is not null)
        {
            if (node is FrameworkElement element && element.Name == name) return true;
            node = node is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(node)
                : LogicalTreeHelper.GetParent(node);
        }
        return false;
    }

    private void ShowChatSetupPanel()
    {
        ChatSetupPanel.Visibility = Visibility.Visible;
        ChatSettingsToggle.IsChecked = true;
    }

    private bool TryValidateChatSettings(out AiRuntimeConfig chatConfig, out AiRuntimeConfig embeddingConfig)
    {
        chatConfig = default!;
        embeddingConfig = default!;

        if (!HasActiveDocument)
        {
            ShowChatModelsStatus("Open a PDF or Markdown file first.");
            return false;
        }

        // The quick-panel Server field continues to edit the shared Ollama endpoint for local Ollama.
        var llmProbe = ResolveEffectiveConfig(AiRole.Llm, ChatEndpointBox.Text);
        if (llmProbe.Provider == AiProviders.Ollama)
        {
            string boxEndpoint = ChatEndpointBox.Text.Trim().TrimEnd('/');
            if (!Uri.TryCreate(boxEndpoint, UriKind.Absolute, out _))
            {
                ShowChatModelsStatus("Enter a valid Ollama URL.");
                ShowChatSetupPanel();
                return false;
            }
            if (!string.Equals(_recentFiles.State.OllamaEndpoint, boxEndpoint, StringComparison.OrdinalIgnoreCase))
            {
                _recentFiles.State.OllamaEndpoint = boxEndpoint;
                if (!string.Equals(OllamaEndpointBox.Text, boxEndpoint, StringComparison.Ordinal))
                    OllamaEndpointBox.Text = boxEndpoint;
            }
        }

        string chatModel = GetSelectedChatModel();
        string embeddingModel = GetSelectedChatEmbeddingModel();
        chatConfig = ResolveEffectiveConfig(AiRole.Llm, ChatEndpointBox.Text);
        embeddingConfig = ResolveEffectiveConfig(AiRole.Embedding, ChatEndpointBox.Text);

        if (string.IsNullOrWhiteSpace(chatModel))
        {
            ShowChatModelsStatus("Choose a chat model, or click Load to fetch models from the selected provider.");
            ShowChatSetupPanel();
            return false;
        }
        if (string.IsNullOrWhiteSpace(embeddingModel))
        {
            ShowChatModelsStatus("Choose an embedding model to index the document for retrieval.");
            ShowChatSetupPanel();
            return false;
        }

        chatConfig = chatConfig with { Model = chatModel.Trim() };
        embeddingConfig = embeddingConfig with { Model = embeddingModel.Trim() };
        string? chatError = AiConfiguration.Validate(chatConfig);
        if (chatError is not null)
        {
            ShowChatModelsStatus(chatError);
            ShowChatSetupPanel();
            return false;
        }
        string? embeddingError = AiConfiguration.Validate(embeddingConfig);
        if (embeddingError is not null)
        {
            ShowChatModelsStatus(embeddingError);
            ShowChatSetupPanel();
            return false;
        }
        return true;
    }

    private async void SendChat_Click(object sender, RoutedEventArgs e) => await SendChatMessageAsync();

    private async Task SendChatMessageAsync()
    {
        if (_chatBusy || !HasActiveDocument || _activeChatSession is null) return;
        string question = ChatInputBox.Text.Trim();
        if (question.Length == 0) return;

        if (!TryValidateChatSettings(out AiRuntimeConfig chatConfig, out AiRuntimeConfig embeddingConfig)) return;
        string endpoint = chatConfig.Provider == AiProviders.Ollama ? chatConfig.Endpoint : _recentFiles.State.OllamaEndpoint;
        string chatModel = chatConfig.Model;
        string embeddingModel = embeddingConfig.Model;

        // Sending without answering the inline scope prompt defaults to the entire PDF.
        if (!_activeChatSession.ScopeChosen)
        {
            _activeChatSession.ScopeMode = ChatScopeMode.EntirePdf;
            _activeChatSession.ScopeChosen = true;
        }
        PdfSection? scopedSection = null;
        if (!_chatDocumentIsMarkdown && _activeChatSession.ScopeMode == ChatScopeMode.CurrentSection)
        {
            if (!TryGetCurrentPdfSection(out var currentSection))
            {
                ShowChatModelsStatus("No outlined section contains the current page. Choose Entire PDF in Scope or move into a section.");
                ShowChatSetupPanel();
                return;
            }
            scopedSection = currentSection;
        }
        string scopeLabel = scopedSection is not null
            ? $"Current section: {scopedSection.Title} ({scopedSection.PageRangeLabel})"
            : _chatDocumentIsMarkdown ? "Entire Markdown document" : "Entire PDF";
        RefreshChatScopeUi(askIfNeeded: false);

        _recentFiles.State.ChatModel = chatModel;
        _recentFiles.State.ChatEmbeddingModel = embeddingModel;
        AiConfiguration.GetSettings(_recentFiles.State, AiRole.Llm).Model = chatModel;
        AiConfiguration.GetSettings(_recentFiles.State, AiRole.Embedding).Model = embeddingModel;
        _recentFiles.Save();
        if (chatConfig.Provider == AiProviders.Ollama &&
            !string.Equals(OllamaEndpointBox.Text, chatConfig.Endpoint, StringComparison.Ordinal))
            OllamaEndpointBox.Text = chatConfig.Endpoint;

        var chatSettings = (_recentFiles.State.Chat ?? new ChatSettings()).Clone();
        chatSettings.Normalize();

        // Snapshot prior turns before adding this question so the prompt does not duplicate it.
        var history = _activeChatSession.Messages
            .Where(message => !message.IsError && !message.IsStreaming && !string.IsNullOrWhiteSpace(message.Text))
            .TakeLast(chatSettings.HistoryMessages)
            .Select(message => (message.IsUser, Text: message.Text))
            .ToList();

        var selectedContext = _activeChatSession.PendingContext;
        var userMessage = new ChatMessageItem(isUser: true) { Text = question };
        if (selectedContext is not null)
        {
            userMessage.ContextLabel = selectedContext.LocationLabel;
            userMessage.ContextText = selectedContext.Text;
        }
        _activeChatSession.Messages.Add(userMessage);
        var assistant = new ChatMessageItem(isUser: false)
        {
            Text = "Looking through the document…",
            IsStreaming = true
        };
        _activeChatSession.Messages.Add(assistant);

        ChatInputBox.Clear();
        _activeChatSession.PendingContext = null;
        UpdateChatSelectionChip();
        ChatSetupPanel.Visibility = Visibility.Collapsed;
        ChatSettingsToggle.IsChecked = false;
        UpdateChatEmptyState();

        _chatBusy = true;
        _chatCts = new CancellationTokenSource();
        var token = _chatCts.Token;
        UpdateChatComposerState();
        StartChatScrollTimer();
        ScrollChatToEnd();

        var answer = new StringBuilder();
        try
        {
            IDocumentTextSource source = _chatDocumentIsMarkdown && _currentMarkdownPath is not null
                ? new MarkdownDocumentSource(_currentMarkdownPath, _currentMarkdownText)
                : _engine;
            if (scopedSection is not null)
                source = new ScopedDocumentTextSource(source, scopedSection.StartPageIndex, scopedSection.EndPageIndex);

            var progress = new Progress<EmbeddingProgress>(update =>
            {
                if (!_chatBusy || token.IsCancellationRequested) return;
                ChatIndexProgressPanel.Visibility = Visibility.Visible;
                ChatIndexProgressTitle.Text = update.Stage;
                ChatIndexProgressText.Text = update.Message;
                ChatIndexProgressBar.IsIndeterminate = update.Total <= 0;
                if (update.Total > 0)
                {
                    ChatIndexProgressBar.Maximum = update.Total;
                    ChatIndexProgressBar.Value = Math.Min(update.Completed, update.Total);
                }
            });

            var decisionConfig = ResolveEffectiveConfig(AiRole.Decision, ChatEndpointBox.Text);
            string decisionModel = (decisionConfig.Model ?? string.Empty).Trim();
            bool decisionEnabled = _recentFiles.State.DecisionModelEnabled && decisionModel.Length > 0;
            double threshold = Math.Clamp(
                _recentFiles.State.DecisionRelevanceThreshold,
                ChatModelPresets.MinDecisionRelevanceThreshold,
                ChatModelPresets.MaxDecisionRelevanceThreshold);

            string promptDocumentTitle = Path.GetFileNameWithoutExtension(_chatDocumentPath ?? "document");
            if (scopedSection is not null)
                promptDocumentTitle = $"{promptDocumentTitle} — {scopedSection.Title}";

            var agent = new DocumentChatAgent(_aiChat, _aiEmbeddings, _aiDecision);
            var request = new ChatAgentRequest
            {
                ChatConfig = chatConfig,
                EmbeddingConfig = embeddingConfig,
                DecisionConfig = decisionConfig,
                DecisionEnabled = decisionEnabled,
                DecisionThreshold = threshold,
                Source = source,
                Question = question,
                SelectedContext = selectedContext,
                DocumentTitle = promptDocumentTitle,
                IsMarkdown = _chatDocumentIsMarkdown,
                History = history,
                Settings = chatSettings,
                ToolCallingSupported = SupportsToolCalling(chatModel, chatConfig),
                IndexProgress = progress,
                OnStatus = status =>
                {
                    if (!_chatBusy || token.IsCancellationRequested) return;
                    ChatIndexProgressPanel.Visibility = Visibility.Collapsed;
                    if (answer.Length == 0) assistant.Text = status;
                },
                OnTextDelta = delta =>
                {
                    if (!_chatBusy || token.IsCancellationRequested) return;
                    ChatIndexProgressPanel.Visibility = Visibility.Collapsed;
                    answer.Append(delta);
                    assistant.Text = answer.ToString();
                }
            };

            ChatAgentResult result = await agent.RunAsync(request, token);
            ChatIndexProgressPanel.Visibility = Visibility.Collapsed;
            token.ThrowIfCancellationRequested();

            if (result.Chunks.Count == 0 && result.Answer.Length == 0)
            {
                assistant.Text = "I couldn't find any selectable text in this document to chat about. If this is a scanned PDF, try one with a text layer.";
                return;
            }

            assistant.Inspection = BuildChatInspection(
                $"{chatConfig.ProviderDisplayName} · {chatModel}",
                $"{embeddingConfig.ProviderDisplayName} · {embeddingModel}",
                result,
                decisionEnabled,
                decisionModel,
                threshold,
                history.Count,
                chatSettings,
                scopeLabel);

            var seenPages = new HashSet<int>();
            foreach (var passage in result.IncludedPassages)
            {
                if (!seenPages.Add(passage.PageIndex)) continue;
                string label = _chatDocumentIsMarkdown ? "Document" : $"p. {passage.PageIndex + 1}";
                assistant.Sources.Add(new ChatSourceItem(passage.PageIndex, label, BuildPassageTooltip(passage)));
            }
            assistant.NotifySourcesChanged();

            if (result.Answer.Length > 0)
                assistant.Text = result.Answer;
            else if (answer.Length > 0)
                assistant.Text = answer.ToString();
            else
                assistant.Text = "The model returned an empty answer. Try rephrasing your question.";
        }
        catch (OperationCanceledException)
        {
            assistant.Text = answer.Length == 0
                ? "Stopped before answering."
                : answer.ToString().TrimEnd() + "\n\n… stopped";
        }
        catch (Exception ex)
        {
            assistant.IsError = true;
            assistant.Text = ex switch
            {
                HttpRequestException { StatusCode: { } status } =>
                    $"{chatConfig.ProviderDisplayName} returned HTTP {(int)status}. Check the selected models, endpoint, and API key.",
                HttpRequestException =>
                    $"Could not reach {chatConfig.ProviderDisplayName}. Check the endpoint, network connection, and API key.",
                _ => ex.Message
            };
        }
        finally
        {
            assistant.IsStreaming = false;
            _chatBusy = false;
            _chatCts?.Dispose();
            _chatCts = null;
            ChatIndexProgressPanel.Visibility = Visibility.Collapsed;
            StopChatScrollTimer();
            UpdateChatComposerState();
            UpdateChatEmptyState();
            ScrollChatToEnd();
        }
    }

    private static ChatResponseInspection BuildChatInspection(
        string chatModel,
        string embeddingModel,
        ChatAgentResult result,
        bool decisionEnabled,
        string decisionModel,
        double decisionThreshold,
        int historyCount,
        ChatSettings settings,
        string scopeLabel)
    {
        var promptMessages = result.PromptMessages
            .Select(message => new ChatPromptMessageInfo(
                message.Role,
                message.Content,
                message.ToolCalls is { Count: > 0 } ? DescribeToolCalls(message.ToolCalls) : null))
            .ToList();
        int selectedCount = result.Chunks.Count(chunk => chunk.IsUserSelection);
        return new ChatResponseInspection
        {
            ChatModel = chatModel,
            EmbeddingModel = embeddingModel,
            RetrievedCount = result.Chunks.Count - selectedCount,
            RequestedPassages = settings.RetrievedPassages,
            SentCount = result.Chunks.Count(chunk => chunk.IncludedInPrompt && !chunk.IsUserSelection),
            SelectedContextCount = selectedCount,
            ContextUsedChars = result.ContextUsedChars,
            ContextBudgetChars = settings.ContextChars,
            HistoryMessageCount = historyCount,
            DecisionEnabled = decisionEnabled,
            DecisionApplied = result.DecisionApplied,
            DecisionModel = decisionModel,
            DecisionThreshold = decisionThreshold,
            DecisionError = result.DecisionError,
            ScopeLabel = scopeLabel,
            Agentic = true,
            ToolCallCount = result.ToolCallCount,
            ToolQueries = result.ToolQueries,
            FallbackUsed = result.FallbackUsed,
            FallbackReason = result.FallbackReason,
            Chunks = result.Chunks,
            PromptMessages = promptMessages
        };
    }

    private static string DescribeToolCalls(IReadOnlyList<ChatToolCall> calls) =>
        string.Join(", ", calls.Select(call => call.ArgumentsJson.Length <= 120
            ? $"{call.Name}({call.ArgumentsJson})"
            : $"{call.Name}({call.ArgumentsJson[..120]}…)"));

    private static string BuildPassageTooltip(DocumentPassage passage)
    {
        string snippet = string.Join(' ', passage.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (snippet.Length > 180) snippet = snippet[..180] + "…";
        return string.IsNullOrWhiteSpace(passage.Title) ? snippet : $"{passage.Title}\n{snippet}";
    }

    private void StartChatScrollTimer()
    {
        if (!_chatScrollTimer.IsEnabled) _chatScrollTimer.Start();
    }

    private void StopChatScrollTimer() => _chatScrollTimer.Stop();

    private void ScrollChatToEnd()
    {
        int count = ChatMessagesList.Items.Count;
        if (count > 0) ChatMessagesList.ScrollIntoView(ChatMessagesList.Items[count - 1]);
    }

    private void CancelChat()
    {
        try { _chatCts?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    #endregion

    #region Drag & Drop + Keyboard Shortcuts

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
        {
            var doc = files.FirstOrDefault(f => f.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) || IsMarkdownFile(f)) ?? files[0];
            OpenDocument(doc);
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (EmbeddedVideoOverlay.Visibility == Visibility.Visible)
        {
            HandleEmbeddedVideoKeyDown(e);
            return;
        }
        if (InlineVideoLayer.Visibility == Visibility.Visible && InlineVideoPlayer.IsKeyboardFocusWithin)
        {
            HandleInlineVideoKeyDown(e);
            if (e.Handled) return;
        }

        // A focused editable box owns single-key input. Read-only text boxes (the selectable chat
        // transcript) still consume Ctrl+C / Ctrl+A, but Esc and reader shortcuts stay with the window.
        bool focusedInTextBox = Keyboard.FocusedElement is TextBox;
        bool typingInBox = Keyboard.FocusedElement is TextBox { IsReadOnly: false };
        var mods = Keyboard.Modifiers;

        // Like browsers: any keyboard input hands control back to the keyboard/normal UI.
        if (_mdMiddleAutoScrolling) StopMarkdownMiddleAutoScroll();

        if (e.Key == Key.F11)
        {
            ToggleFullscreen();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape)
        {
            // An open dropdown consumes Esc before the drawer/search/chat layers see it.
            var openCombo = (Keyboard.FocusedElement is DependencyObject focused
                             ? FindAncestor<ComboBox>(focused)
                             : null)
                            ?? (SetDefaultZoomCombo is { IsDropDownOpen: true } ? SetDefaultZoomCombo : null)
                            ?? (SetMdThemeCombo is { IsDropDownOpen: true } ? SetMdThemeCombo : null)
                            ?? (QuickMdThemeCombo is { IsDropDownOpen: true } ? QuickMdThemeCombo : null);
            if (openCombo is { IsDropDownOpen: true })
            {
                openCombo.IsDropDownOpen = false;
                e.Handled = true;
                return;
            }

            if (FindOverlay.Visibility == Visibility.Visible)
            {
                CloseFind_Click(this, new RoutedEventArgs());
                e.Handled = true;
            }
            else if (SettingsOverlay.Visibility == Visibility.Visible)
            {
                CloseSettingsPage_Click(this, new RoutedEventArgs());
                e.Handled = true;
            }
            else if (ChatPanel.Visibility == Visibility.Visible && !typingInBox)
            {
                SetChatPanelVisible(false);
                e.Handled = true;
            }
            else if (DarkSettingsPopup.IsOpen)
            {
                DarkSettingsPopup.IsOpen = false;
                e.Handled = true;
            }
            else if (_mdAutoScrolling)
            {
                SetMarkdownAutoScroll(false);
                e.Handled = true;
            }
            else if (PdfCanvas.IsAutoScrolling)
            {
                PdfCanvas.SetAutoScroll(false);
                e.Handled = true;
            }
            else if (InlineVideoLayer.Visibility == Visibility.Visible)
            {
                CloseInlineVideo();
                e.Handled = true;
            }
            else if (_isFullscreen)
            {
                ToggleFullscreen();
                e.Handled = true;
            }
            else if (!focusedInTextBox && !_isMarkdownOpen && PdfCanvas.HasSelection)
            {
                PdfCanvas.ClearSelection();
                e.Handled = true;
            }
            return;
        }

        if ((mods & ModifierKeys.Control) != 0)
        {
            switch (e.Key)
            {
                case Key.O: OpenButton_Click(this, new RoutedEventArgs()); e.Handled = true; return;
                case Key.F:
                    if (HasActiveDocument)
                    {
                        FindOverlay.Visibility = Visibility.Visible;
                        FindTextBox.Focus();
                        FindTextBox.SelectAll();
                    }
                    e.Handled = true;
                    return;
                case Key.OemComma:
                    if ((mods & ModifierKeys.Shift) != 0)
                    {
                        OpenSettingsPage();
                    }
                    else if (HasActiveDocument)
                    {
                        DarkSettingsToggle.IsChecked = !DarkSettingsPopup.IsOpen;
                        DarkSettingsPopup.IsOpen = !DarkSettingsPopup.IsOpen;
                    }
                    e.Handled = true;
                    return;
                case Key.C:
                    if ((mods & ModifierKeys.Shift) != 0)
                    {
                        if (HasActiveDocument) SetChatPanelVisible(ChatPanel.Visibility != Visibility.Visible);
                        e.Handled = true;
                        return;
                    }
                    if (!focusedInTextBox && !_isMarkdownOpen && PdfCanvas.CopySelectionToClipboard())
                    {
                        e.Handled = true;
                    }
                    return;
                case Key.A:
                    if (!focusedInTextBox && !_isMarkdownOpen)
                    {
                        PdfCanvas.SelectAll();
                        e.Handled = true;
                    }
                    return;
                case Key.B:
                    if (HasActiveDocument) ToggleSidebar();
                    e.Handled = true;
                    return;
                case Key.D:
                    DarkReadingToggle.IsChecked = !(DarkReadingToggle.IsChecked == true);
                    DarkReadingToggle_Click(this, new RoutedEventArgs());
                    e.Handled = true;
                    return;
                case Key.R:
                    if (!_isMarkdownOpen) { PdfCanvas.RotateBy((mods & ModifierKeys.Shift) != 0 ? -90 : 90); RefreshThumbnailImages(); }
                    e.Handled = true;
                    return;
                case Key.D0:
                case Key.NumPad0:
                    if (_isMarkdownOpen) SetMarkdownZoom(100.0); else PdfCanvas.SetZoom(1.0, notifyFitInvalidated: true);
                    e.Handled = true;
                    return;
                case Key.D1:
                case Key.NumPad1:
                    FitWidth_Click(this, new RoutedEventArgs());
                    e.Handled = true;
                    return;
                case Key.D2:
                case Key.NumPad2:
                    if (!_isMarkdownOpen) PdfCanvas.FitPage();
                    e.Handled = true;
                    return;
                case Key.OemPlus:
                case Key.Add:
                    if ((mods & ModifierKeys.Shift) != 0 && ChatPanel.Visibility == Visibility.Visible)
                    {
                        AdjustChatFontScale(ChatFontScaleStep);
                        e.Handled = true;
                        return;
                    }
                    ZoomIn_Click(this, new RoutedEventArgs());
                    e.Handled = true;
                    return;
                case Key.OemMinus:
                case Key.Subtract:
                    if ((mods & ModifierKeys.Shift) != 0 && ChatPanel.Visibility == Visibility.Visible)
                    {
                        AdjustChatFontScale(1.0 / ChatFontScaleStep);
                        e.Handled = true;
                        return;
                    }
                    ZoomOut_Click(this, new RoutedEventArgs());
                    e.Handled = true;
                    return;
            }
        }

        if (typingInBox) return;

        // Shift+Arrow/Home/End extends the textglide selection from the focus caret with sticky
        // column movement across lines and pages. Only route when the PDF canvas owns the keyboard
        // or already has a selection so side panels keep their own Shift+arrow behavior.
        if (!_isMarkdownOpen &&
            (mods & ModifierKeys.Shift) != 0 &&
            e.Key is Key.Left or Key.Right or Key.Up or Key.Down or Key.Home or Key.End &&
            (PdfCanvas.IsKeyboardFocused || PdfCanvas.IsKeyboardFocusWithin || ReferenceEquals(Keyboard.FocusedElement, this)))
        {
            if (PdfCanvas.HandleSelectionKey(e)) return;
        }

        double keyStep = _recentFiles.State.Reader?.KeyboardStepPx ?? 96;
        switch (e.Key)
        {
            case Key.A:
                if (IsAutoScrollEnabled)
                {
                    if (_isMarkdownOpen) SetMarkdownAutoScroll(!_mdAutoScrolling);
                    else PdfCanvas.ToggleAutoScroll();
                }
                e.Handled = true;
                break;
            case Key.Space:
                if (!_isMarkdownOpen) PdfCanvas.SetSpacePanActive(true);
                break;
            case Key.G:
                if (!_isMarkdownOpen)
                {
                    PageInputBox.Focus();
                    PageInputBox.SelectAll();
                    e.Handled = true;
                }
                break;
            case Key.PageDown:
                if (_isMarkdownOpen) ScrollMarkdownBy(MarkdownViewer.ActualHeight * 0.85, smooth: true);
                else PdfCanvas.ScrollBy(0, PdfCanvas.ActualHeight * 0.85, smooth: true);
                e.Handled = true;
                break;
            case Key.PageUp:
                if (_isMarkdownOpen) ScrollMarkdownBy(-MarkdownViewer.ActualHeight * 0.85, smooth: true);
                else PdfCanvas.ScrollBy(0, -PdfCanvas.ActualHeight * 0.85, smooth: true);
                e.Handled = true;
                break;
            case Key.Down:
                if (_isMarkdownOpen) ScrollMarkdownBy(keyStep, smooth: true);
                else PdfCanvas.ScrollBy(0, keyStep, smooth: true);
                e.Handled = true;
                break;
            case Key.Up:
                if (_isMarkdownOpen) ScrollMarkdownBy(-keyStep, smooth: true);
                else PdfCanvas.ScrollBy(0, -keyStep, smooth: true);
                e.Handled = true;
                break;
            case Key.Home:
                if (_isMarkdownOpen) { StopMarkdownMiddleAutoScroll(); AttachMarkdownScrollViewer(); _mdScrollViewer?.ScrollToHome(); }
                else NavigatePdfToPage(0, immediate: false);
                e.Handled = true;
                break;
            case Key.End:
                if (_isMarkdownOpen) { StopMarkdownMiddleAutoScroll(); AttachMarkdownScrollViewer(); _mdScrollViewer?.ScrollToEnd(); }
                else NavigatePdfToPage(_engine.PageCount - 1, immediate: false);
                e.Handled = true;
                break;
        }
    }

    private void Window_PreviewKeyUp(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Space)
        {
            PdfCanvas.SetSpacePanActive(false);
        }
    }

    private void Window_Deactivated(object? sender, EventArgs e)
    {
        // Don't keep scrolling (with the pointer hidden) after the user switches to another window.
        StopMarkdownMiddleAutoScroll();
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        CloseEmbeddedVideo(focusCanvas: false);
        CancelEmbeddedVideoScan();
        _filterSaveTimer.Stop();
        _thumbnailRefreshTimer.Stop();
        SaveCurrentFileProgress();
        _recentFiles.Save();
        StopMarkdownMiddleAutoScroll();
        StopMarkdownAutoScroll();
        StopMarkdownSpring();
        _mdFrameClock?.Dispose();
        _mdFrameClock = null;
        PdfCanvas.ShutdownAnimation();
        StopPerformanceOverlayMonitoring();
        CancelSearch();
        CancelChat();
        _chatScrollTimer.Stop();
        _cache.Dispose();
        _engine.Dispose();
    }

    #endregion

    #region Performance Overlay

    private void SyncPerformanceOverlayControls()
    {
        bool enabled = _recentFiles.State.ShowPerformanceOverlay;
        SetPerfOverlayCheck.IsChecked = enabled;
    }

    private void PerfOverlayCheck_Click(object sender, RoutedEventArgs e)
    {
        bool enabled = sender is CheckBox check && check.IsChecked == true;
        _recentFiles.State.ShowPerformanceOverlay = enabled;
        _recentFiles.Save();
        SyncPerformanceOverlayControls();
        ApplyPerformanceOverlay(enabled);
        UpdateSectionResetStates();
    }

    private void ApplyPerformanceOverlay(bool enabled)
    {
        _perfOverlayEnabled = enabled;
        PerformanceOverlay.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        UpdatePerformanceOverlayActivity();
        if (enabled) UpdatePerformanceOverlay();
    }

    private void UpdatePerformanceOverlayActivity()
    {
        if (!IsLoaded) return;

        bool active = _perfOverlayEnabled && WindowState != WindowState.Minimized;
        if (active == _perfOverlayActive) return;
        _perfOverlayActive = active;

        if (active)
        {
            if (_perfOverlayTimer is null)
            {
                _perfOverlayTimer = new DispatcherTimer(DispatcherPriority.Normal)
                {
                    Interval = TimeSpan.FromMilliseconds(100)
                };
                _perfOverlayTimer.Tick += (_, _) => UpdatePerformanceOverlay();
            }
            _frameMonitor.Start();
            _perfOverlayTimer.Start();
            UpdatePerformanceOverlay();
        }
        else
        {
            _perfOverlayTimer?.Stop();
            _frameMonitor.Stop();
        }
    }

    private void UpdatePerformanceOverlay()
    {
        if (!_perfOverlayEnabled) return;

        bool vsyncEnabled = _recentFiles.State.Reader?.VSyncEnabled != false;
        if (_perfVsyncShown != vsyncEnabled)
        {
            _perfVsyncShown = vsyncEnabled;
            PerfVSyncLabel.Text = vsyncEnabled ? "VSYNC ON" : "VSYNC OFF";
            PerfVSyncLabel.Foreground = (Brush)FindResource(vsyncEnabled ? "TextMutedBrush" : "AccentBrush");
        }

        // With VSync off, CompositionTarget.Rendering's RenderingTime stays quantized to the
        // display refresh even though WPF redraws far more often, so the PDF HUD reports the
        // actual canvas paint cadence from OnRender timestamps instead.
        bool usePaintStats = !vsyncEnabled && !_isMarkdownOpen && _engine.IsOpen;
        var frame = usePaintStats ? PdfCanvas.PaintFrameStats : _frameMonitor.GetStats();
        bool hasFrames = frame.SampleCount > 0;
        PerfFpsValue.Text = hasFrames ? $"{frame.Fps:0}" : "—";
        PerfFrameAvgText.Text = hasFrames ? $"{frame.AverageFrameMs:0.0} ms avg" : "— ms avg";
        PerfFrameMaxText.Text = hasFrames ? $"max {frame.MaxFrameMs:0.0} ms" : "max — ms";

        if (_perfGraphSamples.Length < FrameMetricsMonitor.SampleCapacity)
            _perfGraphSamples = new double[FrameMetricsMonitor.SampleCapacity];
        int sampleCount = usePaintStats
            ? PdfCanvas.CopyRecentPaintSamples(_perfGraphSamples)
            : _frameMonitor.CopyRecentSamples(_perfGraphSamples);
        PerfFrameGraph.SetSamples(_perfGraphSamples, sampleCount);

        if (_isMarkdownOpen)
        {
            UpdateMarkdownPerformanceOverlay();
            return;
        }

        if (_engine.IsOpen)
        {
            _perfLastMdTick = 0;
            PerfModeLabel.Text = "PDF";
            PerfPdfRows.Visibility = Visibility.Visible;
            PerfMdRows.Visibility = Visibility.Collapsed;
            PerfNoDocText.Visibility = Visibility.Collapsed;

            var cache = _cache.GetStats();
            var raster = _cache.GetRasterStats();

            PerfRenderValue.Text = PdfCanvas.RenderCount > 0
                ? $"{PdfCanvas.AverageRenderMs:0.00} ms avg · {FormatPageCount(PdfCanvas.LastRenderedPages)}"
                : "—";

            PerfRasterValue.Text = raster.CompletedRenders > 0
                ? $"avg {raster.AverageRenderMs:0.0} · last {raster.LastRenderMs:0.0} ms"
                : "idle";

            PerfCacheValue.Text =
                $"{cache.CachedPages} pages · {FormatMegabytes(cache.UsedBytes)} / {FormatMegabytes(cache.PageBudgetBytes)}";

            PerfQueueValue.Text =
                $"{cache.PendingJobs} pending · {(cache.RenderingJobs > 0 ? "busy" : "idle")} · {raster.CompletedRenders} done";

            string scrollState;
            if (PdfCanvas.IsAutoScrolling) scrollState = "auto";
            else if (PdfCanvas.IsPanning) scrollState = "pan";
            else if (PdfCanvas.IsAnimatingScroll) scrollState = "glide";
            else scrollState = "idle";

            double velocity = Math.Abs(PdfCanvas.ScrollVelocityY);
            PerfScrollValue.Text = scrollState is "glide" or "auto"
                ? $"{scrollState} · {velocity:0} px/s"
                : scrollState;

            var (firstVisible, lastVisible) = PdfCanvas.VisiblePages;
            PerfPagesValue.Text = firstVisible == lastVisible
                ? $"{firstVisible + 1} of {_engine.PageCount}"
                : $"{firstVisible + 1}–{lastVisible + 1} of {_engine.PageCount}";

            PerfScaleValue.Text = $"{PdfCanvas.Zoom * 100:0}% zoom · {PdfCanvas.RenderScaleBucket}% render";
            return;
        }

        _perfLastMdTick = 0;
        PerfModeLabel.Text = "—";
        PerfPdfRows.Visibility = Visibility.Collapsed;
        PerfMdRows.Visibility = Visibility.Collapsed;
        PerfNoDocText.Visibility = Visibility.Visible;
    }

    private void UpdateMarkdownPerformanceOverlay()
    {
        PerfModeLabel.Text = "MD";
        PerfPdfRows.Visibility = Visibility.Collapsed;
        PerfMdRows.Visibility = Visibility.Visible;
        PerfNoDocText.Visibility = Visibility.Collapsed;

        if (_mdScrollViewer is null) AttachMarkdownScrollViewer();

        long now = Stopwatch.GetTimestamp();
        double offset = _mdScrollViewer?.VerticalOffset ?? 0;
        double velocity = 0;
        if (_perfLastMdTick != 0)
        {
            double dt = Stopwatch.GetElapsedTime(_perfLastMdTick, now).TotalSeconds;
            if (dt > 0.001) velocity = Math.Abs(offset - _perfLastMdOffset) / dt;
        }
        _perfLastMdTick = now;
        _perfLastMdOffset = offset;

        string scrollState = _mdAutoScrolling || _mdMiddleAutoScrolling ? "auto" : _mdSpringActive ? "glide" : "idle";
        PerfMdScrollValue.Text = scrollState is "glide" or "auto"
            ? $"{scrollState} · {velocity:0} px/s"
            : scrollState;

        if (_mdScrollViewer is not null)
        {
            PerfMdOffsetValue.Text = $"{offset:0} / {_mdScrollViewer.ScrollableHeight:0} px";
            PerfMdViewValue.Text =
                $"{_mdScrollViewer.ViewportWidth:0}×{_mdScrollViewer.ViewportHeight:0} · zoom {(int)Math.Round(MarkdownViewer.Zoom)}%";
        }
        else
        {
            PerfMdOffsetValue.Text = "—";
            PerfMdViewValue.Text = $"zoom {(int)Math.Round(MarkdownViewer.Zoom)}%";
        }
    }

    private static string FormatPageCount(int pages) => pages == 1 ? "1 page" : $"{pages} pages";

    private static string FormatMegabytes(long bytes)
    {
        double mb = bytes / (1024.0 * 1024.0);
        return mb >= 100.0 ? $"{mb:0} MB" : $"{mb:0.0} MB";
    }

    private void StopPerformanceOverlayMonitoring()
    {
        _perfOverlayTimer?.Stop();
        _frameMonitor.Stop();
        _perfOverlayActive = false;
    }

    #endregion

    private sealed record EmptyRecentDisplay(string FilePath, string DisplayName, string PageLabel);
}
