using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using SnappyPdfViewer.Models;

namespace SnappyPdfViewer.Controls;

/// <summary>
/// Minimal flat video player built around WPF's MediaElement (Windows Media Foundation).
/// The video is presented as a single aspect-fitted card with auto-hiding, chrome-free
/// transport controls so it never looks like a raw system media surface.
/// </summary>
public partial class VideoPlayerControl : UserControl
{
    private static readonly double[] SpeedOptions = { 0.5, 0.75, 1.0, 1.25, 1.5, 1.75, 2.0 };
    private static readonly Brush NormalSurfaceBrush = new SolidColorBrush(Color.FromRgb(0x0B, 0x0C, 0x0E));

    private readonly DispatcherTimer _progressTimer;
    private readonly DispatcherTimer _hideControlsTimer;
    private readonly DispatcherTimer _singleClickTimer;
    private readonly List<(Button Button, TextBlock Check)> _speedMenuItems = new();

    private string? _filePath;
    private bool _mediaLoaded;
    private bool _isOpening;
    private bool _hasError;
    private bool _hasEnded;
    private bool _isPlaying;
    private bool _isBuffering;
    private bool _isScrubbing;
    private bool _resumeAfterScrub;
    private bool _muted;
    private float _volume = 0.8f;
    private double _speed = 1.0;
    private TimeSpan _duration;
    private double _pendingResumeRatio;
    private int _naturalWidth;
    private int _naturalHeight;
    private bool _isFullscreen;
    private bool _isInline;
    private bool _suppressSeek;
    private bool _suppressVolume;
    private bool _controlsVisible = true;
    private bool _pointerOverControls;
    private bool _spinnerRunning;

    // Reader page filters (Dark Reading Mode / Soft Paper) applied to the video frames.
    private ReadingFilterEffect? _readingEffect;
    private bool _darkReadingMode;
    private DarkFilterSettings _darkFilter = new();
    private SoftPaperSettings _softPaper = new();

    public event EventHandler? FullscreenRequested;
    public event EventHandler? ExpandRequested;
    public event EventHandler? CloseRequested;

    public bool IsFullscreen => _isFullscreen;

    public bool IsInline => _isInline;

    public bool IsPlaying => _isPlaying;

    public bool IsMediaLoaded => _mediaLoaded;

    public string? CurrentFilePath => _filePath;

    /// <summary>Playback progress from 0 to 1, or 0 when nothing playable is loaded.</summary>
    public double PositionRatio
    {
        get
        {
            if (!_mediaLoaded || _hasError || _hasEnded || _duration.TotalSeconds <= 0.5) return 0;
            double seconds = Math.Clamp(Media.Position.TotalSeconds, 0, _duration.TotalSeconds);
            return Math.Clamp(seconds / _duration.TotalSeconds, 0, 1);
        }
    }

    public VideoPlayerControl()
    {
        InitializeComponent();

        _progressTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(120)
        };
        _progressTimer.Tick += (_, _) => OnProgressTick();

        _hideControlsTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(2400)
        };
        _hideControlsTimer.Tick += (_, _) => OnHideControlsTimerTick();

        _singleClickTimer = new DispatcherTimer(DispatcherPriority.Input)
        {
            Interval = TimeSpan.FromMilliseconds(210)
        };
        _singleClickTimer.Tick += (_, _) =>
        {
            _singleClickTimer.Stop();
            TogglePlayPause();
        };

        BuildSpeedMenu();

        LayoutRoot.PreviewMouseDown += (_, _) => Focus();

        ControlsOverlay.MouseEnter += (_, _) =>
        {
            _pointerOverControls = true;
            RestartHideControlsTimer();
        };
        ControlsOverlay.MouseLeave += (_, _) =>
        {
            _pointerOverControls = false;
            if (_isPlaying) RestartHideControlsTimer();
        };
        SpeedMenuPopup.Closed += (_, _) =>
        {
            if (_isPlaying && !_hasError) RestartHideControlsTimer();
        };
        PlayerSurface.SizeChanged += (_, _) => UpdateMediaClip();
        Media.SizeChanged += (_, _) => UpdateReadingEffectScale();

        _suppressVolume = true;
        VolumeSlider.Value = _volume;
        _suppressVolume = false;
        UpdateVolumeIcon();
        UpdatePlaybackVisuals();
        SetControlsVisible(true, animate: false);
    }

    #region Public playback API

    public void Open(string filePath, double startRatio = 0, bool autoPlay = true)
    {
        string fullPath = Path.GetFullPath(filePath);
        _filePath = fullPath;
        _pendingResumeRatio = Math.Clamp(startRatio, 0.0, 1.0);
        _mediaLoaded = false;
        _isOpening = true;
        _hasError = false;
        _hasEnded = false;
        _isPlaying = autoPlay;
        _isBuffering = false;
        _isScrubbing = false;
        _duration = TimeSpan.Zero;
        _naturalWidth = 0;
        _naturalHeight = 0;

        SpeedMenuPopup.IsOpen = false;
        _singleClickTimer.Stop();
        ErrorPanel.Visibility = Visibility.Collapsed;
        ErrorDetailText.ClearValue(ToolTipProperty);
        BigPlayButton.Visibility = Visibility.Collapsed;
        ControlsOverlay.Visibility = Visibility.Collapsed;
        _suppressSeek = true;
        SeekSlider.Maximum = 0;
        SeekSlider.Value = 0;
        _suppressSeek = false;
        UpdateTimeUi(TimeSpan.Zero, TimeSpan.Zero);
        UpdateSurfaceLayout();
        UpdateLoadingVisual();
        UpdatePlaybackVisuals();
        SetControlsVisible(true, animate: false);

        try
        {
            Media.Stop();
            Media.Source = new Uri(fullPath, UriKind.Absolute);
            Media.Volume = _volume;
            Media.IsMuted = _muted;
            Media.SpeedRatio = _speed;
            Media.Play();
        }
        catch (Exception ex)
        {
            ShowError(ex);
        }
    }

    public void Close()
    {
        _progressTimer.Stop();
        _hideControlsTimer.Stop();
        _singleClickTimer.Stop();
        StopSpinner();
        SpeedMenuPopup.IsOpen = false;

        _isOpening = false;
        _mediaLoaded = false;
        _hasError = false;
        _hasEnded = false;
        _isPlaying = false;
        _isBuffering = false;
        _isScrubbing = false;
        _pointerOverControls = false;
        _duration = TimeSpan.Zero;
        _filePath = null;

        try
        {
            Media.Stop();
            Media.Source = null;
            Media.Close();
        }
        catch
        {
            // Ignore teardown races from Media Foundation.
        }

        LoadingPanel.Visibility = Visibility.Collapsed;
        ErrorPanel.Visibility = Visibility.Collapsed;
        BigPlayButton.Visibility = Visibility.Collapsed;
        ControlsOverlay.Visibility = Visibility.Collapsed;
        SetControlsVisible(true, animate: false);
        UpdatePlaybackVisuals();
    }

    public void Pause()
    {
        if (!_mediaLoaded || _hasError || _isOpening || !_isPlaying) return;
        Media.Pause();
        _isPlaying = false;
        _hideControlsTimer.Stop();
        SetControlsVisible(true, animate: true);
        UpdatePlaybackVisuals();
    }

    public void TogglePlayPause()
    {
        if (!_mediaLoaded || _hasError || _isOpening) return;

        if (_isPlaying)
        {
            Media.Pause();
            _isPlaying = false;
            _hideControlsTimer.Stop();
            SetControlsVisible(true, animate: true);
        }
        else
        {
            if (_hasEnded || (_duration > TimeSpan.Zero && Media.Position >= _duration - TimeSpan.FromMilliseconds(150)))
            {
                try { Media.Position = TimeSpan.Zero; } catch { }
                _hasEnded = false;
                UpdateTimeUi(TimeSpan.Zero, _duration);
                UpdateSeekBar(TimeSpan.Zero);
            }
            Media.Play();
            _isPlaying = true;
            SetControlsVisible(true, animate: true);
            RestartHideControlsTimer();
        }
        UpdatePlaybackVisuals();
    }

    public void ToggleMute()
    {
        if (_muted)
        {
            _muted = false;
        }
        else if (_volume <= 0.001f)
        {
            _muted = false;
            _volume = 0.8f;
            _suppressVolume = true;
            VolumeSlider.Value = _volume;
            _suppressVolume = false;
            if (Media is not null) Media.Volume = _volume;
        }
        else
        {
            _muted = true;
        }
        if (Media is not null) Media.IsMuted = _muted;
        UpdateVolumeIcon();
    }

    public void AdjustVolume(double delta)
    {
        float next = (float)Math.Clamp(_volume + delta, 0.0, 1.0);
        _volume = next;
        _suppressVolume = true;
        VolumeSlider.Value = _volume;
        _suppressVolume = false;
        if (_muted && _volume > 0.001f)
        {
            _muted = false;
            if (Media is not null) Media.IsMuted = false;
        }
        if (Media is not null) Media.Volume = _volume;
        UpdateVolumeIcon();
    }

    public void SeekBy(TimeSpan offset)
    {
        if (!_mediaLoaded || _hasError || _duration <= TimeSpan.Zero) return;
        TimeSpan target = ClampPosition(Media.Position + offset);
        SeekTo(target);
        ShowControlsAfterKeyboardSeek();
    }

    public void SeekToStart()
    {
        if (!_mediaLoaded || _hasError) return;
        SeekTo(TimeSpan.Zero);
        ShowControlsAfterKeyboardSeek();
    }

    public void SeekToEnd()
    {
        if (!_mediaLoaded || _hasError || _duration <= TimeSpan.Zero) return;
        SeekTo(TimeSpan.FromSeconds(Math.Max(0, _duration.TotalSeconds - 0.05)));
        ShowControlsAfterKeyboardSeek();
    }

    public bool DismissSpeedMenu()
    {
        if (!SpeedMenuPopup.IsOpen) return false;
        SpeedMenuPopup.IsOpen = false;
        SpeedButton.IsChecked = false;
        return true;
    }

    public void SetFullscreen(bool fullscreen)
    {
        if (_isFullscreen == fullscreen) return;
        _isFullscreen = fullscreen;
        PlayerSurface.CornerRadius = fullscreen ? new CornerRadius(0) : new CornerRadius(_isInline ? 8 : 10);
        PlayerSurface.BorderThickness = fullscreen ? new Thickness(0) : new Thickness(1);
        PlayerSurface.Background = fullscreen ? Brushes.Black : NormalSurfaceBrush;
        EnterFullscreenIcon.Visibility = fullscreen ? Visibility.Collapsed : Visibility.Visible;
        ExitFullscreenIcon.Visibility = fullscreen ? Visibility.Visible : Visibility.Collapsed;
        FullscreenButton.ToolTip = fullscreen ? "Exit fullscreen (F)" : "Fullscreen (F)";
        UpdateSurfaceLayout();
        UpdateMediaClip();
        if (fullscreen && _mediaLoaded && !_hasError)
        {
            SetControlsVisible(true, animate: true);
            RestartHideControlsTimer();
        }
    }

    /// <summary>
    /// Switches between the inline page-embedded presentation (fills its host rect, compact
    /// controls, expand/close buttons) and the expanded modal presentation.
    /// </summary>
    public void SetInlineMode(bool inline)
    {
        if (_isInline == inline) return;
        _isInline = inline;
        ExpandButton.Visibility = inline ? Visibility.Visible : Visibility.Collapsed;
        CloseButton.Visibility = inline ? Visibility.Visible : Visibility.Collapsed;
        PlayerSurface.CornerRadius = _isFullscreen ? new CornerRadius(0) : new CornerRadius(inline ? 8 : 10);
        PlayerSurface.BorderThickness = _isFullscreen ? new Thickness(0) : new Thickness(1);
        BigPlayButton.Width = inline ? 48 : 68;
        BigPlayButton.Height = inline ? 48 : 68;
        BigPlayIcon.Width = inline ? 14 : 19;
        BigPlayIcon.Height = inline ? 16 : 22;
        ErrorIconBorder.Visibility = inline ? Visibility.Collapsed : Visibility.Visible;
        ErrorTitleText.FontSize = inline ? 12 : 15;
        ErrorTitleText.Margin = inline ? new Thickness(0) : new Thickness(0, 12, 0, 0);
        ErrorDetailText.FontSize = inline ? 10.5 : 12;
        ErrorDetailText.LineHeight = inline ? 14 : 17;
        ErrorDetailText.Margin = inline ? new Thickness(0, 3, 0, 0) : new Thickness(0, 6, 0, 0);
        ErrorDetailText.MaxHeight = inline ? 30 : double.PositiveInfinity;
        ErrorDetailText.TextTrimming = inline ? TextTrimming.CharacterEllipsis : TextTrimming.None;
        ErrorPanel.Margin = inline ? new Thickness(6) : new Thickness(24);
        ErrorPanel.Padding = inline ? new Thickness(10, 8, 10, 8) : new Thickness(24, 20, 24, 20);
        ErrorButtonsPanel.Margin = inline ? new Thickness(0, 8, 0, 0) : new Thickness(0, 16, 0, 0);
        OpenExternallyButton.Padding = inline ? new Thickness(8, 4, 8, 4) : new Thickness(12, 6, 12, 6);
        RetryButton.Padding = inline ? new Thickness(8, 4, 8, 4) : new Thickness(12, 6, 12, 6);
        OpenExternallyButton.FontSize = inline ? 11 : 12;
        RetryButton.FontSize = inline ? 11 : 12;
        UpdateSurfaceLayout();
        UpdateMediaClip();
    }

    #endregion

    #region Reader filters

    /// <summary>
    /// Applies the reader's current page filter (Dark Reading Mode or Soft Paper) to the
    /// video frames so embedded video does not escape the surrounding page treatment.
    /// </summary>
    public void SetReadingAppearance(bool darkReadingMode, DarkFilterSettings darkFilter, SoftPaperSettings softPaper)
    {
        _darkReadingMode = darkReadingMode;
        _darkFilter = darkFilter.Clone();
        _softPaper = softPaper.Clone();
        _softPaper.Normalize();
        ApplyReadingFilter();
    }

    private void ApplyReadingFilter()
    {
        bool useDark = _darkReadingMode;
        bool useSoft = !useDark && _softPaper.Enabled && _softPaper.Strength > 0.0001;

        if (!useDark && !useSoft)
        {
            Media.Effect = null;
            return;
        }

        if (_readingEffect is null)
            _readingEffect = new ReadingFilterEffect();

        if (useDark)
        {
            _readingEffect.FilterMode = 1;
            _readingEffect.DarkBackground = _darkFilter.BackgroundLevel;
            _readingEffect.DarkText = _darkFilter.TextLevel;
            _readingEffect.DarkContrast = _darkFilter.Contrast;
            _readingEffect.DarkWarmth = _darkFilter.Warmth;
            _readingEffect.DarkGrayscale = _darkFilter.Grayscale ? 1.0 : 0.0;
        }
        else
        {
            _readingEffect.FilterMode = 2;
            _readingEffect.SoftStrength = _softPaper.Strength;
            _readingEffect.SoftWarmth = _softPaper.Warmth;
            _readingEffect.SoftPaperLevel = _softPaper.PaperLevelPercent;
            _readingEffect.SoftGrain = _softPaper.Grain;
        }

        UpdateReadingEffectScale();
        if (!ReferenceEquals(Media.Effect, _readingEffect))
            Media.Effect = _readingEffect;
    }

    private void UpdateReadingEffectScale()
    {
        if (_readingEffect is null) return;
        var dpi = VisualTreeHelper.GetDpi(this);
        _readingEffect.SetGrainScale(Math.Max(1.0, dpi.DpiScaleX));
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        UpdateReadingEffectScale();
    }

    #endregion

    #region Layout & chrome

    private void LayoutRoot_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateSurfaceLayout();

    private void UpdateSurfaceLayout()
    {
        double availableWidth = ActualWidth;
        double availableHeight = ActualHeight;
        if (double.IsNaN(availableWidth) || double.IsNaN(availableHeight) ||
            availableWidth < 1 || availableHeight < 1)
            return;

        if (_isFullscreen)
        {
            PlayerSurface.Width = availableWidth;
            PlayerSurface.Height = availableHeight;
            MediaHost.Clip = null;
            UpdateInlineChrome(availableWidth, availableHeight);
            return;
        }

        if (_isInline)
        {
            // Inline playback fills the annotation rectangle on the PDF page exactly.
            PlayerSurface.Width = Math.Max(1, availableWidth);
            PlayerSurface.Height = Math.Max(1, availableHeight);
            UpdateInlineChrome(availableWidth, availableHeight);
            UpdateMediaClip();
            return;
        }

        const double margin = 22;
        double maxWidth = Math.Max(120, availableWidth - margin * 2);
        double maxHeight = Math.Max(90, availableHeight - margin * 2);

        double aspect = _naturalWidth > 0 && _naturalHeight > 0
            ? (double)_naturalWidth / _naturalHeight
            : 16.0 / 9.0;
        if (double.IsNaN(aspect) || aspect <= 0) aspect = 16.0 / 9.0;

        double width = maxWidth;
        double height = width / aspect;
        if (height > maxHeight)
        {
            height = maxHeight;
            width = height * aspect;
        }

        PlayerSurface.Width = Math.Max(1, width);
        PlayerSurface.Height = Math.Max(1, height);
        UpdateInlineChrome(availableWidth, availableHeight);
        UpdateMediaClip();
    }

    private void UpdateInlineChrome(double width, double height)
    {
        if (!_isInline)
        {
            SkipBackButton.Visibility = Visibility.Visible;
            SkipForwardButton.Visibility = Visibility.Visible;
            TimeText.Visibility = Visibility.Visible;
            SpeedButton.Visibility = Visibility.Visible;
            MuteButton.Visibility = Visibility.Visible;
            VolumeSlider.Visibility = Visibility.Visible;
            ExpandButton.Margin = new Thickness(6, 0, 0, 0);
            FullscreenButton.Margin = new Thickness(6, 0, 0, 0);
            CloseButton.Margin = new Thickness(2, 0, 0, 0);
            ControlsOverlay.Padding = new Thickness(12, 28, 12, 7);
            return;
        }

        bool compact = height < 132;
        bool veryNarrow = width < 220;
        ControlsOverlay.Padding = veryNarrow
            ? new Thickness(3, 12, 3, 3)
            : compact ? new Thickness(7, 14, 7, 4) : new Thickness(9, 20, 9, 5);
        ExpandButton.Margin = veryNarrow ? new Thickness(2, 0, 0, 0) : new Thickness(6, 0, 0, 0);
        FullscreenButton.Margin = veryNarrow ? new Thickness(2, 0, 0, 0) : new Thickness(6, 0, 0, 0);
        CloseButton.Margin = veryNarrow ? new Thickness(0) : new Thickness(2, 0, 0, 0);
        SkipBackButton.Visibility = width >= 500 && height >= 96 ? Visibility.Visible : Visibility.Collapsed;
        SkipForwardButton.Visibility = width >= 500 && height >= 96 ? Visibility.Visible : Visibility.Collapsed;
        TimeText.Visibility = width >= 390 ? Visibility.Visible : Visibility.Collapsed;
        SpeedButton.Visibility = width >= 300 ? Visibility.Visible : Visibility.Collapsed;
        MuteButton.Visibility = width >= 240 ? Visibility.Visible : Visibility.Collapsed;
        VolumeSlider.Visibility = width >= 470 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateMediaClip()
    {
        if (_isFullscreen || MediaHost.ActualWidth < 1 || MediaHost.ActualHeight < 1)
        {
            MediaHost.Clip = null;
            return;
        }
        double radius = _isInline ? 7 : 9;
        MediaHost.Clip = new RectangleGeometry(
            new Rect(0, 0, MediaHost.ActualWidth, MediaHost.ActualHeight), radius, radius);
    }

    private void SetControlsVisible(bool visible, bool animate)
    {
        if (_controlsVisible == visible && animate) return;
        _controlsVisible = visible;
        ControlsOverlay.IsHitTestVisible = visible;
        MediaHost.Cursor = visible ? Cursors.Arrow : Cursors.None;

        double target = visible ? 1.0 : 0.0;
        if (animate)
        {
            ControlsOverlay.BeginAnimation(OpacityProperty,
                new DoubleAnimation(target, TimeSpan.FromMilliseconds(140)));
        }
        else
        {
            ControlsOverlay.BeginAnimation(OpacityProperty, null);
            ControlsOverlay.Opacity = target;
        }
    }

    private void RestartHideControlsTimer()
    {
        _hideControlsTimer.Stop();
        if (!_isPlaying || !_mediaLoaded || _isScrubbing || _hasError || SpeedMenuPopup.IsOpen)
            return;
        _hideControlsTimer.Start();
    }

    private void OnHideControlsTimerTick()
    {
        _hideControlsTimer.Stop();
        if (!_isPlaying || _isScrubbing || _hasError || SpeedMenuPopup.IsOpen || _pointerOverControls)
        {
            if (_isPlaying && !_hasError) _hideControlsTimer.Start();
            return;
        }
        SetControlsVisible(false, animate: true);
    }

    private void ShowControlsAfterKeyboardSeek()
    {
        if (!_mediaLoaded) return;
        SetControlsVisible(true, animate: true);
        UpdatePlaybackVisuals();
        RestartHideControlsTimer();
    }

    #endregion

    #region Media events

    private void Media_MediaOpened(object sender, RoutedEventArgs e)
    {
        _isOpening = false;
        _isBuffering = false;
        _mediaLoaded = true;
        _hasError = false;
        _hasEnded = false;

        _duration = Media.NaturalDuration.HasTimeSpan ? Media.NaturalDuration.TimeSpan : TimeSpan.Zero;
        _naturalWidth = Media.NaturalVideoWidth;
        _naturalHeight = Media.NaturalVideoHeight;
        UpdateSurfaceLayout();

        _suppressSeek = true;
        SeekSlider.Maximum = Math.Max(0.001, _duration.TotalSeconds);
        SeekSlider.Value = 0;
        _suppressSeek = false;

        TimeSpan start = TimeSpan.Zero;
        if (_pendingResumeRatio > 0.02 && _pendingResumeRatio < 0.97 && _duration.TotalSeconds > 1.5)
            start = TimeSpan.FromSeconds(_duration.TotalSeconds * _pendingResumeRatio);
        _pendingResumeRatio = 0;

        Media.Volume = _volume;
        Media.IsMuted = _muted;
        Media.SpeedRatio = _speed;
        if (start > TimeSpan.Zero)
        {
            try { Media.Position = start; } catch { }
        }

        UpdateTimeUi(start, _duration);
        UpdateSeekBar(start);
        UpdateLoadingVisual();
        ErrorPanel.Visibility = Visibility.Collapsed;
        ControlsOverlay.Visibility = Visibility.Visible;
        BigPlayButton.Visibility = Visibility.Collapsed;
        UpdatePlaybackVisuals();
        _progressTimer.Start();

        if (_isPlaying)
        {
            Media.Play();
            SetControlsVisible(true, animate: false);
            RestartHideControlsTimer();
        }
        else
        {
            Media.Pause();
            SetControlsVisible(true, animate: false);
        }
    }

    private void Media_MediaEnded(object sender, RoutedEventArgs e)
    {
        _isPlaying = false;
        _hasEnded = true;
        _isScrubbing = false;
        _resumeAfterScrub = false;
        _hideControlsTimer.Stop();
        UpdateTimeUi(_duration, _duration);
        UpdateSeekBar(_duration);
        UpdatePlaybackVisuals();
        SetControlsVisible(true, animate: false);
        MediaHost.Cursor = Cursors.Arrow;
    }

    private void Media_MediaFailed(object sender, ExceptionRoutedEventArgs e)
    {
        ShowError(e.ErrorException);
    }

    private void Media_BufferingStarted(object sender, RoutedEventArgs e)
    {
        if (!_mediaLoaded || _hasError) return;
        _isBuffering = true;
        UpdateLoadingVisual();
    }

    private void Media_BufferingEnded(object sender, RoutedEventArgs e)
    {
        _isBuffering = false;
        UpdateLoadingVisual();
    }

    private void ShowError(Exception? exception)
    {
        _isOpening = false;
        _mediaLoaded = false;
        _hasError = true;
        _hasEnded = false;
        _isPlaying = false;
        _isBuffering = false;
        _isScrubbing = false;
        _resumeAfterScrub = false;
        _progressTimer.Stop();
        _hideControlsTimer.Stop();
        _singleClickTimer.Stop();
        SpeedMenuPopup.IsOpen = false;
        UpdateLoadingVisual();
        ControlsOverlay.Visibility = Visibility.Collapsed;
        LoadingPanel.Visibility = Visibility.Collapsed;
        BigPlayButton.Visibility = Visibility.Collapsed;
        ErrorPanel.Visibility = Visibility.Visible;
        SetControlsVisible(true, animate: false);
        MediaHost.Cursor = Cursors.Arrow;
        UpdatePlaybackVisuals();

        string ext = _filePath is not null ? Path.GetExtension(_filePath).ToLowerInvariant() : string.Empty;
        if (ext is ".webm" or ".mkv" or ".ogv" or ".flv")
        {
            ErrorDetailText.Text =
                "Windows couldn't decode this file. This format often needs extra media extensions — " +
                "open it in your default player or install the matching codec.";
        }
        else
        {
            ErrorDetailText.Text =
                "Windows couldn't decode this file. Its format or codec may not be supported on this PC.";
        }
        if (exception is not null) ErrorDetailText.ToolTip = exception.Message;
    }

    private void UpdateLoadingVisual()
    {
        bool show = (_isOpening || _isBuffering) && !_hasError;
        LoadingPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show)
        {
            StopSpinner();
            return;
        }
        LoadingText.Text = _isOpening ? "Loading video…" : "Buffering…";
        StartSpinner();
    }

    private void StartSpinner()
    {
        if (_spinnerRunning) return;
        _spinnerRunning = true;
        var animation = new DoubleAnimation(0, 360, TimeSpan.FromSeconds(0.9))
        {
            RepeatBehavior = RepeatBehavior.Forever
        };
        SpinnerRotate.BeginAnimation(RotateTransform.AngleProperty, animation);
    }

    private void StopSpinner()
    {
        if (!_spinnerRunning && SpinnerRotate.Angle == 0) return;
        _spinnerRunning = false;
        SpinnerRotate.BeginAnimation(RotateTransform.AngleProperty, null);
        SpinnerRotate.Angle = 0;
    }

    #endregion

    #region Playback UI updates

    private void OnProgressTick()
    {
        if (!_mediaLoaded || _hasError || _isScrubbing) return;
        TimeSpan position = ClampPosition(Media.Position);
        UpdateTimeUi(position, _duration);
        UpdateSeekBar(position);
    }

    private void UpdatePlaybackVisuals()
    {
        bool playable = _mediaLoaded && !_hasError;
        PlayIcon.Visibility = _isPlaying ? Visibility.Collapsed : Visibility.Visible;
        PauseIcon.Visibility = _isPlaying ? Visibility.Visible : Visibility.Collapsed;
        BigPlayButton.Visibility = playable && !_isPlaying && !_isScrubbing
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void UpdateTimeUi(TimeSpan position, TimeSpan duration)
    {
        CurrentTimeRun.Text = FormatTime(position);
        DurationTimeRun.Text = FormatTime(duration);
    }

    private void UpdateSeekBar(TimeSpan position)
    {
        if (_duration.TotalSeconds <= 0) return;
        _suppressSeek = true;
        SeekSlider.Value = Math.Clamp(position.TotalSeconds, 0, _duration.TotalSeconds);
        _suppressSeek = false;
    }

    private static string FormatTime(TimeSpan time)
    {
        int totalSeconds = (int)Math.Floor(Math.Max(0, time.TotalSeconds));
        int hours = totalSeconds / 3600;
        int minutes = (totalSeconds % 3600) / 60;
        int seconds = totalSeconds % 60;
        return hours > 0
            ? $"{hours}:{minutes:00}:{seconds:00}"
            : $"{minutes}:{seconds:00}";
    }

    private static string FormatSpeed(double speed) =>
        speed.ToString("0.##", CultureInfo.InvariantCulture) + "×";

    private TimeSpan ClampPosition(TimeSpan position)
    {
        if (_duration <= TimeSpan.Zero) return TimeSpan.Zero;
        return TimeSpan.FromSeconds(Math.Clamp(position.TotalSeconds, 0, _duration.TotalSeconds));
    }

    private void SeekTo(TimeSpan position)
    {
        if (!_mediaLoaded || _hasError) return;
        TimeSpan target = ClampPosition(position);
        try { Media.Position = target; } catch { }
        _hasEnded = _duration > TimeSpan.Zero && target >= _duration - TimeSpan.FromMilliseconds(100);
        if (!_isScrubbing)
        {
            UpdateTimeUi(target, _duration);
            UpdateSeekBar(target);
        }
    }

    private void UpdateVolumeIcon()
    {
        bool sound = !_muted && _volume > 0.001f;
        VolumeIcon.Visibility = sound ? Visibility.Visible : Visibility.Collapsed;
        MutedIcon.Visibility = sound ? Visibility.Collapsed : Visibility.Visible;
        MuteButton.ToolTip = sound ? "Mute (M)" : "Unmute (M)";
    }

    #endregion

    #region Transport controls

    private void PlayPauseButton_Click(object sender, RoutedEventArgs e) => TogglePlayPause();

    private void BigPlayButton_Click(object sender, RoutedEventArgs e) => TogglePlayPause();

    private void SkipBack_Click(object sender, RoutedEventArgs e) => SeekBy(TimeSpan.FromSeconds(-10));

    private void SkipForward_Click(object sender, RoutedEventArgs e) => SeekBy(TimeSpan.FromSeconds(10));

    private void MuteButton_Click(object sender, RoutedEventArgs e) => ToggleMute();

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressVolume || Media is null) return;
        _volume = (float)Math.Clamp(e.NewValue, 0.0, 1.0);
        Media.Volume = _volume;
        if (_volume > 0.001f && _muted)
        {
            _muted = false;
            Media.IsMuted = false;
        }
        UpdateVolumeIcon();
    }

    private void FullscreenButton_Click(object sender, RoutedEventArgs e) =>
        FullscreenRequested?.Invoke(this, EventArgs.Empty);

    private void ExpandButton_Click(object sender, RoutedEventArgs e) =>
        ExpandRequested?.Invoke(this, EventArgs.Empty);

    private void CloseButton_Click(object sender, RoutedEventArgs e) =>
        CloseRequested?.Invoke(this, EventArgs.Empty);

    private void OpenExternally_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_filePath)) return;
        try
        {
            Process.Start(new ProcessStartInfo(_filePath) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(Window.GetWindow(this), $"Could not open the default player:\n{ex.Message}",
                "Snappy Viewer", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void Retry_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_filePath) && File.Exists(_filePath))
            Open(_filePath);
    }

    #endregion

    #region Speed menu

    private void BuildSpeedMenu()
    {
        SpeedMenuPanel.Children.Clear();
        _speedMenuItems.Clear();
        foreach (double speed in SpeedOptions)
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var label = new TextBlock
            {
                Text = FormatSpeed(speed),
                VerticalAlignment = VerticalAlignment.Center
            };
            var check = new TextBlock
            {
                Text = "✓",
                Foreground = (Brush)FindResource("AccentBrush"),
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(10, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Visibility = Visibility.Collapsed
            };
            Grid.SetColumn(label, 0);
            Grid.SetColumn(check, 1);
            grid.Children.Add(label);
            grid.Children.Add(check);

            var item = new Button
            {
                Style = (Style)FindResource("VideoMenuItemStyle"),
                Content = grid,
                Tag = speed
            };
            item.Click += SpeedMenuItem_Click;
            SpeedMenuPanel.Children.Add(item);
            _speedMenuItems.Add((item, check));
        }
        UpdateSpeedMenuChecks();
    }

    private void UpdateSpeedMenuChecks()
    {
        foreach (var (button, check) in _speedMenuItems)
        {
            bool selected = button.Tag is double speed && Math.Abs(speed - _speed) < 0.001;
            check.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
            button.Foreground = selected
                ? (Brush)FindResource("AccentBrush")
                : (Brush)FindResource("TextPrimaryBrush");
        }
        SpeedButtonText.Text = FormatSpeed(_speed);
    }

    private void SpeedMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: double speed }) return;
        _speed = speed;
        if (_mediaLoaded && Media is not null)
        {
            try { Media.SpeedRatio = _speed; } catch { }
        }
        UpdateSpeedMenuChecks();
        SpeedMenuPopup.IsOpen = false;
        if (_isPlaying) RestartHideControlsTimer();
    }

    #endregion

    #region Mouse & seek interactions

    private void MediaHost_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (IsInteractiveSource(e.OriginalSource as DependencyObject)) return;
        if (!_mediaLoaded || _hasError) return;

        if (e.ClickCount >= 2)
        {
            _singleClickTimer.Stop();
            if (_isInline)
                ExpandRequested?.Invoke(this, EventArgs.Empty);
            else
                FullscreenRequested?.Invoke(this, EventArgs.Empty);
            e.Handled = true;
            return;
        }

        _singleClickTimer.Stop();
        _singleClickTimer.Start();
        e.Handled = true;
    }

    private bool IsInteractiveSource(DependencyObject? node)
    {
        while (node is not null)
        {
            if (node is ButtonBase or Slider or Thumb) return true;
            if (node is FrameworkElement element && ReferenceEquals(element, ControlsOverlay)) return true;
            node = node is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(node)
                : LogicalTreeHelper.GetParent(node);
        }
        return false;
    }

    private void MediaHost_MouseMove(object sender, MouseEventArgs e)
    {
        if (_hasError || !_mediaLoaded) return;
        if (!_controlsVisible)
        {
            SetControlsVisible(true, animate: true);
        }
        if (_isPlaying) RestartHideControlsTimer();
    }

    private void MediaHost_MouseLeave(object sender, MouseEventArgs e)
    {
        if (!_isPlaying || _isScrubbing || _hasError || SpeedMenuPopup.IsOpen) return;
        _hideControlsTimer.Stop();
        SetControlsVisible(false, animate: true);
    }

    private void SeekSlider_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!_mediaLoaded || _hasError) return;
        BeginScrub();
    }

    private void SeekSlider_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e) => EndScrub();

    private void SeekSlider_LostMouseCapture(object sender, MouseEventArgs e) => EndScrub();

    private void SeekSlider_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_mediaLoaded || _hasError || _duration.TotalSeconds <= 0) return;
        double width = SeekSlider.ActualWidth;
        if (width <= 0.5) return;
        double x = Math.Clamp(e.GetPosition(SeekSlider).X, 0, width);
        TimeSpan hover = TimeSpan.FromSeconds(_duration.TotalSeconds * (x / width));
        SeekSlider.ToolTip = FormatTime(hover);
    }

    private void SeekSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressSeek || !_mediaLoaded || _hasError) return;
        TimeSpan position = TimeSpan.FromSeconds(Math.Clamp(e.NewValue, 0, _duration.TotalSeconds));
        if (_isScrubbing)
        {
            UpdateTimeUi(position, _duration);
            try { Media.Position = position; } catch { }
        }
        else
        {
            SeekTo(position);
            ShowControlsAfterKeyboardSeek();
        }
    }

    private void BeginScrub()
    {
        if (_isScrubbing) return;
        _isScrubbing = true;
        _resumeAfterScrub = _isPlaying;
        if (_isPlaying)
        {
            Media.Pause();
            _isPlaying = false;
        }
        _hideControlsTimer.Stop();
        SetControlsVisible(true, animate: true);
        UpdatePlaybackVisuals();
    }

    private void EndScrub()
    {
        if (!_isScrubbing) return;
        _isScrubbing = false;
        if (_mediaLoaded && !_hasError)
        {
            TimeSpan target = TimeSpan.FromSeconds(Math.Clamp(SeekSlider.Value, 0, _duration.TotalSeconds));
            try { Media.Position = target; } catch { }
            _hasEnded = _duration > TimeSpan.Zero && target >= _duration - TimeSpan.FromMilliseconds(100);
            UpdateTimeUi(target, _duration);
            if (_resumeAfterScrub && !_hasEnded)
            {
                Media.Play();
                _isPlaying = true;
            }
            else
            {
                _isPlaying = false;
            }
        }
        _resumeAfterScrub = false;
        UpdatePlaybackVisuals();
        if (_isPlaying) RestartHideControlsTimer();
        else SetControlsVisible(true, animate: true);
    }

    #endregion
}
