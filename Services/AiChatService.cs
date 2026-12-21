using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SnappyPdfViewer.Models;

namespace SnappyPdfViewer.Services;

/// <summary>One message in a chat conversation, including optional tool calls and tool results.</summary>
public sealed record OllamaChatMessage(
    string Role,
    string Content,
    IReadOnlyList<ChatToolCall>? ToolCalls = null,
    string? ToolCallId = null,
    string? ToolName = null);

/// <summary>
/// Streams grounded chat answers from local Ollama, Ollama Cloud, OpenAI-compatible endpoints,
/// or Google Gemini. Document retrieval and prompt construction live in the UI/service layer;
/// this class only owns the HTTP conversation.
/// </summary>
public sealed class AiChatService
{
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromMinutes(10) };

    public async Task<List<string>> GetModelsAsync(AiRuntimeConfig config, CancellationToken token = default) =>
        (await GetModelDescriptorsAsync(config, token)).Select(model => model.Name).ToList();

    public async Task<List<AiModelDescriptor>> GetModelDescriptorsAsync(AiRuntimeConfig config, CancellationToken token = default) =>
        await AiModelCatalog.GetModelsAsync(config, token);

    /// <summary>Streams assistant text. Tool calls are ignored; use <see cref="StreamChatEventsAsync"/> when tools are offered.</summary>
    public async IAsyncEnumerable<string> StreamChatAsync(
        AiRuntimeConfig config,
        IReadOnlyList<OllamaChatMessage> messages,
        [EnumeratorCancellation] CancellationToken token = default,
        bool? think = null,
        double? temperature = null)
    {
        await foreach (var item in StreamChatEventsAsync(config, messages, null, token, think, temperature))
        {
            if (item is ChatTextDelta delta)
                yield return delta.Text;
        }
    }

    /// <summary>Streams text deltas and any tool calls the model requests.</summary>
    public async IAsyncEnumerable<ChatStreamEvent> StreamChatEventsAsync(
        AiRuntimeConfig config,
        IReadOnlyList<OllamaChatMessage> messages,
        IReadOnlyList<ChatToolDefinition>? tools,
        [EnumeratorCancellation] CancellationToken token = default,
        bool? think = null,
        double? temperature = null)
    {
        string? error = AiConfiguration.Validate(config);
        if (error is not null) throw new InvalidOperationException(error);

        IAsyncEnumerable<ChatStreamEvent> stream = config.Provider switch
        {
            AiProviders.Ollama or AiProviders.OllamaCloud => StreamOllamaAsync(config, messages, tools, token, think, temperature),
            AiProviders.OpenAiCompatible => StreamOpenAiCompatibleAsync(config, messages, tools, token, temperature),
            AiProviders.Google => StreamGoogleAsync(config, messages, tools, token, think, temperature),
            _ => throw new InvalidOperationException($"Unsupported provider: {config.Provider}.")
        };
        await foreach (var item in stream.WithCancellation(token))
            yield return item;
    }

    private static async IAsyncEnumerable<ChatStreamEvent> StreamOllamaAsync(
        AiRuntimeConfig config,
        IReadOnlyList<OllamaChatMessage> messages,
        IReadOnlyList<ChatToolDefinition>? tools,
        [EnumeratorCancellation] CancellationToken token,
        bool? think,
        double? temperature)
    {
        var request = new ChatRequest(
            config.Model,
            messages.Select(BuildOllamaMessage).ToArray(),
            Stream: true,
            Think: think,
            Options: temperature is null ? null : new ChatRequestOptions(temperature.Value),
            Tools: tools is { Count: > 0 } ? BuildOllamaTools(tools) : null);

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, AiModelCatalog.BuildUri(config.Endpoint, "/api/chat"))
        {
            Content = JsonContent.Create(request)
        };
        AiModelCatalog.AddBearer(httpRequest, config.ApiKey);
        using var response = await Client.SendAsync(httpRequest, HttpCompletionOption.ResponseHeadersRead, token);
        if (!response.IsSuccessStatusCode)
        {
            string body = await response.Content.ReadAsStringAsync(token);
            throw CreateProviderError(config, response, body, tools is { Count: > 0 });
        }

        var toolCalls = new List<ChatToolCall>();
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
                {
                    string errorMessage = error.ValueKind == JsonValueKind.String
                        ? error.GetString() ?? $"{config.ProviderDisplayName} returned an error."
                        : AiHttpErrors.ExtractMessage(error.ToString()) ?? $"{config.ProviderDisplayName} returned an error.";
                    throw new InvalidOperationException(errorMessage);
                }
                if (root.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object)
                {
                    if (message.TryGetProperty("content", out var contentElement) &&
                        contentElement.ValueKind == JsonValueKind.String)
                        content = contentElement.GetString();
                    if (message.TryGetProperty("tool_calls", out var toolCallsElement) &&
                        toolCallsElement.ValueKind == JsonValueKind.Array)
                        ReadOllamaToolCalls(toolCallsElement, toolCalls);
                }
                if (root.TryGetProperty("done", out var doneElement) && doneElement.ValueKind == JsonValueKind.True)
                    done = true;
            }
            catch (JsonException)
            {
                continue;
            }

            if (!string.IsNullOrEmpty(content)) yield return new ChatTextDelta(content);
            if (done) break;
        }

        foreach (var call in toolCalls)
            yield return new ChatToolCallEvent(call);
    }

    private static async IAsyncEnumerable<ChatStreamEvent> StreamOpenAiCompatibleAsync(
        AiRuntimeConfig config,
        IReadOnlyList<OllamaChatMessage> messages,
        IReadOnlyList<ChatToolDefinition>? tools,
        [EnumeratorCancellation] CancellationToken token,
        double? temperature)
    {
        var payload = new Dictionary<string, object?>
        {
            ["model"] = config.Model,
            ["messages"] = messages.Select(BuildOpenAiMessage).ToArray(),
            ["stream"] = true
        };
        if (temperature is not null) payload["temperature"] = temperature.Value;
        if (tools is { Count: > 0 }) payload["tools"] = BuildOpenAiTools(tools);

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, AiModelCatalog.BuildUri(config.Endpoint, "/chat/completions"))
        {
            Content = JsonContent.Create(payload)
        };
        AiModelCatalog.AddBearer(httpRequest, config.ApiKey);
        using var response = await Client.SendAsync(httpRequest, HttpCompletionOption.ResponseHeadersRead, token);
        if (!response.IsSuccessStatusCode)
        {
            string body = await response.Content.ReadAsStringAsync(token);
            throw CreateProviderError(config, response, body, tools is { Count: > 0 });
        }

        var toolCallAccumulators = new SortedDictionary<int, OpenAiToolCallAccumulator>();
        await using var stream = await response.Content.ReadAsStreamAsync(token);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        while (true)
        {
            string? line = await reader.ReadLineAsync(token);
            if (line is null) break;
            line = line.Trim();
            if (line.Length == 0 || line.StartsWith(':')) continue;
            if (!line.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) continue;
            string data = line[5..].Trim();
            if (data.Length == 0) continue;
            if (data == "[DONE]") break;

            string? content = null;
            try
            {
                using var json = JsonDocument.Parse(data);
                var root = json.RootElement;
                if (root.TryGetProperty("error", out var error))
                    throw new InvalidOperationException(AiHttpErrors.ExtractMessage(error.ToString()) ?? $"{config.ProviderDisplayName} returned an error.");
                if (root.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() > 0)
                {
                    var choice = choices[0];
                    if (choice.TryGetProperty("delta", out var delta) && delta.ValueKind == JsonValueKind.Object)
                    {
                        if (delta.TryGetProperty("content", out var contentElement) &&
                            contentElement.ValueKind == JsonValueKind.String)
                            content = contentElement.GetString();
                        if (delta.TryGetProperty("tool_calls", out var deltaToolCalls) &&
                            deltaToolCalls.ValueKind == JsonValueKind.Array)
                            AccumulateOpenAiToolCalls(deltaToolCalls, toolCallAccumulators);
                    }
                    else if (choice.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object)
                    {
                        if (message.TryGetProperty("content", out var messageContent) &&
                            messageContent.ValueKind == JsonValueKind.String)
                            content = messageContent.GetString();
                        if (message.TryGetProperty("tool_calls", out var messageToolCalls) &&
                            messageToolCalls.ValueKind == JsonValueKind.Array)
                            AccumulateOpenAiToolCalls(messageToolCalls, toolCallAccumulators);
                    }
                }
            }
            catch (JsonException)
            {
                continue;
            }
            if (!string.IsNullOrEmpty(content)) yield return new ChatTextDelta(content);
        }

        foreach (var (index, accumulator) in toolCallAccumulators)
        {
            if (string.IsNullOrWhiteSpace(accumulator.Name)) continue;
            string id = string.IsNullOrWhiteSpace(accumulator.Id) ? $"call_{index}" : accumulator.Id!;
            string arguments = string.IsNullOrWhiteSpace(accumulator.Arguments) ? "{}" : accumulator.Arguments;
            yield return new ChatToolCallEvent(new ChatToolCall(id, accumulator.Name, arguments));
        }
    }

    private static async IAsyncEnumerable<ChatStreamEvent> StreamGoogleAsync(
        AiRuntimeConfig config,
        IReadOnlyList<OllamaChatMessage> messages,
        IReadOnlyList<ChatToolDefinition>? tools,
        [EnumeratorCancellation] CancellationToken token,
        bool? think,
        double? temperature)
    {
        string model = config.Model.StartsWith("models/", StringComparison.OrdinalIgnoreCase)
            ? config.Model["models/".Length..]
            : config.Model;
        var uri = AiModelCatalog.BuildUri(config.Endpoint, $"/models/{Uri.EscapeDataString(model)}:streamGenerateContent?alt=sse");

        string? systemText = string.Join("\n\n", messages
            .Where(message => string.Equals(message.Role, "system", StringComparison.OrdinalIgnoreCase))
            .Select(message => message.Content)
            .Where(text => !string.IsNullOrWhiteSpace(text)));
        if (string.IsNullOrWhiteSpace(systemText)) systemText = null;

        var contents = BuildGoogleContents(messages);

        bool includeThinkingOff = think == false;
        HttpResponseMessage? response = null;
        try
        {
            while (true)
            {
                var payload = new Dictionary<string, object?>
                {
                    ["contents"] = contents
                };
                if (systemText is not null)
                {
                    payload["system_instruction"] = new Dictionary<string, object?>
                    {
                        ["parts"] = new[] { new Dictionary<string, string> { ["text"] = systemText } }
                    };
                }
                if (tools is { Count: > 0 }) payload["tools"] = BuildGoogleTools(tools);
                var generationConfig = new Dictionary<string, object?>();
                if (temperature is not null) generationConfig["temperature"] = temperature.Value;
                if (includeThinkingOff)
                    generationConfig["thinkingConfig"] = new Dictionary<string, object?> { ["thinkingBudget"] = 0 };
                if (generationConfig.Count > 0) payload["generationConfig"] = generationConfig;

                using var httpRequest = new HttpRequestMessage(HttpMethod.Post, uri)
                {
                    Content = JsonContent.Create(payload)
                };
                httpRequest.Headers.TryAddWithoutValidation("x-goog-api-key", config.ApiKey);
                response = await Client.SendAsync(httpRequest, HttpCompletionOption.ResponseHeadersRead, token);
                if (response.IsSuccessStatusCode) break;

                string body = await response.Content.ReadAsStringAsync(token);
                if (tools is { Count: > 0 } && IsToolUnsupported(response.StatusCode, body))
                    throw new ChatToolsUnsupportedException(AiHttpErrors.Extract(response, config.ProviderDisplayName, body));
                if (includeThinkingOff && response.StatusCode == HttpStatusCode.BadRequest)
                {
                    // Some Gemini models do not accept thinkingBudget=0; retry with model defaults.
                    response.Dispose();
                    response = null;
                    includeThinkingOff = false;
                    continue;
                }
                throw new InvalidOperationException(AiHttpErrors.Extract(response, config.ProviderDisplayName, body));
            }
        }
        catch
        {
            response?.Dispose();
            throw;
        }

        var toolCalls = new List<ChatToolCall>();
        using (response)
        {
            await using var stream = await response.Content.ReadAsStreamAsync(token);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            while (true)
            {
                string? line = await reader.ReadLineAsync(token);
                if (line is null) break;
                line = line.Trim();
                if (line.Length == 0 || line.StartsWith(':')) continue;
                if (!line.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) continue;
                string data = line[5..].Trim();
                if (data.Length == 0 || data == "[DONE]") continue;

                var text = new StringBuilder();
                bool errorResponse = false;
                try
                {
                    using var json = JsonDocument.Parse(data);
                    var root = json.RootElement;
                    if (root.TryGetProperty("error", out var error))
                    {
                        errorResponse = true;
                        throw new InvalidOperationException(AiHttpErrors.ExtractMessage(error.ToString()) ?? $"{config.ProviderDisplayName} returned an error.");
                    }
                    if (root.TryGetProperty("candidates", out var candidates) &&
                        candidates.ValueKind == JsonValueKind.Array && candidates.GetArrayLength() > 0)
                    {
                        var candidate = candidates[0];
                        if (candidate.TryGetProperty("content", out var candidateContent) &&
                            candidateContent.TryGetProperty("parts", out var parts) &&
                            parts.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var part in parts.EnumerateArray())
                            {
                                if (part.ValueKind != JsonValueKind.Object) continue;
                                if (part.TryGetProperty("thought", out var thought) &&
                                    thought.ValueKind == JsonValueKind.True) continue;
                                if (part.TryGetProperty("text", out var textElement) &&
                                    textElement.ValueKind == JsonValueKind.String)
                                    text.Append(textElement.GetString());
                                if (part.TryGetProperty("functionCall", out var functionCall) &&
                                    functionCall.ValueKind == JsonValueKind.Object)
                                    ReadGoogleToolCall(functionCall, toolCalls);
                            }
                        }
                    }
                }
                catch (JsonException)
                {
                    continue;
                }
                if (errorResponse) break;
                if (text.Length > 0) yield return new ChatTextDelta(text.ToString());
            }
        }

        foreach (var call in toolCalls)
            yield return new ChatToolCallEvent(call);
    }

    private static ChatRequestMessage BuildOllamaMessage(OllamaChatMessage message)
    {
        object[]? toolCalls = null;
        if (message.ToolCalls is { Count: > 0 })
        {
            toolCalls = message.ToolCalls.Select(call => (object)new Dictionary<string, object?>
            {
                ["function"] = new Dictionary<string, object?>
                {
                    ["name"] = call.Name,
                    ["arguments"] = ParseJsonValue(call.ArgumentsJson)
                }
            }).ToArray();
        }
        return new ChatRequestMessage(message.Role, message.Content, toolCalls, message.ToolName);
    }

    private static Dictionary<string, object?> BuildOpenAiMessage(OllamaChatMessage message)
    {
        var result = new Dictionary<string, object?>
        {
            ["role"] = message.Role,
            ["content"] = message.Content
        };
        if (message.ToolCalls is { Count: > 0 })
        {
            if (string.IsNullOrEmpty(message.Content)) result["content"] = null;
            result["tool_calls"] = message.ToolCalls.Select(call => new Dictionary<string, object?>
            {
                ["id"] = call.Id,
                ["type"] = "function",
                ["function"] = new Dictionary<string, object?>
                {
                    ["name"] = call.Name,
                    ["arguments"] = call.ArgumentsJson
                }
            }).ToArray();
        }
        if (string.Equals(message.Role, "tool", StringComparison.OrdinalIgnoreCase))
        {
            result.Remove("tool_calls");
            result["tool_call_id"] = message.ToolCallId ?? string.Empty;
        }
        return result;
    }

    private static List<Dictionary<string, object?>> BuildGoogleContents(IReadOnlyList<OllamaChatMessage> messages)
    {
        var contents = new List<Dictionary<string, object?>>();
        foreach (var message in messages)
        {
            if (string.Equals(message.Role, "system", StringComparison.OrdinalIgnoreCase)) continue;

            if (string.Equals(message.Role, "tool", StringComparison.OrdinalIgnoreCase))
            {
                AddGooglePart(contents, "user", new Dictionary<string, object?>
                {
                    ["functionResponse"] = new Dictionary<string, object?>
                    {
                        ["name"] = message.ToolName ?? DocumentChatTools.GetContextName,
                        ["response"] = new Dictionary<string, object?>
                        {
                            ["result"] = message.Content
                        }
                    }
                });
                continue;
            }

            string role = string.Equals(message.Role, "assistant", StringComparison.OrdinalIgnoreCase) ? "model" : "user";
            if (!string.IsNullOrWhiteSpace(message.Content))
                AddGooglePart(contents, role, new Dictionary<string, object?> { ["text"] = message.Content });

            if (message.ToolCalls is { Count: > 0 })
            {
                foreach (var call in message.ToolCalls)
                {
                    AddGooglePart(contents, role, new Dictionary<string, object?>
                    {
                        ["functionCall"] = new Dictionary<string, object?>
                        {
                            ["name"] = call.Name,
                            ["args"] = ParseJsonValue(call.ArgumentsJson)
                        }
                    });
                }
            }
        }
        return contents;
    }

    private static void AddGooglePart(
        List<Dictionary<string, object?>> contents,
        string role,
        Dictionary<string, object?> part)
    {
        if (contents.Count > 0 && string.Equals(contents[^1]["role"] as string, role, StringComparison.Ordinal))
        {
            var parts = (List<Dictionary<string, object?>>)contents[^1]["parts"]!;
            parts.Add(part);
        }
        else
        {
            contents.Add(new Dictionary<string, object?>
            {
                ["role"] = role,
                ["parts"] = new List<Dictionary<string, object?>> { part }
            });
        }
    }

    private static object[] BuildOllamaTools(IReadOnlyList<ChatToolDefinition> tools) =>
        tools.Select(tool => (object)new Dictionary<string, object?>
        {
            ["type"] = "function",
            ["function"] = new Dictionary<string, object?>
            {
                ["name"] = tool.Name,
                ["description"] = tool.Description,
                ["parameters"] = tool.Parameters
            }
        }).ToArray();

    private static object[] BuildOpenAiTools(IReadOnlyList<ChatToolDefinition> tools) =>
        tools.Select(tool => (object)new Dictionary<string, object?>
        {
            ["type"] = "function",
            ["function"] = new Dictionary<string, object?>
            {
                ["name"] = tool.Name,
                ["description"] = tool.Description,
                ["parameters"] = tool.Parameters
            }
        }).ToArray();

    private static object[] BuildGoogleTools(IReadOnlyList<ChatToolDefinition> tools) =>
        new object[]
        {
            new Dictionary<string, object?>
            {
                ["functionDeclarations"] = tools.Select(tool => new Dictionary<string, object?>
                {
                    ["name"] = tool.Name,
                    ["description"] = tool.Description,
                    ["parameters"] = ToGoogleSchema(tool.Parameters)
                }).ToArray()
            }
        };

    private static object ToGoogleSchema(object? value)
    {
        if (value is IDictionary<string, object?> dictionary)
        {
            var result = new Dictionary<string, object?>();
            foreach (var (key, item) in dictionary)
            {
                result[key] = key == "type" && item is string type
                    ? type.ToUpperInvariant()
                    : ToGoogleSchema(item);
            }
            return result;
        }
        if (value is string[] array) return array;
        if (value is IEnumerable<object?> items) return items.Select(ToGoogleSchema).ToArray();
        return value!;
    }

    private static void ReadOllamaToolCalls(JsonElement toolCallsElement, List<ChatToolCall> toolCalls)
    {
        foreach (var toolCall in toolCallsElement.EnumerateArray())
        {
            if (!toolCall.TryGetProperty("function", out var function)) continue;
            string name = function.TryGetProperty("name", out var nameElement) &&
                          nameElement.ValueKind == JsonValueKind.String
                ? nameElement.GetString() ?? string.Empty
                : string.Empty;
            if (string.IsNullOrWhiteSpace(name)) continue;
            string arguments = function.TryGetProperty("arguments", out var argumentsElement)
                ? ReadArguments(argumentsElement)
                : "{}";
            if (toolCalls.Any(existing =>
                    string.Equals(existing.Name, name, StringComparison.Ordinal) &&
                    string.Equals(existing.ArgumentsJson, arguments, StringComparison.Ordinal)))
                continue;
            toolCalls.Add(new ChatToolCall($"ollama_{toolCalls.Count}", name, arguments));
        }
    }

    private static void AccumulateOpenAiToolCalls(
        JsonElement toolCallsElement,
        SortedDictionary<int, OpenAiToolCallAccumulator> accumulators)
    {
        int position = 0;
        foreach (var toolCall in toolCallsElement.EnumerateArray())
        {
            int index = toolCall.TryGetProperty("index", out var indexElement) &&
                        indexElement.TryGetInt32(out int parsedIndex)
                ? parsedIndex
                : position;
            position++;
            if (!accumulators.TryGetValue(index, out var accumulator))
            {
                accumulator = new OpenAiToolCallAccumulator();
                accumulators[index] = accumulator;
            }
            if (toolCall.TryGetProperty("id", out var idElement) && idElement.ValueKind == JsonValueKind.String)
                accumulator.Id = idElement.GetString();
            if (!toolCall.TryGetProperty("function", out var function)) continue;
            if (function.TryGetProperty("name", out var nameElement) && nameElement.ValueKind == JsonValueKind.String)
                accumulator.Name += nameElement.GetString();
            if (function.TryGetProperty("arguments", out var argumentsElement))
                accumulator.Arguments += ReadArguments(argumentsElement);
        }
    }

    private static void ReadGoogleToolCall(JsonElement functionCall, List<ChatToolCall> toolCalls)
    {
        string name = functionCall.TryGetProperty("name", out var nameElement) &&
                      nameElement.ValueKind == JsonValueKind.String
            ? nameElement.GetString() ?? string.Empty
            : string.Empty;
        if (string.IsNullOrWhiteSpace(name)) return;
        string arguments = functionCall.TryGetProperty("args", out var argsElement)
            ? ReadArguments(argsElement)
            : "{}";
        if (toolCalls.Any(existing =>
                string.Equals(existing.Name, name, StringComparison.Ordinal) &&
                string.Equals(existing.ArgumentsJson, arguments, StringComparison.Ordinal)))
            return;
        toolCalls.Add(new ChatToolCall($"google_{toolCalls.Count}", name, arguments));
    }

    private static string ReadArguments(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => element.GetString() ?? "{}",
        JsonValueKind.Object => element.GetRawText(),
        _ => "{}"
    };

    private static object ParseJsonValue(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new Dictionary<string, object?>();
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return new Dictionary<string, object?> { ["query"] = json };
        }
    }

    private static Exception CreateProviderError(
        AiRuntimeConfig config,
        HttpResponseMessage response,
        string body,
        bool toolsRequested)
    {
        string message = AiHttpErrors.Extract(response, config.ProviderDisplayName, body);
        return toolsRequested && IsToolUnsupported(response.StatusCode, body)
            ? new ChatToolsUnsupportedException(message)
            : new InvalidOperationException(message);
    }

    private static bool IsToolUnsupported(HttpStatusCode status, string body)
    {
        if (status is not (HttpStatusCode.BadRequest or HttpStatusCode.NotFound or
            HttpStatusCode.UnprocessableEntity or HttpStatusCode.NotImplemented or
            HttpStatusCode.MethodNotAllowed))
            return false;
        string lower = body.ToLowerInvariant();
        return lower.Contains("tool") || lower.Contains("function") ||
               lower.Contains("unsupported") || lower.Contains("not supported");
    }

    private sealed class OpenAiToolCallAccumulator
    {
        public string? Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public string Arguments { get; set; } = string.Empty;
    }

    private sealed record ChatRequest(
        [property: JsonPropertyName("model")] string Model,
        [property: JsonPropertyName("messages")] ChatRequestMessage[] Messages,
        [property: JsonPropertyName("stream")] bool Stream,
        [property: JsonPropertyName("think"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Think = null,
        [property: JsonPropertyName("options"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ChatRequestOptions? Options = null,
        [property: JsonPropertyName("tools"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] object[]? Tools = null);

    private sealed record ChatRequestOptions(
        [property: JsonPropertyName("temperature")] double Temperature);

    private sealed record ChatRequestMessage(
        [property: JsonPropertyName("role")] string Role,
        [property: JsonPropertyName("content")] string Content,
        [property: JsonPropertyName("tool_calls"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] object[]? ToolCalls = null,
        [property: JsonPropertyName("tool_name"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ToolName = null);
}
