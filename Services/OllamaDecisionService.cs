using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using SnappyPdfViewer.Models;

namespace SnappyPdfViewer.Services;

/// <summary>A retrieved passage paired with the decision model's relevance probability (0–1).</summary>
public sealed record PassageRelevance(DocumentPassage Passage, double Relevance);

/// <summary>
/// Scores how relevant retrieved document excerpts are to a user's question using an Ollama
/// decision model through the System One endpoint (<c>/v1/systemone</c>, Ollama 0.35+).
/// Each excerpt becomes its own yes/no (<c>noul</c>) question in a single request, and the
/// returned probability is compared against a user-tunable threshold before the excerpts are
/// passed to the chat model.
/// </summary>
public sealed class OllamaDecisionService
{
    public const int MaxQuestionsPerRequest = 64;
    public const double DefaultRelevanceThreshold = 0.5;

    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromMinutes(3) };

    /// <summary>
    /// Asks the decision model how relevant each passage is to <paramref name="query"/>.
    /// Returns one score per input passage, in the same order.
    /// </summary>
    public async Task<IReadOnlyList<PassageRelevance>> ScoreRelevanceAsync(
        string endpoint,
        string model,
        string query,
        IReadOnlyList<DocumentPassage> passages,
        CancellationToken token = default)
    {
        if (passages.Count == 0) return Array.Empty<PassageRelevance>();

        endpoint = endpoint.Trim().TrimEnd('/');
        model = model.Trim();
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var baseUri))
            throw new InvalidOperationException("Enter a valid Ollama URL.");
        if (string.IsNullOrWhiteSpace(model))
            throw new InvalidOperationException("Choose a decision model first.");

        int count = Math.Min(passages.Count, MaxQuestionsPerRequest);
        var questions = new Dictionary<string, object>(count);
        var statePassages = new List<StatePassage>(count);
        for (int i = 0; i < count; i++)
        {
            string key = $"excerpt_{i + 1}";
            string instruction =
                $"Is the excerpt named `{key}` relevant to answering the user's question in `query`? " +
                "Answer true only if the excerpt contains information that helps answer the question. " +
                "Answer false if it is unrelated, merely shares a topic or keyword, or does not help answer the question.";
            questions[key] = new NoulQuestion(
                "noul",
                instruction,
                new NoulCriteria(
                    "The excerpt does not help answer the question.",
                    "The excerpt contains information that helps answer the question."));
            statePassages.Add(new StatePassage(key, passages[i].Title ?? string.Empty, passages[i].Text));
        }

        var request = new SystemOneRequest(
            model,
            new StatePayload(query, statePassages),
            questions);

        using var response = await Client.PostAsJsonAsync(new Uri(baseUri, "/v1/systemone"), request, token);
        if (!response.IsSuccessStatusCode)
        {
            string body = await response.Content.ReadAsStringAsync(token);
            throw new InvalidOperationException(
                ExtractError(body) ?? $"Ollama returned HTTP {(int)response.StatusCode}.");
        }

        var result = await response.Content.ReadFromJsonAsync<SystemOneResponse>(cancellationToken: token)
            ?? throw new InvalidOperationException("Ollama returned an empty decision response.");

        var scores = new List<PassageRelevance>(count);
        for (int i = 0; i < count; i++)
        {
            string key = $"excerpt_{i + 1}";
            if (!result.Answers.TryGetValue(key, out var answer) ||
                !answer.TryGetProperty("noul", out var noulElement) ||
                noulElement.ValueKind != JsonValueKind.Number ||
                !noulElement.TryGetDouble(out double probability))
            {
                throw new InvalidOperationException("Ollama returned an incomplete decision response.");
            }
            scores.Add(new PassageRelevance(passages[i], Math.Clamp(probability, 0.0, 1.0)));
        }
        return scores;
    }

    /// <summary>
    /// Returns the passages whose relevance probability is at least <paramref name="threshold"/>,
    /// preserving the original relevance ordering.
    /// </summary>
    public async Task<IReadOnlyList<DocumentPassage>> FilterRelevantAsync(
        string endpoint,
        string model,
        string query,
        IReadOnlyList<DocumentPassage> passages,
        double threshold,
        CancellationToken token = default)
    {
        var scores = await ScoreRelevanceAsync(endpoint, model, query, passages, token);
        return scores.Where(score => score.Relevance >= threshold)
            .Select(score => score.Passage)
            .ToList();
    }

    private static string? ExtractError(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            using var json = JsonDocument.Parse(body);
            if (json.RootElement.TryGetProperty("error", out var error))
            {
                string? message = error.ValueKind == JsonValueKind.String ? error.GetString() : error.ToString();
                if (!string.IsNullOrWhiteSpace(message)) return message;
            }
        }
        catch (JsonException)
        {
            // Fall through to the raw body snippet.
        }
        return body.Length > 240 ? body[..240] : body;
    }

    private sealed record SystemOneRequest(
        [property: JsonPropertyName("model")] string Model,
        [property: JsonPropertyName("state")] StatePayload State,
        [property: JsonPropertyName("questions")] Dictionary<string, object> Questions);

    private sealed record StatePayload(
        [property: JsonPropertyName("query")] string Query,
        [property: JsonPropertyName("excerpts")] List<StatePassage> Excerpts);

    private sealed record StatePassage(
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("title")] string Title,
        [property: JsonPropertyName("text")] string Text);

    private sealed record NoulQuestion(
        [property: JsonPropertyName("type")] string Type,
        [property: JsonPropertyName("instructions")] string Instructions,
        [property: JsonPropertyName("criteria")] NoulCriteria Criteria);

    private sealed record NoulCriteria(
        [property: JsonPropertyName("false")] string False,
        [property: JsonPropertyName("true")] string True);

    private sealed class SystemOneResponse
    {
        [JsonPropertyName("answers")] public Dictionary<string, JsonElement> Answers { get; set; } = new();
    }
}
