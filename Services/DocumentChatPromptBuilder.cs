using System.Text;
using SnappyPdfViewer.Models;

namespace SnappyPdfViewer.Services;

/// <summary>
/// Builds the grounded chat prompt for the "Chat with document" flow. Kept independent of
/// the WPF window so the same prompt construction can be exercised by background tests.
/// </summary>
public static class DocumentChatPromptBuilder
{
    public const int MaxContextChars = 9000;

    private const string MathSelectionGuidance =
        "Mathematical notation in selected text is linearized with _{...} for subscripts and ^{...} for superscripts " +
        "(for example, ∑_{i} i p_{i}); interpret these as standard mathematical expressions, not as damaged or corrupted text.";

    /// <summary>The chat messages plus the passages that actually made it into the context budget.</summary>
    public sealed record ChatPromptResult(
        List<OllamaChatMessage> Messages,
        IReadOnlyList<DocumentPassage> IncludedPassages,
        IReadOnlyList<int>? IncludedPassageIndices = null);

    /// <summary>Formatted excerpts plus the original passages and indices that fit the budget.</summary>
    public sealed record FormattedExcerpts(
        string Text,
        IReadOnlyList<DocumentPassage> IncludedPassages,
        IReadOnlyList<int> IncludedIndices,
        int UsedChars);

    /// <summary>
    /// Prompt used when the model can call <c>get_context_from_document</c>. No excerpts are
    /// injected up front; the model decides whether it needs the document.
    /// </summary>
    public static List<OllamaChatMessage> BuildAgentic(
        string question,
        IReadOnlyList<(bool IsUser, string Text)> history,
        string title,
        bool isMarkdown,
        string? extraInstructions = null,
        ChatSelectedContext? selectedContext = null)
    {
        string citationInstruction = isMarkdown
            ? "mention the relevant section title when it helps."
            : "cite the page number in square brackets like [p. 3] after statements that rely on an excerpt.";

        string systemPrompt =
            $"You are Snappy, a friendly document assistant chatting with the user about \"{title}\". " +
            $"You can call {DocumentChatTools.GetContextName} to search the document. " +
            "Call it whenever the answer depends on what the document says, even if you think you already know the answer. " +
            "Use a focused, standalone search query with the key names or terms from the conversation; do not just repeat the user's entire message. " +
            "You may call it more than once with different queries when that helps. " +
            "Do not call the tool for greetings, small talk, clarifying questions, or questions about the conversation itself. " +
            "Answer those directly in a natural, conversational way. " +
            "When you use document excerpts, " + citationInstruction; 
        if (HasSelectedContext(selectedContext))
            systemPrompt += " The user attached text they selected from the document to their latest question; it is included below as authoritative document context. " +
                MathSelectionGuidance + " Use it directly when answering instead of searching for it again, and refer to its page when you rely on it.";
        systemPrompt +=
            " If the excerpts do not contain the answer, say you could not find it in the document instead of guessing. " +
            "When the user asks for your opinion or interpretation, give a brief, thoughtful take grounded in the conversation and excerpts " +
            "rather than refusing; make clear it is your reading of the text, not a fact stated by the author. " +
            "Be concise, clear, and well organized; short paragraphs and bullet points are welcome. " +
            "Do not mention the tool or the retrieval process.";
        if (!string.IsNullOrWhiteSpace(extraInstructions))
            systemPrompt += " " + extraInstructions.Trim();

        var messages = new List<OllamaChatMessage>
        {
            new("system", systemPrompt)
        };
        if (HasSelectedContext(selectedContext))
            messages.Add(new("system", FormatSelectedContext(selectedContext!, isMarkdown)));
        foreach (var turn in history)
            messages.Add(new(turn.IsUser ? "user" : "assistant", turn.Text));
        messages.Add(new("user", question));
        return messages;
    }

    private static bool HasSelectedContext(ChatSelectedContext? selectedContext) =>
        selectedContext is not null && !string.IsNullOrWhiteSpace(selectedContext.Text);

    /// <summary>Formats the text the user selected in the document as an explicit context message.</summary>
    public static string FormatSelectedContext(ChatSelectedContext selectedContext, bool isMarkdown)
    {
        string location = isMarkdown || selectedContext.PageIndex is null
            ? string.Empty
            : $" (page {selectedContext.PageIndex.Value + 1})";
        return $"Text the user selected from the document{location}:\n\n{selectedContext.Text.Trim()}";
    }

    public static List<OllamaChatMessage> Build(
        string question,
        IReadOnlyList<DocumentPassage> passages,
        IReadOnlyList<(bool IsUser, string Text)> history,
        string title,
        bool isMarkdown,
        int maxContextChars = MaxContextChars,
        string? extraInstructions = null,
        bool prefixExcerptTitles = false)
        => BuildWithSelection(question, passages, history, title, isMarkdown,
            maxContextChars, extraInstructions, prefixExcerptTitles).Messages;

    public static ChatPromptResult BuildWithSelection(
        string question,
        IReadOnlyList<DocumentPassage> passages,
        IReadOnlyList<(bool IsUser, string Text)> history,
        string title,
        bool isMarkdown,
        int maxContextChars = MaxContextChars,
        string? extraInstructions = null,
        bool prefixExcerptTitles = false,
        ChatSelectedContext? selectedContext = null)
    {
        string citationInstruction = isMarkdown
            ? "Mention the relevant section title when it helps."
            : "Cite the page number in square brackets like [p. 3] after statements that rely on an excerpt.";

        string systemPrompt =
            $"You are Snappy, a friendly document assistant chatting with the user about \"{title}\". " +
            "Use the document excerpts below as your main source for facts about the document. " +
            "You can answer greetings, follow-up questions, and conversational asides naturally. " +
            "When the user asks for your opinion or interpretation, give a brief, thoughtful take grounded in the excerpts " +
            "rather than refusing; make clear it is your reading of the text, not a fact stated by the author. " +
            citationInstruction;
        if (HasSelectedContext(selectedContext))
            systemPrompt += " The user attached text they selected from the document to their latest question; it is included below as authoritative document context and should take priority when answering. " +
                MathSelectionGuidance;
        systemPrompt +=
            " If the excerpts do not contain the answer, say you could not find it in the document instead of guessing. " +
            "Be concise, clear, and well organized; short paragraphs and bullet points are welcome.";
        if (!string.IsNullOrWhiteSpace(extraInstructions))
            systemPrompt += " " + extraInstructions.Trim();

        var messages = new List<OllamaChatMessage>
        {
            new("system", systemPrompt)
        };
        if (HasSelectedContext(selectedContext))
            messages.Add(new("system", FormatSelectedContext(selectedContext!, isMarkdown)));

        int totalBudget = Math.Clamp(maxContextChars, 0, ChatSettings.MaxContextChars);
        int selectionChars = HasSelectedContext(selectedContext) ? selectedContext!.Text.Trim().Length : 0;
        int excerptBudget = Math.Max(0, totalBudget - selectionChars);
        var formatted = FormatExcerpts(
            passages,
            isMarkdown,
            excerptBudget,
            prefixExcerptTitles);
        if (formatted.Text.Length > 0)
            messages.Add(new("system", "Document excerpts (ordered by relevance):\n\n" + formatted.Text));

        foreach (var turn in history)
            messages.Add(new(turn.IsUser ? "user" : "assistant", turn.Text));
        messages.Add(new("user", question));
        return new ChatPromptResult(messages, formatted.IncludedPassages, formatted.IncludedIndices);
    }

    /// <summary>
    /// Formats passages for a tool result or a system prompt. Passages already sent in an earlier
    /// tool round can be skipped so the same text does not consume the context budget twice.
    /// </summary>
    public static FormattedExcerpts FormatExcerpts(
        IReadOnlyList<DocumentPassage> passages,
        bool isMarkdown,
        int maxContextChars,
        bool prefixExcerptTitles,
        ISet<DocumentPassage>? alreadyIncluded = null)
    {
        var context = new StringBuilder();
        var includedPassages = new List<DocumentPassage>();
        var includedIndices = new List<int>();
        int remaining = Math.Max(0, maxContextChars);
        for (int i = 0; i < passages.Count && remaining > 40; i++)
        {
            var passage = passages[i];
            if (alreadyIncluded is not null && alreadyIncluded.Contains(passage)) continue;
            string text = passage.Text.Length <= remaining ? passage.Text : passage.Text[..remaining];
            remaining -= text.Length;
            var sentPassage = passage with { Text = text };
            includedPassages.Add(sentPassage);
            includedIndices.Add(i);
            if (isMarkdown) context.Append("[Excerpt ").Append(includedPassages.Count).Append("] ");
            else context.Append("[Page ").Append(passage.PageIndex + 1).Append("] ");
            if (prefixExcerptTitles && !string.IsNullOrWhiteSpace(passage.Title))
                context.Append(passage.Title).Append(" — ");
            context.AppendLine(text);
            context.AppendLine();
        }
        return new FormattedExcerpts(
            context.ToString().TrimEnd(),
            includedPassages,
            includedIndices,
            Math.Max(0, maxContextChars) - remaining);
    }
}
