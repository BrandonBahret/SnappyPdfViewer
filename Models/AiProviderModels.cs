namespace SnappyPdfViewer.Models;

/// <summary>
/// Declarative schema for one AI provider family shown on the Providers page.
/// UI renders setup fields from this schema instead of hard-coding a form per provider.
/// </summary>
public sealed record AiProviderDefinition(
    string Id,
    string Name,
    string Category,
    string AuthType,
    string Description,
    bool RequiresBaseUrl,
    bool SupportsModelDiscovery,
    string DocsUrl,
    string RuntimeProvider,
    string DefaultEndpoint,
    string IconGlyph,
    string RecommendationBadge,
    string SourceBadge,
    bool RequiresApiKey,
    bool IsPopular,
    string[] EnvKeyNames,
    string[] EnvEndpointNames,
    string? DefaultChatModel,
    string? DefaultEmbeddingModel,
    string? DefaultDecisionModel,
    string? DefaultFastModel)
{
    public override string ToString() => Name;
}

/// <summary>A provider connection persisted in ViewerState. API keys are DPAPI-encrypted.</summary>
public sealed class AiProviderConnection
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string RuntimeProvider { get; set; } = AiProviders.OpenAiCompatible;
    public string Endpoint { get; set; } = string.Empty;
    public string ApiKeyProtected { get; set; } = string.Empty;
    public bool IsCustom { get; set; }
    public string Category { get; set; } = "Cloud";
    public string DocsUrl { get; set; } = string.Empty;
    public bool SupportsModelDiscovery { get; set; } = true;

    /// <summary>User-added model IDs for this provider; visible in pickers unless disabled.</summary>
    public List<string> CustomModels { get; set; } = new();

    /// <summary>Model IDs hidden from the unified Provider / Model picker.</summary>
    public List<string> DisabledModels { get; set; } = new();

    /// <summary>
    /// True once default visibility has been seeded for this connection. Newly discovered
    /// models are hidden from pickers by default until the user enables them.
    /// </summary>
    public bool ModelVisibilityInitialized { get; set; }

    /// <summary>Last models discovered from the provider, cached so lists work immediately on next open.</summary>
    public List<AiModelCacheEntry> CachedModels { get; set; } = new();

    public AiProviderConnection Clone()
    {
        var clone = (AiProviderConnection)MemberwiseClone();
        clone.CustomModels = CustomModels?.ToList() ?? new();
        clone.DisabledModels = DisabledModels?.ToList() ?? new();
        clone.CachedModels = CachedModels?.Select(entry => entry.Clone()).ToList() ?? new();
        return clone;
    }

    public void Normalize()
    {
        Id = (Id ?? string.Empty).Trim();
        Name = (Name ?? string.Empty).Trim();
        Description = (Description ?? string.Empty).Trim();
        RuntimeProvider = string.IsNullOrWhiteSpace(RuntimeProvider)
            ? (IsCustom ? AiProviders.OpenAiCompatible : AiProviders.Ollama)
            : RuntimeProvider.Trim().ToLowerInvariant();
        Endpoint = (Endpoint ?? string.Empty).Trim();
        ApiKeyProtected = (ApiKeyProtected ?? string.Empty).Trim();
        Category = string.IsNullOrWhiteSpace(Category) ? (IsCustom ? "Custom" : "Cloud") : Category.Trim();
        DocsUrl = (DocsUrl ?? string.Empty).Trim();
        CustomModels = CleanList(CustomModels);
        DisabledModels = CleanList(DisabledModels);
        CachedModels ??= new();
        CachedModels = CachedModels
            .Where(entry => entry is not null && !string.IsNullOrWhiteSpace(entry.Name))
            .GroupBy(entry => entry.Name.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToList();
        foreach (var entry in CachedModels) entry.Normalize();
    }

    private static List<string> CleanList(List<string>? values) =>
        (values ?? new List<string>())
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
}

public sealed class AiModelCacheEntry
{
    public string Name { get; set; } = string.Empty;
    public List<string> Capabilities { get; set; } = new();

    public AiModelCacheEntry Clone() => new()
    {
        Name = Name,
        Capabilities = Capabilities?.ToList() ?? new()
    };

    public void Normalize()
    {
        Name = (Name ?? string.Empty).Trim();
        Capabilities = (Capabilities ?? new List<string>())
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}

/// <summary>Selection item used by the unified searchable Provider / Model picker.</summary>
public sealed record AiModelOption(
    string ProviderId,
    string ProviderName,
    string Model,
    string RuntimeProvider,
    string IconGlyph = "",
    string ProviderBadge = "",
    bool IsOff = false,
    bool IsNone = false,
    bool IsCustom = false)
{
    public string DisplayText => IsNone ? "Not set" : IsOff ? "Off" : Model;

    public string ProviderLabel => IsOff ? "Decision filter" : IsNone ? "Optional" : ProviderName;

    public string FullLabel => IsNone
        ? "Not set — use primary model"
        : IsOff
            ? "Off — no relevance filter"
            : $"{ProviderName} / {Model}";

    public static AiModelOption DecisionOff { get; } = new(
        string.Empty, "Decision filter", "Off", string.Empty, "∅", string.Empty, IsOff: true);

    public static AiModelOption FastNone { get; } = new(
        string.Empty, "Optional", string.Empty, string.Empty, "∅", string.Empty, IsNone: true);
}

/// <summary>The built-in provider registry (summary schema -> setup dialog fields).</summary>
public static class AiProviderRegistry
{
    public const string DefaultOllamaEndpoint = "http://localhost:11434";
    public const string OllamaId = "ollama";
    public const string OllamaCloudId = "ollama-cloud";
    public const string OpenRouterId = "openrouter";
    public const string OpenAiId = "openai";
    public const string GoogleId = "google";

    public static IReadOnlyList<AiProviderDefinition> All { get; } = new[]
    {
        new AiProviderDefinition(
            OllamaId,
            "Ollama",
            "Local",
            "None",
            "Run open models on this machine. Private, offline, and no API key needed.",
            RequiresBaseUrl: true,
            SupportsModelDiscovery: true,
            DocsUrl: "https://ollama.com/download",
            RuntimeProvider: AiProviders.Ollama,
            DefaultEndpoint: DefaultOllamaEndpoint,
            IconGlyph: "◎",
            RecommendationBadge: "Best for privacy / offline",
            SourceBadge: "Local",
            RequiresApiKey: false,
            IsPopular: true,
            EnvKeyNames: Array.Empty<string>(),
            EnvEndpointNames: new[] { "OLLAMA_HOST" },
            DefaultChatModel: ChatModelPresets.RecommendedChatModel,
            DefaultEmbeddingModel: ChatModelPresets.RecommendedEmbeddingModel,
            DefaultDecisionModel: "clef",
            DefaultFastModel: "granite4:350m"),

        new AiProviderDefinition(
            OpenRouterId,
            "OpenRouter",
            "Cloud",
            "API Key",
            "One key for hundreds of hosted models across providers. A strong default for cloud use.",
            RequiresBaseUrl: false,
            SupportsModelDiscovery: true,
            DocsUrl: "https://openrouter.ai/docs",
            RuntimeProvider: AiProviders.OpenAiCompatible,
            DefaultEndpoint: "https://openrouter.ai/api/v1",
            IconGlyph: "⇄",
            RecommendationBadge: "Best cloud variety",
            SourceBadge: "API Key",
            RequiresApiKey: true,
            IsPopular: true,
            EnvKeyNames: new[] { "OPENROUTER_API_KEY" },
            EnvEndpointNames: Array.Empty<string>(),
            DefaultChatModel: "openai/gpt-4o-mini",
            DefaultEmbeddingModel: "openai/text-embedding-3-small",
            DefaultDecisionModel: "openai/gpt-4o-mini",
            DefaultFastModel: "openai/gpt-4o-mini"),

        new AiProviderDefinition(
            OpenAiId,
            "OpenAI",
            "Cloud",
            "API Key",
            "Direct OpenAI API for GPT chat models and embeddings.",
            RequiresBaseUrl: false,
            SupportsModelDiscovery: true,
            DocsUrl: "https://platform.openai.com/docs",
            RuntimeProvider: AiProviders.OpenAiCompatible,
            DefaultEndpoint: "https://api.openai.com/v1",
            IconGlyph: "✦",
            RecommendationBadge: string.Empty,
            SourceBadge: "API Key",
            RequiresApiKey: true,
            IsPopular: true,
            EnvKeyNames: new[] { "OPENAI_API_KEY" },
            EnvEndpointNames: new[] { "OPENAI_BASE_URL" },
            DefaultChatModel: "gpt-4o-mini",
            DefaultEmbeddingModel: "text-embedding-3-small",
            DefaultDecisionModel: "gpt-4o-mini",
            DefaultFastModel: "gpt-4o-mini"),

        new AiProviderDefinition(
            OllamaCloudId,
            "Ollama Cloud",
            "Cloud",
            "API Key",
            "Hosted Ollama models for larger models without local hardware.",
            RequiresBaseUrl: false,
            SupportsModelDiscovery: true,
            DocsUrl: "https://ollama.com",
            RuntimeProvider: AiProviders.OllamaCloud,
            DefaultEndpoint: "https://ollama.com",
            IconGlyph: "☁",
            RecommendationBadge: "Ollama without local hardware",
            SourceBadge: "API Key",
            RequiresApiKey: true,
            IsPopular: true,
            EnvKeyNames: new[] { "OLLAMA_API_KEY" },
            EnvEndpointNames: new[] { "OLLAMA_CLOUD_HOST", "OLLAMA_CLOUD_ENDPOINT" },
            DefaultChatModel: "gemma4:31b",
            DefaultEmbeddingModel: "embeddinggemma",
            DefaultDecisionModel: "clef",
            DefaultFastModel: "gemma4:31b"),

        new AiProviderDefinition(
            GoogleId,
            "Google Gemini",
            "Cloud",
            "API Key",
            "Gemini models for chat, embeddings, and structured decisions.",
            RequiresBaseUrl: false,
            SupportsModelDiscovery: true,
            DocsUrl: "https://ai.google.dev/gemini-api/docs",
            RuntimeProvider: AiProviders.Google,
            DefaultEndpoint: "https://generativelanguage.googleapis.com/v1beta",
            IconGlyph: "G",
            RecommendationBadge: "Generous free tier",
            SourceBadge: "API Key",
            RequiresApiKey: true,
            IsPopular: true,
            EnvKeyNames: new[] { "GEMINI_API_KEY", "GOOGLE_API_KEY" },
            EnvEndpointNames: new[] { "GEMINI_BASE_URL", "GOOGLE_GEMINI_BASE_URL" },
            DefaultChatModel: "gemini-2.5-flash",
            DefaultEmbeddingModel: "gemini-embedding-2",
            DefaultDecisionModel: "gemini-decision-2",
            DefaultFastModel: "gemini-2.5-flash"),

        new AiProviderDefinition(
            "groq",
            "Groq",
            "Cloud",
            "API Key",
            "Very fast hosted inference for open models.",
            RequiresBaseUrl: false,
            SupportsModelDiscovery: true,
            DocsUrl: "https://console.groq.com/docs",
            RuntimeProvider: AiProviders.OpenAiCompatible,
            DefaultEndpoint: "https://api.groq.com/openai/v1",
            IconGlyph: "⚡",
            RecommendationBadge: string.Empty,
            SourceBadge: "API Key",
            RequiresApiKey: true,
            IsPopular: false,
            EnvKeyNames: new[] { "GROQ_API_KEY" },
            EnvEndpointNames: Array.Empty<string>(),
            DefaultChatModel: "llama-3.3-70b-versatile",
            DefaultEmbeddingModel: "nomic-embed-text-v1.5",
            DefaultDecisionModel: "llama-3.3-70b-versatile",
            DefaultFastModel: "llama-3.1-8b-instant"),

        new AiProviderDefinition(
            "mistral",
            "Mistral AI",
            "Cloud",
            "API Key",
            "Mistral chat and embedding models through the official API.",
            RequiresBaseUrl: false,
            SupportsModelDiscovery: true,
            DocsUrl: "https://docs.mistral.ai",
            RuntimeProvider: AiProviders.OpenAiCompatible,
            DefaultEndpoint: "https://api.mistral.ai/v1",
            IconGlyph: "M",
            RecommendationBadge: string.Empty,
            SourceBadge: "API Key",
            RequiresApiKey: true,
            IsPopular: false,
            EnvKeyNames: new[] { "MISTRAL_API_KEY" },
            EnvEndpointNames: Array.Empty<string>(),
            DefaultChatModel: "mistral-small-latest",
            DefaultEmbeddingModel: "mistral-embed",
            DefaultDecisionModel: "mistral-small-latest",
            DefaultFastModel: "mistral-small-latest"),

        new AiProviderDefinition(
            "deepseek",
            "DeepSeek",
            "Cloud",
            "API Key",
            "DeepSeek chat and reasoning models via an OpenAI-compatible API.",
            RequiresBaseUrl: false,
            SupportsModelDiscovery: true,
            DocsUrl: "https://api-docs.deepseek.com",
            RuntimeProvider: AiProviders.OpenAiCompatible,
            DefaultEndpoint: "https://api.deepseek.com/v1",
            IconGlyph: "D",
            RecommendationBadge: string.Empty,
            SourceBadge: "API Key",
            RequiresApiKey: true,
            IsPopular: false,
            EnvKeyNames: new[] { "DEEPSEEK_API_KEY" },
            EnvEndpointNames: Array.Empty<string>(),
            DefaultChatModel: "deepseek-chat",
            DefaultEmbeddingModel: "deepseek-chat",
            DefaultDecisionModel: "deepseek-chat",
            DefaultFastModel: "deepseek-chat"),

        new AiProviderDefinition(
            "together",
            "Together AI",
            "Cloud",
            "API Key",
            "Hosted open models with OpenAI-compatible endpoints.",
            RequiresBaseUrl: false,
            SupportsModelDiscovery: true,
            DocsUrl: "https://docs.together.ai",
            RuntimeProvider: AiProviders.OpenAiCompatible,
            DefaultEndpoint: "https://api.together.xyz/v1",
            IconGlyph: "T",
            RecommendationBadge: string.Empty,
            SourceBadge: "API Key",
            RequiresApiKey: true,
            IsPopular: false,
            EnvKeyNames: new[] { "TOGETHER_API_KEY" },
            EnvEndpointNames: Array.Empty<string>(),
            DefaultChatModel: "meta-llama/Llama-3.3-70B-Instruct-Turbo",
            DefaultEmbeddingModel: "BAAI/bge-large-en-v1.5",
            DefaultDecisionModel: "meta-llama/Llama-3.3-70B-Instruct-Turbo",
            DefaultFastModel: "meta-llama/Meta-Llama-3.1-8B-Instruct-Turbo"),

        new AiProviderDefinition(
            "lmstudio",
            "LM Studio",
            "Local",
            "None",
            "OpenAI-compatible local server from LM Studio.",
            RequiresBaseUrl: true,
            SupportsModelDiscovery: true,
            DocsUrl: "https://lmstudio.ai/docs",
            RuntimeProvider: AiProviders.OpenAiCompatible,
            DefaultEndpoint: "http://localhost:1234/v1",
            IconGlyph: "◫",
            RecommendationBadge: string.Empty,
            SourceBadge: "Local",
            RequiresApiKey: false,
            IsPopular: false,
            EnvKeyNames: Array.Empty<string>(),
            EnvEndpointNames: Array.Empty<string>(),
            DefaultChatModel: null,
            DefaultEmbeddingModel: null,
            DefaultDecisionModel: null,
            DefaultFastModel: null),

        new AiProviderDefinition(
            "llamacpp",
            "llama.cpp server",
            "Local",
            "None",
            "Local OpenAI-compatible server (llama-server).",
            RequiresBaseUrl: true,
            SupportsModelDiscovery: true,
            DocsUrl: "https://github.com/ggml-org/llama.cpp",
            RuntimeProvider: AiProviders.OpenAiCompatible,
            DefaultEndpoint: "http://localhost:8080/v1",
            IconGlyph: "▤",
            RecommendationBadge: string.Empty,
            SourceBadge: "Local",
            RequiresApiKey: false,
            IsPopular: false,
            EnvKeyNames: Array.Empty<string>(),
            EnvEndpointNames: Array.Empty<string>(),
            DefaultChatModel: null,
            DefaultEmbeddingModel: null,
            DefaultDecisionModel: null,
            DefaultFastModel: null)
    };

    public static AiProviderDefinition? Find(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        return All.FirstOrDefault(def => string.Equals(def.Id, id.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    public static IReadOnlyList<AiProviderDefinition> Popular { get; } =
        All.Where(def => def.IsPopular).ToList();

    public static IReadOnlyList<AiProviderDefinition> More { get; } =
        All.Where(def => !def.IsPopular).ToList();

    public static AiProviderDefinition GetDefinition(AiProviderConnection connection)
    {
        var known = Find(connection.Id);
        if (known is not null && !connection.IsCustom) return known;
        return new AiProviderDefinition(
            connection.Id,
            string.IsNullOrWhiteSpace(connection.Name) ? "Custom provider" : connection.Name,
            string.IsNullOrWhiteSpace(connection.Category) ? "Custom" : connection.Category,
            "Optional API key",
            string.IsNullOrWhiteSpace(connection.Description)
                ? "Custom OpenAI-compatible endpoint."
                : connection.Description,
            RequiresBaseUrl: true,
            SupportsModelDiscovery: connection.SupportsModelDiscovery,
            DocsUrl: connection.DocsUrl ?? string.Empty,
            RuntimeProvider: AiProviders.OpenAiCompatible,
            DefaultEndpoint: connection.Endpoint,
            IconGlyph: "◇",
            RecommendationBadge: string.Empty,
            SourceBadge: "Custom",
            RequiresApiKey: false,
            IsPopular: false,
            EnvKeyNames: Array.Empty<string>(),
            EnvEndpointNames: Array.Empty<string>(),
            DefaultChatModel: null,
            DefaultEmbeddingModel: null,
            DefaultDecisionModel: null,
            DefaultFastModel: null);
    }

    public static AiProviderDefinition CreateCustomDefinition(string? name = null) => new(
        string.Empty,
        string.IsNullOrWhiteSpace(name) ? "Custom provider" : name.Trim(),
        "Custom",
        "Optional API key",
        "Connect any OpenAI-compatible endpoint such as a local server, gateway, or proxy.",
        RequiresBaseUrl: true,
        SupportsModelDiscovery: true,
        DocsUrl: string.Empty,
        RuntimeProvider: AiProviders.OpenAiCompatible,
        DefaultEndpoint: "http://localhost:8000/v1",
        IconGlyph: "◇",
        RecommendationBadge: string.Empty,
        SourceBadge: "Custom",
        RequiresApiKey: false,
        IsPopular: false,
        EnvKeyNames: Array.Empty<string>(),
        EnvEndpointNames: Array.Empty<string>(),
        DefaultChatModel: null,
        DefaultEmbeddingModel: null,
        DefaultDecisionModel: null,
        DefaultFastModel: null);

    /// <summary>Maps an OpenAI-compatible endpoint back to a known registry provider when possible.</summary>
    public static AiProviderDefinition? MatchOpenAiCompatibleEndpoint(string? endpoint)
    {
        string value = (endpoint ?? string.Empty).Trim().ToLowerInvariant();
        if (value.Length == 0) return Find(OpenAiId);
        if (value.Contains("openrouter.ai")) return Find(OpenRouterId);
        if (value.Contains("api.openai.com")) return Find(OpenAiId);
        if (value.Contains("api.groq.com")) return Find("groq");
        if (value.Contains("api.mistral.ai")) return Find("mistral");
        if (value.Contains("api.deepseek.com") || value.Contains("deepseek.com")) return Find("deepseek");
        if (value.Contains("api.together.xyz")) return Find("together");
        if (value.Contains("localhost:1234") || value.Contains("127.0.0.1:1234")) return Find("lmstudio");
        if (value.Contains("localhost:8080") || value.Contains("127.0.0.1:8080")) return Find("llamacpp");
        return null;
    }
}
