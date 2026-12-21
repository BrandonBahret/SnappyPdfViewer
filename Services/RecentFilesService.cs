using System.IO;
using System.Text.Json;
using SnappyPdfViewer.Models;

namespace SnappyPdfViewer.Services;

/// <summary>
/// Persists recent PDFs, last-read page position, zoom, and reading preferences to LocalAppData.
/// </summary>
public sealed class RecentFilesService
{
    private const int MaxRecentFiles = 15;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly string _stateFilePath;
    public ViewerState State { get; private set; } = new();

    public RecentFilesService()
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SnappyPdfViewer");
        Directory.CreateDirectory(dir);
        _stateFilePath = Path.Combine(dir, "state.json");
        Load();

        // A fresh state (no file yet, or an unreadable file) starts at the current version.
        // Legacy files were already migrated to the matching model preset in Load().
        if (State.ChatSettingsVersion < ChatModelPresets.CurrentSettingsVersion)
        {
            State.Chat ??= new ChatSettings();
            State.ChatSettingsVersion = ChatModelPresets.CurrentSettingsVersion;
        }
        AiProviderManagement.EnsureInitialized(State);
    }

    public void Load()
    {
        try
        {
            if (!File.Exists(_stateFilePath)) return;
            var json = File.ReadAllText(_stateFilePath);
            var loaded = JsonSerializer.Deserialize<ViewerState>(json);
            if (loaded is not null)
            {
                loaded.RecentFiles = loaded.RecentFiles
                    .Where(f => !string.IsNullOrWhiteSpace(f.FilePath))
                    .OrderByDescending(f => f.LastOpenedUtc)
                    .Take(MaxRecentFiles)
                    .ToList();

                if (string.IsNullOrWhiteSpace(loaded.ChatModel))
                    loaded.ChatModel = ChatModelPresets.RecommendedChatModel;
                if (string.IsNullOrWhiteSpace(loaded.ChatEmbeddingModel) && string.IsNullOrWhiteSpace(loaded.EmbeddingModel))
                    loaded.ChatEmbeddingModel = ChatModelPresets.RecommendedEmbeddingModel;

                loaded.Chat ??= new ChatSettings();
                if (loaded.ChatSettingsVersion < ChatModelPresets.CurrentSettingsVersion)
                {
                    // State saved before chat tuning existed: start from the preset for the
                    // already-selected model so small Granite gets its guardrails immediately.
                    loaded.Chat = ChatModelPresets.ForModel(loaded.ChatModel);
                    loaded.ChatSettingsVersion = ChatModelPresets.CurrentSettingsVersion;
                }
                loaded.Chat.Normalize();
                loaded.ChatDecisionModel = (loaded.ChatDecisionModel ?? string.Empty).Trim();
                loaded.Llm ??= new AiProviderSettings();
                loaded.SoftPaper ??= new SoftPaperSettings();
                loaded.SoftPaper.Normalize();
                loaded.Embedding ??= new AiProviderSettings();
                loaded.Decision ??= new AiProviderSettings();
                loaded.Fast ??= new AiProviderSettings();
                loaded.Llm.Normalize();
                loaded.Embedding.Normalize();
                loaded.Decision.Normalize();
                loaded.Fast.Normalize();
                loaded.FastModel = (loaded.FastModel ?? string.Empty).Trim();
                AiProviderManagement.EnsureInitialized(loaded);
                loaded.DecisionRelevanceThreshold = Math.Round(Math.Clamp(
                    loaded.DecisionRelevanceThreshold,
                    ChatModelPresets.MinDecisionRelevanceThreshold,
                    ChatModelPresets.MaxDecisionRelevanceThreshold), 2);

                State = loaded;
            }
        }
        catch
        {
            State = new ViewerState();
        }
    }

    public void Save()
    {
        try
        {
            State.Chat ??= new ChatSettings();
            State.Chat.Normalize();
            State.ChatDecisionModel = (State.ChatDecisionModel ?? string.Empty).Trim();
            State.SoftPaper ??= new SoftPaperSettings();
            State.SoftPaper.Normalize();
            State.Llm ??= new AiProviderSettings();
            State.Embedding ??= new AiProviderSettings();
            State.Decision ??= new AiProviderSettings();
            State.Fast ??= new AiProviderSettings();
            State.Llm.Normalize();
            State.Embedding.Normalize();
            State.Decision.Normalize();
            State.Fast.Normalize();
            State.FastModel = (State.FastModel ?? string.Empty).Trim();
            AiProviderManagement.NormalizeState(State);
            State.DecisionRelevanceThreshold = Math.Round(Math.Clamp(
                State.DecisionRelevanceThreshold,
                ChatModelPresets.MinDecisionRelevanceThreshold,
                ChatModelPresets.MaxDecisionRelevanceThreshold), 2);
            var json = JsonSerializer.Serialize(State, JsonOptions);
            File.WriteAllText(_stateFilePath, json);
        }
        catch
        {
            // Non-fatal: reading should never be interrupted by state persistence errors.
        }
    }

    public RecentFileEntry? GetEntry(string filePath)
    {
        return State.RecentFiles.FirstOrDefault(e =>
            string.Equals(e.FilePath, filePath, StringComparison.OrdinalIgnoreCase));
    }

    public void ClearRecentFiles()
    {
        if (State.RecentFiles.Count == 0) return;
        State.RecentFiles.Clear();
        Save();
    }

    public void RemoveRecentFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return;
        if (State.RecentFiles.RemoveAll(e =>
                string.Equals(e.FilePath, filePath, StringComparison.OrdinalIgnoreCase)) > 0)
        {
            Save();
        }
    }

    public void RecordFileProgress(string filePath, int pageIndex, double zoom, int rotation, double scrollRatio = 0)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return;

        var existing = GetEntry(filePath);
        if (existing is not null)
        {
            State.RecentFiles.Remove(existing);
            existing.LastPageIndex = Math.Max(0, pageIndex);
            existing.LastZoom = Math.Clamp(zoom, 0.25, 5.0);
            existing.LastRotation = ((rotation % 360) + 360) % 360;
            existing.LastScrollRatio = Math.Clamp(scrollRatio, 0.0, 1.0);
            existing.LastOpenedUtc = DateTime.UtcNow;
            State.RecentFiles.Insert(0, existing);
        }
        else
        {
            State.RecentFiles.Insert(0, new RecentFileEntry
            {
                FilePath = filePath,
                LastPageIndex = Math.Max(0, pageIndex),
                LastZoom = Math.Clamp(zoom, 0.25, 5.0),
                LastRotation = ((rotation % 360) + 360) % 360,
                LastScrollRatio = Math.Clamp(scrollRatio, 0.0, 1.0),
                LastOpenedUtc = DateTime.UtcNow
            });
        }

        if (State.RecentFiles.Count > MaxRecentFiles)
        {
            State.RecentFiles.RemoveRange(MaxRecentFiles, State.RecentFiles.Count - MaxRecentFiles);
        }

        Save();
    }
}
