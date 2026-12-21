using System.Text;
using System.Text.Json;
using SnappyPdfViewer.Models;

namespace SnappyPdfViewer.Services;

/// <summary>Inputs for one agentic document-chat turn.</summary>
public sealed record ChatAgentRequest
{
    public required AiRuntimeConfig ChatConfig { get; init; }
    public required AiRuntimeConfig EmbeddingConfig { get; init; }
    public AiRuntimeConfig? DecisionConfig { get; init; }
    public bool DecisionEnabled { get; init; }
    public double DecisionThreshold { get; init; }
    public required IDocumentTextSource Source { get; init; }
    public required string Question { get; init; }
    /// <summary>Document text the user explicitly selected to use as context for this question.</summary>
    public ChatSelectedContext? SelectedContext { get; init; }
    public required string DocumentTitle { get; init; }
    public bool IsMarkdown { get; init; }
    public IReadOnlyList<(bool IsUser, string Text)> History { get; init; } = Array.Empty<(bool, string)>();
    public ChatSettings Settings { get; init; } = new();
    public bool ToolCallingSupported { get; init; } = true;
    public int MaxToolRounds { get; init; } = 3;
    public IProgress<EmbeddingProgress>? IndexProgress { get; init; }
    public Action<string>? OnStatus { get; init; }
    public Action<string>? OnTextDelta { get; init; }
}

/// <summary>One retrieval the agent performed, either through a tool call or the fallback path.</summary>
public sealed record ChatRetrievalTrace(
    int Round,
    string Query,
    IReadOnlyList<RetrievedPassage> Retrieved,
    IReadOnlyDictionary<DocumentPassage, string> SentTextByPassage,
    bool DecisionApplied,
    IReadOnlyList<PassageRelevance>? DecisionScores,
    string? DecisionError,
    int ContextCharsUsed);

/// <summary>Everything one agentic turn produced, including the exact prompt and retrieval traces.</summary>
public sealed record ChatAgentResult(
    string Answer,
    IReadOnlyList<OllamaChatMessage> PromptMessages,
    IReadOnlyList<ChatContextChunk> Chunks,
    IReadOnlyList<ChatRetrievalTrace> Retrievals,
    IReadOnlyList<DocumentPassage> IncludedPassages,
    IReadOnlyList<string> ToolQueries,
    int ToolCallCount,
    bool UsedTools,
    bool FallbackUsed,
    string? FallbackReason,
    bool DecisionEnabled,
    bool DecisionApplied,
    string? DecisionError,
    int ContextUsedChars);

/// <summary>
/// Runs a document-chat turn. The model is offered a single
/// <c>get_context_from_document</c> tool; when it calls the tool Snappy retrieves passages and
/// feeds them back. Models that cannot use tools fall back to the classic "retrieve with the
/// user's question" prompt.
/// </summary>
public sealed class DocumentChatAgent
{
    private readonly AiChatService _chat;
    private readonly AiEmbeddingService _embeddings;
    private readonly AiDecisionService _decision;

    public DocumentChatAgent(
        AiChatService chat,
        AiEmbeddingService embeddings,
        AiDecisionService decision)
    {
        _chat = chat;
        _embeddings = embeddings;
        _decision = decision;
    }

    public async Task<ChatAgentResult> RunAsync(ChatAgentRequest request, CancellationToken token)
    {
        var traces = new List<ChatRetrievalTrace>();
        var toolQueries = new List<string>();
        var answer = new StringBuilder();
        var seenSentPassages = new HashSet<DocumentPassage>();
        int remainingContext = Math.Clamp(
            request.Settings.ContextChars,
            ChatSettings.MinContextChars,
            ChatSettings.MaxContextChars);

        // Explicitly selected text is authoritative context: include it first and spend the
        // remaining context budget on any document retrieval the model asks for.
        ChatSelectedContext? promptSelection = null;
        string selectedTrimmed = request.SelectedContext?.Text?.Trim() ?? string.Empty;
        if (selectedTrimmed.Length > 0)
        {
            if (selectedTrimmed.Length > remainingContext)
                selectedTrimmed = selectedTrimmed[..remainingContext].TrimEnd();
            if (selectedTrimmed.Length > 0)
            {
                promptSelection = request.SelectedContext! with { Text = selectedTrimmed };
                remainingContext -= selectedTrimmed.Length;
            }
        }

        var messages = DocumentChatPromptBuilder.BuildAgentic(
            request.Question,
            request.History,
            request.DocumentTitle,
            request.IsMarkdown,
            request.Settings.ExtraInstructions,
            promptSelection);

        int toolCallCount = 0;
        bool usedTools = false;

        if (!request.ToolCallingSupported)
        {
            return await RunFallbackAsync(
                request, promptSelection, messages, traces, toolQueries, answer,
                remainingContext, seenSentPassages,
                fallbackUsed: true,
                fallbackReason: "The selected chat model does not support tool calling.",
                toolCallCount, usedTools, token);
        }

        bool needsFinalAnswer = false;
        bool executedToolsInLastRound = false;
        int rounds = Math.Max(1, request.MaxToolRounds);
        for (int round = 1; round <= rounds; round++)
        {
            executedToolsInLastRound = false;
            request.OnStatus?.Invoke(round == 1
                ? "Thinking about how to answer…"
                : "Reading the retrieved excerpts…");

            var roundToolCalls = new List<ChatToolCall>();
            bool sawText = false;
            try
            {
                await foreach (var item in _chat.StreamChatEventsAsync(
                    request.ChatConfig,
                    messages,
                    DocumentChatTools.All,
                    token,
                    think: request.Settings.ThinkingEnabled,
                    temperature: request.Settings.Temperature))
                {
                    switch (item)
                    {
                        case ChatTextDelta delta:
                            sawText = true;
                            answer.Append(delta.Text);
                            request.OnTextDelta?.Invoke(delta.Text);
                            break;
                        case ChatToolCallEvent call:
                            roundToolCalls.Add(call.Call);
                            break;
                    }
                }
            }
            catch (ChatToolsUnsupportedException ex)
            {
                if (answer.Length == 0 && round == 1)
                {
                    return await RunFallbackAsync(
                        request, promptSelection, messages, traces, toolQueries, answer,
                        remainingContext, seenSentPassages,
                        fallbackUsed: true,
                        fallbackReason: ex.Message,
                        toolCallCount, usedTools, token);
                }
                throw;
            }

            if (roundToolCalls.Count == 0)
            {
                if (!sawText && answer.Length == 0 && round == 1)
                {
                    // Some endpoints accept the tool schema but silently ignore it. Use the
                    // classic grounded path so the answer still has document context.
                    return await RunFallbackAsync(
                        request, promptSelection, messages, traces, toolQueries, answer,
                        remainingContext, seenSentPassages,
                        fallbackUsed: true,
                        fallbackReason: "The selected chat model did not use the document tool.",
                        toolCallCount, usedTools, token);
                }
                if (!sawText && usedTools) needsFinalAnswer = true;
                break;
            }

            usedTools = true;
            executedToolsInLastRound = true;
            toolCallCount += roundToolCalls.Count;
            messages.Add(new OllamaChatMessage("assistant", string.Empty, roundToolCalls));
            if (sawText)
            {
                // Keep a conversational preamble separate from the post-tool answer.
                answer.Append("\n\n");
                request.OnTextDelta?.Invoke("\n\n");
            }

            foreach (var call in roundToolCalls)
            {
                if (!string.Equals(call.Name, DocumentChatTools.GetContextName, StringComparison.Ordinal))
                {
                    messages.Add(new OllamaChatMessage(
                        "tool",
                        $"Unknown tool \"{call.Name}\". Only {DocumentChatTools.GetContextName} is available.",
                        ToolCallId: call.Id,
                        ToolName: call.Name));
                    continue;
                }

                string query = ParseQuery(call.ArgumentsJson, request.Question);
                toolQueries.Add(query);
                request.OnStatus?.Invoke($"Searching the document for “{query}”…");
                var result = await RetrieveAndFilterAsync(request, query, token);
                var formatted = FormatToolExcerpts(request, result, remainingContext, seenSentPassages);
                remainingContext -= formatted.UsedChars;

                traces.Add(new ChatRetrievalTrace(
                    round,
                    query,
                    result.Retrieved,
                    formatted.SentTextByPassage,
                    result.DecisionApplied,
                    result.DecisionScores,
                    result.DecisionError,
                    formatted.UsedChars));

                string toolText;
                if (formatted.Text.Length > 0)
                {
                    toolText = $"Document excerpts (search: \"{query}\"):\n\n{formatted.Text}";
                }
                else if (remainingContext <= 40)
                {
                    toolText = "The document context budget is full. Answer using the excerpts already provided.";
                }
                else if (result.Eligible.Count > 0)
                {
                    toolText = "Those excerpts were already provided above. Answer using them, or search with a different query.";
                }
                else
                {
                    toolText = $"No relevant excerpts were found in the document for the search \"{query}\".";
                }
                messages.Add(new OllamaChatMessage("tool", toolText, ToolCallId: call.Id, ToolName: call.Name));
            }
        }

        if (needsFinalAnswer || executedToolsInLastRound)
        {
            messages.Add(new OllamaChatMessage(
                "system",
                "Answer the user's latest question now using the document excerpts above. Do not call any tools."));
            request.OnStatus?.Invoke("Writing an answer…");
            await foreach (var item in _chat.StreamChatEventsAsync(
                request.ChatConfig,
                messages,
                DocumentChatTools.All,
                token,
                think: request.Settings.ThinkingEnabled,
                temperature: request.Settings.Temperature))
            {
                if (item is ChatTextDelta delta)
                {
                    answer.Append(delta.Text);
                    request.OnTextDelta?.Invoke(delta.Text);
                }
            }
        }

        return BuildResult(request, answer, messages, traces, toolQueries, toolCallCount, usedTools,
            fallbackUsed: false, fallbackReason: null, promptSelection: promptSelection);
    }

    private async Task<ChatAgentResult> RunFallbackAsync(
        ChatAgentRequest request,
        ChatSelectedContext? promptSelection,
        List<OllamaChatMessage> messages,
        List<ChatRetrievalTrace> traces,
        List<string> toolQueries,
        StringBuilder answer,
        int remainingContext,
        HashSet<DocumentPassage> seenSentPassages,
        bool fallbackUsed,
        string? fallbackReason,
        int toolCallCount,
        bool usedTools,
        CancellationToken token)
    {
        request.OnStatus?.Invoke("Searching the document for the best excerpts…");
        var result = await RetrieveAndFilterAsync(request, request.Question, token);
        var eligible = result.Eligible.Select(item => item.Passage).ToList();
        int selectionChars = promptSelection?.Text.Length ?? 0;
        var prompt = DocumentChatPromptBuilder.BuildWithSelection(
            request.Question,
            eligible,
            request.History,
            request.DocumentTitle,
            request.IsMarkdown,
            Math.Min(request.Settings.ContextChars, remainingContext + selectionChars),
            request.Settings.ExtraInstructions,
            request.Settings.PrefixExcerptTitles,
            promptSelection);

        if (result.Retrieved.Count == 0 && promptSelection is null)
        {
            traces.Add(new ChatRetrievalTrace(
                0,
                request.Question,
                result.Retrieved,
                new Dictionary<DocumentPassage, string>(),
                result.DecisionApplied,
                result.DecisionScores,
                result.DecisionError,
                0));
            messages.Clear();
            messages.AddRange(prompt.Messages);
            return BuildResult(request, answer, messages, traces, toolQueries, toolCallCount, usedTools,
                fallbackUsed, fallbackReason, promptSelection);
        }

        if (result.DecisionApplied && result.Eligible.Count == 0 && promptSelection is null)
        {
            string decisionModel = request.DecisionConfig?.Model ?? "the decision model";
            answer.Append(
                $"I couldn't find any excerpts that {decisionModel} judged relevant to this question " +
                $"at the current {request.DecisionThreshold:0.00} threshold. Try rephrasing the question or lowering the " +
                "relevance threshold in Settings → Structured / Backend.");
            traces.Add(new ChatRetrievalTrace(
                0,
                request.Question,
                result.Retrieved,
                new Dictionary<DocumentPassage, string>(),
                result.DecisionApplied,
                result.DecisionScores,
                result.DecisionError,
                0));
            messages.Clear();
            messages.AddRange(prompt.Messages);
            return BuildResult(request, answer, messages, traces, toolQueries, toolCallCount, usedTools,
                fallbackUsed, fallbackReason, promptSelection);
        }

        var sentTextByPassage = new Dictionary<DocumentPassage, string>();
        for (int i = 0; i < prompt.IncludedPassages.Count; i++)
        {
            int eligibleIndex = prompt.IncludedPassageIndices is { } indices && i < indices.Count
                ? indices[i]
                : i;
            if (eligibleIndex < 0 || eligibleIndex >= eligible.Count) continue;
            var original = eligible[eligibleIndex];
            sentTextByPassage[original] = prompt.IncludedPassages[i].Text;
            seenSentPassages.Add(original);
        }

        int contextUsed = prompt.IncludedPassages.Sum(passage => passage.Text.Length);
        traces.Add(new ChatRetrievalTrace(
            Round: 0,
            request.Question,
            result.Retrieved,
            sentTextByPassage,
            result.DecisionApplied,
            result.DecisionScores,
            result.DecisionError,
            contextUsed));

        messages.Clear();
        messages.AddRange(prompt.Messages);
        request.OnStatus?.Invoke("Writing an answer…");
        await foreach (var item in _chat.StreamChatEventsAsync(
            request.ChatConfig,
            messages,
            tools: null,
            token,
            think: request.Settings.ThinkingEnabled,
            temperature: request.Settings.Temperature))
        {
            if (item is ChatTextDelta delta)
            {
                answer.Append(delta.Text);
                request.OnTextDelta?.Invoke(delta.Text);
            }
        }

        return BuildResult(request, answer, messages, traces, toolQueries, toolCallCount, usedTools,
            fallbackUsed, fallbackReason, promptSelection);
    }

    private async Task<RetrievalResult> RetrieveAndFilterAsync(
        ChatAgentRequest request,
        string query,
        CancellationToken token)
    {
        var retrieved = await _embeddings.RetrieveScoredPassagesAsync(
            request.Source,
            query,
            request.EmbeddingConfig,
            request.Settings.RetrievedPassages,
            token,
            request.IndexProgress);
        token.ThrowIfCancellationRequested();

        if (retrieved.Count == 0)
        {
            return new RetrievalResult(
                retrieved,
                retrieved,
                Array.Empty<int>(),
                DecisionScores: null,
                DecisionApplied: false,
                DecisionError: null);
        }

        bool decisionEnabled = request.DecisionEnabled &&
                               request.DecisionConfig is not null &&
                               !string.IsNullOrWhiteSpace(request.DecisionConfig.Model);
        if (!decisionEnabled)
        {
            return new RetrievalResult(
                retrieved,
                retrieved,
                Enumerable.Range(0, retrieved.Count).ToList(),
                DecisionScores: null,
                DecisionApplied: false,
                DecisionError: null);
        }

        try
        {
            var scores = await _decision.ScoreRelevanceAsync(
                request.DecisionConfig!,
                query,
                retrieved.Select(item => item.Passage).ToList(),
                token);
            token.ThrowIfCancellationRequested();

            var eligible = new List<RetrievedPassage>();
            var eligibleIndices = new List<int>();
            for (int i = 0; i < retrieved.Count && i < scores.Count; i++)
            {
                if (scores[i].Relevance < request.DecisionThreshold) continue;
                eligible.Add(retrieved[i]);
                eligibleIndices.Add(i);
            }
            return new RetrievalResult(
                retrieved,
                eligible,
                eligibleIndices,
                scores,
                DecisionApplied: true,
                DecisionError: null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Decision filtering is optional: if the model or server cannot score, keep the
            // retrieved excerpts so chat still answers instead of failing outright.
            return new RetrievalResult(
                retrieved,
                retrieved,
                Enumerable.Range(0, retrieved.Count).ToList(),
                DecisionScores: null,
                DecisionApplied: false,
                DecisionError: ex.Message);
        }
    }

    private static FormattedToolExcerpts FormatToolExcerpts(
        ChatAgentRequest request,
        RetrievalResult result,
        int remainingContext,
        HashSet<DocumentPassage> seenSentPassages)
    {
        var eligible = result.Eligible.Select(item => item.Passage).ToList();
        var formatted = DocumentChatPromptBuilder.FormatExcerpts(
            eligible,
            request.IsMarkdown,
            remainingContext,
            request.Settings.PrefixExcerptTitles,
            seenSentPassages);

        var sentTextByPassage = new Dictionary<DocumentPassage, string>();
        for (int i = 0; i < formatted.IncludedPassages.Count; i++)
        {
            int eligibleIndex = formatted.IncludedIndices[i];
            if (eligibleIndex < 0 || eligibleIndex >= eligible.Count) continue;
            var original = eligible[eligibleIndex];
            sentTextByPassage[original] = formatted.IncludedPassages[i].Text;
            seenSentPassages.Add(original);
        }

        return new FormattedToolExcerpts(formatted.Text, sentTextByPassage, formatted.UsedChars);
    }

    private static ChatAgentResult BuildResult(
        ChatAgentRequest request,
        StringBuilder answer,
        IReadOnlyList<OllamaChatMessage> messages,
        IReadOnlyList<ChatRetrievalTrace> traces,
        IReadOnlyList<string> toolQueries,
        int toolCallCount,
        bool usedTools,
        bool fallbackUsed,
        string? fallbackReason,
        ChatSelectedContext? promptSelection = null)
    {
        var chunks = BuildChunks(request, traces, promptSelection);
        var includedPassages = chunks
            .Where(chunk => chunk.IncludedInPrompt)
            .Select(chunk => new DocumentPassage(chunk.PageIndex, chunk.SentText, chunk.Title))
            .ToList();
        bool decisionApplied = traces.Any(trace => trace.DecisionApplied);
        string? decisionError = traces
            .Select(trace => trace.DecisionError)
            .FirstOrDefault(error => !string.IsNullOrWhiteSpace(error));
        int contextUsed = chunks
            .Where(chunk => chunk.IncludedInPrompt)
            .Sum(chunk => chunk.SentText.Length);

        return new ChatAgentResult(
            answer.ToString().Trim(),
            messages.ToList(),
            chunks,
            traces,
            includedPassages,
            toolQueries.ToList(),
            toolCallCount,
            usedTools,
            fallbackUsed,
            fallbackReason,
            request.DecisionEnabled && request.DecisionConfig is not null,
            decisionApplied,
            decisionError,
            contextUsed);
    }

    private static IReadOnlyList<ChatContextChunk> BuildChunks(
        ChatAgentRequest request,
        IReadOnlyList<ChatRetrievalTrace> traces,
        ChatSelectedContext? promptSelection)
    {
        var chunks = new List<ChatContextChunk>();
        var seen = new HashSet<DocumentPassage>();
        int order = 0;
        if (promptSelection is not null && !string.IsNullOrWhiteSpace(promptSelection.Text))
        {
            order++;
            bool hasPage = !promptSelection.IsMarkdown && promptSelection.PageIndex is not null;
            chunks.Add(new ChatContextChunk
            {
                Order = order,
                PageIndex = hasPage ? promptSelection.PageIndex!.Value : -1,
                PageLabel = hasPage ? $"p. {promptSelection.PageIndex!.Value + 1}" : "Selected text",
                Title = hasPage ? "Selected text" : string.Empty,
                Text = promptSelection.Text,
                SentText = promptSelection.Text,
                IncludedInPrompt = true,
                IsUserSelection = true,
                ToolQuery = "User selection",
                ToolRound = 0
            });
        }
        foreach (var trace in traces)
        {
            for (int i = 0; i < trace.Retrieved.Count; i++)
            {
                var item = trace.Retrieved[i];
                if (!seen.Add(item.Passage)) continue;
                order++;
                double? relevance = trace.DecisionApplied &&
                                    trace.DecisionScores is not null &&
                                    i < trace.DecisionScores.Count
                    ? trace.DecisionScores[i].Relevance
                    : null;
                bool? approved = relevance is double value ? value >= request.DecisionThreshold : null;
                bool sent = trace.SentTextByPassage.TryGetValue(item.Passage, out string? sentText);
                chunks.Add(new ChatContextChunk
                {
                    Order = order,
                    PageIndex = item.Passage.PageIndex,
                    PageLabel = request.IsMarkdown ? "Document" : $"p. {item.Passage.PageIndex + 1}",
                    Title = item.Passage.Title ?? string.Empty,
                    Text = item.Passage.Text,
                    SentText = sentText ?? string.Empty,
                    IncludedInPrompt = sent,
                    DenseSimilarity = item.DenseSimilarity,
                    DenseRank = item.DenseRank,
                    LexicalScore = item.LexicalScore,
                    LexicalRank = item.LexicalRank,
                    FusedScore = item.FusedScore,
                    DecisionRelevance = relevance,
                    DecisionApproved = approved,
                    DecisionThreshold = request.DecisionEnabled ? request.DecisionThreshold : null,
                    ToolQuery = trace.Query,
                    ToolRound = trace.Round
                });
            }
        }
        return chunks;
    }

    private static string ParseQuery(string argumentsJson, string fallback)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson)) return fallback;
        try
        {
            using var document = JsonDocument.Parse(argumentsJson);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("query", out var queryElement) &&
                queryElement.ValueKind == JsonValueKind.String)
            {
                string? query = queryElement.GetString()?.Trim();
                if (!string.IsNullOrWhiteSpace(query))
                    return query.Length <= 400 ? query : query[..400];
            }
        }
        catch (JsonException)
        {
            // Fall through to the user's question.
        }
        return fallback;
    }

    private sealed record RetrievalResult(
        IReadOnlyList<RetrievedPassage> Retrieved,
        IReadOnlyList<RetrievedPassage> Eligible,
        IReadOnlyList<int> EligibleSourceIndices,
        IReadOnlyList<PassageRelevance>? DecisionScores,
        bool DecisionApplied,
        string? DecisionError);

    private sealed record FormattedToolExcerpts(
        string Text,
        IReadOnlyDictionary<DocumentPassage, string> SentTextByPassage,
        int UsedChars);
}
