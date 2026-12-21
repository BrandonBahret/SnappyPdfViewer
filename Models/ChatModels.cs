using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace SnappyPdfViewer.Models;

/// <summary>A retrieved document passage used as grounding context for a chat answer.</summary>
public sealed record DocumentPassage(int PageIndex, string Text, string Title);

/// <summary>A retrieved passage plus the dense, lexical, and fused scores that ranked it.</summary>
public sealed record RetrievedPassage(
    DocumentPassage Passage,
    double DenseSimilarity,
    int? DenseRank,
    double LexicalScore,
    int? LexicalRank,
    double FusedScore);

/// <summary>One retrieved chunk and every step it went through before reaching (or missing) the chat prompt.</summary>
public sealed class ChatContextChunk
{
    public int Order { get; init; }
    public int PageIndex { get; init; }
    public string PageLabel { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string Text { get; init; } = string.Empty;
    public string SentText { get; init; } = string.Empty;
    public bool IncludedInPrompt { get; init; }
    public double DenseSimilarity { get; init; }
    public int? DenseRank { get; init; }
    public double LexicalScore { get; init; }
    public int? LexicalRank { get; init; }
    public double FusedScore { get; init; }
    public double? DecisionRelevance { get; init; }
    public bool? DecisionApproved { get; init; }
    public double? DecisionThreshold { get; init; }
    public string? ToolQuery { get; init; }
    public int ToolRound { get; init; }

    /// <summary>True when this context came from text the user selected in the document.</summary>
    public bool IsUserSelection { get; init; }

    public bool WasFilteredOut => DecisionApproved == false;
    public bool WasTruncated => IncludedInPrompt && SentText.Length < Text.Length;
    public bool WasOverBudget => DecisionApproved != false && !IncludedInPrompt;

    public string Heading
    {
        get
        {
            string heading = $"#{Order} · {PageLabel}";
            return string.IsNullOrWhiteSpace(Title) ? heading : $"{heading} · {Title}";
        }
    }

    public string ToolLabel => ToolRound > 0 && !string.IsNullOrWhiteSpace(ToolQuery)
        ? $"Tool call {ToolRound} · search: {ToolQuery}"
        : string.Empty;

    public bool HasToolLabel => ToolLabel.Length > 0;

    public string DisplayText => IncludedInPrompt ? SentText : Text;

    public string TextLabel => !IncludedInPrompt
        ? "Chunk text (not sent to the model)"
        : WasTruncated
            ? FormattableString.Invariant($"Text actually sent (truncated to {SentText.Length:N0} of {Text.Length:N0} chars)")
            : "Text sent to the model";

    public string RetrievalScores
    {
        get
        {
            if (IsUserSelection) return "Attached directly from the user's document selection";
            string dense = DenseRank is int denseRank
                ? FormattableString.Invariant($"Dense {DenseSimilarity:0.000} (#{denseRank})")
                : FormattableString.Invariant($"Dense {DenseSimilarity:0.000}");
            string lexical = LexicalRank is int lexicalRank
                ? FormattableString.Invariant($"BM25 {LexicalScore:0.00} (#{lexicalRank})")
                : "BM25 no match";
            return FormattableString.Invariant($"{dense} · {lexical} · Fused {FusedScore:0.0000}");
        }
    }

    public string DecisionStatus
    {
        get
        {
            if (IsUserSelection) return "Decision model: not applied to selected text";
            if (DecisionRelevance is not double relevance || DecisionApproved is not bool approved)
                return "Decision model: not scored";
            double threshold = DecisionThreshold ?? 0;
            return approved
                ? FormattableString.Invariant($"Decision model: approved · relevance {relevance:0.000} ≥ {threshold:0.00}")
                : FormattableString.Invariant($"Decision model: rejected · relevance {relevance:0.000} < {threshold:0.00}");
        }
    }

    public string InclusionStatus
    {
        get
        {
            if (IncludedInPrompt)
            {
                return WasTruncated
                    ? FormattableString.Invariant($"Sent to model · truncated to {SentText.Length:N0} of {Text.Length:N0} chars by the context budget")
                    : FormattableString.Invariant($"Sent to model · {Text.Length:N0} chars");
            }
            return WasFilteredOut
                ? "Not sent · rejected by the decision model"
                : "Not sent · context budget was already full";
        }
    }

    public string StatusKind => !IncludedInPrompt
        ? (WasFilteredOut ? "Rejected" : "OverBudget")
        : WasTruncated ? "Truncated" : "Sent";

    public string BadgeLabel => StatusKind switch
    {
        "Sent" => "Sent",
        "Truncated" => "Truncated",
        "Rejected" => "Rejected",
        _ => "Over budget"
    };
}

/// <summary>One message exactly as it was sent to the chat model.</summary>
public sealed record ChatPromptMessageInfo(string Role, string Content, string? ToolCalls = null)
{
    public string Label => Role.ToLowerInvariant() switch
    {
        "system" => "System",
        "user" => "User",
        "assistant" => "Assistant",
        "tool" => "Tool",
        _ => Role
    };

    public string Header => string.IsNullOrWhiteSpace(ToolCalls)
        ? FormattableString.Invariant($"{Label} · {Content.Length:N0} chars")
        : FormattableString.Invariant($"{Label} · {Content.Length:N0} chars · {ToolCalls}");
}

/// <summary>Everything that went into one assistant answer: retrieval scores, decision verdicts, prompt budget, and messages.</summary>
public sealed class ChatResponseInspection
{
    public string ChatModel { get; init; } = string.Empty;
    public string EmbeddingModel { get; init; } = string.Empty;
    public int RetrievedCount { get; init; }
    public int RequestedPassages { get; init; }
    public int SentCount { get; init; }
    public int SelectedContextCount { get; init; }
    public int ContextUsedChars { get; init; }
    public int ContextBudgetChars { get; init; }
    public int HistoryMessageCount { get; init; }
    public bool DecisionEnabled { get; init; }
    public bool DecisionApplied { get; init; }
    public string DecisionModel { get; init; } = string.Empty;
    public double DecisionThreshold { get; init; }
    public string? DecisionError { get; init; }
    public string ScopeLabel { get; init; } = string.Empty;
    public bool Agentic { get; init; }
    public int ToolCallCount { get; init; }
    public IReadOnlyList<string> ToolQueries { get; init; } = Array.Empty<string>();
    public bool FallbackUsed { get; init; }
    public string? FallbackReason { get; init; }
    public IReadOnlyList<ChatContextChunk> Chunks { get; init; } = Array.Empty<ChatContextChunk>();
    public IReadOnlyList<ChatPromptMessageInfo> PromptMessages { get; init; } = Array.Empty<ChatPromptMessageInfo>();

    public bool HasChunks => Chunks.Count > 0;
    public bool HasNoChunks => Chunks.Count == 0;

    public int ApprovedCount => Chunks.Count(chunk => chunk.DecisionApproved == true);

    public string ModelSummary => $"Chat model: {ChatModel} · Index model: {EmbeddingModel}";

    public string ScopeSummary => string.IsNullOrWhiteSpace(ScopeLabel)
        ? string.Empty
        : $"Scope: {ScopeLabel}";

    public string ToolSummary
    {
        get
        {
            if (FallbackUsed)
            {
                string reason = string.IsNullOrWhiteSpace(FallbackReason)
                    ? "the selected model could not use the document tool"
                    : FallbackReason.Trim().TrimEnd('.', '!', '?');
                return $"Document tool: {reason}. Retrieved context with your question instead.";
            }
            if (ToolCallCount > 0)
            {
                string queries = ToolQueries.Count == 0
                    ? string.Empty
                    : " · " + string.Join(" · ", ToolQueries.Select(query => $"\"{query}\""));
                return FormattableString.Invariant(
                    $"Document tool: {ToolCallCount} call{(ToolCallCount == 1 ? string.Empty : "s")}{queries}");
            }
            return Agentic
                ? "Document tool: the model answered without retrieving document context."
                : "Document tool: not offered.";
        }
    }

    public string DecisionSummary
    {
        get
        {
            if (!DecisionEnabled) return "Decision filter: off — every retrieved chunk was eligible.";
            if (!string.IsNullOrWhiteSpace(DecisionError))
            {
                string error = DecisionError.Trim();
                if (error.Length > 0 && !error.EndsWith('.') && !error.EndsWith('!') && !error.EndsWith('?'))
                    error += ".";
                return $"Decision filter: {DecisionModel} failed — {error} Retrieved chunks were kept unfiltered.";
            }
            if (DecisionApplied)
                return FormattableString.Invariant($"Decision filter: {DecisionModel} · threshold {DecisionThreshold:0.00} · {ApprovedCount} of {RetrievedCount} chunks approved");
            return $"Decision filter: {DecisionModel} was not applied.";
        }
    }

    public string BudgetSummary => FormattableString.Invariant(
        $"{SentCount} of {RetrievedCount} retrieved chunks sent · {ContextUsedChars:N0} of {ContextBudgetChars:N0} context chars used · {HistoryMessageCount} history message{(HistoryMessageCount == 1 ? string.Empty : "s")} included")
        + (SelectedContextCount > 0
            ? $" · {SelectedContextCount} selected text attachment{(SelectedContextCount == 1 ? string.Empty : "s")} included"
            : string.Empty);

    public string PromptToggleLabel => $"Full prompt sent to the model ({PromptMessages.Count} messages)";
}

/// <summary>A clickable source chip shown under an assistant answer.</summary>
public sealed record ChatSourceItem(int PageIndex, string Label, string? ToolTip = null);

/// <summary>Text the user selected in the open document to attach to their next chat question.</summary>
public sealed record ChatSelectedContext(string Text, int? PageIndex, bool IsMarkdown = false)
{
    public string LocationLabel => IsMarkdown || PageIndex is null
        ? "Selected text"
        : $"Selected text · p. {PageIndex.Value + 1}";
}

/// <summary>Bindable chat bubble used by the document chat transcript.</summary>
public sealed class ChatMessageItem : INotifyPropertyChanged
{
    private string _text = string.Empty;
    private bool _isStreaming;
    private bool _isError;

    public ChatMessageItem(bool isUser) => IsUser = isUser;

    public bool IsUser { get; }
    public bool IsAssistant => !IsUser;
    public string RoleLabel => IsUser ? "You" : "Snappy";

    public string Text
    {
        get => _text;
        set
        {
            if (string.Equals(_text, value, StringComparison.Ordinal)) return;
            _text = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(DisplayText));
        }
    }

    /// <summary>Text shown in the bubble with lightweight Markdown noise removed.</summary>
    public string DisplayText => IsError ? _text : ChatText.PlainText(_text);

    public bool IsStreaming
    {
        get => _isStreaming;
        set
        {
            if (_isStreaming == value) return;
            _isStreaming = value;
            OnPropertyChanged();
        }
    }

    public bool IsError
    {
        get => _isError;
        set
        {
            if (_isError == value) return;
            _isError = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(DisplayText));
        }
    }

    public ObservableCollection<ChatSourceItem> Sources { get; } = new();

    public bool HasSources => Sources.Count > 0;

    public void NotifySourcesChanged() => OnPropertyChanged(nameof(HasSources));

    private string _contextText = string.Empty;
    private string _contextLabel = string.Empty;

    /// <summary>Selected document text attached to this user message, if any.</summary>
    public string ContextText
    {
        get => _contextText;
        set
        {
            value ??= string.Empty;
            if (string.Equals(_contextText, value, StringComparison.Ordinal)) return;
            _contextText = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasContext));
            OnPropertyChanged(nameof(ContextPreview));
        }
    }

    public string ContextLabel
    {
        get => _contextLabel;
        set
        {
            value ??= string.Empty;
            if (string.Equals(_contextLabel, value, StringComparison.Ordinal)) return;
            _contextLabel = value;
            OnPropertyChanged();
        }
    }

    public bool HasContext => _contextText.Length > 0;

    public string ContextPreview
    {
        get
        {
            string collapsed = string.Join(' ', _contextText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            return collapsed.Length <= 180 ? collapsed : collapsed[..180].TrimEnd() + "…";
        }
    }

    private ChatResponseInspection? _inspection;
    private bool _isInspectionExpanded;
    private bool _isPromptExpanded;

    /// <summary>Debug details for an assistant answer; null for user messages and unanswered errors.</summary>
    public ChatResponseInspection? Inspection
    {
        get => _inspection;
        set
        {
            if (ReferenceEquals(_inspection, value)) return;
            _inspection = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasInspection));
            OnPropertyChanged(nameof(InspectLabel));
        }
    }

    public bool HasInspection => _inspection is not null;

    public bool IsInspectionExpanded
    {
        get => _isInspectionExpanded;
        set
        {
            if (_isInspectionExpanded == value) return;
            _isInspectionExpanded = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(InspectLabel));
        }
    }

    public bool IsPromptExpanded
    {
        get => _isPromptExpanded;
        set
        {
            if (_isPromptExpanded == value) return;
            _isPromptExpanded = value;
            OnPropertyChanged();
        }
    }

    public string InspectLabel => _isInspectionExpanded
        ? "Hide details"
        : _inspection is { } inspection
            ? inspection.ToolCallCount > 0
                ? FormattableString.Invariant($"Inspect · {inspection.SentCount} chunks · {inspection.ToolCallCount} tool call{(inspection.ToolCallCount == 1 ? string.Empty : "s")}")
                : $"Inspect · {inspection.SentCount} of {inspection.RetrievedCount} chunks sent"
            : string.Empty;

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>Which part of a PDF the chat should retrieve excerpts from.</summary>
public enum ChatScopeMode
{
    EntirePdf,
    CurrentSection
}

/// <summary>
/// Persisted tuning for document chat. Defaults match the benchmarked production configuration.
/// </summary>
public sealed class ChatSettings
{
    public const bool DefaultThinkingEnabled = false;
    public const double DefaultTemperature = 0.8;          // Ollama's default; benchmarks used it unchanged
    public const double MinTemperature = 0.0;
    public const double MaxTemperature = 1.5;
    public const int DefaultRetrievedPassages = 6;
    public const int MinRetrievedPassages = 1;
    public const int MaxRetrievedPassages = 12;
    public const int DefaultContextChars = 9000;
    public const int MinContextChars = 2000;
    public const int MaxContextChars = 16000;
    public const int DefaultHistoryMessages = 8;
    public const int MinHistoryMessages = 0;
    public const int MaxHistoryMessages = 16;
    public const int MaxExtraInstructionsChars = 2000;
    public const bool DefaultPrefixExcerptTitles = false;

    public bool ThinkingEnabled { get; set; } = DefaultThinkingEnabled;
    public double Temperature { get; set; } = DefaultTemperature;
    public int RetrievedPassages { get; set; } = DefaultRetrievedPassages;
    public int ContextChars { get; set; } = DefaultContextChars;
    public int HistoryMessages { get; set; } = DefaultHistoryMessages;
    public string ExtraInstructions { get; set; } = string.Empty;
    public bool PrefixExcerptTitles { get; set; } = DefaultPrefixExcerptTitles;

    public ChatSettings Clone() => (ChatSettings)MemberwiseClone();

    public void Normalize()
    {
        Temperature = Math.Round(Math.Clamp(Temperature, MinTemperature, MaxTemperature), 2);
        RetrievedPassages = Math.Clamp(RetrievedPassages, MinRetrievedPassages, MaxRetrievedPassages);
        ContextChars = Math.Clamp(ContextChars, MinContextChars, MaxContextChars);
        HistoryMessages = Math.Clamp(HistoryMessages, MinHistoryMessages, MaxHistoryMessages);
        ExtraInstructions ??= string.Empty;
        if (ExtraInstructions.Length > MaxExtraInstructionsChars)
            ExtraInstructions = ExtraInstructions[..MaxExtraInstructionsChars];
    }
}

/// <summary>
/// Benchmark-backed chat defaults and per-model presets. Selecting a known model applies its
/// preset; every value remains editable in Settings → Prompts & Output.
/// </summary>
public static class ChatModelPresets
{
    public const int CurrentSettingsVersion = 1;
    public const string RecommendedChatModel = "gemma4:e2b";
    public const string RecommendedEmbeddingModel = "embeddinggemma-2:740m";
    public const double DefaultDecisionRelevanceThreshold = 0.5;
    public const double MinDecisionRelevanceThreshold = 0.0;
    public const double MaxDecisionRelevanceThreshold = 1.0;

    // granite4:350m has no thinking capability, a 4K context window, and in the benchmark
    // scored 0% on citations while occasionally producing JSON-looking output. This preset
    // shrinks the context/history so it fits comfortably in 4K and adds strict citation and
    // refusal instructions plus lower-temperature decoding. It is a guardrail derived from
    // those observed failure modes, not a separately measured sweep; the quality defaults
    // below are the measured production configuration.
    public const string SmallGraniteInstructions =
        "Use a very simple, direct style and keep the answer short. Cite the source page like [p. 3] after each fact. " +
        "Never output JSON or code blocks. If the excerpts do not contain the answer, reply exactly: " +
        "I could not find that in the document.";

    public static ChatSettings DefaultSettings() => new();

    public static bool IsSmallGranite(string? model)
    {
        string lower = (model ?? string.Empty).Trim().ToLowerInvariant();
        if (lower.StartsWith("granite4.2", StringComparison.Ordinal)) return false;
        if (!lower.StartsWith("granite4", StringComparison.Ordinal)) return false;
        return lower.Contains("350m", StringComparison.Ordinal)
               || lower.EndsWith(":latest", StringComparison.Ordinal)
               || !lower.Contains(':');
    }

    public static ChatSettings ForModel(string? model)
    {
        var settings = new ChatSettings();
        if (IsSmallGranite(model))
        {
            settings.Temperature = 0.2;
            settings.RetrievedPassages = 4;
            settings.ContextChars = 6000;
            settings.HistoryMessages = 4;
            settings.ExtraInstructions = SmallGraniteInstructions;
        }
        return settings;
    }

    public static string PresetName(string? model) =>
        IsSmallGranite(model) ? "Small-model guardrails" : "Standard benchmark default";

    public static string DescribeForModel(string? model)
    {
        if (IsSmallGranite(model))
            return "thinking off, temperature 0.2, 4 excerpts within 6,000 chars, 4 history messages, " +
                   "and strict citation/refusal instructions — guardrails for its 4K context and observed noisy output.";
        return "thinking off, temperature 0.8, 6 excerpts, 9,000-char context budget, and 8 history messages — " +
               "the measured production configuration.";
    }

    public static bool SettingsEqual(ChatSettings? a, ChatSettings? b)
    {
        if (a is null || b is null) return a is null && b is null;
        return a.ThinkingEnabled == b.ThinkingEnabled
               && Math.Abs(a.Temperature - b.Temperature) < 0.0001
               && a.RetrievedPassages == b.RetrievedPassages
               && a.ContextChars == b.ContextChars
               && a.HistoryMessages == b.HistoryMessages
               && a.PrefixExcerptTitles == b.PrefixExcerptTitles
               && string.Equals(a.ExtraInstructions?.Trim(), b.ExtraInstructions?.Trim(), StringComparison.Ordinal);
    }
}

/// <summary>
/// Small, forgiving Markdown cleanup for chat bubbles. It keeps the prose and list structure
/// while dropping emphasis markers, inline-code backticks, links, and fence languages.
/// </summary>
internal static class ChatText
{
    private static readonly Regex FenceLanguage = new(@"```[^\r\n]*", RegexOptions.Compiled);
    private static readonly Regex InlineCode = new(@"`([^`\r\n]+)`", RegexOptions.Compiled);
    private static readonly Regex Bold = new(@"\*\*([^*\r\n]+)\*\*", RegexOptions.Compiled);
    private static readonly Regex BoldUnderscore = new(@"__([^_\r\n]+)__", RegexOptions.Compiled);
    private static readonly Regex Italic = new(@"(?<!\*)\*([^*\r\n]+)\*(?!\*)", RegexOptions.Compiled);
    private static readonly Regex Link = new(@"\[([^\]]+)\]\([^)]+\)", RegexOptions.Compiled);
    private static readonly Regex Heading = new(@"^\s{0,3}#{1,6}\s*", RegexOptions.Multiline | RegexOptions.Compiled);

    public static string PlainText(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        string result = text.Replace("\r\n", "\n");
        result = FenceLanguage.Replace(result, string.Empty);
        result = InlineCode.Replace(result, "$1");
        result = Bold.Replace(result, "$1");
        result = BoldUnderscore.Replace(result, "$1");
        result = Italic.Replace(result, "$1");
        result = Link.Replace(result, "$1");
        result = Heading.Replace(result, string.Empty);
        return result.Trim();
    }
}
