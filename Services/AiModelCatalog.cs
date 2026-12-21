using System.Net.Http;
using System.Text.Json;
using SnappyPdfViewer.Models;

namespace SnappyPdfViewer.Services;

/// <summary>Lists models from the selected provider and filters them by role capability or name.</summary>
public static class AiModelCatalog
{
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(45) };

    public static async Task<List<AiModelDescriptor>> GetModelsAsync(AiRuntimeConfig config, CancellationToken token = default)
    {
        if (!Uri.TryCreate(config.Endpoint, UriKind.Absolute, out _))
            throw new InvalidOperationException($"Enter a valid {config.ProviderDisplayName} endpoint URL.");

        return config.Provider switch
        {
            AiProviders.Ollama or AiProviders.OllamaCloud => await GetOllamaModelsAsync(config, token),
            AiProviders.OpenAiCompatible => await GetOpenAiModelsAsync(config, token),
            AiProviders.Google => await GetGoogleModelsAsync(config, token),
            _ => new List<AiModelDescriptor>()
        };
    }

    public static List<AiModelDescriptor> FilterForRole(IReadOnlyList<AiModelDescriptor> models, AiRole role)
    {
        if (models.Count == 0) return new List<AiModelDescriptor>();
        bool hasCapabilities = models.Any(model => model.Capabilities.Count > 0);

        if (hasCapabilities)
        {
            string capability = role switch
            {
                AiRole.Llm => "completion",
                AiRole.Embedding => "embedding",
                AiRole.Decision => "decision",
                _ => "completion"
            };
            var withCapability = models.Where(model => model.HasCapability(capability)).ToList();
            // OpenAI/Google listings carry no Ollama tags; only filter strictly when any tags exist.
            if (withCapability.Count > 0) return withCapability;
        }

        return role switch
        {
            AiRole.Embedding => FilterEmbedding(models),
            AiRole.Decision => FilterDecision(models),
            _ => FilterChat(models)
        };
    }

    private static List<AiModelDescriptor> FilterChat(IReadOnlyList<AiModelDescriptor> models)
    {
        var result = models.Where(model => !LooksLikeEmbeddingModel(model.Name) && !LooksLikeDecisionModel(model.Name)).ToList();
        return result.Count > 0 ? result : models.ToList();
    }

    private static List<AiModelDescriptor> FilterEmbedding(IReadOnlyList<AiModelDescriptor> models)
    {
        var result = models.Where(model => LooksLikeEmbeddingModel(model.Name)).ToList();
        return result.Count > 0 ? result : models.ToList();
    }

    private static List<AiModelDescriptor> FilterDecision(IReadOnlyList<AiModelDescriptor> models)
    {
        var result = models.Where(model => LooksLikeDecisionModel(model.Name)).ToList();
        return result;
    }

    private static bool LooksLikeEmbeddingModel(string name)
    {
        string lower = name.ToLowerInvariant();
        return lower.Contains("embed") || lower.Contains("bge") || lower.Contains("nomic") ||
               lower.Contains("mxbai") || lower.Contains("minilm") || lower.Contains("snowflake") ||
               lower.Contains("gte-") || lower.StartsWith("e5") || lower.Contains("/e5");
    }

    private static bool LooksLikeDecisionModel(string name)
    {
        string lower = name.ToLowerInvariant();
        string baseName = lower.Contains(':') ? lower[..lower.IndexOf(':')] : lower;
        return baseName is "nimble" or "tev1" or "clef" or "clef-flash" || lower.Contains("decision");
    }

    private static async Task<List<AiModelDescriptor>> GetOllamaModelsAsync(AiRuntimeConfig config, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, BuildUri(config.Endpoint, "/api/tags"));
        AddBearer(request, config.ApiKey);
        using var response = await Client.SendAsync(request, token);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(AiHttpErrors.Extract(response, config.ProviderDisplayName, await response.Content.ReadAsStringAsync(token)));
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
        var list = new List<AiModelDescriptor>();
        if (json.RootElement.TryGetProperty("models", out var modelsElement) && modelsElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var model in modelsElement.EnumerateArray())
            {
                if (!model.TryGetProperty("name", out var nameElement)) continue;
                string? name = nameElement.GetString();
                if (string.IsNullOrWhiteSpace(name)) continue;
                var capabilities = new List<string>();
                if (model.TryGetProperty("capabilities", out var caps) && caps.ValueKind == JsonValueKind.Array)
                    foreach (var cap in caps.EnumerateArray())
                        if (cap.GetString() is { Length: > 0 } value) capabilities.Add(value);
                list.Add(new AiModelDescriptor(name, capabilities));
            }
        }
        return list
            .GroupBy(model => model.Name, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .OrderBy(model => model.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static async Task<List<AiModelDescriptor>> GetOpenAiModelsAsync(AiRuntimeConfig config, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, BuildUri(config.Endpoint, "/models"));
        AddBearer(request, config.ApiKey);
        using var response = await Client.SendAsync(request, token);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(AiHttpErrors.Extract(response, config.ProviderDisplayName, await response.Content.ReadAsStringAsync(token)));
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
        var list = new List<AiModelDescriptor>();
        if (json.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
        {
            foreach (var model in data.EnumerateArray())
            {
                if (!model.TryGetProperty("id", out var idElement)) continue;
                string? id = idElement.GetString();
                if (!string.IsNullOrWhiteSpace(id)) list.Add(new AiModelDescriptor(id, Array.Empty<string>()));
            }
        }
        return list.DistinctBy(model => model.Name, StringComparer.OrdinalIgnoreCase)
            .OrderBy(model => model.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static async Task<List<AiModelDescriptor>> GetGoogleModelsAsync(AiRuntimeConfig config, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, BuildUri(config.Endpoint, "/models?pageSize=1000"));
        request.Headers.TryAddWithoutValidation("x-goog-api-key", config.ApiKey);
        using var response = await Client.SendAsync(request, token);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(AiHttpErrors.Extract(response, config.ProviderDisplayName, await response.Content.ReadAsStringAsync(token)));
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
        var list = new List<AiModelDescriptor>();
        if (json.RootElement.TryGetProperty("models", out var modelsElement) && modelsElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var model in modelsElement.EnumerateArray())
            {
                if (!model.TryGetProperty("name", out var nameElement)) continue;
                string? name = nameElement.GetString();
                if (string.IsNullOrWhiteSpace(name)) continue;
                if (name.StartsWith("models/", StringComparison.OrdinalIgnoreCase)) name = name["models/".Length..];
                var capabilities = new List<string>();
                if (model.TryGetProperty("supportedGenerationMethods", out var methods) && methods.ValueKind == JsonValueKind.Array)
                {
                    foreach (var method in methods.EnumerateArray())
                    {
                        string? value = method.GetString();
                        if (value is null) continue;
                        if (value.Contains("generateContent", StringComparison.OrdinalIgnoreCase) && !capabilities.Contains("completion"))
                            capabilities.Add("completion");
                        if (value.Contains("embed", StringComparison.OrdinalIgnoreCase) && !capabilities.Contains("embedding"))
                            capabilities.Add("embedding");
                        if (value.Contains("decision", StringComparison.OrdinalIgnoreCase) && !capabilities.Contains("decision"))
                            capabilities.Add("decision");
                    }
                }
                if (name.Contains("embedding", StringComparison.OrdinalIgnoreCase) && !capabilities.Contains("embedding"))
                    capabilities.Add("embedding");
                if (name.Contains("decision", StringComparison.OrdinalIgnoreCase) && !capabilities.Contains("decision"))
                    capabilities.Add("decision");
                // Decision models cannot generate text, so do not advertise completion for them.
                if (name.Contains("decision", StringComparison.OrdinalIgnoreCase))
                    capabilities.RemoveAll(cap => cap.Equals("completion", StringComparison.OrdinalIgnoreCase));
                list.Add(new AiModelDescriptor(name, capabilities));
            }
        }
        return list.DistinctBy(model => model.Name, StringComparer.OrdinalIgnoreCase)
            .OrderBy(model => model.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    internal static Uri BuildUri(string endpoint, string suffix)
    {
        endpoint = endpoint.Trim().TrimEnd('/');
        if (!Uri.TryCreate(endpoint + suffix, UriKind.Absolute, out var uri))
            throw new InvalidOperationException("Enter a valid provider URL.");
        return uri;
    }

    internal static void AddBearer(HttpRequestMessage request, string apiKey)
    {
        if (!string.IsNullOrWhiteSpace(apiKey))
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey.Trim());
    }
}

internal static class AiHttpErrors
{
    public static string Extract(HttpResponseMessage response, string providerName, string body)
    {
        string? message = ExtractMessage(body);
        if (!string.IsNullOrWhiteSpace(message))
            return $"{providerName} returned HTTP {(int)response.StatusCode}: {message.Trim()}";
        return $"{providerName} returned HTTP {(int)response.StatusCode}.";
    }

    public static string? ExtractMessage(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            using var json = JsonDocument.Parse(body);
            var root = json.RootElement;
            if (root.TryGetProperty("error", out var error))
            {
                if (error.ValueKind == JsonValueKind.String) return error.GetString();
                if (error.ValueKind == JsonValueKind.Object)
                {
                    if (error.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String)
                        return message.GetString();
                    if (error.TryGetProperty("error", out var nested) && nested.ValueKind == JsonValueKind.String)
                        return nested.GetString();
                }
                return error.ToString();
            }
            if (root.TryGetProperty("detail", out var detail)) return detail.ToString();
            if (root.TryGetProperty("message", out var rootMessage) && rootMessage.ValueKind == JsonValueKind.String)
                return rootMessage.GetString();
        }
        catch (JsonException)
        {
            // Fall back to raw body snippet.
        }
        return body.Length > 240 ? body[..240] : body;
    }
}
