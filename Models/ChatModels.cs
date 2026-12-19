using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace SnappyPdfViewer.Models;

/// <summary>A retrieved document passage used as grounding context for a chat answer.</summary>
public sealed record DocumentPassage(int PageIndex, string Text, string Title);

/// <summary>A clickable source chip shown under an assistant answer.</summary>
public sealed record ChatSourceItem(int PageIndex, string Label, string? ToolTip = null);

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

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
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
