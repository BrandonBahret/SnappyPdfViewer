namespace SnappyPdfViewer.Models;

/// <summary>The three model roles configured independently in Settings and resolved from the environment.</summary>
public enum AiRole
{
    Llm,
    Embedding,
    Decision,

    /// <summary>Optional fast/lightweight model used for low-latency tasks and presets.</summary>
    Fast
}

/// <summary>Supported official API families. Ollama local and Ollama Cloud share the native Ollama protocol.</summary>
public static class AiProviders
{
    public const string Ollama = "ollama";
    public const string OllamaCloud = "ollama-cloud";
    public const string OpenAiCompatible = "openai-compatible";
    public const string Google = "google";

    public sealed record ProviderChoice(string Id, string Name, string DefaultEndpoint, string KeyHint)
    {
        public override string ToString() => Name;
    }

    public static readonly IReadOnlyList<ProviderChoice> All = new[]
    {
        new ProviderChoice("", "Auto (environment, else Ollama local)", "http://localhost:11434", "No key for local Ollama"),
        new ProviderChoice(Ollama, "Ollama (local)", "http://localhost:11434", "No API key needed"),
        new ProviderChoice(OllamaCloud, "Ollama Cloud", "https://ollama.com", "OLLAMA_API_KEY"),
        new ProviderChoice(OpenAiCompatible, "OpenAI-compatible", "https://api.openai.com/v1", "OPENAI_API_KEY"),
        new ProviderChoice(Google, "Google Gemini", "https://generativelanguage.googleapis.com/v1beta", "GEMINI_API_KEY or GOOGLE_API_KEY")
    };

    public static string Normalize(string? value)
    {
        string v = (value ?? string.Empty).Trim().ToLowerInvariant().Replace('_', '-');
        return v switch
        {
            "" or "auto" => Ollama,
            "ollama" or "local" => Ollama,
            "ollama-cloud" or "ollamacloud" or "ollama.com" => OllamaCloud,
            "openai" or "openai-compatible" or "openai-compatible-api" or "compatible" => OpenAiCompatible,
            "google" or "gemini" or "google-gemini" or "google-ai" => Google,
            _ => OpenAiCompatible
        };
    }

    public static string DisplayName(string? provider) => Normalize(provider) switch
    {
        Ollama => "Ollama (local)",
        OllamaCloud => "Ollama Cloud",
        OpenAiCompatible => "OpenAI-compatible",
        Google => "Google Gemini",
        _ => "Ollama (local)"
    };

    public static string DefaultEndpoint(string provider) => Normalize(provider) switch
    {
        Ollama => "http://localhost:11434",
        OllamaCloud => "https://ollama.com",
        OpenAiCompatible => "https://api.openai.com/v1",
        Google => "https://generativelanguage.googleapis.com/v1beta",
        _ => "http://localhost:11434"
    };

    public static string DefaultModel(AiRole role, string provider) => (Normalize(provider), role) switch
    {
        (OllamaCloud, AiRole.Llm) => "gemma4:31b",
        (OllamaCloud, AiRole.Embedding) => "embeddinggemma",
        (OllamaCloud, AiRole.Decision) => "clef",
        (OpenAiCompatible, AiRole.Llm) => "gpt-4o-mini",
        (OpenAiCompatible, AiRole.Embedding) => "text-embedding-3-small",
        (OpenAiCompatible, AiRole.Decision) => "gpt-4o-mini",
        (OpenAiCompatible, AiRole.Fast) => "gpt-4o-mini",
        (Google, AiRole.Llm) => "gemini-2.5-flash",
        (Google, AiRole.Embedding) => "gemini-embedding-2",
        (Google, AiRole.Decision) => "gemini-decision-2",
        (Google, AiRole.Fast) => "gemini-2.5-flash",
        (OllamaCloud, AiRole.Fast) => "gemma4:31b",
        _ => string.Empty
    };

    public static bool RequiresApiKey(string provider) => Normalize(provider) != Ollama;

    /// <summary>
    /// Accepts a pasted full API URL as well as a base URL by stripping paths the clients append themselves.
    /// For example, https://api.openai.com/v1/models becomes https://api.openai.com/v1.
    /// </summary>
    public static string NormalizeEndpoint(string provider, string? endpoint)
    {
        string value = (endpoint ?? string.Empty).Trim().TrimEnd('/');
        if (value.Length == 0) return value;
        string normalizedProvider = Normalize(provider);
        if (normalizedProvider == OpenAiCompatible)
        {
            foreach (string suffix in new[] { "/chat/completions", "/completions", "/embeddings", "/models", "/responses" })
            {
                if (value.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    value = value[..^suffix.Length].TrimEnd('/');
                    break;
                }
            }
        }
        else if (normalizedProvider is Ollama or OllamaCloud)
        {
            foreach (string suffix in new[] { "/v1/systemone", "/api/chat", "/api/embed", "/api/tags", "/api" })
            {
                if (value.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    value = value[..^suffix.Length].TrimEnd('/');
                    break;
                }
            }
        }
        else if (normalizedProvider == Google)
        {
            foreach (string suffix in new[] { "/models" })
            {
                if (value.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    value = value[..^suffix.Length].TrimEnd('/');
                    break;
                }
            }
        }
        return value;
    }
}

/// <summary>Persisted per-role provider configuration. API keys are stored DPAPI-encrypted.</summary>
public sealed class AiProviderSettings
{
    /// <summary>Registry connection this role is assigned to, when configured through the Providers page.</summary>
    public string ConnectionId { get; set; } = string.Empty;

    /// <summary>Empty means "auto": use the role environment variable, otherwise Ollama local.</summary>
    public string Provider { get; set; } = string.Empty;
    public string Endpoint { get; set; } = string.Empty;
    public string ApiKeyProtected { get; set; } = string.Empty;
    public string Model { get; set; } = string.Empty;
    public int? Dimensions { get; set; }

    public AiProviderSettings Clone() => (AiProviderSettings)MemberwiseClone();

    public void Normalize()
    {
        ConnectionId = (ConnectionId ?? string.Empty).Trim();
        Provider = (Provider ?? string.Empty).Trim().ToLowerInvariant();
        Endpoint = (Endpoint ?? string.Empty).Trim();
        ApiKeyProtected = (ApiKeyProtected ?? string.Empty).Trim();
        Model = (Model ?? string.Empty).Trim();
        if (Dimensions is int dims && (dims < 1 || dims > 32_768)) Dimensions = null;
    }
}

/// <summary>Effective configuration for one role after persisted settings, environment, and defaults are merged.</summary>
public sealed record AiRuntimeConfig(
    AiRole Role,
    string Provider,
    string Endpoint,
    string ApiKey,
    string Model,
    int? Dimensions,
    bool RequiresApiKey = true)
{
    public string ProviderDisplayName => AiProviders.DisplayName(Provider);
    public bool IsOllama => Provider is AiProviders.Ollama or AiProviders.OllamaCloud;
    public bool IsOllamaCloud => Provider == AiProviders.OllamaCloud;
    public string Describe() => string.IsNullOrWhiteSpace(Model) ? ProviderDisplayName : $"{ProviderDisplayName} · {Model}";
}

/// <summary>A model listed by a provider, with optional capability tags when the provider reports them.</summary>
public sealed record AiModelDescriptor(string Name, IReadOnlyList<string> Capabilities)
{
    public bool HasCapability(string capability) =>
        Capabilities.Any(value => string.Equals(value, capability, StringComparison.OrdinalIgnoreCase));
}
