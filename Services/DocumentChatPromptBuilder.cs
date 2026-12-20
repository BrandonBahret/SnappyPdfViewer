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

    /// <summary>The chat messages plus the passages that actually made it into the context budget.</summary>
    public sealed record ChatPromptResult(
        List<OllamaChatMessage> Messages,
        IReadOnlyList<DocumentPassage> IncludedPassages,
        IReadOnlyList<int>? IncludedPassageIndices = null);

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
        bool prefixExcerptTitles = false)
    {
        string citationInstruction = isMarkdown
            ? "Mention the relevant section title when it helps."
            : "Cite the page number in square brackets like [p. 3] after statements that rely on an excerpt.";

        string systemPrompt =
            $"You are Snappy, a friendly document assistant. Answer the user's questions about \"{title}\" using only the excerpts provided. " +
            citationInstruction +
            " If the excerpts do not contain the answer, say you could not find it in the document instead of guessing. " +
            "Be concise, clear, and well organized; short paragraphs and bullet points are welcome.";
        if (!string.IsNullOrWhiteSpace(extraInstructions))
            systemPrompt += " " + extraInstructions.Trim();

        var messages = new List<OllamaChatMessage>
        {
            new("system", systemPrompt)
        };

        var context = new StringBuilder();
        var includedPassages = new List<DocumentPassage>();
        var includedIndices = new List<int>();
        int remaining = Math.Clamp(maxContextChars, ChatSettings.MinContextChars, ChatSettings.MaxContextChars);
        for (int i = 0; i < passages.Count && remaining > 40; i++)
        {
            var passage = passages[i];
            string text = passage.Text.Length <= remaining ? passage.Text : passage.Text[..remaining];
            remaining -= text.Length;
            includedPassages.Add(passage with { Text = text });
            includedIndices.Add(i);
            if (isMarkdown) context.Append("[Excerpt ").Append(i + 1).Append("] ");
            else context.Append("[Page ").Append(passage.PageIndex + 1).Append("] ");
            if (prefixExcerptTitles && !string.IsNullOrWhiteSpace(passage.Title))
                context.Append(passage.Title).Append(" — ");
            context.AppendLine(text);
            context.AppendLine();
        }
        if (context.Length > 0)
            messages.Add(new("system", "Document excerpts (ordered by relevance):\n\n" + context.ToString().TrimEnd()));

        foreach (var turn in history)
            messages.Add(new(turn.IsUser ? "user" : "assistant", turn.Text));
        messages.Add(new("user", question));
        return new ChatPromptResult(messages, includedPassages, includedIndices);
    }
}
