using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Tokens;

namespace SnappyPdfViewer.Services;

/// <summary>A playable video embedded in a PDF annotation, with its rect normalized to top-left page space.</summary>
public sealed record EmbeddedVideoAnnotation(
    int PageIndex,
    Rect NormalizedRect,
    string DisplayName,
    string Extension,
    string MimeType,
    int AnnotationIndex,
    int AssetOrdinal,
    string AssetName);

/// <summary>
/// Finds and extracts video media embedded in PDF annotations (RichMedia, Movie, and Screen
/// annotations). PDFium handles page rendering; PdfPig's object model is used here because it
/// exposes the annotation asset dictionaries and embedded-file streams PDFium does not surface.
/// </summary>
public static class PdfEmbeddedVideoService
{
    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".m4v", ".mov", ".webm", ".mkv", ".avi", ".wmv", ".asf",
        ".mpg", ".mpeg", ".mpe", ".ogv", ".3gp", ".3g2", ".ts", ".mts", ".m2ts", ".flv"
    };

    private static readonly (string Mime, string Extension)[] VideoMimeMap =
    {
        ("video/mp4", ".mp4"),
        ("video/quicktime", ".mov"),
        ("video/webm", ".webm"),
        ("video/x-matroska", ".mkv"),
        ("video/x-msvideo", ".avi"),
        ("video/avi", ".avi"),
        ("video/x-ms-wmv", ".wmv"),
        ("video/x-ms-asf", ".asf"),
        ("video/mpeg", ".mpg"),
        ("video/ogg", ".ogv"),
        ("video/3gpp", ".3gp"),
        ("video/3gpp2", ".3g2"),
        ("video/mp2t", ".ts"),
        ("video/x-flv", ".flv")
    };

    private sealed record VideoAssetCandidate(
        string Name,
        string Extension,
        string MimeType,
        StreamToken Stream);

    private sealed class TokenResolver
    {
        private readonly PdfDocument _doc;

        public TokenResolver(PdfDocument doc) => _doc = doc;

        public IToken? Resolve(IToken? token)
        {
            for (int depth = 0; token is IndirectReferenceToken reference && depth < 24; depth++)
            {
                try
                {
                    token = _doc.Structure.GetObject(reference.Data)?.Data;
                }
                catch
                {
                    return null;
                }
            }
            return token;
        }

        public DictionaryToken? AsDictionary(IToken? token) => Resolve(token) as DictionaryToken;

        public ArrayToken? AsArray(IToken? token) => Resolve(token) as ArrayToken;

        public string? AsName(IToken? token) => (Resolve(token) as NameToken)?.Data;

        public string? AsString(IToken? token)
        {
            return Resolve(token) switch
            {
                StringToken s => s.Data,
                HexToken h => h.Data,
                _ => null
            };
        }

        public IToken? TryGet(DictionaryToken? dictionary, string key)
        {
            if (dictionary is null || !dictionary.Data.TryGetValue(key, out var value)) return null;
            return Resolve(value);
        }

        public DictionaryToken? Dict(DictionaryToken? dictionary, string key) => TryGet(dictionary, key) as DictionaryToken;

        public ArrayToken? Arr(DictionaryToken? dictionary, string key) => TryGet(dictionary, key) as ArrayToken;

        public string? Str(DictionaryToken? dictionary, string key) => AsString(TryGet(dictionary, key));

        public string? Name(DictionaryToken? dictionary, string key) => AsName(TryGet(dictionary, key));

        public double? Number(DictionaryToken? dictionary, string key)
        {
            return TryGet(dictionary, key) is NumericToken number ? number.Double : null;
        }
    }

    /// <summary>Scans the PDF and returns all video annotations in page order.</summary>
    public static IReadOnlyList<EmbeddedVideoAnnotation> Scan(string filePath)
    {
        var results = new List<EmbeddedVideoAnnotation>();
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return results;

        try
        {
            byte[] bytes = File.ReadAllBytes(filePath);
            using var doc = PdfDocument.Open(bytes);
            var resolver = new TokenResolver(doc);
            var pages = CollectPages(doc, resolver);

            for (int pageIndex = 0; pageIndex < pages.Count; pageIndex++)
            {
                var page = pages[pageIndex];
                var annots = resolver.Arr(page, "Annots");
                if (annots is null || annots.Length == 0) continue;

                var pageBox = ResolvePageBox(resolver, page);
                if (pageBox.Width <= 0 || pageBox.Height <= 0) continue;

                for (int annotIndex = 0; annotIndex < annots.Length; annotIndex++)
                {
                    var annot = resolver.AsDictionary(annots[annotIndex]);
                    if (annot is null) continue;

                    string? subtype = resolver.Name(annot, "Subtype");
                    if (!IsVideoCapableAnnotation(subtype)) continue;

                    var rect = ResolveAnnotationRect(resolver, annot);
                    if (rect is null) continue;
                    Rect normalized = NormalizeRect(rect.Value, pageBox);
                    if (normalized.Width <= 0.001 || normalized.Height <= 0.001) continue;

                    var candidates = ExtractVideoCandidates(resolver, annot, subtype);
                    if (candidates.Count == 0) continue;

                    // Keep the first playable rendition (PDFs usually carry a single video asset;
                    // when several alternate renditions exist, the first is the primary one).
                    var asset = candidates[0];
                    string displayName = string.IsNullOrWhiteSpace(asset.Name) ? "Embedded video" : asset.Name;
                    results.Add(new EmbeddedVideoAnnotation(
                        pageIndex,
                        normalized,
                        displayName,
                        asset.Extension,
                        asset.MimeType,
                        annotIndex,
                        0,
                        asset.Name));
                }
            }
        }
        catch
        {
            // Embedded video scanning is best-effort; malformed annotation trees are non-fatal.
        }

        return results;
    }

    /// <summary>
    /// Extracts the media stream for an annotation into a per-document cache file and returns
    /// the path that WPF's MediaElement can play.
    /// </summary>
    public static string Extract(string filePath, EmbeddedVideoAnnotation annotation, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string cachePath = GetCachePath(filePath, annotation);
        if (File.Exists(cachePath))
        {
            var cached = new FileInfo(cachePath);
            if (cached.Length > 0) return cachePath;
        }

        byte[] bytes = File.ReadAllBytes(filePath);
        cancellationToken.ThrowIfCancellationRequested();
        using var doc = PdfDocument.Open(bytes);
        var resolver = new TokenResolver(doc);
        var pages = CollectPages(doc, resolver);
        if (annotation.PageIndex < 0 || annotation.PageIndex >= pages.Count)
            throw new InvalidOperationException("The embedded video's page is no longer present.");

        var annots = resolver.Arr(pages[annotation.PageIndex], "Annots");
        if (annots is null || annotation.AnnotationIndex < 0 || annotation.AnnotationIndex >= annots.Length)
            throw new InvalidOperationException("The embedded video annotation is no longer present.");

        var annot = resolver.AsDictionary(annots[annotation.AnnotationIndex])
            ?? throw new InvalidOperationException("The embedded video annotation is damaged.");
        string? subtype = resolver.Name(annot, "Subtype");
        if (!IsVideoCapableAnnotation(subtype))
            throw new InvalidOperationException("The annotation is not a video annotation.");

        var candidates = ExtractVideoCandidates(resolver, annot, subtype);
        if (candidates.Count == 0)
            throw new InvalidOperationException("No embedded video stream was found in this annotation.");

        VideoAssetCandidate asset;
        if (annotation.AssetOrdinal >= 0 && annotation.AssetOrdinal < candidates.Count)
        {
            asset = candidates[annotation.AssetOrdinal];
        }
        else
        {
            asset = candidates.FirstOrDefault(c =>
                        string.Equals(c.Name, annotation.AssetName, StringComparison.OrdinalIgnoreCase))
                    ?? candidates[0];
        }

        cancellationToken.ThrowIfCancellationRequested();
        byte[] media = DecodeStream(doc, asset.Stream);
        cancellationToken.ThrowIfCancellationRequested();
        if (media.Length == 0)
            throw new InvalidOperationException("The embedded video stream is empty.");

        string? cacheDir = Path.GetDirectoryName(cachePath);
        if (!string.IsNullOrEmpty(cacheDir)) Directory.CreateDirectory(cacheDir);
        string tempPath = cachePath + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(tempPath, media);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(tempPath, cachePath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
        }
        return cachePath;
    }

    private static bool IsVideoCapableAnnotation(string? subtype) =>
        subtype is "RichMedia" or "Movie" or "Screen";

    private static List<DictionaryToken> CollectPages(PdfDocument doc, TokenResolver resolver)
    {
        var pages = new List<DictionaryToken>();
        var visited = new HashSet<DictionaryToken>(ReferenceEqualityComparer.Instance);
        var root = resolver.Dict(doc.Structure.Catalog.CatalogDictionary, "Pages");
        CollectPagesRecursive(resolver, root, pages, visited, 0);
        return pages;
    }

    private static void CollectPagesRecursive(
        TokenResolver resolver,
        DictionaryToken? node,
        List<DictionaryToken> pages,
        HashSet<DictionaryToken> visited,
        int depth)
    {
        if (node is null || depth > 96 || pages.Count >= 200000 || !visited.Add(node)) return;

        string? type = resolver.Name(node, "Type");
        var kids = resolver.Arr(node, "Kids");
        if (kids is not null && !string.Equals(type, "Page", StringComparison.Ordinal))
        {
            foreach (var kid in kids.Data)
            {
                CollectPagesRecursive(resolver, resolver.AsDictionary(kid), pages, visited, depth + 1);
            }
            return;
        }

        if (string.Equals(type, "Page", StringComparison.Ordinal) ||
            node.Data.ContainsKey("Contents") ||
            node.Data.ContainsKey("MediaBox") ||
            node.Data.ContainsKey("Annots"))
        {
            pages.Add(node);
        }
    }

    private sealed record PageBox(double X, double Y, double Width, double Height, int Rotation);

    private static PageBox ResolvePageBox(TokenResolver resolver, DictionaryToken page)
    {
        var media = ResolveInheritedRectangle(resolver, page, "MediaBox") ?? new Rect(0, 0, 612, 792);
        var crop = ResolveInheritedRectangle(resolver, page, "CropBox");
        double x0 = media.Left;
        double y0 = media.Top;
        double x1 = media.Right;
        double y1 = media.Bottom;
        if (crop is { Width: > 0, Height: > 0 })
        {
            x0 = Math.Max(x0, crop.Value.Left);
            y0 = Math.Max(y0, crop.Value.Top);
            x1 = Math.Min(x1, crop.Value.Right);
            y1 = Math.Min(y1, crop.Value.Bottom);
            if (x1 <= x0 || y1 <= y0)
            {
                x0 = crop.Value.Left;
                y0 = crop.Value.Top;
                x1 = crop.Value.Right;
                y1 = crop.Value.Bottom;
            }
        }

        double width = Math.Max(0, x1 - x0);
        double height = Math.Max(0, y1 - y0);
        double rotation = 0;
        var node = page;
        for (int depth = 0; node is not null && depth < 64; depth++)
        {
            if (resolver.TryGet(node, "Rotate") is NumericToken rotToken)
            {
                rotation = rotToken.Double;
                break;
            }
            node = resolver.Dict(node, "Parent");
        }
        int normalizedRotation = ((int)Math.Round(rotation / 90.0) * 90 % 360 + 360) % 360;
        return new PageBox(x0, y0, width, height, normalizedRotation);
    }

    private static Rect? ResolveInheritedRectangle(TokenResolver resolver, DictionaryToken page, string key)
    {
        var node = page;
        for (int depth = 0; node is not null && depth < 64; depth++)
        {
            var arr = resolver.Arr(node, key);
            if (arr is not null && arr.Length >= 4)
            {
                var values = new double[4];
                for (int i = 0; i < 4; i++)
                {
                    if (resolver.Resolve(arr[i]) is not NumericToken number) return null;
                    values[i] = number.Double;
                }
                double x0 = Math.Min(values[0], values[2]);
                double y0 = Math.Min(values[1], values[3]);
                double x1 = Math.Max(values[0], values[2]);
                double y1 = Math.Max(values[1], values[3]);
                return new Rect(x0, y0, Math.Max(0, x1 - x0), Math.Max(0, y1 - y0));
            }
            node = resolver.Dict(node, "Parent");
        }
        return null;
    }

    private static Rect? ResolveAnnotationRect(TokenResolver resolver, DictionaryToken annot)
    {
        var arr = resolver.Arr(annot, "Rect");
        if (arr is null || arr.Length < 4) return null;
        var values = new double[4];
        for (int i = 0; i < 4; i++)
        {
            if (resolver.Resolve(arr[i]) is not NumericToken number) return null;
            values[i] = number.Double;
        }
        double x0 = Math.Min(values[0], values[2]);
        double y0 = Math.Min(values[1], values[3]);
        double x1 = Math.Max(values[0], values[2]);
        double y1 = Math.Max(values[1], values[3]);
        return new Rect(x0, y0, Math.Max(0, x1 - x0), Math.Max(0, y1 - y0));
    }

    private static Rect NormalizeRect(Rect rect, PageBox page)
    {
        double left = Math.Clamp((rect.Left - page.X) / page.Width, 0, 1);
        double right = Math.Clamp((rect.Right - page.X) / page.Width, 0, 1);
        double top = Math.Clamp(1.0 - (rect.Bottom - page.Y) / page.Height, 0, 1);
        double bottom = Math.Clamp(1.0 - (rect.Top - page.Y) / page.Height, 0, 1);
        var normalized = new Rect(left, top, Math.Max(0, right - left), Math.Max(0, bottom - top));

        // PDF pages can carry an intrinsic /Rotate. PDFium renders that rotation into the page
        // raster, so rotate the annotation rectangle into the same view orientation.
        return page.Rotation switch
        {
            90 => new Rect(1.0 - normalized.Bottom, normalized.Left, normalized.Height, normalized.Width),
            180 => new Rect(1.0 - normalized.Right, 1.0 - normalized.Bottom, normalized.Width, normalized.Height),
            270 => new Rect(normalized.Top, 1.0 - normalized.Right, normalized.Height, normalized.Width),
            _ => normalized
        };
    }

    private static List<VideoAssetCandidate> ExtractVideoCandidates(
        TokenResolver resolver,
        DictionaryToken annot,
        string? subtype)
    {
        var raw = new List<(string? Name, StreamToken Stream, string? RawKey)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void AddFilespec(IToken? filespecToken, string? fallbackName)
        {
            var filespec = resolver.AsDictionary(filespecToken);
            if (filespec is null) return;

            string? name = resolver.Str(filespec, "UF")
                           ?? resolver.Str(filespec, "F")
                           ?? resolver.Str(filespec, "DOS")
                           ?? fallbackName;
            var ef = resolver.Dict(filespec, "EF");
            if (ef is null) return; // External or missing file reference; nothing to play.

            IToken? streamToken = resolver.TryGet(ef, "UF") ?? resolver.TryGet(ef, "F");
            if (streamToken is not StreamToken stream) return;

            string key = GetStreamIdentity(ef, stream);
            if (!seen.Add(key)) return;
            raw.Add((name, stream, key));
        }

        if (subtype == "RichMedia")
        {
            var content = resolver.Dict(annot, "RichMediaContent");
            var assets = resolver.Dict(content, "Assets");
            var names = resolver.Arr(assets, "Names");
            if (names is not null)
            {
                for (int i = 0; i + 1 < names.Length; i += 2)
                {
                    string? pairName = resolver.AsString(names[i]);
                    AddFilespec(names[i + 1], pairName);
                }
            }

            if (raw.Count == 0)
            {
                // Some producers omit /Assets in favor of configuration -> instance -> asset.
                var configurations = resolver.Arr(content, "Configurations");
                if (configurations is not null)
                {
                    foreach (var configToken in configurations.Data)
                    {
                        var config = resolver.AsDictionary(configToken);
                        var instances = resolver.Arr(config, "Instances");
                        if (instances is null) continue;
                        foreach (var instanceToken in instances.Data)
                        {
                            var instance = resolver.AsDictionary(instanceToken);
                            AddFilespec(resolver.TryGet(instance, "Asset"), null);
                        }
                    }
                }
            }
        }
        else if (subtype == "Movie")
        {
            var movie = resolver.Dict(annot, "Movie");
            AddFilespec(resolver.TryGet(movie, "F") ?? resolver.TryGet(annot, "FS"), null);
        }
        else if (subtype == "Screen")
        {
            // Screen annotations can wrap media renditions inside /A or /AA actions.
            var visited = new HashSet<DictionaryToken>(ReferenceEqualityComparer.Instance);
            ScanForFilespecs(resolver, annot, AddFilespec, visited, 0);
        }

        var videos = new List<VideoAssetCandidate>();
        foreach (var (name, stream, _) in raw)
        {
            string? mime = resolver.Name(stream.StreamDictionary, "Subtype");
            if (!TryResolveVideoFormat(name, mime, out string displayName, out string extension, out string resolvedMime))
                continue;
            videos.Add(new VideoAssetCandidate(displayName, extension, resolvedMime, stream));
        }
        return videos;
    }

    private static string GetStreamIdentity(DictionaryToken ef, StreamToken stream)
    {
        if (ef.Data.TryGetValue("UF", out var uf) && uf is IndirectReferenceToken ufRef)
            return $"ref:{ufRef.Data.ObjectNumber}:{ufRef.Data.Generation}";
        if (ef.Data.TryGetValue("F", out var f) && f is IndirectReferenceToken fRef)
            return $"ref:{fRef.Data.ObjectNumber}:{fRef.Data.Generation}";
        long length = 0;
        if (stream.StreamDictionary.Data.TryGetValue("Length", out var lengthToken) &&
            lengthToken is NumericToken numeric)
            length = numeric.Long;
        return $"inline:{length}:{stream.Data.Length}";
    }

    private static void ScanForFilespecs(
        TokenResolver resolver,
        IToken? token,
        Action<IToken?, string?> addFilespec,
        HashSet<DictionaryToken> visited,
        int depth)
    {
        if (depth > 10) return;
        token = resolver.Resolve(token);
        switch (token)
        {
            case DictionaryToken dictionary:
                if (!visited.Add(dictionary)) return;
                if (dictionary.Data.ContainsKey("EF") &&
                    (resolver.Name(dictionary, "Type") == "Filespec" || dictionary.Data.ContainsKey("F") || dictionary.Data.ContainsKey("UF")))
                {
                    addFilespec(dictionary, null);
                    return;
                }
                foreach (var value in dictionary.Data.Values)
                {
                    ScanForFilespecs(resolver, value, addFilespec, visited, depth + 1);
                }
                break;
            case ArrayToken array:
                foreach (var item in array.Data)
                {
                    ScanForFilespecs(resolver, item, addFilespec, visited, depth + 1);
                }
                break;
        }
    }

    private static bool TryResolveVideoFormat(
        string? assetName,
        string? mime,
        out string displayName,
        out string extension,
        out string resolvedMime)
    {
        string name = string.IsNullOrWhiteSpace(assetName) ? "Embedded video" : assetName.Trim();
        string? nameExtension = Path.GetExtension(name);
        string normalizedMime = NormalizeMime(mime);

        if (!string.IsNullOrWhiteSpace(nameExtension) &&
            VideoExtensions.Contains(nameExtension) &&
            normalizedMime.StartsWith("video/", StringComparison.OrdinalIgnoreCase))
        {
            displayName = name;
            extension = nameExtension.ToLowerInvariant();
            resolvedMime = normalizedMime;
            return true;
        }

        if (!string.IsNullOrWhiteSpace(nameExtension) &&
            VideoExtensions.Contains(nameExtension))
        {
            displayName = name;
            extension = nameExtension.ToLowerInvariant();
            resolvedMime = normalizedMime.Length > 0 ? normalizedMime : GuessMimeFromExtension(extension);
            return true;
        }

        foreach (var (knownMime, knownExtension) in VideoMimeMap)
        {
            if (string.Equals(normalizedMime, knownMime, StringComparison.OrdinalIgnoreCase) ||
                normalizedMime.StartsWith(knownMime + ";", StringComparison.OrdinalIgnoreCase))
            {
                displayName = EnsureVideoExtension(name, knownExtension);
                extension = knownExtension;
                resolvedMime = knownMime;
                return true;
            }
        }

        displayName = string.Empty;
        extension = string.Empty;
        resolvedMime = string.Empty;
        return false;
    }

    private static string EnsureVideoExtension(string name, string extension)
    {
        if (string.IsNullOrWhiteSpace(name) || name == "Embedded video")
            return "Embedded video" + extension;
        if (VideoExtensions.Contains(Path.GetExtension(name)))
            return name;
        return name + extension;
    }

    private static string NormalizeMime(string? mime)
    {
        if (string.IsNullOrWhiteSpace(mime) || mime == "application/octet-stream") return string.Empty;
        // PdfPig resolves PDF name escapes (#2f) already; strip any leftover '#xx' style slashes
        // just in case an older parser leaves them percent-encoded.
        return mime.Replace("#2f", "/", StringComparison.OrdinalIgnoreCase)
                   .Replace("#2F", "/", StringComparison.Ordinal)
                   .Trim();
    }

    private static string GuessMimeFromExtension(string extension)
    {
        foreach (var (mime, ext) in VideoMimeMap)
        {
            if (string.Equals(ext, extension, StringComparison.OrdinalIgnoreCase)) return mime;
        }
        return "video/" + extension.TrimStart('.');
    }

    private static byte[] DecodeStream(PdfDocument doc, StreamToken stream)
    {
        IReadOnlyList<UglyToad.PdfPig.Filters.IFilter> filters;
        try
        {
            filters = doc.Structure.FilterProvider.GetFilters(stream.StreamDictionary, doc.Structure.TokenScanner);
        }
        catch
        {
            filters = Array.Empty<UglyToad.PdfPig.Filters.IFilter>();
        }

        byte[] data = stream.Data.ToArray();
        for (int i = 0; i < filters.Count; i++)
        {
            data = filters[i].Decode(
                new Memory<byte>(data),
                stream.StreamDictionary,
                doc.Structure.FilterProvider,
                i).ToArray();
        }
        return data;
    }

    private static string GetCachePath(string filePath, EmbeddedVideoAnnotation annotation)
    {
        string fullPath = Path.GetFullPath(filePath);
        string key;
        try
        {
            var info = new FileInfo(fullPath);
            string material = $"{fullPath.ToLowerInvariant()}|{info.Length}|{info.LastWriteTimeUtc.Ticks}|" +
                              $"{annotation.PageIndex}|{annotation.AnnotationIndex}|{annotation.AssetOrdinal}|{annotation.AssetName}";
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(material));
            key = Convert.ToHexString(hash, 0, 12).ToLowerInvariant();
        }
        catch
        {
            key = Guid.NewGuid().ToString("N")[..24];
        }

        string extension = annotation.Extension.StartsWith('.') ? annotation.Extension : "." + annotation.Extension;
        if (!VideoExtensions.Contains(extension)) extension = ".mp4";
        string cacheRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SnappyPdfViewer",
            "embedded-videos");
        return Path.Combine(cacheRoot, key + extension.ToLowerInvariant());
    }
}
