using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SnappyPdfViewer.Services;

/// <summary>One message in an Ollama /api/chat conversation.</summary>
public sealed record OllamaChatMessage(string Role, string Content);

/// <summary>
/// Streams grounded chat answers from a local Ollama server. Document retrieval and prompt
/// construction live in the UI/service layer; this class only owns the HTTP conversation.
/// </summary>
public sealed class OllamaChatService
{
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromMinutes(10) };

    public async Task<List<string>> GetModelsAsync(string endpoint, CancellationToken token = default)
    {
        var baseUri = CreateBaseUri(endpoint);
        using var response = await Client.GetAsync(new Uri(baseUri, "/api/tags"), token);
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<ModelsResponse>(cancellationToken: token)
            ?? throw new InvalidOperationException("Ollama returned an empty model list.");
        return result.Models.Select(model => model.Name)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Streams content deltas from /api/chat. The HTTP response stays open until the model
    /// reports done, so answers appear token-by-token in the chat transcript.
    /// </summary>
    public async IAsyncEnumerable<string> StreamChatAsync(
        string endpoint,
        string model,
        IReadOnlyList<OllamaChatMessage> messages,
        [EnumeratorCancellation] CancellationToken token = default)
    {
        var baseUri = CreateBaseUri(endpoint);
        model = model.Trim();
        if (string.IsNullOrWhiteSpace(model))
            throw new InvalidOperationException("Choose a chat model first.");

        var request = new ChatRequest(
            model,
            messages.Select(message => new ChatRequestMessage(message.Role, message.Content)).ToArray(),
            Stream: true);

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, new Uri(baseUri, "/api/chat"))
        {
            Content = JsonContent.Create(request)
        };
        using var response = await Client.SendAsync(httpRequest, HttpCompletionOption.ResponseHeadersRead, token);
        if (!response.IsSuccessStatusCode)
        {
            string body = await response.Content.ReadAsStringAsync(token);
            throw new InvalidOperationException(ExtractError(body) ?? $"Ollama returned HTTP {(int)response.StatusCode}.");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(token);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        while (true)
        {
            string? line = await reader.ReadLineAsync(token);
            if (line is null) break;
            line = line.Trim();
            if (line.Length == 0) continue;

            string? content = null;
            bool done = false;
            try
            {
                using var json = JsonDocument.Parse(line);
                var root = json.RootElement;
                if (root.TryGetProperty("error", out var error))
                    throw new InvalidOperationException(error.GetString() ?? "Ollama returned an error.");
                if (root.TryGetProperty("message", out var message) &&
                    message.TryGetProperty("content", out var contentElement))
                    content = contentElement.GetString();
                if (root.TryGetProperty("done", out var doneElement) && doneElement.ValueKind == JsonValueKind.True)
                    done = true;
            }
            catch (JsonException)
            {
                continue;
            }

            if (!string.IsNullOrEmpty(content)) yield return content;
            if (done) break;
        }
    }

    private static Uri CreateBaseUri(string endpoint)
    {
        endpoint = endpoint.Trim().TrimEnd('/');
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var baseUri))
            throw new InvalidOperationException("Enter a valid Ollama URL.");
        return baseUri;
    }

    private static string? ExtractError(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            using var json = JsonDocument.Parse(body);
            return json.RootElement.TryGetProperty("error", out var error) ? error.GetString() : null;
        }
        catch (JsonException)
        {
            return body.Length > 240 ? body[..240] : body;
        }
    }

    private sealed record ChatRequest(
        [property: JsonPropertyName("model")] string Model,
        [property: JsonPropertyName("messages")] ChatRequestMessage[] Messages,
        [property: JsonPropertyName("stream")] bool Stream);

    private sealed record ChatRequestMessage(
        [property: JsonPropertyName("role")] string Role,
        [property: JsonPropertyName("content")] string Content);

    private sealed class ModelsResponse
    {
        [JsonPropertyName("models")] public List<ModelInfo> Models { get; set; } = new();
    }

    private sealed class ModelInfo
    {
        [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    }
}
