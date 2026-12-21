using SnappyPdfViewer.Models;

namespace SnappyPdfViewer.Services;

/// <summary>
/// Resolves each AI role from persisted settings first, then role-specific environment variables,
/// then provider-standard environment variables, then provider defaults.
/// </summary>
public static class AiConfiguration
{
    public static AiProviderSettings GetSettings(ViewerState state, AiRole role) => role switch
    {
        AiRole.Llm => state.Llm ??= new AiProviderSettings(),
        AiRole.Embedding => state.Embedding ??= new AiProviderSettings(),
        AiRole.Decision => state.Decision ??= new AiProviderSettings(),
        AiRole.Fast => state.Fast ??= new AiProviderSettings(),
        _ => throw new ArgumentOutOfRangeException(nameof(role))
    };

    public static int? GetDimensions(ViewerState state, AiRole role) =>
        role == AiRole.Embedding ? GetSettings(state, role).Dimensions : null;

    public static string GetStoredApiKey(AiProviderSettings settings) =>
        DpapiProtector.Unprotect(settings.ApiKeyProtected);

    public static void SetStoredApiKey(AiProviderSettings settings, string? plaintext)
    {
        settings.ApiKeyProtected = string.IsNullOrWhiteSpace(plaintext)
            ? string.Empty
            : DpapiProtector.Protect(plaintext.Trim());
    }

    public static AiRuntimeConfig Resolve(ViewerState state, AiRole role)
    {
        var settings = GetSettings(state, role);
        string prefix = role switch
        {
            AiRole.Llm => "SNAPPY_LLM",
            AiRole.Embedding => "SNAPPY_EMBEDDING",
            AiRole.Decision => "SNAPPY_DECISION",
            AiRole.Fast => "SNAPPY_FAST",
            _ => "SNAPPY_DECISION"
        };

        var connection = FindConnection(state, settings.ConnectionId);
        string provider;
        string endpoint;
        string storedKey;
        string apiKey;
        string legacyModel;
        string defaultModel;
        bool requiresApiKey;

        if (connection is not null)
        {
            // A connection assigned through the Providers / Models page is the source of truth:
            // this keeps endpoint edits, environment credentials, and registry defaults in sync.
            var definition = AiProviderRegistry.GetDefinition(connection);
            provider = AiProviders.Normalize(definition.RuntimeProvider);
            endpoint = AiProviders.NormalizeEndpoint(provider, FirstNonEmpty(
                connection.Endpoint,
                AiProviderManagement.GetEnvEndpoint(definition),
                definition.DefaultEndpoint));
            storedKey = DpapiProtector.Unprotect(connection.ApiKeyProtected);
            apiKey = FirstNonEmpty(
                storedKey,
                Env(prefix + "_API_KEY"),
                AiProviderManagement.GetEnvKey(definition),
                ProviderEnvKey(provider));
            legacyModel = provider == AiProviders.Ollama ? LegacyModel(state, role) : string.Empty;
            defaultModel = DefaultModelForRole(definition, role);
            requiresApiKey = definition.RequiresApiKey;
        }
        else
        {
            string rawProvider = FirstNonEmpty(
                settings.Provider,
                Env(prefix + "_PROVIDER"),
                "ollama");
            provider = AiProviders.Normalize(rawProvider);

            string legacyEndpoint = provider == AiProviders.Ollama ? state.OllamaEndpoint : string.Empty;
            endpoint = AiProviders.NormalizeEndpoint(provider, FirstNonEmpty(
                settings.Endpoint,
                Env(prefix + "_ENDPOINT"),
                Env(prefix + "_BASE_URL"),
                ProviderEnvEndpoint(provider),
                legacyEndpoint,
                AiProviders.DefaultEndpoint(provider)));

            storedKey = DpapiProtector.Unprotect(settings.ApiKeyProtected);
            apiKey = FirstNonEmpty(
                storedKey,
                Env(prefix + "_API_KEY"),
                ProviderEnvKey(provider));
            legacyModel = provider == AiProviders.Ollama ? LegacyModel(state, role) : string.Empty;
            defaultModel = AiProviders.DefaultModel(role, provider);
            requiresApiKey = AiProviders.RequiresApiKey(provider);
        }

        string model = FirstNonEmpty(
            settings.Model,
            Env(prefix + "_MODEL"),
            legacyModel,
            defaultModel).Trim();

        int? dimensions = null;
        if (role == AiRole.Embedding)
        {
            if (settings.Dimensions is int storedDims && storedDims > 0)
                dimensions = storedDims;
            else if (int.TryParse(Env(prefix + "_DIMENSIONS"), out int envDims) && envDims > 0)
                dimensions = envDims;
        }

        return new AiRuntimeConfig(
            role,
            provider,
            endpoint,
            apiKey.Trim(),
            model,
            dimensions,
            requiresApiKey);
    }

    private static AiProviderConnection? FindConnection(ViewerState state, string? connectionId)
    {
        if (string.IsNullOrWhiteSpace(connectionId) || state.ProviderConnections is null) return null;
        string id = connectionId.Trim();
        return state.ProviderConnections.FirstOrDefault(item =>
            string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase));
    }

    private static string DefaultModelForRole(AiProviderDefinition definition, AiRole role)
    {
        string? configured = role switch
        {
            AiRole.Llm => definition.DefaultChatModel,
            AiRole.Embedding => definition.DefaultEmbeddingModel,
            AiRole.Decision => definition.DefaultDecisionModel,
            AiRole.Fast => definition.DefaultFastModel,
            _ => null
        };
        return !string.IsNullOrWhiteSpace(configured)
            ? configured
            : AiProviders.DefaultModel(role, definition.RuntimeProvider);
    }

    /// <summary>Human-readable effective configuration with credential source for Settings status lines.</summary>
    public static string DescribeEffective(ViewerState state, AiRole role)
    {
        var config = Resolve(state, role);
        string keySource;
        var settings = GetSettings(state, role);
        string prefix = role switch
        {
            AiRole.Llm => "SNAPPY_LLM",
            AiRole.Embedding => "SNAPPY_EMBEDDING",
            AiRole.Decision => "SNAPPY_DECISION",
            _ => "SNAPPY_FAST"
        };
        var connection = FindConnection(state, settings.ConnectionId);
        var definition = connection is null ? null : AiProviderRegistry.GetDefinition(connection);
        bool stored = connection is not null
            ? !string.IsNullOrWhiteSpace(DpapiProtector.Unprotect(connection.ApiKeyProtected))
            : !string.IsNullOrWhiteSpace(DpapiProtector.Unprotect(settings.ApiKeyProtected));
        bool roleEnv = !string.IsNullOrWhiteSpace(Env(prefix + "_API_KEY"));
        bool providerEnv = !string.IsNullOrWhiteSpace(config.ApiKey);
        string envName = definition is not null && !string.IsNullOrWhiteSpace(AiProviderManagement.GetEnvKey(definition))
            ? string.Join(" / ", definition.EnvKeyNames)
            : ProviderKeyEnvName(config.Provider);
        keySource = stored ? "API key saved (DPAPI encrypted)"
            : roleEnv ? $"API key from {prefix}_API_KEY"
            : providerEnv ? $"API key from {envName}"
            : !config.RequiresApiKey ? "no key required"
            : "API key missing";
        string dims = config.Dimensions is int d ? $" · {d} dims" : string.Empty;
        return $"Effective: {config.ProviderDisplayName} · {config.Endpoint} · {config.Model}{dims} · {keySource}";
    }

    public static string ProviderKeyEnvName(string provider) => AiProviders.Normalize(provider) switch
    {
        AiProviders.OllamaCloud => "OLLAMA_API_KEY",
        AiProviders.Google => "GEMINI_API_KEY / GOOGLE_API_KEY",
        AiProviders.OpenAiCompatible => "OPENAI_API_KEY",
        _ => string.Empty
    };

    /// <summary>Returns a user-facing validation error, or null when the config has the required fields.</summary>
    public static string? Validate(AiRuntimeConfig config)
    {
        if (!Uri.TryCreate(config.Endpoint, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            return $"Enter a valid {config.ProviderDisplayName} endpoint URL.";
        if (string.IsNullOrWhiteSpace(config.Model))
            return $"Choose a {config.ProviderDisplayName} model.";
        if (config.RequiresApiKey && string.IsNullOrWhiteSpace(config.ApiKey))
            return $"Enter a {config.ProviderDisplayName} API key in Settings → Providers or set {ProviderKeyEnvName(config.Provider)}.";
        return null;
    }

    private static string LegacyModel(ViewerState state, AiRole role) => role switch
    {
        AiRole.Llm => state.ChatModel ?? string.Empty,
        AiRole.Embedding => !string.IsNullOrWhiteSpace(state.ChatEmbeddingModel)
            ? state.ChatEmbeddingModel
            : state.EmbeddingModel ?? string.Empty,
        AiRole.Decision => state.ChatDecisionModel ?? string.Empty,
        AiRole.Fast => state.FastModel ?? string.Empty,
        _ => string.Empty
    };

    private static string? ProviderEnvKey(string provider) => AiProviders.Normalize(provider) switch
    {
        AiProviders.OpenAiCompatible => Env("OPENAI_API_KEY"),
        AiProviders.Google => FirstNonEmpty(Env("GEMINI_API_KEY"), Env("GOOGLE_API_KEY")),
        AiProviders.OllamaCloud => Env("OLLAMA_API_KEY"),
        _ => null
    };

    private static string? ProviderEnvEndpoint(string provider) => AiProviders.Normalize(provider) switch
    {
        AiProviders.OpenAiCompatible => Env("OPENAI_BASE_URL"),
        AiProviders.Google => FirstNonEmpty(Env("GEMINI_BASE_URL"), Env("GOOGLE_GEMINI_BASE_URL")),
        AiProviders.OllamaCloud => FirstNonEmpty(Env("OLLAMA_CLOUD_HOST"), Env("OLLAMA_CLOUD_ENDPOINT")),
        AiProviders.Ollama => Env("OLLAMA_HOST"),
        _ => null
    };

    private static string? Env(string name)
    {
        string? value = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private static string FirstNonEmpty(params string?[] values)
    {
        foreach (string? value in values)
            if (!string.IsNullOrWhiteSpace(value)) return value.Trim();
        return string.Empty;
    }
}
