using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using SnappyPdfViewer.Models;

namespace SnappyPdfViewer.Controls;

/// <summary>
/// Unified, searchable Provider / Model picker. Shows only the enabled model options
/// supplied by the caller, grouped by provider inside the popup.
/// </summary>
public sealed class AiModelPicker : UserControl
{
    private readonly Border _buttonBorder;
    private readonly TextBlock _iconText;
    private readonly TextBlock _primaryText;
    private readonly TextBlock _secondaryText;
    private readonly TextBlock _chevronText;
    private readonly Popup _popup;
    private readonly TextBox _searchBox;
    private readonly TextBlock _searchPlaceholder;
    private readonly StackPanel _listPanel;
    private readonly TextBlock _emptyText;

    private IReadOnlyList<AiModelOption> _options = Array.Empty<AiModelOption>();
    private AiModelOption? _selectedOption;

    public event EventHandler<AiModelOption?>? SelectionChanged;

    public AiModelOption? SelectedOption => _selectedOption;
    public string? SelectedModel => _selectedOption?.Model;

    public string Placeholder { get; set; } = "Choose a provider / model…";

    public bool IsOffSelected => _selectedOption?.IsOff == true;
    public bool IsNoneSelected => _selectedOption?.IsNone == true;

    public AiModelPicker()
    {
        Focusable = true;
        MinHeight = 32;

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _iconText = new TextBlock
        {
            Text = "◇",
            FontSize = 13,
            Foreground = Brush("#9AB4D6"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 7, 0)
        };
        Grid.SetColumn(_iconText, 0);

        var textStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        _primaryText = new TextBlock
        {
            Text = Placeholder,
            Foreground = Brush("#E8EAEE"),
            FontSize = 12,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        _secondaryText = new TextBlock
        {
            Foreground = Brush("#9AA1AD"),
            FontSize = 10.5,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Visibility = Visibility.Collapsed
        };
        textStack.Children.Add(_primaryText);
        textStack.Children.Add(_secondaryText);
        Grid.SetColumn(textStack, 1);

        _chevronText = new TextBlock
        {
            Text = "⌄",
            FontSize = 13,
            Foreground = Brush("#9AA1AD"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0)
        };
        Grid.SetColumn(_chevronText, 2);

        grid.Children.Add(_iconText);
        grid.Children.Add(textStack);
        grid.Children.Add(_chevronText);

        _buttonBorder = new Border
        {
            Background = Brush("#22242A"),
            BorderBrush = Brush("#3A3E46"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(9, 6, 8, 6),
            Cursor = Cursors.Hand,
            Child = grid
        };
        _buttonBorder.MouseEnter += (_, _) =>
        {
            if (IsEnabled) _buttonBorder.BorderBrush = Brush("#565D69");
        };
        _buttonBorder.MouseLeave += (_, _) =>
        {
            if (!_popup!.IsOpen) _buttonBorder.BorderBrush = Brush("#3A3E46");
        };
        _buttonBorder.MouseLeftButtonUp += (_, e) =>
        {
            if (!IsEnabled) return;
            TogglePopup();
            e.Handled = true;
        };
        _buttonBorder.SizeChanged += (_, _) =>
        {
            if (_popup!.IsOpen) _popup.Width = ComputePopupWidth();
        };

        _searchBox = new TextBox
        {
            Background = Brush("#252830"),
            Foreground = Brush("#E8EAEE"),
            CaretBrush = Brush("#E8EAEE"),
            SelectionBrush = Brush("#4E6C93"),
            BorderBrush = Brush("#3A3E46"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(7, 5, 7, 5),
            FontSize = 12,
            Margin = new Thickness(0, 0, 0, 6)
        };
        _searchBox.TextChanged += (_, _) =>
        {
            _searchPlaceholder!.Visibility = string.IsNullOrEmpty(_searchBox.Text)
                ? Visibility.Visible
                : Visibility.Collapsed;
            RenderList();
        };
        _searchBox.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                _popup!.IsOpen = false;
                e.Handled = true;
            }
        };

        _searchPlaceholder = new TextBlock
        {
            Text = "Search providers or models…",
            Foreground = Brush("#7E8794"),
            FontSize = 12,
            IsHitTestVisible = false,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(9, 0, 0, 0)
        };

        var searchHost = new Grid();
        searchHost.Children.Add(_searchBox);
        searchHost.Children.Add(_searchPlaceholder);

        _listPanel = new StackPanel();
        _emptyText = new TextBlock
        {
            Text = "No models available. Connect a provider or add a model in Settings → Models.",
            Foreground = Brush("#9AA1AD"),
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(6, 4, 6, 6),
            Visibility = Visibility.Collapsed
        };

        var listStack = new StackPanel();
        listStack.Children.Add(_emptyText);
        listStack.Children.Add(_listPanel);

        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            MaxHeight = 330,
            Content = listStack
        };

        var popupContent = new StackPanel();
        popupContent.Children.Add(searchHost);
        popupContent.Children.Add(scroll);

        _popup = new Popup
        {
            PlacementTarget = _buttonBorder,
            Placement = PlacementMode.Bottom,
            StaysOpen = false,
            AllowsTransparency = true,
            Focusable = false,
            Child = new Border
            {
                Background = Brush("#1F2126"),
                BorderBrush = Brush("#4A505C"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(6),
                Child = popupContent
            }
        };
        _popup.Opened += (_, _) =>
        {
            _buttonBorder.BorderBrush = Brush("#9AB4D6");
            Dispatcher.BeginInvoke(new Action(() =>
            {
                _searchBox.Focus();
                _searchBox.SelectAll();
            }), System.Windows.Threading.DispatcherPriority.Input);
        };
        _popup.Closed += (_, _) =>
        {
            _buttonBorder.BorderBrush = Brush("#3A3E46");
            _searchBox.Text = string.Empty;
        };

        Content = _buttonBorder;
        IsEnabledChanged += (_, _) =>
        {
            Opacity = IsEnabled ? 1.0 : 0.45;
            if (!IsEnabled) _popup.IsOpen = false;
        };
    }

    private double ComputePopupWidth()
    {
        double actual = ActualWidth > 0 ? ActualWidth : 240;
        double max = Math.Max(300, Math.Min(520, SystemParameters.WorkArea.Width * 0.45));
        return Math.Clamp(actual, 260, max);
    }

    private void TogglePopup()
    {
        if (_popup.IsOpen)
        {
            _popup.IsOpen = false;
            return;
        }
        _popup.Width = ComputePopupWidth();
        RenderList();
        _popup.IsOpen = true;
    }

    public void SetOptions(IEnumerable<AiModelOption> options, AiModelOption? selected = null)
    {
        _options = options?.ToList() ?? new List<AiModelOption>();
        _selectedOption = ResolveSelected(selected);
        UpdateDisplay();
        if (_popup.IsOpen) RenderList();
    }

    /// <summary>Updates the options while trying to keep the current model selected.</summary>
    public void UpdateOptions(IEnumerable<AiModelOption> options)
    {
        var previous = _selectedOption;
        _options = options?.ToList() ?? new List<AiModelOption>();
        _selectedOption = ResolveSelected(previous);
        UpdateDisplay();
        if (_popup.IsOpen) RenderList();
    }

    public void SetSelectedOption(AiModelOption? option, bool raiseSelectionChanged = false)
    {
        _selectedOption = ResolveSelected(option)
            ?? (option is null ? null : option with { });
        UpdateDisplay();
        if (raiseSelectionChanged)
            SelectionChanged?.Invoke(this, _selectedOption);
    }

    public bool SelectModel(string? model, string? providerId = null)
    {
        if (string.IsNullOrWhiteSpace(model)) return false;
        var match = _options.FirstOrDefault(option =>
            !option.IsOff && !option.IsNone &&
            string.Equals(option.Model, model.Trim(), StringComparison.OrdinalIgnoreCase) &&
            (string.IsNullOrWhiteSpace(providerId) ||
             string.Equals(option.ProviderId, providerId, StringComparison.OrdinalIgnoreCase)));
        if (match is null) return false;
        SetSelectedOption(match, raiseSelectionChanged: false);
        return true;
    }

    public bool SelectOff()
    {
        var off = _options.FirstOrDefault(option => option.IsOff);
        if (off is null) return false;
        SetSelectedOption(off, raiseSelectionChanged: false);
        return true;
    }

    public bool SelectNone()
    {
        var none = _options.FirstOrDefault(option => option.IsNone);
        if (none is null) return false;
        SetSelectedOption(none, raiseSelectionChanged: false);
        return true;
    }

    private AiModelOption? ResolveSelected(AiModelOption? candidate)
    {
        if (candidate is null) return null;
        if (candidate.IsOff || candidate.IsNone)
            return _options.FirstOrDefault(option => option.IsOff == candidate.IsOff && option.IsNone == candidate.IsNone);
        return _options.FirstOrDefault(option =>
            !option.IsOff && !option.IsNone &&
            string.Equals(option.Model, candidate.Model, StringComparison.OrdinalIgnoreCase) &&
            (string.IsNullOrWhiteSpace(candidate.ProviderId) ||
             string.Equals(option.ProviderId, candidate.ProviderId, StringComparison.OrdinalIgnoreCase)))
            ?? _options.FirstOrDefault(option =>
                !option.IsOff && !option.IsNone &&
                string.Equals(option.Model, candidate.Model, StringComparison.OrdinalIgnoreCase));
    }

    private void UpdateDisplay()
    {
        if (_selectedOption is null)
        {
            _iconText.Text = "◇";
            _iconText.Foreground = Brush("#7E8794");
            _primaryText.Text = Placeholder;
            _primaryText.Foreground = Brush("#9AA1AD");
            _secondaryText.Visibility = Visibility.Collapsed;
            return;
        }

        _iconText.Text = string.IsNullOrWhiteSpace(_selectedOption.IconGlyph) ? "◇" : _selectedOption.IconGlyph;
        _iconText.Foreground = Brush("#9AB4D6");
        _primaryText.Foreground = Brush("#E8EAEE");
        _primaryText.Text = _selectedOption.IsOff
            ? "Off — no relevance filter"
            : _selectedOption.IsNone
                ? "Not set (optional)"
                : _selectedOption.Model;

        string secondary = _selectedOption.IsOff || _selectedOption.IsNone
            ? string.Empty
            : string.Join(" · ", new[]
            {
                _selectedOption.ProviderName,
                _selectedOption.IsCustom ? "Custom model" : string.Empty,
                _selectedOption.ProviderBadge
            }.Where(value => !string.IsNullOrWhiteSpace(value)));
        _secondaryText.Text = secondary;
        _secondaryText.Visibility = secondary.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RenderList()
    {
        _listPanel.Children.Clear();
        string query = (_searchBox.Text ?? string.Empty).Trim();
        var filtered = _options.Where(option =>
            query.Length == 0 ||
            option.Model.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            option.ProviderName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            option.ProviderBadge.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            option.FullLabel.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();

        _emptyText.Visibility = filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (filtered.Count == 0)
        {
            _emptyText.Text = _options.Count == 0
                ? "No models available. Connect a provider or add a model in Settings → Models."
                : "No models match your search.";
            return;
        }

        foreach (var group in filtered.GroupBy(option =>
                     option.IsOff ? "Decision filter"
                     : option.IsNone ? "Optional"
                     : $"{option.ProviderName}|{option.ProviderId}"))
        {
            var first = group.First();
            if (!first.IsOff && !first.IsNone)
            {
                var header = new DockPanel { Margin = new Thickness(6, 6, 6, 3) };
                var name = new TextBlock
                {
                    Text = first.ProviderName,
                    Foreground = Brush("#C8CED8"),
                    FontSize = 11,
                    FontWeight = FontWeights.SemiBold
                };
                if (!string.IsNullOrWhiteSpace(first.ProviderBadge))
                {
                    var badge = new TextBlock
                    {
                        Text = first.ProviderBadge,
                        Foreground = Brush("#8FA6C4"),
                        FontSize = 9.5,
                        Margin = new Thickness(7, 0, 0, 0),
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    DockPanel.SetDock(name, Dock.Left);
                    header.Children.Add(name);
                    header.Children.Add(badge);
                }
                else header.Children.Add(name);
                _listPanel.Children.Add(header);
            }

            foreach (var option in group)
                _listPanel.Children.Add(CreateOptionButton(option));
        }
    }

    private Button CreateOptionButton(AiModelOption option)
    {
        bool selected = _selectedOption is not null &&
                        ((option.IsOff && _selectedOption.IsOff) ||
                         (option.IsNone && _selectedOption.IsNone) ||
                         (!option.IsOff && !option.IsNone && _selectedOption is not null &&
                          !_selectedOption.IsOff && !_selectedOption.IsNone &&
                          string.Equals(option.Model, _selectedOption.Model, StringComparison.OrdinalIgnoreCase) &&
                          string.Equals(option.ProviderId, _selectedOption.ProviderId, StringComparison.OrdinalIgnoreCase)));

        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var check = new TextBlock
        {
            Text = selected ? "✓" : string.Empty,
            Foreground = Brush("#9AB4D6"),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(check, 0);

        var primary = new TextBlock
        {
            Text = option.IsOff
                ? "Off — disable relevance filter"
                : option.IsNone
                    ? "Not set — use primary model"
                    : option.Model,
            Foreground = Brush("#E8EAEE"),
            FontSize = 12,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(primary, 1);

        var badge = new TextBlock
        {
            Text = option.IsOff || option.IsNone ? string.Empty : option.ProviderBadge,
            Foreground = Brush("#7F8896"),
            FontSize = 9.5,
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(badge, 2);

        row.Children.Add(check);
        row.Children.Add(primary);
        row.Children.Add(badge);

        var button = new Button
        {
            Content = row,
            Background = selected ? Brush("#2D3B4F") : Brushes.Transparent,
            Foreground = Brush("#E8EAEE"),
            BorderThickness = new Thickness(0),
            Padding = new Thickness(6, 6, 6, 6),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Cursor = Cursors.Hand,
            Focusable = true
        };
        button.Template = CreateFlatButtonTemplate(selected ? "#2D3B4F" : "#1F2126", "#30333A");
        button.Click += (_, e) =>
        {
            _popup.IsOpen = false;
            _selectedOption = option;
            UpdateDisplay();
            SelectionChanged?.Invoke(this, _selectedOption);
            e.Handled = true;
        };
        return button;
    }

    private static ControlTemplate CreateFlatButtonTemplate(string normal, string hover)
    {
        var border = new FrameworkElementFactory(typeof(Border));
        border.Name = "Bd";
        border.SetValue(Border.BackgroundProperty, Brush(normal));
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(5));
        border.SetValue(Border.PaddingProperty, new Thickness(6, 4, 6, 4));
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Stretch);
        presenter.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(presenter);

        var template = new ControlTemplate(typeof(Button)) { VisualTree = border };
        var trigger = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        trigger.Setters.Add(new Setter(Border.BackgroundProperty, Brush(hover), "Bd"));
        template.Triggers.Add(trigger);
        var disabled = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
        disabled.Setters.Add(new Setter(UIElement.OpacityProperty, 0.4));
        template.Triggers.Add(disabled);
        return template;
    }

    private static SolidColorBrush Brush(string color) =>
        new((Color)ColorConverter.ConvertFromString(color));
}
