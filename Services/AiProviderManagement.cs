using System.Diagnostics;
using System.Net.Http;
using SnappyPdfViewer.Models;

namespace SnappyPdfViewer.Services;

/// <summary>A connected provider flattened for UI rendering.</summary>
public sealed record AiConfiguredProvider(
    AiProviderConnection Connection,
    AiProviderDefinition Definition,
    string SourceBadge,
    string Endpoint,
    string ApiKey,
    bool HasStoredKey,
    string? EnvironmentKey);

/// <summary>A model row shown inside a provider accordion on the Models page.</summary>
public sealed record AiProviderModelEntry(
    string Name,
    bool IsCustom,
    bool IsEnabled,
    IReadOnlyList<string> Capabilities);

/// <summary>Outcome of a Test Connection request, including discovered models on success.</summary>
public sealed record AiProviderTestResult(
    bool Success,
    int LatencyMs,
    string Message,
    IReadOnlyList<AiModelDescriptor> Models);

public sealed class AiProviderRefreshResult
{
    public int ProviderCount { get; set; }
    public int ModelCount { get; set; }
    public bool AnySucceeded { get; set; }
    public List<string> Errors { get; } = new();
}

/// <summary>
/// Bridges the provider registry/connection store with persisted role settings.
/// Kept backward compatible: legacy per-role settings are migrated into connections on first load.
/// </summary>
public static class AiProviderManagement
{
    private static readonly AiRole[] AllRoles = { AiRole.Llm, AiRole.Embedding, AiRole.Decision, AiRole.Fast };
    private static readonly HttpClient ProbeClient = new() { Timeout = TimeSpan.FromSeconds(20) };

    public static void NormalizeState(ViewerState state)
    {
        state.ProviderConnections ??= new();
        foreach (var connection in state.ProviderConnections) connection.Normalize();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        state.ProviderConnections = state.ProviderConnections
            .Where(connection => !string.IsNullOrWhiteSpace(connection.Id) && seen.Add(connection.Id))
            .ToList();
        state.Llm ??= new AiProviderSettings();
        state.Embedding ??= new AiProviderSettings();
        state.Decision ??= new AiProviderSettings();
        state.Fast ??= new AiProviderSettings();
        state.Llm.Normalize();
        state.Embedding.Normalize();
        state.Decision.Normalize();
        state.Fast.Normalize();
        state.FastModel = (state.FastModel ?? string.Empty).Trim();
        foreach (var connection in state.ProviderConnections)
        {
            if (!connection.ModelVisibilityInitialized)
                InitializeModelVisibility(state, connection);
        }
    }

    /// <summary>
    /// Seeds default model visibility. Discovered/default models start hidden from pickers;
    /// models currently in use and user-added custom model IDs stay visible.
    /// </summary>
    private static void InitializeModelVisibility(ViewerState state, AiProviderConnection connection)
    {
        var definition = AiProviderRegistry.GetDefinition(connection);
        var inUse = GetModelsInUseByConnection(state, connection, definition);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var descriptor in GetDescriptors(connection, definition))
        {
            if (!string.IsNullOrWhiteSpace(descriptor.Name))
                names.Add(descriptor.Name.Trim());
        }
        foreach (var role in AllRoles)
        {
            var settings = AiConfiguration.GetSettings(state, role);
            if (IdEquals(settings.ConnectionId, connection.Id) && !string.IsNullOrWhiteSpace(settings.Model))
                names.Add(settings.Model.Trim());
        }
        foreach (string name in names)
        {
            if (inUse.Contains(name)) continue;
            if (connection.CustomModels.Contains(name, StringComparer.OrdinalIgnoreCase)) continue;
            if (!connection.DisabledModels.Contains(name, StringComparer.OrdinalIgnoreCase))
                connection.DisabledModels.Add(name);
        }
        connection.ModelVisibilityInitialized = true;
    }

    /// <summary>
    /// Applies off-by-default visibility to models that were newly discovered since
    /// <paramref name="previousModelNames"/>. Existing enabled choices are preserved.
    /// </summary>
    public static void ApplyVisibilityToNewModels(
        ViewerState state, AiProviderConnection connection, IEnumerable<string>? previousModelNames)
    {
        if (!connection.ModelVisibilityInitialized)
        {
            InitializeModelVisibility(state, connection);
            return;
        }
        var previous = new HashSet<string>(
            previousModelNames ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        var definition = AiProviderRegistry.GetDefinition(connection);
        var inUse = GetModelsInUseByConnection(state, connection, definition);
        foreach (var entry in connection.CachedModels)
        {
            string name = entry.Name;
            if (string.IsNullOrWhiteSpace(name)) continue;
            if (previous.Contains(name)) continue;
            if (inUse.Contains(name)) continue;
            if (connection.CustomModels.Contains(name, StringComparer.OrdinalIgnoreCase)) continue;
            if (!connection.DisabledModels.Contains(name, StringComparer.OrdinalIgnoreCase))
                connection.DisabledModels.Add(name);
        }
    }

    /// <summary>Model IDs currently assigned to task slots and owned by this connection.</summary>
    public static HashSet<string> GetModelsInUseByConnection(
        ViewerState state, AiProviderConnection connection, AiProviderDefinition definition)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool isLocalOllama = !connection.IsCustom
            && string.Equals(definition.Id, AiProviderRegistry.OllamaId, StringComparison.OrdinalIgnoreCase)
            && definition.RuntimeProvider == AiProviders.Ollama;
        foreach (var role in AllRoles)
        {
            var settings = AiConfiguration.GetSettings(state, role);
            var resolved = AiConfiguration.Resolve(state, role);
            if (string.IsNullOrWhiteSpace(resolved.Model)) continue;
            if (IdEquals(settings.ConnectionId, connection.Id)
                || (string.IsNullOrWhiteSpace(settings.ConnectionId) && isLocalOllama))
            {
                result.Add(resolved.Model.Trim());
            }
        }
        return result;
    }

    /// <summary>
    /// One-time migration from legacy role fields and environment variables into connections.
    /// A fresh state starts with Ollama local connected because that is the app's built-in default.
    /// </summary>
    public static void EnsureInitialized(ViewerState state)
    {
        NormalizeState(state);
        if (state.ProviderConnectionsInitialized) return;

        foreach (var role in AllRoles)
        {
            var settings = AiConfiguration.GetSettings(state, role);
            bool hasExplicitConfiguration =
                !string.IsNullOrWhiteSpace(settings.ConnectionId)
                || !string.IsNullOrWhiteSpace(settings.Provider)
                || !string.IsNullOrWhiteSpace(settings.Endpoint)
                || !string.IsNullOrWhiteSpace(settings.ApiKeyProtected)
                || !string.IsNullOrWhiteSpace(settings.Model);
            if (!hasExplicitConfiguration) continue;

            var config = AiConfiguration.Resolve(state, role);
            var connection = FindOrCreateConnectionForConfig(state, config, settings.ApiKeyProtected);
            settings.ConnectionId = connection.Id;
        }

        // Local Ollama is the built-in fallback provider and always stays available.
        // Preserve the legacy OLLAMA_HOST environment fallback when capturing its endpoint.
        if (!state.ProviderConnections.Any(IsOllamaConnection))
        {
            var ollamaDefinition = AiProviderRegistry.Find(AiProviderRegistry.OllamaId)!;
            string endpoint = FirstNonEmpty(
                GetEnvEndpoint(ollamaDefinition),
                state.OllamaEndpoint,
                AiProviderRegistry.DefaultOllamaEndpoint);
            AddOllamaConnection(state, endpoint);
        }

        foreach (var definition in AiProviderRegistry.All)
        {
            if (state.ProviderConnections.Any(connection => IdEquals(connection.Id, definition.Id))) continue;
            string? envKey = GetEnvKey(definition);
            string? envEndpoint = GetEnvEndpoint(definition);
            if (string.IsNullOrWhiteSpace(envKey) && string.IsNullOrWhiteSpace(envEndpoint)) continue;
            state.ProviderConnections.Add(CreateConnectionFromDefinition(definition, envEndpoint, string.Empty));
        }

        state.ProviderConnectionsInitialized = true;
    }

    public static List<AiConfiguredProvider> GetConfiguredProviders(ViewerState state)
    {
        NormalizeState(state);
        var result = new List<AiConfiguredProvider>();
        foreach (var connection in state.ProviderConnections)
        {
            var definition = AiProviderRegistry.GetDefinition(connection);
            string storedKey = DpapiProtector.Unprotect(connection.ApiKeyProtected);
            string? envKey = GetEnvKey(definition);
            bool hasStoredKey = !string.IsNullOrWhiteSpace(storedKey);
            string apiKey = hasStoredKey ? storedKey : envKey ?? string.Empty;
            string endpoint = ResolveEndpoint(connection, definition);
            string sourceBadge = connection.IsCustom
                ? "Custom"
                : !definition.RequiresApiKey
                    ? "Local"
                    : hasStoredKey
                        ? "API Key"
                        : !string.IsNullOrWhiteSpace(envKey)
                            ? "Environment"
                            : "API Key";
            result.Add(new AiConfiguredProvider(
                connection, definition, sourceBadge, endpoint, apiKey, hasStoredKey, envKey));
        }
        return result;
    }

    public static string ResolveEndpoint(AiProviderConnection connection, AiProviderDefinition definition)
    {
        string endpoint = !string.IsNullOrWhiteSpace(connection.Endpoint)
            ? connection.Endpoint
            : GetEnvEndpoint(definition) ?? definition.DefaultEndpoint;
        return AiProviders.NormalizeEndpoint(definition.RuntimeProvider, endpoint);
    }

    public static string ResolveApiKey(AiProviderConnection connection, AiProviderDefinition definition)
    {
        string stored = DpapiProtector.Unprotect(connection.ApiKeyProtected);
        if (!string.IsNullOrWhiteSpace(stored)) return stored.Trim();
        return GetEnvKey(definition) ?? string.Empty;
    }

    public static string GetStoredApiKey(AiProviderConnection connection) =>
        DpapiProtector.Unprotect(connection.ApiKeyProtected);

    public static void SetStoredApiKey(AiProviderConnection connection, string? plaintext)
    {
        connection.ApiKeyProtected = string.IsNullOrWhiteSpace(plaintext)
            ? string.Empty
            : DpapiProtector.Protect(plaintext.Trim());
    }

    public static string? GetEnvKey(AiProviderDefinition definition)
    {
        foreach (string name in definition.EnvKeyNames)
        {
            string? value = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrWhiteSpace(value)) return value.Trim();
        }
        return null;
    }

    public static string? GetEnvEndpoint(AiProviderDefinition definition)
    {
        foreach (string name in definition.EnvEndpointNames)
        {
            string? value = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrWhiteSpace(value)) return value.Trim();
        }
        return null;
    }

    public static AiProviderConnection CreateConnectionFromDefinition(
        AiProviderDefinition definition, string? endpoint, string? apiKeyProtected)
    {
        var connection = new AiProviderConnection
        {
            Id = definition.Id,
            Name = definition.Name,
            Description = definition.Description,
            RuntimeProvider = definition.RuntimeProvider,
            Endpoint = string.IsNullOrWhiteSpace(endpoint) ? definition.DefaultEndpoint : endpoint.Trim(),
            ApiKeyProtected = apiKeyProtected ?? string.Empty,
            IsCustom = false,
            Category = definition.Category,
            DocsUrl = definition.DocsUrl,
            SupportsModelDiscovery = definition.SupportsModelDiscovery
        };
        connection.Normalize();
        return connection;
    }

    public static AiProviderConnection CreateCustomConnection(
        string name, string endpoint, string? apiKey, string? description = null)
    {
        var connection = new AiProviderConnection
        {
            Id = "custom:" + Guid.NewGuid().ToString("N")[..10],
            Name = string.IsNullOrWhiteSpace(name) ? "Custom provider" : name.Trim(),
            Description = string.IsNullOrWhiteSpace(description)
                ? "Custom OpenAI-compatible endpoint."
                : description.Trim(),
            RuntimeProvider = AiProviders.OpenAiCompatible,
            Endpoint = endpoint.Trim(),
            IsCustom = true,
            Category = "Custom",
            SupportsModelDiscovery = true
        };
        SetStoredApiKey(connection, apiKey);
        connection.Normalize();
        return connection;
    }

    public static AiProviderConnection UpsertConnection(ViewerState state, AiProviderConnection draft)
    {
        NormalizeState(state);
        draft.Normalize();
        if (string.IsNullOrWhiteSpace(draft.Id))
            draft.Id = "custom:" + Guid.NewGuid().ToString("N")[..10];

        var existing = state.ProviderConnections.FirstOrDefault(connection => IdEquals(connection.Id, draft.Id));
        if (existing is null)
        {
            existing = draft.Clone();
            state.ProviderConnections.Add(existing);
            ApplyVisibilityToNewModels(state, existing, Array.Empty<string>());
        }
        else if (!ReferenceEquals(existing, draft))
        {
            var previousModelNames = existing.CachedModels.Select(entry => entry.Name).ToList();
            var wasVisibilityInitialized = existing.ModelVisibilityInitialized;
            existing.Name = string.IsNullOrWhiteSpace(draft.Name) ? existing.Name : draft.Name;
            existing.Description = string.IsNullOrWhiteSpace(draft.Description) ? existing.Description : draft.Description;
            existing.RuntimeProvider = draft.RuntimeProvider;
            existing.Endpoint = draft.Endpoint;
            existing.ApiKeyProtected = draft.ApiKeyProtected;
            existing.IsCustom = draft.IsCustom;
            existing.Category = draft.Category;
            existing.DocsUrl = draft.DocsUrl;
            existing.SupportsModelDiscovery = draft.SupportsModelDiscovery;
            existing.CustomModels = draft.CustomModels.ToList();
            existing.DisabledModels = draft.DisabledModels.ToList();
            existing.CachedModels = draft.CachedModels.Select(entry => entry.Clone()).ToList();
            existing.ModelVisibilityInitialized = wasVisibilityInitialized || draft.ModelVisibilityInitialized;
            if (existing.ModelVisibilityInitialized)
                ApplyVisibilityToNewModels(state, existing, previousModelNames);
        }

        SyncRolesWithConnection(state, existing);
        if (existing.RuntimeProvider == AiProviders.Ollama)
        {
            var definition = AiProviderRegistry.GetDefinition(existing);
            string endpoint = ResolveEndpoint(existing, definition);
            if (!string.IsNullOrWhiteSpace(endpoint)) state.OllamaEndpoint = endpoint;
        }
        existing.Normalize();
        return existing;
    }

    public static void SyncRolesWithConnection(ViewerState state, AiProviderConnection connection)
    {
        var definition = AiProviderRegistry.GetDefinition(connection);
        string endpoint = ResolveEndpoint(connection, definition);
        foreach (var role in AllRoles)
        {
            var settings = AiConfiguration.GetSettings(state, role);
            if (!IdEquals(settings.ConnectionId, connection.Id)) continue;
            settings.Provider = definition.RuntimeProvider;
            settings.Endpoint = endpoint;
            settings.ApiKeyProtected = connection.ApiKeyProtected;
            settings.Normalize();
        }
    }

    public static AiProviderConnection AssignModel(
        ViewerState state, AiRole role, string connectionId, string model)
    {
        NormalizeState(state);
        var connection = state.ProviderConnections.FirstOrDefault(item => IdEquals(item.Id, connectionId))
            ?? throw new InvalidOperationException("Provider connection not found.");
        var definition = AiProviderRegistry.GetDefinition(connection);
        string endpoint = ResolveEndpoint(connection, definition);
        var settings = AiConfiguration.GetSettings(state, role);
        settings.ConnectionId = connection.Id;
        settings.Provider = definition.RuntimeProvider;
        settings.Endpoint = endpoint;
        settings.ApiKeyProtected = connection.ApiKeyProtected;
        settings.Model = (model ?? string.Empty).Trim();
        settings.Normalize();

        switch (role)
        {
            case AiRole.Llm:
                state.ChatModel = settings.Model;
                break;
            case AiRole.Embedding:
                state.ChatEmbeddingModel = settings.Model;
                break;
            case AiRole.Decision:
                state.ChatDecisionModel = settings.Model;
                break;
            case AiRole.Fast:
                state.FastModel = settings.Model;
                break;
        }

        if (definition.RuntimeProvider == AiProviders.Ollama && !string.IsNullOrWhiteSpace(endpoint))
            state.OllamaEndpoint = endpoint;
        return connection;
    }

    public static void ResetTaskSlot(ViewerState state, AiRole role)
    {
        NormalizeState(state);
        if (role is AiRole.Llm or AiRole.Embedding)
        {
            string endpoint = string.IsNullOrWhiteSpace(state.OllamaEndpoint)
                ? AiProviderRegistry.DefaultOllamaEndpoint
                : state.OllamaEndpoint;
            var connection = EnsureOllamaConnection(state, endpoint);
            string model = role == AiRole.Llm
                ? ChatModelPresets.RecommendedChatModel
                : ChatModelPresets.RecommendedEmbeddingModel;
            AssignModel(state, role, connection.Id, model);
            if (role == AiRole.Embedding)
                AiConfiguration.GetSettings(state, role).Dimensions = null;
            return;
        }

        var settings = AiConfiguration.GetSettings(state, role);
        settings.ConnectionId = string.Empty;
        settings.Provider = string.Empty;
        settings.Endpoint = string.Empty;
        settings.ApiKeyProtected = string.Empty;
        settings.Model = string.Empty;
        settings.Normalize();
        if (role == AiRole.Decision)
        {
            state.DecisionModelEnabled = false;
            state.ChatDecisionModel = string.Empty;
        }
        else if (role == AiRole.Fast)
        {
            state.FastModel = string.Empty;
        }
    }

    public static bool RemoveConnection(ViewerState state, string connectionId)
    {
        NormalizeState(state);
        var connection = state.ProviderConnections.FirstOrDefault(item => IdEquals(item.Id, connectionId));
        if (connection is null) return false;
        var definition = AiProviderRegistry.GetDefinition(connection);
        // Local Ollama is the app's built-in fallback provider; keep it connected.
        if (definition.RuntimeProvider == AiProviders.Ollama && string.Equals(definition.Id, AiProviderRegistry.OllamaId, StringComparison.OrdinalIgnoreCase))
            return false;

        state.ProviderConnections.Remove(connection);
        foreach (var role in AllRoles)
        {
            var settings = AiConfiguration.GetSettings(state, role);
            if (!IdEquals(settings.ConnectionId, connection.Id)) continue;
            if (role is AiRole.Llm or AiRole.Embedding)
            {
                ResetTaskSlot(state, role);
            }
            else
            {
                settings.ConnectionId = string.Empty;
                settings.Provider = string.Empty;
                settings.Endpoint = string.Empty;
                settings.ApiKeyProtected = string.Empty;
                settings.Model = string.Empty;
                settings.Normalize();
                if (role == AiRole.Decision)
                {
                    state.DecisionModelEnabled = false;
                    state.ChatDecisionModel = string.Empty;
                }
                else if (role == AiRole.Fast)
                {
                    state.FastModel = string.Empty;
                }
            }
        }
        return true;
    }

    public static AiProviderConnection EnsureOllamaConnection(ViewerState state, string? endpoint = null)
    {
        NormalizeState(state);
        var existing = state.ProviderConnections.FirstOrDefault(IsOllamaConnection);
        if (existing is not null) return existing;
        return AddOllamaConnection(
            state,
            string.IsNullOrWhiteSpace(endpoint) ? AiProviderRegistry.DefaultOllamaEndpoint : endpoint);
    }

    private static AiProviderConnection AddOllamaConnection(ViewerState state, string endpoint)
    {
        var definition = AiProviderRegistry.Find(AiProviderRegistry.OllamaId)!;
        var connection = CreateConnectionFromDefinition(definition, endpoint, string.Empty);
        state.ProviderConnections.Insert(0, connection);
        return connection;
    }

    private static bool IsOllamaConnection(AiProviderConnection connection)
    {
        var definition = AiProviderRegistry.GetDefinition(connection);
        return !connection.IsCustom
               && string.Equals(definition.Id, AiProviderRegistry.OllamaId, StringComparison.OrdinalIgnoreCase)
               && definition.RuntimeProvider == AiProviders.Ollama;
    }

    private static AiProviderConnection FindOrCreateConnectionForConfig(
        ViewerState state, AiRuntimeConfig config, string? apiKeyProtected)
    {
        string id;
        string name;
        bool isCustom = false;
        if (config.Provider == AiProviders.Ollama)
        {
            id = AiProviderRegistry.OllamaId;
            name = "Ollama";
        }
        else if (config.Provider == AiProviders.OllamaCloud)
        {
            id = AiProviderRegistry.OllamaCloudId;
            name = "Ollama Cloud";
        }
        else if (config.Provider == AiProviders.Google)
        {
            id = AiProviderRegistry.GoogleId;
            name = "Google Gemini";
        }
        else
        {
            var match = AiProviderRegistry.MatchOpenAiCompatibleEndpoint(config.Endpoint);
            if (match is not null)
            {
                id = match.Id;
                name = match.Name;
            }
            else
            {
                var endpointMatch = state.ProviderConnections.FirstOrDefault(connection =>
                    connection.IsCustom &&
                    string.Equals(
                        AiProviders.NormalizeEndpoint(connection.RuntimeProvider, connection.Endpoint),
                        config.Endpoint,
                        StringComparison.OrdinalIgnoreCase));
                if (endpointMatch is not null)
                {
                    if (string.IsNullOrWhiteSpace(endpointMatch.ApiKeyProtected) && !string.IsNullOrWhiteSpace(apiKeyProtected))
                        endpointMatch.ApiKeyProtected = apiKeyProtected;
                    return endpointMatch;
                }
                id = "custom:" + MakeEndpointSlug(config.Endpoint);
                name = "OpenAI-compatible";
                isCustom = true;
            }
        }

        var existing = state.ProviderConnections.FirstOrDefault(connection => IdEquals(connection.Id, id));
        if (existing is not null)
        {
            if (string.IsNullOrWhiteSpace(existing.Endpoint)) existing.Endpoint = config.Endpoint;
            if (string.IsNullOrWhiteSpace(existing.ApiKeyProtected) && !string.IsNullOrWhiteSpace(apiKeyProtected))
                existing.ApiKeyProtected = apiKeyProtected;
            return existing;
        }

        var definition = AiProviderRegistry.Find(id);
        AiProviderConnection created;
        if (definition is not null && !isCustom)
        {
            created = CreateConnectionFromDefinition(definition, config.Endpoint, apiKeyProtected);
        }
        else
        {
            created = new AiProviderConnection
            {
                Id = id,
                Name = name,
                Description = "OpenAI-compatible endpoint",
                RuntimeProvider = AiProviders.OpenAiCompatible,
                Endpoint = config.Endpoint,
                ApiKeyProtected = apiKeyProtected ?? string.Empty,
                IsCustom = true,
                Category = "Custom",
                SupportsModelDiscovery = true
            };
        }
        state.ProviderConnections.Add(created);
        return created;
    }

    private static string MakeEndpointSlug(string endpoint)
    {
        var builder = new System.Text.StringBuilder();
        foreach (char ch in endpoint.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(ch)) builder.Append(ch);
            else if (builder.Length > 0 && builder[^1] != '-') builder.Append('-');
        }
        string slug = builder.ToString().Trim('-');
        if (slug.Length > 36) slug = slug[^36..];
        return slug.Length == 0 ? Guid.NewGuid().ToString("N")[..8] : slug;
    }

    public static List<AiModelDescriptor> GetDefaultDescriptors(AiProviderDefinition definition)
    {
        var merged = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        void Add(string? name, string capability)
        {
            if (string.IsNullOrWhiteSpace(name)) return;
            name = name.Trim();
            if (!merged.TryGetValue(name, out var capabilities))
            {
                capabilities = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                merged[name] = capabilities;
            }
            capabilities.Add(capability);
        }
        Add(definition.DefaultChatModel, "completion");
        Add(definition.DefaultEmbeddingModel, "embedding");
        Add(definition.DefaultDecisionModel, "decision");
        Add(definition.DefaultFastModel, "completion");
        return merged
            .Select(pair => new AiModelDescriptor(pair.Key, pair.Value.ToList()))
            .ToList();
    }

    public static List<AiModelDescriptor> GetDescriptors(AiProviderConnection connection, AiProviderDefinition definition)
    {
        if (connection.CachedModels.Count > 0)
        {
            return connection.CachedModels
                .Select(entry => new AiModelDescriptor(entry.Name, entry.Capabilities))
                .ToList();
        }
        return GetDefaultDescriptors(definition);
    }

    public static List<AiProviderModelEntry> GetModelEntries(ViewerState state, AiConfiguredProvider view)
    {
        var entries = new Dictionary<string, (bool IsCustom, List<string> Capabilities)>(StringComparer.OrdinalIgnoreCase);
        void Add(string? name, bool isCustom, IEnumerable<string> capabilities)
        {
            if (string.IsNullOrWhiteSpace(name)) return;
            name = name.Trim();
            if (entries.TryGetValue(name, out var existing))
            {
                if (isCustom && !existing.IsCustom) existing.IsCustom = true;
                foreach (string capability in capabilities)
                    if (!existing.Capabilities.Contains(capability, StringComparer.OrdinalIgnoreCase))
                        existing.Capabilities.Add(capability);
                entries[name] = existing;
            }
            else
            {
                entries[name] = (isCustom, capabilities.Distinct(StringComparer.OrdinalIgnoreCase).ToList());
            }
        }

        foreach (var descriptor in GetDescriptors(view.Connection, view.Definition))
            Add(descriptor.Name, false, descriptor.Capabilities);
        foreach (string custom in view.Connection.CustomModels)
            Add(custom, true, Array.Empty<string>());
        foreach (var role in AllRoles)
        {
            var settings = AiConfiguration.GetSettings(state, role);
            if (IdEquals(settings.ConnectionId, view.Connection.Id) && !string.IsNullOrWhiteSpace(settings.Model))
                Add(settings.Model, false, Array.Empty<string>());
        }

        var inUse = GetModelsInUseByConnection(state, view.Connection, view.Definition);
        return entries
            .Select(pair => new AiProviderModelEntry(
                pair.Key,
                pair.Value.IsCustom,
                inUse.Contains(pair.Key) ||
                !view.Connection.DisabledModels.Contains(pair.Key, StringComparer.OrdinalIgnoreCase),
                pair.Value.Capabilities))
            .ToList();
    }

    public static List<string> GetModelNamesForRole(
        ViewerState state, AiConfiguredProvider view, AiRole role, bool includeDisabled = false)
    {
        var connection = view.Connection;
        var definition = view.Definition;
        var descriptors = GetDescriptors(connection, definition);
        AiRole filterRole = role == AiRole.Fast ? AiRole.Llm : role;
        var names = AiModelCatalog.FilterForRole(descriptors, filterRole)
            .Select(descriptor => descriptor.Name)
            .ToList();

        if (role == AiRole.Decision && names.Count == 0 && definition.RuntimeProvider == AiProviders.OpenAiCompatible)
        {
            names = AiModelCatalog.FilterForRole(descriptors, AiRole.Llm)
                .Select(descriptor => descriptor.Name)
                .ToList();
        }

        foreach (string custom in connection.CustomModels)
        {
            if (!names.Contains(custom, StringComparer.OrdinalIgnoreCase)) names.Add(custom);
        }

        var assigned = AiConfiguration.GetSettings(state, role);
        if (IdEquals(assigned.ConnectionId, connection.Id) &&
            !string.IsNullOrWhiteSpace(assigned.Model) &&
            !names.Contains(assigned.Model, StringComparer.OrdinalIgnoreCase))
        {
            names.Add(assigned.Model);
        }

        if (!includeDisabled)
        {
            names = names.Where(name =>
                !connection.DisabledModels.Contains(name, StringComparer.OrdinalIgnoreCase) ||
                (IdEquals(assigned.ConnectionId, connection.Id) &&
                 string.Equals(name, assigned.Model, StringComparison.OrdinalIgnoreCase))).ToList();
        }
        return names
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static List<AiModelOption> GetPickerOptions(
        ViewerState state, AiRole role, bool includeOff = false, bool includeNone = false)
    {
        NormalizeState(state);
        var options = new List<AiModelOption>();
        if (includeNone) options.Add(AiModelOption.FastNone);
        if (includeOff) options.Add(AiModelOption.DecisionOff);
        foreach (var view in GetConfiguredProviders(state))
        {
            foreach (string model in GetModelNamesForRole(state, view, role))
            {
                bool isCustom = view.Connection.CustomModels.Contains(model, StringComparer.OrdinalIgnoreCase) ||
                                view.Connection.IsCustom;
                options.Add(new AiModelOption(
                    view.Connection.Id,
                    view.Definition.Name,
                    model,
                    view.Definition.RuntimeProvider,
                    view.Definition.IconGlyph,
                    view.SourceBadge,
                    IsCustom: isCustom));
            }
        }
        return options;
    }

    public static Dictionary<string, IReadOnlyList<string>> GetCapabilityMap(ViewerState state)
    {
        var map = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var connection in state.ProviderConnections)
        {
            foreach (var entry in connection.CachedModels)
            {
                if (entry.Capabilities.Count == 0) continue;
                map[entry.Name] = entry.Capabilities.ToList();
            }
        }
        return map;
    }

    public static string? ValidateSetup(
        AiProviderDefinition definition, string? endpoint, string? apiKeyInput, AiProviderConnection? existing)
    {
        bool endpointRequired = definition.RequiresBaseUrl || definition.Id == AiProviderRegistry.OllamaId;
        if (endpointRequired || !string.IsNullOrWhiteSpace(endpoint))
        {
            string candidate = (endpoint ?? string.Empty).Trim();
            if (candidate.Length == 0)
                return $"Enter a {definition.Name} Base URL.";
            if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                return $"Enter a valid {definition.Name} Base URL (starting with http:// or https://).";
        }

        if (definition.RequiresApiKey)
        {
            bool hasEntered = !string.IsNullOrWhiteSpace(apiKeyInput);
            bool hasStored = existing is not null && !string.IsNullOrWhiteSpace(GetStoredApiKey(existing));
            bool hasEnv = !string.IsNullOrWhiteSpace(GetEnvKey(definition));
            if (!hasEntered && !hasStored && !hasEnv)
            {
                string hint = definition.EnvKeyNames.Length > 0
                    ? $", or set {string.Join(" / ", definition.EnvKeyNames)} in the environment."
                    : ".";
                return $"Enter a {definition.Name} API key{hint}";
            }
        }
        return null;
    }

    public static string BuildApiKeyHint(AiProviderDefinition definition)
    {
        if (definition.EnvKeyNames.Length > 0)
            return $"Stored encrypted with Windows DPAPI, or use {string.Join(" / ", definition.EnvKeyNames)} from the environment.";
        return "Stored encrypted with Windows DPAPI. Leave blank if this endpoint does not require a key.";
    }

    public static async Task<AiProviderTestResult> TestConnectionAsync(
        AiProviderDefinition definition,
        string? endpoint,
        string? apiKey,
        CancellationToken token = default)
    {
        string resolvedEndpoint = AiProviders.NormalizeEndpoint(
            definition.RuntimeProvider,
            string.IsNullOrWhiteSpace(endpoint) ? definition.DefaultEndpoint : endpoint.Trim());
        string key = (apiKey ?? string.Empty).Trim();
        var stopwatch = Stopwatch.StartNew();
        try
        {
            if (definition.SupportsModelDiscovery)
            {
                var config = new AiRuntimeConfig(
                    AiRole.Llm,
                    definition.RuntimeProvider,
                    resolvedEndpoint,
                    key,
                    string.IsNullOrWhiteSpace(definition.DefaultChatModel)
                        ? AiProviders.DefaultModel(AiRole.Llm, definition.RuntimeProvider)
                        : definition.DefaultChatModel,
                    null,
                    definition.RequiresApiKey);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(15));
                var models = await AiModelCatalog.GetModelsAsync(config, timeout.Token);
                stopwatch.Stop();
                int count = models.Count;
                string noun = count == 1 ? "model" : "models";
                return new AiProviderTestResult(
                    true,
                    (int)stopwatch.ElapsedMilliseconds,
                    $"Connected · {stopwatch.ElapsedMilliseconds} ms · {count} {noun} found",
                    models);
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, resolvedEndpoint);
            AiModelCatalog.AddBearer(request, key);
            using var probeTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            probeTimeout.CancelAfter(TimeSpan.FromSeconds(15));
            using var response = await ProbeClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, probeTimeout.Token);
            stopwatch.Stop();
            if (response.IsSuccessStatusCode || (int)response.StatusCode < 500)
            {
                return new AiProviderTestResult(
                    true,
                    (int)stopwatch.ElapsedMilliseconds,
                    $"Connected · {stopwatch.ElapsedMilliseconds} ms",
                    Array.Empty<AiModelDescriptor>());
            }
            return new AiProviderTestResult(
                false,
                (int)stopwatch.ElapsedMilliseconds,
                BuildFailureMessage(definition.Name, resolvedEndpoint, $"HTTP {(int)response.StatusCode}"),
                Array.Empty<AiModelDescriptor>());
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            stopwatch.Stop();
            return new AiProviderTestResult(
                false,
                (int)stopwatch.ElapsedMilliseconds,
                $"Timed out reaching {definition.Name} at {resolvedEndpoint}. Check the URL, network, or VPN.",
                Array.Empty<AiModelDescriptor>());
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            return new AiProviderTestResult(
                false,
                (int)stopwatch.ElapsedMilliseconds,
                BuildFailureMessage(definition.Name, resolvedEndpoint, ex),
                Array.Empty<AiModelDescriptor>());
        }
    }

    public static async Task<AiProviderTestResult> RefreshProviderModelsAsync(
        ViewerState state, string connectionId, CancellationToken token = default)
    {
        NormalizeState(state);
        var view = GetConfiguredProviders(state)
            .FirstOrDefault(item => IdEquals(item.Connection.Id, connectionId));
        if (view is null)
            return new AiProviderTestResult(false, 0, "Provider is not connected.", Array.Empty<AiModelDescriptor>());
        if (view.Definition.RequiresApiKey && string.IsNullOrWhiteSpace(view.ApiKey))
            return new AiProviderTestResult(
                false, 0, $"{view.Definition.Name}: API key missing. Add a key in Providers.", Array.Empty<AiModelDescriptor>());

        var result = await TestConnectionAsync(view.Definition, view.Endpoint, view.ApiKey, token);
        if (result.Success)
            ReplaceCachedModels(state, view.Connection, result.Models);
        return result;
    }

    public static async Task<AiProviderRefreshResult> RefreshAllProviderModelsAsync(
        ViewerState state, CancellationToken token = default)
    {
        NormalizeState(state);
        var views = GetConfiguredProviders(state);
        var tasks = views.Select(view => RefreshOneAsync(state, view, token)).ToList();
        var outcomes = await Task.WhenAll(tasks);
        var result = new AiProviderRefreshResult { ProviderCount = views.Count };
        foreach (var (success, count, error) in outcomes)
        {
            if (success)
            {
                result.AnySucceeded = true;
                result.ModelCount += count;
            }
            else if (!string.IsNullOrWhiteSpace(error))
            {
                result.Errors.Add(error);
            }
        }
        return result;
    }

    private static async Task<(bool Success, int Count, string? Error)> RefreshOneAsync(
        ViewerState state, AiConfiguredProvider view, CancellationToken token)
    {
        string name = view.Definition.Name;
        if (view.Definition.RequiresApiKey && string.IsNullOrWhiteSpace(view.ApiKey))
            return (false, 0, $"{name}: API key missing");
        if (!view.Definition.SupportsModelDiscovery)
            return (true, 0, null);

        var result = await TestConnectionAsync(view.Definition, view.Endpoint, view.ApiKey, token);
        if (result.Success)
        {
            ReplaceCachedModels(state, view.Connection, result.Models);
            return (true, result.Models.Count, null);
        }
        return (false, 0, $"{name}: {result.Message}");
    }

    private static void ReplaceCachedModels(
        ViewerState state, AiProviderConnection connection, IEnumerable<AiModelDescriptor> models)
    {
        var previousNames = connection.CachedModels.Select(entry => entry.Name).ToList();
        connection.CachedModels = models
            .Select(model => new AiModelCacheEntry
            {
                Name = model.Name,
                Capabilities = model.Capabilities.ToList()
            })
            .ToList();
        connection.Normalize();
        ApplyVisibilityToNewModels(state, connection, previousNames);
    }

    private static string BuildFailureMessage(string providerName, string endpoint, object error)
    {
        if (error is Exception exception)
        {
            if (exception is HttpRequestException)
            {
                bool isLocal = endpoint.Contains("localhost", StringComparison.OrdinalIgnoreCase)
                               || endpoint.Contains("127.0.0.1", StringComparison.OrdinalIgnoreCase);
                if (isLocal && providerName.Contains("Ollama", StringComparison.OrdinalIgnoreCase))
                    return $"Ollama is unreachable at {endpoint}. Start Ollama (`ollama serve`) or update the Base URL.";
                if (isLocal)
                    return $"Could not reach {providerName} at {endpoint}. Make sure the local server is running and the Base URL is correct.";
                return $"Could not reach {providerName} at {endpoint}. Check the URL, network connection, and whether the server accepts connections.";
            }
            return BuildFailureMessage(providerName, endpoint, exception.Message);
        }

        string message = error?.ToString() ?? "Unknown error";
        if (message.Contains("HTTP 401", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("HTTP 403", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("Unauthorized", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("invalid_api_key", StringComparison.OrdinalIgnoreCase))
        {
            return $"API key was rejected by {providerName}. Check the key and try again.";
        }
        if (message.Contains("HTTP 404", StringComparison.OrdinalIgnoreCase))
        {
            return $"{providerName} returned HTTP 404 at {endpoint}. Check the Base URL — OpenAI-compatible servers usually end with /v1.";
        }
        return message;
    }

    private static string FirstNonEmpty(params string?[] values)
    {
        foreach (string? value in values)
            if (!string.IsNullOrWhiteSpace(value)) return value.Trim();
        return string.Empty;
    }

    private static bool IdEquals(string? a, string? b) =>
        string.Equals((a ?? string.Empty).Trim(), (b ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase);
}
