using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using SnappyPdfViewer.Controls;
using SnappyPdfViewer.Models;
using SnappyPdfViewer.Services;

namespace SnappyPdfViewer;

public partial class MainWindow
{
    private static readonly AiRole[] ProviderTaskRoles =
    {
        AiRole.Llm,
        AiRole.Embedding,
        AiRole.Decision,
        AiRole.Fast
    };

    private bool _showMoreProviders;
    private readonly HashSet<string> _expandedConnectedProviders = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _expandedModelProviders = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (string Status, string Message)> _providerRuntimeStatus = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<AiRole, AiModelPicker> _taskSlotPickers = new();
    private AiModelPicker? _structuredDecisionPicker;
    private bool _refreshingProviderUi;
    private readonly Dictionary<string, string> _providerModelQueries = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _providerModelRegexProviders = new(StringComparer.OrdinalIgnoreCase);

    // Provider setup dialog state.
    private AiProviderDefinition? _dialogDefinition;
    private AiProviderConnection? _dialogExisting;
    private TextBox? _dialogNameBox;
    private TextBox? _dialogDescriptionBox;
    private TextBox? _dialogEndpointBox;
    private PasswordBox? _dialogApiKeyBox;
    private TextBlock? _dialogStatusText;
    private Button? _dialogTestButton;
    private Button? _dialogSaveButton;
    private List<AiModelDescriptor>? _dialogPendingModels;
    private bool _dialogTesting;

    private void SyncAiProviderSettingsPage()
    {
        RefreshProviderManagementUi();
    }

    private void UpdateAiProviderStatuses()
    {
        UpdateProviderSummaries();
    }

    private void RefreshProviderManagementUi()
    {
        if (ConnectedProvidersPanel is null || _refreshingProviderUi) return;
        _refreshingProviderUi = true;
        try
        {
            AiProviderManagement.NormalizeState(_recentFiles.State);
            RebuildConnectedProviders();
            RebuildAvailableProviders();
            RebuildTaskModelSlots();
            RebuildStructuredDecisionSection();
            RebuildProviderModels();
            RefreshChatPickers();
            UpdateProviderSummaries();
            SyncOllamaEndpointControls();
        }
        finally
        {
            _refreshingProviderUi = false;
        }
    }

    private void SyncOllamaEndpointControls()
    {
        var llm = AiConfiguration.Resolve(_recentFiles.State, AiRole.Llm);
        if (llm.Provider == AiProviders.Ollama && ChatEndpointBox is not null &&
            !string.Equals(ChatEndpointBox.Text, llm.Endpoint, StringComparison.Ordinal))
            ChatEndpointBox.Text = llm.Endpoint;
        var embedding = AiConfiguration.Resolve(_recentFiles.State, AiRole.Embedding);
        if (embedding.Provider == AiProviders.Ollama && OllamaEndpointBox is not null &&
            !string.Equals(OllamaEndpointBox.Text, embedding.Endpoint, StringComparison.Ordinal))
            OllamaEndpointBox.Text = embedding.Endpoint;
    }

    private void UpdateProviderSummaries()
    {
        if (SetEmbeddingDimensionsBox is not null)
        {
            int? dims = AiConfiguration.GetSettings(_recentFiles.State, AiRole.Embedding).Dimensions;
            if (!SetEmbeddingDimensionsBox.IsKeyboardFocused)
                SetEmbeddingDimensionsBox.Text = dims?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
        }
        if (ConnectedProvidersCountText is not null)
        {
            int count = AiProviderManagement.GetConfiguredProviders(_recentFiles.State).Count;
            ConnectedProvidersCountText.Text = count == 1 ? "1 connected" : $"{count} connected";
        }
        if (ModelsStatusText is not null && string.IsNullOrWhiteSpace(ModelsStatusText.Text))
            ModelsStatusText.Text = "Toggle model visibility or add custom model IDs. Changes update pickers immediately.";

        var decision = AiConfiguration.Resolve(_recentFiles.State, AiRole.Decision);
        if (StructuredDecisionStatusText is not null)
        {
            StructuredDecisionStatusText.Text = _recentFiles.State.DecisionModelEnabled && !string.IsNullOrWhiteSpace(decision.Model)
                ? $"{AiConfiguration.DescribeEffective(_recentFiles.State, AiRole.Decision)} · threshold {_recentFiles.State.DecisionRelevanceThreshold:0.00}."
                : "Structured decision filter is Off. Chat uses semantic retrieval without a decision model; choose a model above to enable it.";
        }
        if (BackendSummaryText is not null)
        {
            string chat = AiConfiguration.DescribeEffective(_recentFiles.State, AiRole.Llm);
            string embedding = AiConfiguration.DescribeEffective(_recentFiles.State, AiRole.Embedding);
            BackendSummaryText.Text = $"Primary: {chat}\nRetrieval: {embedding}";
        }
    }

    // ---------------------------------------------------------------------
    // Connected providers
    // ---------------------------------------------------------------------

    private void RebuildConnectedProviders()
    {
        if (ConnectedProvidersPanel is null) return;
        ConnectedProvidersPanel.Children.Clear();
        var views = AiProviderManagement.GetConfiguredProviders(_recentFiles.State);
        if (views.Count == 0)
        {
            ConnectedProvidersPanel.Children.Add(UiHint("No providers are configured yet. Connect a recommended provider below."));
            return;
        }

        foreach (var view in views)
            ConnectedProvidersPanel.Children.Add(CreateConnectedProviderCard(view));
    }

    private Border CreateConnectedProviderCard(AiConfiguredProvider view)
    {
        var connection = view.Connection;
        var definition = view.Definition;
        var (status, statusMessage) = GetProviderStatus(view);
        bool expanded = _expandedConnectedProviders.Contains(connection.Id);

        var stack = new StackPanel();
        var top = new Grid();
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var icon = CreateProviderIcon(definition.IconGlyph, 30);
        Grid.SetColumn(icon, 0);
        top.Children.Add(icon);

        var titleStack = new StackPanel { Margin = new Thickness(9, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        var titleRow = new WrapPanel { Orientation = Orientation.Horizontal };
        titleRow.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(definition.Name) ? "Custom provider" : definition.Name,
            Foreground = UiBrush("#E8EAEE"),
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 7, 0)
        });
        titleRow.Children.Add(CreatePill(view.SourceBadge, SourceBadgeColors(view.SourceBadge)));
        titleRow.Children.Add(new Border { Width = 5 });
        titleRow.Children.Add(CreatePill(status, StatusBadgeColors(status)));
        titleStack.Children.Add(titleRow);
        titleStack.Children.Add(new TextBlock
        {
            Text = view.Endpoint,
            Foreground = UiBrush("#9AA1AD"),
            FontSize = 10.5,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 3, 0, 0),
            ToolTip = view.Endpoint
        });
        Grid.SetColumn(titleStack, 1);
        top.Children.Add(titleStack);

        var actionPanel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var testButton = CreateLinkButton("Test", async (_, _) => await TestProviderFromListAsync(connection.Id));
        var editButton = CreateSmallPillButton("Edit", (_, _) => OpenProviderSetupDialog(definition, connection));
        actionPanel.Children.Add(testButton);
        actionPanel.Children.Add(editButton);
        if (!IsProtectedLocalOllama(connection))
        {
            actionPanel.Children.Add(CreateLinkButton("Remove", (_, _) => RemoveProviderConnection(connection.Id)));
        }
        Grid.SetColumn(actionPanel, 2);
        top.Children.Add(actionPanel);

        stack.Children.Add(top);

        if (!string.IsNullOrWhiteSpace(definition.Description))
        {
            stack.Children.Add(new TextBlock
            {
                Text = definition.Description,
                Foreground = UiBrush("#A7AEB9"),
                FontSize = 10.8,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(39, 5, 0, 0)
            });
        }

        if (!string.IsNullOrWhiteSpace(statusMessage) && !string.Equals(statusMessage, "Connected", StringComparison.OrdinalIgnoreCase))
        {
            stack.Children.Add(new TextBlock
            {
                Text = statusMessage,
                Foreground = status == "Unreachable" ? UiBrush("#F2B8B5") : UiBrush("#F0D58C"),
                FontSize = 10.5,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(39, 4, 0, 0)
            });
        }

        var disclosure = CreateLinkButton(expanded ? "Hide details" : "Details", (_, _) =>
        {
            if (!_expandedConnectedProviders.Remove(connection.Id))
                _expandedConnectedProviders.Add(connection.Id);
            RebuildConnectedProviders();
        });
        disclosure.HorizontalAlignment = HorizontalAlignment.Left;
        disclosure.Margin = new Thickness(34, 3, 0, 0);
        stack.Children.Add(disclosure);

        if (expanded)
            stack.Children.Add(CreateConnectedProviderDetails(view, status, statusMessage));

        return new Border
        {
            Background = UiBrush("#282B31"),
            BorderBrush = UiBrush("#363B45"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(11, 9, 11, 9),
            Margin = new Thickness(0, 0, 0, 6),
            Child = stack
        };
    }

    private FrameworkElement CreateConnectedProviderDetails(AiConfiguredProvider view, string status, string statusMessage)
    {
        var connection = view.Connection;
        var definition = view.Definition;
        var stack = new StackPanel { Margin = new Thickness(39, 4, 0, 0) };
        stack.Children.Add(new Border { Height = 1, Background = UiBrush("#343943"), Margin = new Thickness(0, 0, 0, 6) });

        var assignedRoles = ProviderTaskRoles
            .Where(role => string.Equals(
                AiConfiguration.GetSettings(_recentFiles.State, role).ConnectionId,
                connection.Id,
                StringComparison.OrdinalIgnoreCase))
            .Select(RoleDisplayName)
            .ToList();
        stack.Children.Add(UiDetailLine("Assigned tasks", assignedRoles.Count > 0 ? string.Join(" · ", assignedRoles) : "None yet"));
        stack.Children.Add(UiDetailLine("Source", view.SourceBadge +
            (view.HasStoredKey ? " · key saved with Windows DPAPI" :
             !string.IsNullOrWhiteSpace(view.EnvironmentKey) ? " · key from environment" :
             definition.RequiresApiKey ? " · key missing" : " · no key required")));
        stack.Children.Add(UiDetailLine("Models", connection.CachedModels.Count > 0
            ? $"{connection.CachedModels.Count} discovered"
            : "Using built-in defaults until refreshed"));
        if (!string.IsNullOrWhiteSpace(statusMessage))
            stack.Children.Add(UiDetailLine("Last check", statusMessage));
        if (!string.IsNullOrWhiteSpace(definition.DocsUrl))
        {
            var docs = new TextBlock
            {
                Text = definition.DocsUrl,
                Foreground = UiBrush("#9AB4D6"),
                FontSize = 10.5,
                TextTrimming = TextTrimming.CharacterEllipsis,
                ToolTip = definition.DocsUrl,
                Margin = new Thickness(0, 3, 0, 0)
            };
            stack.Children.Add(docs);
        }
        return stack;
    }

    private static FrameworkElement UiDetailLine(string label, string value)
    {
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 3) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(88) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var labelBlock = new TextBlock { Text = label, Foreground = UiBrush("#7F8896"), FontSize = 10.5 };
        var valueBlock = new TextBlock { Text = value, Foreground = UiBrush("#C8CED8"), FontSize = 10.5, TextWrapping = TextWrapping.Wrap };
        Grid.SetColumn(labelBlock, 0);
        Grid.SetColumn(valueBlock, 1);
        grid.Children.Add(labelBlock);
        grid.Children.Add(valueBlock);
        return grid;
    }

    private (string Status, string Message) GetProviderStatus(AiConfiguredProvider view)
    {
        if (view.Definition.RequiresApiKey && string.IsNullOrWhiteSpace(view.ApiKey))
            return ("Key missing", $"{view.Definition.Name}: API key missing. Edit the provider to add a key.");
        if (_providerRuntimeStatus.TryGetValue(view.Connection.Id, out var runtime))
            return runtime;
        return ("Connected", string.Empty);
    }

    private async Task TestProviderFromListAsync(string connectionId)
    {
        var view = AiProviderManagement.GetConfiguredProviders(_recentFiles.State)
            .FirstOrDefault(item => string.Equals(item.Connection.Id, connectionId, StringComparison.OrdinalIgnoreCase));
        if (view is null) return;
        ProviderSetupStatusText.Text = $"Testing {view.Definition.Name}…";
        var result = await AiProviderManagement.RefreshProviderModelsAsync(_recentFiles.State, connectionId);
        _providerRuntimeStatus[connectionId] = result.Success
            ? ("Connected", result.Message)
            : ("Unreachable", result.Message);
        if (result.Success)
        {
            _recentFiles.Save();
            ProviderSetupStatusText.Text = $"{view.Definition.Name}: {result.Message}.";
        }
        else
        {
            ProviderSetupStatusText.Text = $"{view.Definition.Name}: {result.Message}";
        }
        RefreshProviderManagementUi();
    }

    private void RemoveProviderConnection(string connectionId)
    {
        if (AiProviderManagement.RemoveConnection(_recentFiles.State, connectionId))
        {
            _providerRuntimeStatus.Remove(connectionId);
            _expandedConnectedProviders.Remove(connectionId);
            _expandedModelProviders.Remove(connectionId);
            _recentFiles.Save();
            ProviderSetupStatusText.Text = "Provider removed. Any task assigned to it was reset to the local Ollama default.";
            ModelsStatusText.Text = string.Empty;
            RefreshProviderManagementUi();
        }
        else
        {
            ProviderSetupStatusText.Text = "Local Ollama is the built-in fallback provider and stays connected.";
        }
    }

    private static bool IsProtectedLocalOllama(AiProviderConnection connection) =>
        !connection.IsCustom && string.Equals(connection.Id, AiProviderRegistry.OllamaId, StringComparison.OrdinalIgnoreCase);

    // ---------------------------------------------------------------------
    // Available / popular providers
    // ---------------------------------------------------------------------

    private void RebuildAvailableProviders()
    {
        if (AvailableProvidersPanel is null) return;
        AvailableProvidersPanel.Children.Clear();
        var connectedIds = _recentFiles.State.ProviderConnections
            .Where(connection => !connection.IsCustom)
            .Select(connection => connection.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var popular = AiProviderRegistry.Popular
            .Where(definition => !connectedIds.Contains(definition.Id))
            .ToList();
        foreach (var definition in popular)
            AvailableProvidersPanel.Children.Add(CreateAvailableProviderCard(definition));

        if (popular.Count == 0)
        {
            AvailableProvidersPanel.Children.Add(UiHint("All recommended providers are connected. Use “Show more providers” for additional endpoints."));
        }

        var more = AiProviderRegistry.More
            .Where(definition => !connectedIds.Contains(definition.Id))
            .ToList();
        if (_showMoreProviders)
        {
            foreach (var definition in more)
                AvailableProvidersPanel.Children.Add(CreateAvailableProviderCard(definition));
        }

        if (ShowMoreProvidersButton is not null)
        {
            ShowMoreProvidersButton.Visibility = more.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            ShowMoreProvidersButton.Content = _showMoreProviders
                ? $"Show fewer providers"
                : $"Show more providers ({more.Count})";
        }
    }

    private Border CreateAvailableProviderCard(AiProviderDefinition definition)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var icon = CreateProviderIcon(definition.IconGlyph, 34);
        Grid.SetColumn(icon, 0);
        grid.Children.Add(icon);

        var info = new StackPanel { Margin = new Thickness(10, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
        var titleRow = new WrapPanel { Orientation = Orientation.Horizontal };
        titleRow.Children.Add(new TextBlock
        {
            Text = definition.Name,
            Foreground = UiBrush("#E8EAEE"),
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 7, 0)
        });
        titleRow.Children.Add(CreatePill(definition.Category, definition.Category == "Local"
            ? ("#2C3A2F", "#B9E0C0")
            : ("#2E3A4D", "#B9CEF0")));
        if (!string.IsNullOrWhiteSpace(definition.RecommendationBadge))
        {
            titleRow.Children.Add(new Border { Width = 5 });
            titleRow.Children.Add(CreatePill(definition.RecommendationBadge, ("#433828", "#F0D58C")));
        }
        info.Children.Add(titleRow);
        info.Children.Add(new TextBlock
        {
            Text = definition.Description,
            Foreground = UiBrush("#9FA7B4"),
            FontSize = 10.8,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 3, 0, 0)
        });
        Grid.SetColumn(info, 1);
        grid.Children.Add(info);

        var connect = CreateSmallPillButton("+ Connect", (_, _) => OpenProviderSetupDialog(definition, null));
        connect.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(connect, 2);
        grid.Children.Add(connect);

        return new Border
        {
            Background = UiBrush("#282B31"),
            BorderBrush = UiBrush("#363B45"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 9, 10, 9),
            Margin = new Thickness(0, 0, 0, 6),
            Child = grid
        };
    }

    private void ShowMoreProviders_Click(object sender, RoutedEventArgs e)
    {
        _showMoreProviders = !_showMoreProviders;
        RebuildAvailableProviders();
    }

    private void AddCustomProvider_Click(object sender, RoutedEventArgs e)
    {
        OpenProviderSetupDialog(AiProviderRegistry.CreateCustomDefinition(), null);
    }

    // ---------------------------------------------------------------------
    // Provider setup dialog
    // ---------------------------------------------------------------------

    private void OpenProviderSetupDialog(AiProviderDefinition definition, AiProviderConnection? existing)
    {
        _dialogDefinition = definition;
        _dialogExisting = existing;
        _dialogPendingModels = null;
        _dialogTesting = false;
        _dialogNameBox = null;
        _dialogDescriptionBox = null;
        _dialogEndpointBox = null;
        _dialogApiKeyBox = null;

        bool isCustom = existing?.IsCustom == true || string.IsNullOrWhiteSpace(definition.Id);
        ProviderSetupTitleText.Text = existing is null
            ? $"Connect {definition.Name}"
            : $"Edit {existing.Name}";
        ProviderSetupSubtitleText.Text = definition.Description;

        ProviderSetupBodyPanel.Children.Clear();
        var body = ProviderSetupBodyPanel;

        if (isCustom)
        {
            body.Children.Add(UiFieldLabel("Provider name"));
            _dialogNameBox = CreateDialogTextBox(existing?.Name ?? string.Empty, "e.g. Team gateway, vLLM, LM Studio");
            body.Children.Add(_dialogNameBox);
            body.Children.Add(UiSpacer(9));

            body.Children.Add(UiFieldLabel("Description (optional)"));
            _dialogDescriptionBox = CreateDialogTextBox(existing?.Description ?? string.Empty, "Short note shown on the Providers page");
            body.Children.Add(_dialogDescriptionBox);
            body.Children.Add(UiSpacer(9));
        }

        if (definition.RequiresBaseUrl || isCustom)
        {
            body.Children.Add(UiFieldLabel("Base URL"));
            string endpointValue = existing?.Endpoint ?? definition.DefaultEndpoint;
            _dialogEndpointBox = CreateDialogTextBox(endpointValue, "http://localhost:8000/v1");
            _dialogEndpointBox.TextChanged += (_, _) => OnDialogInputChanged();
            body.Children.Add(_dialogEndpointBox);
            body.Children.Add(UiHint(definition.RuntimeProvider == AiProviders.OpenAiCompatible
                ? "OpenAI-compatible base URL, usually ending with /v1. You can paste a full /models or /chat/completions URL and it will be normalized."
                : "Local Ollama server URL. Start Ollama with “ollama serve” if this is unreachable."));
            body.Children.Add(UiSpacer(9));
        }

        if (definition.RequiresApiKey || isCustom)
        {
            body.Children.Add(UiFieldLabel(isCustom ? "API key (optional)" : "API key"));
            _dialogApiKeyBox = new PasswordBox
            {
                Background = UiBrush("#22242A"),
                Foreground = UiBrush("#E8EAEE"),
                BorderBrush = UiBrush("#3A3E46"),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(7, 6, 7, 6),
                FontSize = 12,
                ToolTip = "Stored encrypted with Windows DPAPI"
            };
            _dialogApiKeyBox.PasswordChanged += (_, _) => OnDialogInputChanged();
            body.Children.Add(_dialogApiKeyBox);

            var hints = new List<string>();
            if (existing is not null && existing.IsCustom == isCustom && !string.IsNullOrWhiteSpace(AiProviderManagement.GetStoredApiKey(existing)))
                hints.Add("A saved key exists; leave blank to keep it.");
            hints.Add(AiProviderManagement.BuildApiKeyHint(definition));
            body.Children.Add(UiHint(string.Join(" ", hints)));
            body.Children.Add(UiSpacer(9));
        }

        var testRow = new Grid { Margin = new Thickness(0, 4, 0, 0) };
        testRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        testRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _dialogTestButton = CreateSmallPillButton("Test Connection", async (_, _) => await TestProviderDialogAsync());
        Grid.SetColumn(_dialogTestButton, 0);
        testRow.Children.Add(_dialogTestButton);
        _dialogStatusText = new TextBlock
        {
            Text = "Not tested yet.",
            Foreground = UiBrush("#9AA1AD"),
            FontSize = 10.8,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0)
        };
        Grid.SetColumn(_dialogStatusText, 1);
        testRow.Children.Add(_dialogStatusText);
        body.Children.Add(testRow);

        var footer = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 16, 0, 0)
        };
        var cancel = CreateLinkButton("Cancel", (_, _) => CloseProviderSetupDialog());
        cancel.Margin = new Thickness(0, 0, 8, 0);
        _dialogSaveButton = new Button
        {
            Content = existing is null ? "Connect" : "Save changes",
            Style = (Style)FindResource("PrimaryPillButtonStyle"),
            Padding = new Thickness(16, 6, 16, 6),
            FontSize = 12
        };
        _dialogSaveButton.Click += (_, _) => SaveProviderDialog();
        footer.Children.Add(cancel);
        footer.Children.Add(_dialogSaveButton);
        body.Children.Add(footer);

        ProviderSetupOverlay.Visibility = Visibility.Visible;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_dialogNameBox is not null) _dialogNameBox.Focus();
            else if (_dialogEndpointBox is not null) _dialogEndpointBox.Focus();
            else if (_dialogApiKeyBox is not null) _dialogApiKeyBox.Focus();
        }), System.Windows.Threading.DispatcherPriority.Input);
    }

    private void OnDialogInputChanged()
    {
        _dialogPendingModels = null;
        if (!_dialogTesting)
            SetDialogStatus("Not tested yet.", isError: false);
    }

    private string ResolveDialogEndpoint()
    {
        if (_dialogEndpointBox is not null) return _dialogEndpointBox.Text.Trim();
        if (_dialogExisting is not null && !string.IsNullOrWhiteSpace(_dialogExisting.Endpoint))
            return _dialogExisting.Endpoint;
        if (_dialogDefinition is null) return string.Empty;
        return AiProviderManagement.GetEnvEndpoint(_dialogDefinition)
               ?? _dialogDefinition.DefaultEndpoint;
    }

    private string ResolveDialogApiKeyForTest()
    {
        if (_dialogApiKeyBox is not null && !string.IsNullOrWhiteSpace(_dialogApiKeyBox.Password))
            return _dialogApiKeyBox.Password.Trim();
        if (_dialogExisting is not null)
        {
            string stored = AiProviderManagement.GetStoredApiKey(_dialogExisting);
            if (!string.IsNullOrWhiteSpace(stored)) return stored.Trim();
        }
        return _dialogDefinition is not null
            ? AiProviderManagement.GetEnvKey(_dialogDefinition) ?? string.Empty
            : string.Empty;
    }

    private async Task TestProviderDialogAsync()
    {
        if (_dialogTesting || _dialogDefinition is null || _dialogTestButton is null || _dialogStatusText is null) return;
        string endpoint = ResolveDialogEndpoint();
        string enteredKey = _dialogApiKeyBox?.Password ?? string.Empty;
        _dialogPendingModels = null;
        string? validation = AiProviderManagement.ValidateSetup(_dialogDefinition, endpoint, enteredKey, _dialogExisting);
        if (validation is not null)
        {
            SetDialogStatus(validation, isError: true);
            return;
        }

        _dialogTesting = true;
        _dialogTestButton.IsEnabled = false;
        if (_dialogSaveButton is not null) _dialogSaveButton.IsEnabled = false;
        SetDialogStatus("Testing connection…", isError: false);
        try
        {
            string key = ResolveDialogApiKeyForTest();
            var result = await AiProviderManagement.TestConnectionAsync(_dialogDefinition, endpoint, key);
            if (result.Success)
            {
                _dialogPendingModels = result.Models.ToList();
                SetDialogStatus($"✓ {result.Message}", isError: false, success: true);
            }
            else
            {
                _dialogPendingModels = null;
                SetDialogStatus($"✕ {result.Message}", isError: true);
            }
        }
        catch (Exception ex)
        {
            _dialogPendingModels = null;
            SetDialogStatus($"✕ {ex.Message}", isError: true);
        }
        finally
        {
            _dialogTesting = false;
            if (_dialogTestButton is not null) _dialogTestButton.IsEnabled = true;
            if (_dialogSaveButton is not null) _dialogSaveButton.IsEnabled = true;
        }
    }

    private void SaveProviderDialog()
    {
        if (_dialogDefinition is null) return;
        var definition = _dialogDefinition;
        bool isCustom = _dialogExisting?.IsCustom == true || string.IsNullOrWhiteSpace(definition.Id);
        string endpoint = ResolveDialogEndpoint();
        string enteredKey = _dialogApiKeyBox?.Password ?? string.Empty;
        string? validation = AiProviderManagement.ValidateSetup(definition, endpoint, enteredKey, _dialogExisting);
        if (validation is null && isCustom && string.IsNullOrWhiteSpace(_dialogNameBox?.Text))
            validation = "Enter a provider name.";
        if (validation is not null)
        {
            SetDialogStatus(validation, isError: true);
            return;
        }

        var state = _recentFiles.State;
        bool wasExisting = _dialogExisting is not null;
        AiProviderConnection connection;
        if (_dialogExisting is not null)
        {
            connection = _dialogExisting.Clone();
            if (isCustom)
            {
                connection.Name = _dialogNameBox!.Text.Trim();
                connection.Description = string.IsNullOrWhiteSpace(_dialogDescriptionBox?.Text)
                    ? "Custom OpenAI-compatible endpoint."
                    : _dialogDescriptionBox!.Text.Trim();
            }
            string oldEndpoint = connection.Endpoint;
            if (_dialogEndpointBox is not null) connection.Endpoint = endpoint;
            if (!string.IsNullOrWhiteSpace(enteredKey))
                AiProviderManagement.SetStoredApiKey(connection, enteredKey);
            if (_dialogPendingModels is not null)
            {
                connection.CachedModels = _dialogPendingModels.Select(model => new AiModelCacheEntry
                {
                    Name = model.Name,
                    Capabilities = model.Capabilities.ToList()
                }).ToList();
            }
            else if (!string.Equals(oldEndpoint, connection.Endpoint, StringComparison.OrdinalIgnoreCase))
            {
                connection.CachedModels.Clear();
            }
            connection.Normalize();
            connection = AiProviderManagement.UpsertConnection(state, connection);
        }
        else
        {
            if (isCustom)
            {
                connection = AiProviderManagement.CreateCustomConnection(
                    _dialogNameBox!.Text.Trim(),
                    endpoint,
                    enteredKey,
                    _dialogDescriptionBox?.Text);
            }
            else
            {
                string protectedKey = string.IsNullOrWhiteSpace(enteredKey)
                    ? string.Empty
                    : DpapiProtector.Protect(enteredKey.Trim());
                connection = AiProviderManagement.CreateConnectionFromDefinition(definition, endpoint, protectedKey);
            }
            if (_dialogPendingModels is not null)
            {
                connection.CachedModels = _dialogPendingModels.Select(model => new AiModelCacheEntry
                {
                    Name = model.Name,
                    Capabilities = model.Capabilities.ToList()
                }).ToList();
            }
            connection = AiProviderManagement.UpsertConnection(state, connection);
        }

        _providerRuntimeStatus[connection.Id] = ("Connected", string.Empty);
        _recentFiles.Save();
        CloseProviderSetupDialog();
        ProviderSetupStatusText.Text = !wasExisting
            ? $"{connection.Name} connected. Assign its models in Models → Task model slots."
            : $"{connection.Name} updated.";
        ModelsStatusText.Text = string.Empty;
        RefreshProviderManagementUi();
        UpdateChatModelSummary();
    }

    private void CloseProviderSetupDialog_Click(object sender, RoutedEventArgs e) => CloseProviderSetupDialog();

    private void CloseProviderSetupDialog()
    {
        if (ProviderSetupOverlay is not null) ProviderSetupOverlay.Visibility = Visibility.Collapsed;
        _dialogDefinition = null;
        _dialogExisting = null;
        _dialogPendingModels = null;
        _dialogNameBox = null;
        _dialogDescriptionBox = null;
        _dialogEndpointBox = null;
        _dialogApiKeyBox = null;
        _dialogStatusText = null;
        _dialogTestButton = null;
        _dialogSaveButton = null;
    }

    private void ProviderSetupOverlay_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (ReferenceEquals(sender, e.OriginalSource)) CloseProviderSetupDialog();
    }

    private void ProviderSetupDialog_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
    }

    private void SetDialogStatus(string message, bool isError, bool success = false)
    {
        if (_dialogStatusText is null) return;
        _dialogStatusText.Text = message;
        _dialogStatusText.Foreground = isError
            ? UiBrush("#F2B8B5")
            : success ? UiBrush("#B4E6C8") : UiBrush("#9AA1AD");
    }

    // ---------------------------------------------------------------------
    // Model page: task slots + provider accordions
    // ---------------------------------------------------------------------

    private void RebuildTaskModelSlots()
    {
        if (TaskModelSlotsPanel is null) return;
        TaskModelSlotsPanel.Children.Clear();
        _taskSlotPickers.Clear();
        foreach (AiRole role in ProviderTaskRoles)
            TaskModelSlotsPanel.Children.Add(CreateTaskSlotRow(role));
    }

    private Border CreateTaskSlotRow(AiRole role)
    {
        string title = role switch
        {
            AiRole.Llm => "Primary Reading / Q&A Model",
            AiRole.Embedding => "Document Index / Embedding Model",
            AiRole.Decision => "Structured Decision / Classification Model",
            AiRole.Fast => "Fast / Lightweight Model (optional)",
            _ => role.ToString()
        };
        string description = role switch
        {
            AiRole.Llm => "Answers questions about the open document and runs extraction.",
            AiRole.Embedding => "Embeds document passages for semantic search and chat retrieval.",
            AiRole.Decision => "Optionally scores which retrieved excerpts are relevant before chat answers.",
            AiRole.Fast => "Optional low-latency model for lightweight tasks. Leave as Not set if unused.",
            _ => string.Empty
        };

        var stack = new StackPanel();
        var header = new Grid();
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var titleBlock = new TextBlock
        {
            Text = title,
            Foreground = UiBrush("#E8EAEE"),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(titleBlock, 0);
        header.Children.Add(titleBlock);
        var reset = CreateLinkButton("Reset to default", (_, _) => ResetTaskSlotFromUi(role));
        reset.IsEnabled = !IsTaskSlotAtDefault(role);
        Grid.SetColumn(reset, 1);
        header.Children.Add(reset);
        stack.Children.Add(header);
        stack.Children.Add(new TextBlock
        {
            Text = description,
            Foreground = UiBrush("#9AA1AD"),
            FontSize = 10.5,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 3, 0, 6)
        });

        var picker = new AiModelPicker();
        var options = AiProviderManagement.GetPickerOptions(
            _recentFiles.State,
            role,
            includeOff: role == AiRole.Decision,
            includeNone: role == AiRole.Fast);
        var selected = ResolveTaskSlotOption(role, options);
        picker.SetOptions(options, selected);
        picker.SelectionChanged += (_, option) => OnTaskSlotSelectionChanged(role, option);
        _taskSlotPickers[role] = picker;
        stack.Children.Add(picker);

        string effective = role == AiRole.Decision && !_recentFiles.State.DecisionModelEnabled
            ? "Current: Off"
            : role == AiRole.Fast && string.IsNullOrWhiteSpace(AiConfiguration.Resolve(_recentFiles.State, role).Model)
                ? "Current: Not set (optional)"
                : $"Current: {AiConfiguration.DescribeEffective(_recentFiles.State, role)}";
        stack.Children.Add(new TextBlock
        {
            Text = effective,
            Foreground = UiBrush("#7F8896"),
            FontSize = 10,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 5, 0, 0)
        });

        return new Border
        {
            Background = UiBrush("#22252B"),
            BorderBrush = UiBrush("#343943"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(10, 8, 10, 9),
            Margin = new Thickness(0, 0, 0, 8),
            Child = stack
        };
    }

    private AiModelOption? ResolveTaskSlotOption(AiRole role, IReadOnlyList<AiModelOption> options)
    {
        if (role == AiRole.Decision && !_recentFiles.State.DecisionModelEnabled)
            return options.FirstOrDefault(option => option.IsOff);
        if (role == AiRole.Fast)
        {
            var fast = AiConfiguration.Resolve(_recentFiles.State, AiRole.Fast);
            if (string.IsNullOrWhiteSpace(fast.Model))
                return options.FirstOrDefault(option => option.IsNone);
        }
        var settings = AiConfiguration.GetSettings(_recentFiles.State, role);
        var resolved = AiConfiguration.Resolve(_recentFiles.State, role);
        string model = !string.IsNullOrWhiteSpace(settings.Model) ? settings.Model : resolved.Model;
        if (string.IsNullOrWhiteSpace(model)) return null;
        string connectionId = settings.ConnectionId;
        return options.FirstOrDefault(option => !option.IsOff && !option.IsNone &&
                                                string.Equals(option.Model, model, StringComparison.OrdinalIgnoreCase) &&
                                                (string.IsNullOrWhiteSpace(connectionId) ||
                                                 string.Equals(option.ProviderId, connectionId, StringComparison.OrdinalIgnoreCase)))
               ?? options.FirstOrDefault(option => !option.IsOff && !option.IsNone &&
                                                   string.Equals(option.Model, model, StringComparison.OrdinalIgnoreCase));
    }

    private bool IsTaskSlotAtDefault(AiRole role)
    {
        var state = _recentFiles.State;
        if (role == AiRole.Decision) return !state.DecisionModelEnabled;
        if (role == AiRole.Fast)
            return string.IsNullOrWhiteSpace(state.Fast?.Model) && string.IsNullOrWhiteSpace(state.FastModel);
        string defaultModel = role == AiRole.Llm
            ? ChatModelPresets.RecommendedChatModel
            : ChatModelPresets.RecommendedEmbeddingModel;
        var resolved = AiConfiguration.Resolve(state, role);
        if (resolved.Provider != AiProviders.Ollama) return false;
        if (!string.Equals(resolved.Model, defaultModel, StringComparison.OrdinalIgnoreCase)) return false;
        if (role == AiRole.Embedding && state.Embedding?.Dimensions is int) return false;
        return true;
    }

    private void OnTaskSlotSelectionChanged(AiRole role, AiModelOption? option)
    {
        if (_refreshingProviderUi || option is null) return;
        var state = _recentFiles.State;
        if (role == AiRole.Decision && option.IsOff)
        {
            state.DecisionModelEnabled = false;
            _recentFiles.Save();
            RefreshProviderManagementUi();
            UpdateChatSettingsLabels(state.Chat ?? new ChatSettings());
            return;
        }
        if (role == AiRole.Fast && option.IsNone)
        {
            AiProviderManagement.ResetTaskSlot(state, AiRole.Fast);
            _recentFiles.Save();
            RefreshProviderManagementUi();
            return;
        }
        if (option.IsOff || option.IsNone || string.IsNullOrWhiteSpace(option.ProviderId)) return;

        string previousModel = AiConfiguration.Resolve(state, role).Model;
        AiProviderManagement.AssignModel(state, role, option.ProviderId, option.Model);
        if (role == AiRole.Decision)
        {
            state.DecisionModelEnabled = true;
            state.ChatDecisionModel = option.Model;
        }
        else if (role == AiRole.Embedding)
        {
            state.EmbeddingModel = option.Model;
            state.ChatEmbeddingModel = option.Model;
        }
        else if (role == AiRole.Llm)
        {
            state.ChatModel = option.Model;
        }
        else if (role == AiRole.Fast)
        {
            state.FastModel = option.Model;
        }
        _recentFiles.Save();

        if (role == AiRole.Llm &&
            !string.Equals(previousModel, option.Model, StringComparison.OrdinalIgnoreCase))
        {
            ApplyChatSettings(ChatModelPresets.ForModel(option.Model));
        }
        RefreshProviderManagementUi();
        UpdateChatModelSummary();
    }

    private void ResetTaskSlotFromUi(AiRole role)
    {
        AiProviderManagement.ResetTaskSlot(_recentFiles.State, role);
        if (role == AiRole.Embedding)
        {
            _recentFiles.State.EmbeddingModel = ChatModelPresets.RecommendedEmbeddingModel;
            _recentFiles.State.ChatEmbeddingModel = ChatModelPresets.RecommendedEmbeddingModel;
        }
        else if (role == AiRole.Llm)
        {
            _recentFiles.State.ChatModel = ChatModelPresets.RecommendedChatModel;
        }
        else if (role == AiRole.Decision)
        {
            _recentFiles.State.ChatDecisionModel = string.Empty;
            _recentFiles.State.DecisionModelEnabled = false;
        }
        else if (role == AiRole.Fast)
        {
            _recentFiles.State.FastModel = string.Empty;
        }
        _recentFiles.Save();
        RefreshProviderManagementUi();
        UpdateChatModelSummary();
    }

    private void ResetAiRolesToDefaults()
    {
        var state = _recentFiles.State;
        AiProviderManagement.EnsureInitialized(state);
        var ollama = AiProviderManagement.EnsureOllamaConnection(state, AiProviderRegistry.DefaultOllamaEndpoint);
        ollama.Endpoint = AiProviderRegistry.DefaultOllamaEndpoint;
        AiProviderManagement.UpsertConnection(state, ollama);
        AiProviderManagement.AssignModel(state, AiRole.Llm, ollama.Id, ChatModelPresets.RecommendedChatModel);
        AiProviderManagement.AssignModel(state, AiRole.Embedding, ollama.Id, ChatModelPresets.RecommendedEmbeddingModel);
        AiProviderManagement.ResetTaskSlot(state, AiRole.Decision);
        AiProviderManagement.ResetTaskSlot(state, AiRole.Fast);
        state.Embedding.Dimensions = null;
        state.FastModel = string.Empty;
        state.ChatDecisionModel = string.Empty;
        state.DecisionModelEnabled = false;
        state.OllamaEndpoint = AiProviderRegistry.DefaultOllamaEndpoint;
    }

    private void RebuildProviderModels()
    {
        if (ProviderModelsPanel is null) return;
        ProviderModelsPanel.Children.Clear();
        foreach (var view in AiProviderManagement.GetConfiguredProviders(_recentFiles.State))
            ProviderModelsPanel.Children.Add(CreateProviderModelAccordion(view));
    }

    private Border CreateProviderModelAccordion(AiConfiguredProvider view)
    {
        var connection = view.Connection;
        bool expanded = _expandedModelProviders.Contains(connection.Id);
        var entries = AiProviderManagement.GetModelEntries(_recentFiles.State, view);
        int visibleCount = entries.Count(entry => entry.IsEnabled);
        var (status, _) = GetProviderStatus(view);
        string baseCountText = $"  {visibleCount}/{entries.Count} visible";

        var stack = new StackPanel();
        var headerContent = new Grid();
        headerContent.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerContent.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerContent.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var icon = CreateProviderIcon(view.Definition.IconGlyph, 26);
        Grid.SetColumn(icon, 0);
        headerContent.Children.Add(icon);

        var titleRow = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(9, 0, 8, 0) };
        titleRow.Children.Add(new TextBlock
        {
            Text = view.Definition.Name,
            Foreground = UiBrush("#E8EAEE"),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 7, 0)
        });
        titleRow.Children.Add(CreatePill(view.SourceBadge, SourceBadgeColors(view.SourceBadge)));
        titleRow.Children.Add(new Border { Width = 5 });
        titleRow.Children.Add(CreatePill(status, StatusBadgeColors(status)));
        var countText = new TextBlock
        {
            Text = baseCountText,
            Foreground = UiBrush("#9AA1AD"),
            FontSize = 10.5,
            VerticalAlignment = VerticalAlignment.Center
        };
        titleRow.Children.Add(countText);
        Grid.SetColumn(titleRow, 1);
        headerContent.Children.Add(titleRow);

        var chevron = new TextBlock
        {
            Text = expanded ? "▴" : "▾",
            Foreground = UiBrush("#9AA1AD"),
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(chevron, 2);
        headerContent.Children.Add(chevron);

        var headerButton = CreateFlatClickButton(headerContent, () =>
        {
            if (!_expandedModelProviders.Remove(connection.Id))
                _expandedModelProviders.Add(connection.Id);
            RebuildProviderModels();
        });
        stack.Children.Add(headerButton);

        if (expanded)
        {
            stack.Children.Add(new Border { Height = 1, Background = UiBrush("#343943"), Margin = new Thickness(0, 8, 0, 7) });
            if (entries.Count == 0)
            {
                stack.Children.Add(UiHint("No models are known for this provider yet. Refresh models or add a custom model ID below."));
            }
            else
            {
                var modelRows = new List<(AiProviderModelEntry Entry, FrameworkElement Row)>();
                var rowsPanel = new StackPanel();
                foreach (var entry in entries)
                {
                    var row = CreateModelVisibilityRow(view, entry);
                    modelRows.Add((entry, row));
                    rowsPanel.Children.Add(row);
                }

                var noMatchesHint = UiHint(string.Empty);
                noMatchesHint.Visibility = Visibility.Collapsed;
                noMatchesHint.Margin = new Thickness(2, 4, 2, 6);

                bool useRegex = _providerModelRegexProviders.Contains(connection.Id);
                var searchBox = new TextBox
                {
                    Style = (Style)FindResource("ChromeInputStyle"),
                    Height = 30,
                    Padding = new Thickness(9, 4, 8, 4),
                    FontSize = 12,
                    Margin = new Thickness(0),
                    Text = _providerModelQueries.TryGetValue(connection.Id, out var savedQuery) ? savedQuery : string.Empty,
                    ToolTip = "Filter this provider's models by name or capability (Esc clears)"
                };
                var searchPlaceholder = new TextBlock
                {
                    Text = $"Search {entries.Count} model{(entries.Count == 1 ? string.Empty : "s")}…",
                    Foreground = UiBrush("#7E8794"),
                    FontSize = 12,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(10, 0, 0, 0),
                    IsHitTestVisible = false,
                    Visibility = string.IsNullOrEmpty(searchBox.Text) ? Visibility.Visible : Visibility.Collapsed
                };
                var regexToggle = new ToggleButton
                {
                    Style = (Style)FindResource("IconToggleStyle"),
                    Width = 30,
                    Height = 30,
                    Margin = new Thickness(6, 0, 0, 0),
                    IsChecked = useRegex,
                    Content = new TextBlock { Text = ".*", FontSize = 11.5, FontFamily = new FontFamily("Consolas") },
                    ToolTip = "Use regular expression (case-insensitive), e.g. ^gpt-4|claude"
                };
                var searchHost = new Grid();
                searchHost.Children.Add(searchBox);
                searchHost.Children.Add(searchPlaceholder);

                var searchRow = new Grid();
                searchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                searchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                Grid.SetColumn(searchHost, 0);
                Grid.SetColumn(regexToggle, 1);
                searchRow.Children.Add(searchHost);
                searchRow.Children.Add(regexToggle);

                void ApplyFilter()
                {
                    string raw = searchBox.Text;
                    bool hasQuery = raw.Trim().Length > 0;
                    searchPlaceholder.Text = useRegex
                        ? $"Regex search {entries.Count} model{(entries.Count == 1 ? string.Empty : "s")}…"
                        : $"Search {entries.Count} model{(entries.Count == 1 ? string.Empty : "s")}…";
                    searchPlaceholder.Visibility = searchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
                    if (raw.Length == 0)
                        _providerModelQueries.Remove(connection.Id);
                    else
                        _providerModelQueries[connection.Id] = raw;

                    string query = useRegex ? raw : raw.Trim();
                    Regex? pattern = null;
                    if (hasQuery && useRegex)
                    {
                        try
                        {
                            pattern = new Regex(query, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));
                        }
                        catch (ArgumentException ex)
                        {
                            noMatchesHint.Text = $"Invalid regular expression: {ex.Message}";
                            noMatchesHint.Visibility = Visibility.Visible;
                            foreach (var (_, row) in modelRows) row.Visibility = Visibility.Visible;
                            countText.Text = baseCountText;
                            return;
                        }
                    }

                    int matches = 0;
                    foreach (var (entry, row) in modelRows)
                    {
                        bool match;
                        if (!hasQuery)
                            match = true;
                        else if (pattern is not null)
                            match = MatchesRegex(pattern, entry);
                        else
                            match = entry.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                                entry.Capabilities.Any(capability => capability.Contains(query, StringComparison.OrdinalIgnoreCase));
                        row.Visibility = match ? Visibility.Visible : Visibility.Collapsed;
                        if (match) matches++;
                    }
                    noMatchesHint.Text = useRegex
                        ? $"No models match regex \"{query}\"."
                        : $"No models match \"{query}\".";
                    noMatchesHint.Visibility = hasQuery && matches == 0 ? Visibility.Visible : Visibility.Collapsed;
                    countText.Text = hasQuery
                        ? $"{baseCountText} · {matches} match{(matches == 1 ? string.Empty : "es")}"
                        : baseCountText;
                }

                static bool MatchesRegex(Regex pattern, AiProviderModelEntry entry)
                {
                    try
                    {
                        return pattern.IsMatch(entry.Name) || entry.Capabilities.Any(pattern.IsMatch);
                    }
                    catch (RegexMatchTimeoutException)
                    {
                        return false;
                    }
                }

                searchBox.TextChanged += (_, _) => ApplyFilter();
                searchBox.KeyDown += (_, e) =>
                {
                    if (e.Key == Key.Escape && searchBox.Text.Length > 0)
                    {
                        searchBox.Text = string.Empty;
                        e.Handled = true;
                    }
                };
                regexToggle.Checked += (_, _) =>
                {
                    useRegex = true;
                    _providerModelRegexProviders.Add(connection.Id);
                    ApplyFilter();
                };
                regexToggle.Unchecked += (_, _) =>
                {
                    useRegex = false;
                    _providerModelRegexProviders.Remove(connection.Id);
                    ApplyFilter();
                };

                stack.Children.Add(searchRow);
                stack.Children.Add(noMatchesHint);
                stack.Children.Add(rowsPanel);
                ApplyFilter();
            }

            if (entries.Count > 0)
            {
                var allOff = CreateLinkButton("Turn all off", (_, _) => HideAllModelsForProviderFromUi(view));
                allOff.HorizontalAlignment = HorizontalAlignment.Left;
                allOff.Margin = new Thickness(0, 4, 0, 2);
                allOff.ToolTip = "Hide every model from this provider in one click (models in use stay visible)";
                stack.Children.Add(allOff);
            }

            var addRow = new Grid { Margin = new Thickness(0, 8, 0, 0) };
            addRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            addRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var addBox = CreateDialogTextBox(string.Empty, "Add a model ID, e.g. llama3.2:3b or vendor/model");
            addBox.MinHeight = 30;
            addBox.Margin = new Thickness(0);
            Grid.SetColumn(addBox, 0);
            addRow.Children.Add(addBox);
            var addButton = CreateSmallPillButton("+ Add custom model", (_, _) => AddCustomModelToProvider(view, addBox.Text));
            addButton.Margin = new Thickness(6, 0, 0, 0);
            Grid.SetColumn(addButton, 1);
            addRow.Children.Add(addButton);
            addBox.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Enter)
                {
                    AddCustomModelToProvider(view, addBox.Text);
                    e.Handled = true;
                }
            };
            stack.Children.Add(addRow);
        }

        return new Border
        {
            Background = UiBrush("#282B31"),
            BorderBrush = UiBrush("#363B45"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 0, 0, 6),
            Child = stack
        };
    }

    private FrameworkElement CreateModelVisibilityRow(AiConfiguredProvider view, AiProviderModelEntry entry)
    {
        var grid = new Grid { Margin = new Thickness(2, 2, 2, 2) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var row = new WrapPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(new TextBlock
        {
            Text = entry.Name,
            Foreground = UiBrush("#E2E6EC"),
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0)
        });
        if (entry.IsCustom)
            row.Children.Add(CreatePill("Custom", ("#3A2F48", "#D6BFF0")));
        if (entry.Capabilities.Count > 0)
        {
            row.Children.Add(new TextBlock
            {
                Text = string.Join(" · ", entry.Capabilities),
                Foreground = UiBrush("#7F8896"),
                FontSize = 9.8,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(6, 0, 0, 0)
            });
        }
        info.Children.Add(row);
        Grid.SetColumn(info, 0);
        grid.Children.Add(info);

        var toggle = new CheckBox
        {
            Content = "Show",
            IsChecked = entry.IsEnabled,
            Style = (Style)FindResource("SettingsCheckBoxStyle"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0),
            ToolTip = entry.IsEnabled ? "Visible in Provider / Model pickers" : "Hidden from pickers"
        };
        toggle.Click += (_, _) => ToggleModelVisibility(view, entry.Name, toggle.IsChecked == true, toggle);
        Grid.SetColumn(toggle, 1);
        grid.Children.Add(toggle);

        return new Border
        {
            Background = UiBrush("#22252B"),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(8, 5, 6, 5),
            Margin = new Thickness(0, 0, 0, 4),
            Child = grid
        };
    }

    private (int Hidden, int KeptInUse) HideAllModelsForProvider(AiConfiguredProvider view)
    {
        var state = _recentFiles.State;
        var entries = AiProviderManagement.GetModelEntries(state, view);
        var inUse = AiProviderManagement.GetModelsInUseByConnection(state, view.Connection, view.Definition);
        int hidden = 0;
        int keptInUse = 0;
        foreach (var entry in entries)
        {
            if (!entry.IsEnabled) continue;
            if (inUse.Contains(entry.Name))
            {
                keptInUse++;
                continue;
            }
            if (!view.Connection.DisabledModels.Contains(entry.Name, StringComparer.OrdinalIgnoreCase))
            {
                view.Connection.DisabledModels.Add(entry.Name);
                hidden++;
            }
        }
        view.Connection.Normalize();
        return (hidden, keptInUse);
    }

    private void HideAllModelsForProviderFromUi(AiConfiguredProvider view)
    {
        var (hidden, keptInUse) = HideAllModelsForProvider(view);
        _recentFiles.Save();
        string providerName = view.Definition.Name;
        if (hidden == 0 && keptInUse == 0)
            ModelsStatusText.Text = $"{providerName}: all models are already off.";
        else if (keptInUse > 0)
            ModelsStatusText.Text = $"{providerName}: turned off {hidden} model{(hidden == 1 ? string.Empty : "s")}. {keptInUse} in-use model{(keptInUse == 1 ? string.Empty : "s")} kept visible.";
        else
            ModelsStatusText.Text = $"{providerName}: turned off all {hidden} visible model{(hidden == 1 ? string.Empty : "s")}.";
        RefreshProviderManagementUi();
    }

    private void HideAllModels_Click(object sender, RoutedEventArgs e)
    {
        int hidden = 0;
        int keptInUse = 0;
        foreach (var view in AiProviderManagement.GetConfiguredProviders(_recentFiles.State))
        {
            var result = HideAllModelsForProvider(view);
            hidden += result.Hidden;
            keptInUse += result.KeptInUse;
        }
        _recentFiles.Save();
        if (hidden == 0 && keptInUse == 0)
            ModelsStatusText.Text = "All models are already turned off.";
        else if (keptInUse > 0)
            ModelsStatusText.Text = $"Turned off {hidden} model{(hidden == 1 ? string.Empty : "s")}. {keptInUse} in-use model{(keptInUse == 1 ? string.Empty : "s")} kept visible because they are assigned to task slots.";
        else
            ModelsStatusText.Text = $"Turned off all {hidden} visible model{(hidden == 1 ? string.Empty : "s")}. Enable models individually or add custom model IDs.";
        RefreshProviderManagementUi();
    }

    private void ToggleModelVisibility(AiConfiguredProvider view, string modelName, bool visible, CheckBox toggle)
    {
        if (_refreshingProviderUi) return;
        var connection = view.Connection;
        if (!visible)
        {
            var inUseBy = ProviderTaskRoles
                .Where(role =>
                {
                    var state = _recentFiles.State;
                    var settings = AiConfiguration.GetSettings(state, role);
                    var resolved = AiConfiguration.Resolve(state, role);
                    if (string.IsNullOrWhiteSpace(resolved.Model) ||
                        !string.Equals(resolved.Model, modelName, StringComparison.OrdinalIgnoreCase))
                        return false;
                    if (string.Equals(settings.ConnectionId, connection.Id, StringComparison.OrdinalIgnoreCase))
                        return true;
                    // Roles without an explicit assignment use the built-in local Ollama connection.
                    return string.IsNullOrWhiteSpace(settings.ConnectionId) &&
                           view.Definition.RuntimeProvider == AiProviders.Ollama &&
                           string.Equals(connection.Id, AiProviderRegistry.OllamaId, StringComparison.OrdinalIgnoreCase);
                })
                .Select(RoleDisplayName)
                .ToList();
            if (inUseBy.Count > 0)
            {
                ModelsStatusText.Text = $"“{modelName}” is currently used by {string.Join(" / ", inUseBy)}. Reassign or reset that task slot before hiding it.";
                toggle.IsChecked = true;
                return;
            }
            if (!connection.DisabledModels.Contains(modelName, StringComparer.OrdinalIgnoreCase))
                connection.DisabledModels.Add(modelName);
            ModelsStatusText.Text = $"“{modelName}” hidden from pickers.";
        }
        else
        {
            connection.DisabledModels.RemoveAll(item => string.Equals(item, modelName, StringComparison.OrdinalIgnoreCase));
            ModelsStatusText.Text = $"“{modelName}” is now visible in pickers.";
        }
        connection.Normalize();
        _recentFiles.Save();
        RefreshProviderManagementUi();
    }

    private void AddCustomModelToProvider(AiConfiguredProvider view, string? rawModel)
    {
        string model = (rawModel ?? string.Empty).Trim();
        if (model.Length == 0)
        {
            ModelsStatusText.Text = "Enter a model ID to add.";
            return;
        }
        var connection = view.Connection;
        if (!connection.CustomModels.Contains(model, StringComparer.OrdinalIgnoreCase))
            connection.CustomModels.Add(model);
        connection.DisabledModels.RemoveAll(item => string.Equals(item, model, StringComparison.OrdinalIgnoreCase));
        connection.Normalize();
        _recentFiles.Save();
        ModelsStatusText.Text = $"Added custom model “{model}” to {view.Definition.Name}.";
        RefreshProviderManagementUi();
    }

    private void RebuildStructuredDecisionSection()
    {
        if (StructuredDecisionModelPanel is null) return;
        StructuredDecisionModelPanel.Children.Clear();
        _structuredDecisionPicker = null;

        var header = new Grid();
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.Children.Add(new TextBlock
        {
            Text = "Decision / classification model",
            Foreground = UiBrush("#E8EAEE"),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        });
        var reset = CreateLinkButton("Reset to Off", (_, _) => ResetTaskSlotFromUi(AiRole.Decision));
        reset.IsEnabled = _recentFiles.State.DecisionModelEnabled;
        Grid.SetColumn(reset, 1);
        header.Children.Add(reset);
        StructuredDecisionModelPanel.Children.Add(header);
        StructuredDecisionModelPanel.Children.Add(new TextBlock
        {
            Text = "Choose a decision model, or leave Off to disable structured scoring. Local / cloud Ollama uses System One, Google uses the Decisions API, and OpenAI-compatible providers score with JSON structured output.",
            Foreground = UiBrush("#9AA1AD"),
            FontSize = 10.5,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 3, 0, 6)
        });

        var options = AiProviderManagement.GetPickerOptions(
            _recentFiles.State,
            AiRole.Decision,
            includeOff: true);
        var picker = new AiModelPicker();
        picker.SetOptions(options, ResolveTaskSlotOption(AiRole.Decision, options));
        picker.SelectionChanged += (_, option) => OnTaskSlotSelectionChanged(AiRole.Decision, option);
        _structuredDecisionPicker = picker;
        StructuredDecisionModelPanel.Children.Add(picker);
    }

    private void OpenModelsTab_Click(object sender, RoutedEventArgs e)
    {
        _activeSettingsTab = "Models";
        OpenSettingsPage();
        SettingsTabModels.IsChecked = true;
    }

    private async void RefreshAllProviderModels_Click(object sender, RoutedEventArgs e)
    {
        await RefreshAllProvidersInternalAsync();
    }

    private async Task<List<string>> RefreshAllProvidersInternalAsync()
    {
        if (ProviderSetupStatusText is not null) ProviderSetupStatusText.Text = "Testing connected providers and refreshing model lists…";
        if (ModelsStatusText is not null) ModelsStatusText.Text = "Refreshing models…";
        if (RefreshModelsButton is not null) RefreshModelsButton.IsEnabled = false;
        if (RefreshProvidersButton is not null) RefreshProvidersButton.IsEnabled = false;
        var errors = new List<string>();
        try
        {
            var views = AiProviderManagement.GetConfiguredProviders(_recentFiles.State);
            var tasks = views.Select(async view =>
            {
                var result = await AiProviderManagement.RefreshProviderModelsAsync(_recentFiles.State, view.Connection.Id);
                return (view, result);
            }).ToList();
            var results = await Task.WhenAll(tasks);
            int modelsFound = 0;
            foreach (var (view, result) in results)
            {
                if (result.Success)
                {
                    _providerRuntimeStatus[view.Connection.Id] = ("Connected", result.Message);
                    modelsFound += result.Models.Count;
                }
                else
                {
                    _providerRuntimeStatus[view.Connection.Id] = ("Unreachable", result.Message);
                    errors.Add($"{view.Definition.Name}: {result.Message}");
                }
            }
            _recentFiles.Save();
            string summary = errors.Count == 0
                ? $"Provider check finished: {modelsFound} model{(modelsFound == 1 ? string.Empty : "s")} discovered across {views.Count} connected provider{(views.Count == 1 ? string.Empty : "s")}."
                : $"Provider check found {errors.Count} issue{(errors.Count == 1 ? string.Empty : "s")}: {string.Join(" · ", errors)}";
            if (ModelsStatusText is not null) ModelsStatusText.Text = summary;
            if (ProviderSetupStatusText is not null) ProviderSetupStatusText.Text = summary;
        }
        finally
        {
            if (RefreshModelsButton is not null) RefreshModelsButton.IsEnabled = true;
            if (RefreshProvidersButton is not null) RefreshProvidersButton.IsEnabled = true;
        }
        RefreshProviderManagementUi();
        return errors;
    }

    // ---------------------------------------------------------------------
    // Unified chat / search pickers
    // ---------------------------------------------------------------------

    private void RefreshChatPickers()
    {
        bool previous = _suppressChatModelPresetApply;
        _suppressChatModelPresetApply = true;
        try
        {
            var state = _recentFiles.State;
            var llmOptions = AiProviderManagement.GetPickerOptions(state, AiRole.Llm);
            ChatModelPicker.SetOptions(llmOptions, ResolveTaskSlotOption(AiRole.Llm, llmOptions));

            var embeddingOptions = AiProviderManagement.GetPickerOptions(state, AiRole.Embedding);
            var embeddingSelected = ResolveTaskSlotOption(AiRole.Embedding, embeddingOptions);
            ChatEmbeddingPicker.SetOptions(embeddingOptions, embeddingSelected);
            if (EmbeddingModelPicker is not null)
                EmbeddingModelPicker.SetOptions(embeddingOptions, embeddingSelected);

            var decisionOptions = AiProviderManagement.GetPickerOptions(state, AiRole.Decision, includeOff: true);
            var decisionSelected = ResolveTaskSlotOption(AiRole.Decision, decisionOptions);
            ChatDecisionPicker.SetOptions(decisionOptions, decisionSelected);
            if (_structuredDecisionPicker is not null)
                _structuredDecisionPicker.SetOptions(decisionOptions, decisionSelected);
        }
        finally
        {
            _suppressChatModelPresetApply = previous;
        }
    }

    private void SyncProviderPickersFromResolved(
        AiRuntimeConfig llm, AiRuntimeConfig embedding, AiRuntimeConfig decision)
    {
        RefreshChatPickers();
    }

    private void ChatModelPicker_SelectionChanged(object sender, AiModelOption? option)
    {
        if (_suppressChatModelPresetApply || _refreshingProviderUi || !IsLoaded || option is null) return;
        if (option.IsOff || option.IsNone || string.IsNullOrWhiteSpace(option.ProviderId)) return;
        var state = _recentFiles.State;
        string previousModel = AiConfiguration.Resolve(state, AiRole.Llm).Model;
        AiProviderManagement.AssignModel(state, AiRole.Llm, option.ProviderId, option.Model);
        state.ChatModel = option.Model;
        _recentFiles.Save();
        if (!string.Equals(previousModel, option.Model, StringComparison.OrdinalIgnoreCase))
            ApplyChatSettings(ChatModelPresets.ForModel(option.Model));
        RefreshProviderManagementUi();
        UpdateChatModelSummary();
    }

    private void ChatEmbeddingPicker_SelectionChanged(object sender, AiModelOption? option)
    {
        if (_suppressChatModelPresetApply || _refreshingProviderUi || !IsLoaded || option is null) return;
        if (option.IsOff || option.IsNone || string.IsNullOrWhiteSpace(option.ProviderId)) return;
        ApplyEmbeddingOption(option);
    }

    private void EmbeddingModelPicker_SelectionChanged(object sender, AiModelOption? option)
    {
        if (_refreshingProviderUi || !IsLoaded || option is null) return;
        if (option.IsOff || option.IsNone || string.IsNullOrWhiteSpace(option.ProviderId)) return;
        ApplyEmbeddingOption(option);
    }

    private void ApplyEmbeddingOption(AiModelOption option)
    {
        var state = _recentFiles.State;
        AiProviderManagement.AssignModel(state, AiRole.Embedding, option.ProviderId, option.Model);
        state.EmbeddingModel = option.Model;
        state.ChatEmbeddingModel = option.Model;
        _recentFiles.Save();
        RefreshProviderManagementUi();
    }

    private void ChatDecisionPicker_SelectionChanged(object sender, AiModelOption? option)
    {
        if (_suppressChatModelPresetApply || _refreshingProviderUi || !IsLoaded || option is null) return;
        ApplyDecisionOption(option);
    }

    private void ApplyDecisionOption(AiModelOption option)
    {
        var state = _recentFiles.State;
        if (option.IsOff)
        {
            state.DecisionModelEnabled = false;
        }
        else if (!option.IsNone && !string.IsNullOrWhiteSpace(option.ProviderId))
        {
            AiProviderManagement.AssignModel(state, AiRole.Decision, option.ProviderId, option.Model);
            state.DecisionModelEnabled = true;
            state.ChatDecisionModel = option.Model;
        }
        _recentFiles.Save();
        RefreshProviderManagementUi();
        UpdateChatSettingsLabels(state.Chat ?? new ChatSettings());
    }

    private void SelectDecisionModelOption(string selection)
    {
        bool previous = _suppressChatModelPresetApply;
        _suppressChatModelPresetApply = true;
        try
        {
            if (string.IsNullOrWhiteSpace(selection) ||
                string.Equals(selection, DecisionFilterOff, StringComparison.OrdinalIgnoreCase))
            {
                ChatDecisionPicker?.SelectOff();
                _structuredDecisionPicker?.SelectOff();
            }
            else
            {
                ChatDecisionPicker?.SelectModel(selection);
                _structuredDecisionPicker?.SelectModel(selection);
            }
        }
        finally
        {
            _suppressChatModelPresetApply = previous;
        }
    }

    private void SyncQuickDecisionCombo(string selection)
    {
        SelectDecisionModelOption(selection);
    }

    private void ApplyDecisionModelSelection(string selection)
    {
        if (string.IsNullOrWhiteSpace(selection)) selection = DecisionFilterOff;
        bool enabled = !string.Equals(selection, DecisionFilterOff, StringComparison.OrdinalIgnoreCase);
        _recentFiles.State.DecisionModelEnabled = enabled;
        if (enabled)
        {
            _recentFiles.State.ChatDecisionModel = selection;
            AiConfiguration.GetSettings(_recentFiles.State, AiRole.Decision).Model = selection;
        }
        _suppressChatModelPresetApply = true;
        try
        {
            SelectDecisionModelOption(selection);
        }
        finally
        {
            _suppressChatModelPresetApply = false;
        }
        _recentFiles.Save();
        RefreshProviderManagementUi();
        UpdateChatSettingsLabels(_recentFiles.State.Chat ?? new ChatSettings());
    }

    // ---------------------------------------------------------------------
    // Embedding dimensions + UI helpers
    // ---------------------------------------------------------------------

    private void EmbeddingDimensionsBox_LostFocus(object sender, RoutedEventArgs e) => CommitEmbeddingDimensionsBox();

    private void EmbeddingDimensionsBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        CommitEmbeddingDimensionsBox();
        e.Handled = true;
    }

    private void CommitEmbeddingDimensionsBox()
    {
        if (SetEmbeddingDimensionsBox is null) return;
        string text = SetEmbeddingDimensionsBox.Text.Trim();
        int? dims = null;
        if (text.Length > 0)
        {
            if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) ||
                parsed < 1 || parsed > 32_768)
            {
                ModelsStatusText.Text = "Embedding dimensions must be a whole number between 1 and 32768, or blank for provider default.";
                int? current = AiConfiguration.GetSettings(_recentFiles.State, AiRole.Embedding).Dimensions;
                SetEmbeddingDimensionsBox.Text = current?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
                return;
            }
            dims = parsed;
        }
        var settings = AiConfiguration.GetSettings(_recentFiles.State, AiRole.Embedding);
        if (settings.Dimensions == dims) return;
        settings.Dimensions = dims;
        settings.Normalize();
        _recentFiles.Save();
        ModelsStatusText.Text = dims is null
            ? "Embedding dimensions reset to the provider / model default."
            : $"Embedding output dimensions set to {dims}.";
        RefreshProviderManagementUi();
    }

    private static string RoleDisplayName(AiRole role) => role switch
    {
        AiRole.Llm => "Primary Reading / Q&A",
        AiRole.Embedding => "Document Index",
        AiRole.Decision => "Structured Decision",
        AiRole.Fast => "Fast / Lightweight",
        _ => role.ToString()
    };

    private Border CreateProviderIcon(string? glyph, double size)
    {
        return new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(size * 0.28),
            Background = UiBrush("#2C3441"),
            BorderBrush = UiBrush("#3D4758"),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(glyph) ? "◇" : glyph,
                Foreground = UiBrush("#A9C2E3"),
                FontSize = size * 0.43,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
    }

    private static (string Background, string Foreground) SourceBadgeColors(string source) => source switch
    {
        "Local" => ("#2C3A2F", "#B9E0C0"),
        "Environment" => ("#3E3324", "#EFCFA0"),
        "Custom" => ("#3A2F48", "#D6BFF0"),
        _ => ("#2E3A4D", "#B9CEF0")
    };

    private static (string Background, string Foreground) StatusBadgeColors(string status) => status switch
    {
        "Unreachable" => ("#552D2D", "#F2B8B5"),
        "Key missing" => ("#55451F", "#F0D58C"),
        _ => ("#204A35", "#B4E6C8")
    };

    private static Border CreatePill(string text, (string Background, string Foreground) colors)
    {
        return new Border
        {
            Background = UiBrush(colors.Background),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(6, 1.5, 6, 1.5),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = text,
                Foreground = UiBrush(colors.Foreground),
                FontSize = 9.5,
                FontWeight = FontWeights.SemiBold
            }
        };
    }

    private static TextBlock UiHint(string text) => new()
    {
        Text = text,
        Foreground = UiBrush("#9AA1AD"),
        FontSize = 10.8,
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(0, 2, 0, 2)
    };

    private static TextBlock UiFieldLabel(string text) => new()
    {
        Text = text,
        Foreground = UiBrush("#E8EAEE"),
        FontSize = 11.5,
        FontWeight = FontWeights.SemiBold,
        Margin = new Thickness(0, 0, 0, 4)
    };

    private static FrameworkElement UiSpacer(double height) => new Border { Height = height };

    private static TextBox CreateDialogTextBox(string value, string tooltip) => new()
    {
        Text = value,
        ToolTip = tooltip,
        Background = UiBrush("#22242A"),
        Foreground = UiBrush("#E8EAEE"),
        CaretBrush = UiBrush("#E8EAEE"),
        SelectionBrush = UiBrush("#4E6C93"),
        BorderBrush = UiBrush("#3A3E46"),
        BorderThickness = new Thickness(1),
        Padding = new Thickness(7, 6, 7, 6),
        FontSize = 12,
        Margin = new Thickness(0, 0, 0, 0)
    };

    private Button CreateLinkButton(string content, RoutedEventHandler click)
    {
        var button = new Button
        {
            Content = content,
            Style = (Style)FindResource("LinkButtonStyle")
        };
        button.Click += click;
        return button;
    }

    private Button CreateSmallPillButton(string content, RoutedEventHandler click)
    {
        var button = new Button
        {
            Content = content,
            Style = (Style)FindResource("PresetButtonStyle"),
            Padding = new Thickness(10, 4, 10, 4),
            FontSize = 11.2
        };
        button.Click += click;
        return button;
    }

    private Button CreateFlatClickButton(object content, Action click)
    {
        var button = new Button
        {
            Content = content,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Foreground = UiBrush("#E8EAEE"),
            Cursor = Cursors.Hand,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(0),
            Template = CreateFlatContentTemplate()
        };
        button.Click += (_, _) => click();
        return button;
    }

    private static ControlTemplate CreateFlatContentTemplate()
    {
        var border = new FrameworkElementFactory(typeof(Border));
        border.Name = "Bd";
        border.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(5));
        border.SetValue(Border.PaddingProperty, new Thickness(2));
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Stretch);
        border.AppendChild(presenter);
        var template = new ControlTemplate(typeof(Button)) { VisualTree = border };
        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BackgroundProperty, UiBrush("#30333A"), "Bd"));
        template.Triggers.Add(hover);
        return template;
    }

    private static SolidColorBrush UiBrush(string hex) =>
        new((Color)ColorConverter.ConvertFromString(hex));
}
