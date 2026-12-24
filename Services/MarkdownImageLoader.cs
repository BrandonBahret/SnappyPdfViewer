using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Windows.Media.Imaging;

namespace SnappyPdfViewer.Services;

/// <summary>
/// Resolves and decodes images referenced by Markdown documents (local files, http/https,
/// and data: URIs). Decoded bitmaps are frozen so they can be handed back to the UI thread.
/// </summary>
public static class MarkdownImageLoader
{
    private static readonly HttpClient Http = CreateHttpClient();
    private static readonly ConcurrentDictionary<string, BitmapSource> Cache = new();

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("SnappyPdfViewer/1.0");
        return client;
    }

    public static Task<BitmapSource?> LoadAsync(string? url, string? baseDirectory)
    {
        if (string.IsNullOrWhiteSpace(url)) return Task.FromResult<BitmapSource?>(null);
        url = url.Trim();

        // data: URIs are decoded in memory.
        if (url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            return Task.FromResult(LoadDataUri(url));

        // Absolute http(s) URLs are fetched off the UI thread.
        if (Uri.TryCreate(url, UriKind.Absolute, out var absoluteUri))
        {
            if (absoluteUri.Scheme == Uri.UriSchemeHttp || absoluteUri.Scheme == Uri.UriSchemeHttps)
                return LoadRemoteAsync(absoluteUri.ToString());

            if (absoluteUri.IsFile)
                return Task.FromResult(LoadLocalFile(absoluteUri.LocalPath));
        }
        else if (url.StartsWith("//", StringComparison.Ordinal) &&
                 Uri.TryCreate("https:" + url, UriKind.Absolute, out var protocolRelative))
        {
            return LoadRemoteAsync(protocolRelative.ToString());
        }

        // Relative or absolute local path.
        string? localPath = ResolveLocalPath(url, baseDirectory);
        return Task.FromResult(localPath is null ? null : LoadLocalFile(localPath));
    }

    public static string? ResolveLocalPath(string url, string? baseDirectory)
    {
        try
        {
            string candidate = url;
            int hash = candidate.IndexOf('#');
            if (hash >= 0) candidate = candidate[..hash];
            if (candidate.Length == 0) return null;

            // Decode %20 and other escapes commonly used in Markdown image links.
            if (candidate.Contains('%'))
                candidate = Uri.UnescapeDataString(candidate);

            string fullPath;
            if (Path.IsPathRooted(candidate))
            {
                fullPath = candidate;
            }
            else
            {
                if (string.IsNullOrWhiteSpace(baseDirectory)) return null;
                string relative = candidate.Replace('/', Path.DirectorySeparatorChar);
                fullPath = Path.Combine(baseDirectory, relative);
            }

            fullPath = Path.GetFullPath(fullPath);
            return File.Exists(fullPath) ? fullPath : null;
        }
        catch
        {
            return null;
        }
    }

    private static BitmapSource? LoadLocalFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            string key = $"file|{path}|{File.GetLastWriteTimeUtc(path).Ticks}";
            if (Cache.TryGetValue(key, out var cached)) return cached;

            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.UriSource = new Uri(path, UriKind.Absolute);
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.EndInit();
            bitmap.Freeze();
            Store(key, bitmap);
            return bitmap;
        }
        catch
        {
            return null;
        }
    }

    private static BitmapSource? LoadDataUri(string url)
    {
        try
        {
            if (Cache.TryGetValue(url, out var cached)) return cached;

            int comma = url.IndexOf(',');
            if (comma < 0) return null;
            string meta = url[5..comma];
            string payload = url[(comma + 1)..];
            byte[] bytes = meta.Contains(";base64", StringComparison.OrdinalIgnoreCase)
                ? Convert.FromBase64String(payload)
                : System.Text.Encoding.UTF8.GetBytes(Uri.UnescapeDataString(payload));

            var bitmap = DecodeBytes(bytes);
            if (bitmap is not null) Store(url, bitmap);
            return bitmap;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<BitmapSource?> LoadRemoteAsync(string url)
    {
        if (Cache.TryGetValue(url, out var cached)) return cached;

        try
        {
            byte[] bytes = await Http.GetByteArrayAsync(url).ConfigureAwait(false);
            var bitmap = DecodeBytes(bytes);
            if (bitmap is not null) Store(url, bitmap);
            return bitmap;
        }
        catch
        {
            return null;
        }
    }

    private static BitmapSource? DecodeBytes(byte[] bytes)
    {
        try
        {
            using var stream = new MemoryStream(bytes);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.StreamSource = stream;
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch
        {
            return null;
        }
    }

    private static void Store(string key, BitmapSource bitmap)
    {
        // Keep the cache bounded so browsing many image-heavy documents doesn't grow forever.
        if (Cache.Count > 256) Cache.Clear();
        Cache[key] = bitmap;
    }
}
