namespace SnappyPdfViewer.Services;

/// <summary>One function call requested by a chat model.</summary>
public sealed record ChatToolCall(string Id, string Name, string ArgumentsJson);

/// <summary>A function the chat model may call. Parameters use JSON Schema syntax.</summary>
public sealed record ChatToolDefinition(
    string Name,
    string Description,
    IReadOnlyDictionary<string, object?> Parameters);

/// <summary>An incremental event from a streaming chat completion.</summary>
public abstract record ChatStreamEvent;

/// <summary>A chunk of assistant text.</summary>
public sealed record ChatTextDelta(string Text) : ChatStreamEvent;

/// <summary>A complete tool call, emitted after the provider finishes the streamed message.</summary>
public sealed record ChatToolCallEvent(ChatToolCall Call) : ChatStreamEvent;

/// <summary>Raised when the selected provider or model rejects a request that included tools.</summary>
public sealed class ChatToolsUnsupportedException : Exception
{
    public ChatToolsUnsupportedException(string message) : base(message) { }

    public ChatToolsUnsupportedException(string message, Exception innerException)
        : base(message, innerException) { }
}

/// <summary>The tools Snappy exposes to document chat models.</summary>
public static class DocumentChatTools
{
    public const string GetContextName = "get_context_from_document";

    public static readonly ChatToolDefinition GetContext = new(
        GetContextName,
        "Search the open document and return the most relevant text excerpts. " +
        "Call this whenever the answer depends on what the document says. " +
        "Pass a short, focused search query with the key terms needed; do not pass the entire conversation.",
        new Dictionary<string, object?>
        {
            ["type"] = "object",
            ["properties"] = new Dictionary<string, object?>
            {
                ["query"] = new Dictionary<string, object?>
                {
                    ["type"] = "string",
                    ["description"] = "A focused search query for the document, using the key names, terms, or question the excerpts should answer."
                }
            },
            ["required"] = new[] { "query" }
        });

    public static readonly IReadOnlyList<ChatToolDefinition> All = new[] { GetContext };
}
