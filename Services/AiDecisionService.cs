using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SnappyPdfViewer.Models;

namespace SnappyPdfViewer.Services;

/// <summary>A retrieved passage paired with the decision model's relevance probability (0–1).</summary>
public sealed record PassageRelevance(DocumentPassage Passage, double Relevance);

/// <summary>
/// Scores how relevant retrieved document excerpts are to a user's question. Uses Ollama System
/// One (<c>/v1/systemone</c>) for local/cloud Ollama, Google's Decisions API
/// (<c>/v1beta/decisions</c>, gemini-decision-* models), or JSON structured output from an
/// OpenAI-compatible chat model.
/// </summary>
public sealed class AiDecisionService
{
    public const int MaxQuestionsPerRequest = 64;
    public const double DefaultRelevanceThreshold = 0.5;

    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromMinutes(3) };

    public async Task<IReadOnlyList<PassageRelevance>> ScoreRelevanceAsync(
        AiRuntimeConfig config,
        string query,
        IReadOnlyList<DocumentPassage> passages,
        CancellationToken token = default)
    {
        if (passages.Count == 0) return Array.Empty<PassageRelevance>();
        string? validation = AiConfiguration.Validate(config);
        if (validation is not null) throw new InvalidOperationException(validation);

        int count = Math.Min(passages.Count, MaxQuestionsPerRequest);
        var list = config.Provider switch
        {
            AiProviders.Ollama or AiProviders.OllamaCloud => await ScoreOllamaAsync(config, query, passages, count, token),
            AiProviders.Google => await ScoreGoogleAsync(config, query, passages, count, token),
            AiProviders.OpenAiCompatible => await ScoreOpenAiCompatibleAsync(config, query, passages, count, token),
            _ => throw new InvalidOperationException($"Unsupported provider: {config.Provider}.")
        };
        return list;
    }

    public async Task<IReadOnlyList<DocumentPassage>> FilterRelevantAsync(
        AiRuntimeConfig config,
        string query,
        IReadOnlyList<DocumentPassage> passages,
        double threshold,
        CancellationToken token = default)
    {
        var scores = await ScoreRelevanceAsync(config, query, passages, token);
        return scores.Where(score => score.Relevance >= threshold)
            .Select(score => score.Passage)
            .ToList();
    }

    private static async Task<IReadOnlyList<PassageRelevance>> ScoreOllamaAsync(
        AiRuntimeConfig config,
        string query,
        IReadOnlyList<DocumentPassage> passages,
        int count,
        CancellationToken token)
    {
        var questions = new Dictionary<string, object>(count);
        var statePassages = new List<StatePassage>(count);
        for (int i = 0; i < count; i++)
        {
            string key = $"excerpt_{i + 1}";
            questions[key] = new NoulQuestion(
                "noul",
                RelevantInstruction(key),
                new NoulCriteria(
                    "The excerpt does not help answer the question.",
                    "The excerpt contains information that helps answer the question."));
            statePassages.Add(new StatePassage(key, passages[i].Title ?? string.Empty, passages[i].Text));
        }

        var request = new SystemOneRequest(config.Model, new StatePayload(query, statePassages), questions);
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, AiModelCatalog.BuildUri(config.Endpoint, "/v1/systemone"))
        {
            Content = JsonContent.Create(request)
        };
        AiModelCatalog.AddBearer(httpRequest, config.ApiKey);
        using var response = await Client.SendAsync(httpRequest, token);
        if (!response.IsSuccessStatusCode)
        {
            string body = await response.Content.ReadAsStringAsync(token);
            throw new InvalidOperationException(AiHttpErrors.Extract(response, config.ProviderDisplayName, body));
        }

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
        var root = json.RootElement;
        if (!root.TryGetProperty("answers", out var answers) || answers.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException($"{config.ProviderDisplayName} returned an empty decision response.");

        var scores = new List<PassageRelevance>(count);
        for (int i = 0; i < count; i++)
        {
            string key = $"excerpt_{i + 1}";
            if (!answers.TryGetProperty(key, out var answer) ||
                !answer.TryGetProperty("noul", out var noul) ||
                noul.ValueKind != JsonValueKind.Number || !noul.TryGetDouble(out double probability))
                throw new InvalidOperationException($"{config.ProviderDisplayName} returned an incomplete decision response.");
            scores.Add(new PassageRelevance(passages[i], Math.Clamp(probability, 0.0, 1.0)));
        }
        return scores;
    }

    private static async Task<IReadOnlyList<PassageRelevance>> ScoreGoogleAsync(
        AiRuntimeConfig config,
        string query,
        IReadOnlyList<DocumentPassage> passages,
        int count,
        CancellationToken token)
    {
        var input = new StringBuilder();
        input.Append("query: ").AppendLine(query).AppendLine();
        for (int i = 0; i < count; i++)
        {
            string key = $"excerpt_{i + 1}";
            string title = string.IsNullOrWhiteSpace(passages[i].Title) ? string.Empty : $" ({passages[i].Title})";
            input.Append(key).Append(title).Append(": ").AppendLine(passages[i].Text).AppendLine();
        }

        var questions = new Dictionary<string, object>(count);
        for (int i = 0; i < count; i++)
        {
            string key = $"excerpt_{i + 1}";
            questions[key] = new Dictionary<string, object?>
            {
                ["type"] = "noul",
                ["instructions"] = RelevantInstruction(key),
                ["criteria"] = new Dictionary<string, string>
                {
                    ["true_description"] = "The excerpt contains information that helps answer the question.",
                    ["false_description"] = "The excerpt is unrelated, merely shares a topic or keyword, or does not help answer the question."
                }
            };
        }

        var payload = new Dictionary<string, object?>
        {
            ["model"] = config.Model,
            ["input"] = input.ToString(),
            ["questions"] = questions
        };
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, AiModelCatalog.BuildUri(config.Endpoint, "/decisions"))
        {
            Content = JsonContent.Create(payload)
        };
        httpRequest.Headers.TryAddWithoutValidation("x-goog-api-key", config.ApiKey);
        using var response = await Client.SendAsync(httpRequest, token);
        if (!response.IsSuccessStatusCode)
        {
            string body = await response.Content.ReadAsStringAsync(token);
            throw new InvalidOperationException(AiHttpErrors.Extract(response, config.ProviderDisplayName, body));
        }

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
        var root = json.RootElement;
        if (!root.TryGetProperty("answers", out var answers) || answers.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException($"{config.ProviderDisplayName} returned an empty decision response.");

        var scores = new List<PassageRelevance>(count);
        for (int i = 0; i < count; i++)
        {
            string key = $"excerpt_{i + 1}";
            if (!answers.TryGetProperty(key, out var answer) ||
                !answer.TryGetProperty("noul", out var noul) ||
                noul.ValueKind != JsonValueKind.Number || !noul.TryGetDouble(out double probability))
                throw new InvalidOperationException($"{config.ProviderDisplayName} returned an incomplete decision response.");
            scores.Add(new PassageRelevance(passages[i], Math.Clamp(probability, 0.0, 1.0)));
        }
        return scores;
    }

    private static async Task<IReadOnlyList<PassageRelevance>> ScoreOpenAiCompatibleAsync(
        AiRuntimeConfig config,
        string query,
        IReadOnlyList<DocumentPassage> passages,
        int count,
        CancellationToken token)
    {
        var excerpts = new StringBuilder();
        for (int i = 0; i < count; i++)
        {
            string title = string.IsNullOrWhiteSpace(passages[i].Title) ? string.Empty : $" ({passages[i].Title})";
            excerpts.Append("excerpt_").Append(i + 1).Append(title).Append(": ")
                .AppendLine(passages[i].Text).AppendLine();
        }

        string systemPrompt =
            "You are a relevance judge. For each numbered excerpt, return the probability from 0 to 1 that it contains information " +
            "that helps answer the user's question. Answer 0 if it is unrelated, only shares a topic/keyword, or does not help answer. " +
            "Respond with JSON only in this exact shape: {\"scores\":[0.0,0.0,...]} with one number per excerpt in order.";
        var payload = new Dictionary<string, object?>
        {
            ["model"] = config.Model,
            ["messages"] = new object[]
            {
                new Dictionary<string, string> { ["role"] = "system", ["content"] = systemPrompt },
                new Dictionary<string, string>
                {
                    ["role"] = "user",
                    ["content"] = $"question: {query}\n\n{excerpts}"
                }
            },
            ["temperature"] = 0.0,
            ["response_format"] = new Dictionary<string, string> { ["type"] = "json_object" }
        };

        string body = await PostDecisionChatAsync(config, payload, token);
        using var json = JsonDocument.Parse(body);
        var root = json.RootElement;
        if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
            throw new InvalidOperationException($"{config.ProviderDisplayName} returned an empty decision response.");
        string? content = null;
        if (choices[0].TryGetProperty("message", out var message) &&
            message.TryGetProperty("content", out var contentElement) &&
            contentElement.ValueKind == JsonValueKind.String)
            content = contentElement.GetString();
        if (string.IsNullOrWhiteSpace(content))
            throw new InvalidOperationException($"{config.ProviderDisplayName} returned an empty decision response.");

        var scores = ParseOpenAiScores(content, count, config.ProviderDisplayName);
        var result = new List<PassageRelevance>(count);
        for (int i = 0; i < count; i++)
            result.Add(new PassageRelevance(passages[i], Math.Clamp(scores[i], 0.0, 1.0)));
        return result;
    }

    private static async Task<string> PostDecisionChatAsync(AiRuntimeConfig config, Dictionary<string, object?> payload, CancellationToken token)
    {
        using var firstRequest = new HttpRequestMessage(HttpMethod.Post, AiModelCatalog.BuildUri(config.Endpoint, "/chat/completions"))
        {
            Content = JsonContent.Create(payload)
        };
        AiModelCatalog.AddBearer(firstRequest, config.ApiKey);
        using var firstResponse = await Client.SendAsync(firstRequest, token);
        string body = await firstResponse.Content.ReadAsStringAsync(token);
        if (firstResponse.IsSuccessStatusCode) return body;

        // Some OpenAI-compatible servers reject response_format; retry once without it.
        if ((int)firstResponse.StatusCode == 400 && payload.Remove("response_format"))
        {
            using var retryRequest = new HttpRequestMessage(HttpMethod.Post, AiModelCatalog.BuildUri(config.Endpoint, "/chat/completions"))
            {
                Content = JsonContent.Create(payload)
            };
            AiModelCatalog.AddBearer(retryRequest, config.ApiKey);
            using var retryResponse = await Client.SendAsync(retryRequest, token);
            string retryBody = await retryResponse.Content.ReadAsStringAsync(token);
            if (!retryResponse.IsSuccessStatusCode)
                throw new InvalidOperationException(AiHttpErrors.Extract(retryResponse, config.ProviderDisplayName, retryBody));
            return retryBody;
        }
        throw new InvalidOperationException(AiHttpErrors.Extract(firstResponse, config.ProviderDisplayName, body));
    }

    private static List<double> ParseOpenAiScores(string content, int expectedCount, string providerName)
    {
        string text = content.Trim();
        int start = text.IndexOf('{');
        int end = text.LastIndexOf('}');
        if (start >= 0 && end > start) text = text[start..(end + 1)];
        try
        {
            using var json = JsonDocument.Parse(text);
            var root = json.RootElement;
            if (root.TryGetProperty("scores", out var scoresElement) && scoresElement.ValueKind == JsonValueKind.Array)
            {
                var values = new List<double>();
                foreach (var item in scoresElement.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Number && item.TryGetDouble(out double value))
                        values.Add(value);
                    else if (item.ValueKind == JsonValueKind.Object &&
                             item.TryGetProperty("relevance", out var relevance) &&
                             relevance.TryGetDouble(out double nested))
                        values.Add(nested);
                }
                if (values.Count >= expectedCount) return values;
            }
        }
        catch (JsonException)
        {
            // Fall through to the shared error below.
        }
        throw new InvalidOperationException($"{providerName} returned an invalid decision response (expected {expectedCount} numeric scores).");
    }

    private static string RelevantInstruction(string key) =>
        $"Is the excerpt named `{key}` relevant to answering the user's question in `query`? " +
        "Answer true only if the excerpt contains information that helps answer the question. " +
        "Answer false if it is unrelated, merely shares a topic or keyword, or does not help answer the question.";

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
}
