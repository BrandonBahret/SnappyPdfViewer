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
