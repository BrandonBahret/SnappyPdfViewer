using System.Collections.Concurrent;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using SnappyPdfViewer.Models;

namespace SnappyPdfViewer.Services;

/// <summary>Indexes coherent PDF passages with provider embeddings and combines semantic and lexical ranking.</summary>
public sealed class AiEmbeddingService
{
    // v4: Markdown sources drop fenced/indented code blocks before chunking, invalidating old caches.
    private const string ChunkerVersion = "paragraph-1400-180-v4";
    private const int MaxChunkCharacters = 1400; // A conservative proxy for roughly 300–400 tokens.
    private const int ChunkOverlapCharacters = 180;
    private const int ResultsToShow = 10;
    private const int CacheFormatVersion = 1;
    private static readonly byte[] CacheMagic = Encoding.ASCII.GetBytes("SPVE");
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromMinutes(3) };
    private static readonly string EmbeddingCacheRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SnappyPdfViewer", "embeddings");
    private readonly ConcurrentDictionary<string, DocumentIndex> _documentIndex = new(StringComparer.OrdinalIgnoreCase);

    public async Task<List<string>> GetModelsAsync(AiRuntimeConfig config, CancellationToken token = default)
    {
        var descriptors = await AiModelCatalog.GetModelsAsync(config, token);
        return AiModelCatalog.FilterForRole(descriptors, AiRole.Embedding)
            .Select(model => model.Name)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<List<SearchHit>> SearchAsync(IDocumentTextSource source, string query, AiRuntimeConfig config, CancellationToken token, IProgress<EmbeddingProgress>? progress = null)
    {
        var index = await EnsureIndexAsync(source, config, token, progress);
        if (index.Passages.Count == 0) return new();
        token.ThrowIfCancellationRequested();
        var queryVector = await EmbedQueryAsync(config, query, token);

        // Ranking scans every passage and tokenizes all text. Keep it off the UI thread so large
        // indexes never stall rendering or input while a semantic query is answered.
        return await Task.Run(() => RankIndex(index, query, queryVector, token), token);
    }

    /// <summary>
    /// Retrieves the most relevant document passages for a chat question. Reuses the exact same
    /// chunking, embedding cache, and hybrid ranking pipeline as semantic search.
    /// </summary>
    public async Task<List<DocumentPassage>> RetrievePassagesAsync(IDocumentTextSource source, string query, AiRuntimeConfig config, int maxPassages, CancellationToken token, IProgress<EmbeddingProgress>? progress = null)
    {
        var scored = await RetrieveScoredPassagesAsync(source, query, config, maxPassages, token, progress);
        return scored.Select(item => item.Passage).ToList();
    }

    /// <summary>
    /// Same retrieval pipeline as <see cref="RetrievePassagesAsync"/>, but keeps the dense,
    /// lexical, and fused scores so the chat UI can show why each chunk was chosen.
    /// </summary>
    public async Task<List<RetrievedPassage>> RetrieveScoredPassagesAsync(IDocumentTextSource source, string query, AiRuntimeConfig config, int maxPassages, CancellationToken token, IProgress<EmbeddingProgress>? progress = null)
    {
        if (maxPassages <= 0) return new();
        var index = await EnsureIndexAsync(source, config, token, progress);
        if (index.Passages.Count == 0) return new();
        token.ThrowIfCancellationRequested();
        var queryVector = await EmbedQueryAsync(config, query, token);
        return await Task.Run(() => RankPassages(index, query, queryVector, token, maxPassages), token);
    }

    private async Task<DocumentIndex> EnsureIndexAsync(IDocumentTextSource source, AiRuntimeConfig config, CancellationToken token, IProgress<EmbeddingProgress>? progress)
    {
        string? validation = AiConfiguration.Validate(config);
        if (validation is not null) throw new InvalidOperationException(validation);
        string model = config.Model;
        string cacheIdentity = GetCacheIdentity(config);
        string endpointKey = $"{config.Provider}|{config.Endpoint.TrimEnd('/')}";

        var fileInfo = source.FilePath is not null ? new FileInfo(source.FilePath) : null;
        string documentTitle = Path.GetFileNameWithoutExtension(source.FilePath ?? "Document");
        if (string.IsNullOrWhiteSpace(documentTitle)) documentTitle = "Document";
        string scopeSuffix = string.IsNullOrEmpty(source.ScopeKey) ? string.Empty : $"|scope:{source.ScopeKey}";
        string indexKey = $"{ChunkerVersion}|{endpointKey}|{config.Model}|{config.Dimensions}|{source.FilePath}|{fileInfo?.Length}|{fileInfo?.LastWriteTimeUtc.Ticks}{scopeSuffix}";

        if (_documentIndex.TryGetValue(indexKey, out var existing))
        {
            progress?.Report(new("Index ready", 1, 1, "Your document is already mapped. Finding the best passages…"));
            return existing;
        }

        var cacheInfo = TryGetCacheInfo(source, cacheIdentity);
        CachedIndex? cached = null;
        if (cacheInfo is { } cache)
        {
            progress?.Report(new("Checking saved index", 0, 0, $"Looking for saved {model} embeddings for this document…"));
            cached = await Task.Run(() => TryLoadCachedIndex(cache.CachePath, cacheIdentity, cache.FullPath, cache.FileInfo), token);
        }

        DocumentIndex index;
        if (cached is not null && cached.TotalCount == cached.Vectors.Count && cached.Passages.Count == cached.TotalCount)
        {
            index = new DocumentIndex(cached.Passages, cached.Vectors);
            _documentIndex[indexKey] = index;
            progress?.Report(new("Index ready", cached.Passages.Count, cached.Passages.Count, "Loaded saved embeddings. Finding the best passages…"));
            return index;
        }

        progress?.Report(new("Reading pages", 0, source.PageCount, "Collecting text from your document…"));
        var passages = await Task.Run(() => ExtractPassages(source, documentTitle, token), token);
        if (passages.Count == 0)
        {
            index = new DocumentIndex(passages, new List<float[]>());
            _documentIndex[indexKey] = index;
            progress?.Report(new("Index ready", 0, 0, "No selectable text was found in this document."));
            return index;
        }

        var vectors = new List<float[]>(passages.Count);
        int resumedCount = 0;
        if (cached is not null && cached.TotalCount == passages.Count &&
            cached.Vectors.Count <= passages.Count && cached.Passages.SequenceEqual(passages.Take(cached.Passages.Count)))
        {
            vectors.AddRange(cached.Vectors);
            resumedCount = vectors.Count;
        }

        const int batchSize = 24;
        const int checkpointEveryChunks = batchSize * 4;
        int lastSavedCount = resumedCount;
        progress?.Report(resumedCount > 0
            ? new("Making bite-size chunks", resumedCount, passages.Count, $"Resuming {model} · {resumedCount:N0} of {passages.Count:N0} passages already saved")
            : new("Making bite-size chunks", 0, passages.Count, $"Found {passages.Count:N0} passages. Feeding them to {model}…"));

        int dimension = vectors.Count > 0 ? vectors[0].Length : 0;
        try
        {
            for (int i = vectors.Count; i < passages.Count; i += batchSize)
            {
                token.ThrowIfCancellationRequested();
                var inputs = passages.Skip(i).Take(batchSize)
                    .Select(p => p.EmbeddingText).ToArray();
                var batch = await EmbedBatchAsync(config, inputs, token);
                if (batch.Count != inputs.Length)
                    throw new InvalidOperationException($"{config.ProviderDisplayName} returned an incomplete embedding batch.");
                foreach (var vector in batch)
                {
                    if (vector is null || vector.Length == 0)
                        throw new InvalidOperationException($"{config.ProviderDisplayName} returned an empty embedding vector.");
                    if (dimension == 0) dimension = vector.Length;
                    else if (vector.Length != dimension)
                        throw new InvalidOperationException($"{config.ProviderDisplayName} returned embeddings with inconsistent dimensions.");
                }
                vectors.AddRange(batch);
                progress?.Report(new("Teaching the model", vectors.Count, passages.Count, $"Giving {model} the gist · {vectors.Count:N0} of {passages.Count:N0} passages"));

                if (cacheInfo is { } saveTarget && (vectors.Count - lastSavedCount >= checkpointEveryChunks || vectors.Count == passages.Count))
                {
                    lastSavedCount = vectors.Count;
                    await SaveCachedIndexAsync(saveTarget.CachePath, cacheIdentity, saveTarget.FullPath, saveTarget.FileInfo,
                        passages, passages.Count, vectors, vectors.Count);
                }
            }
        }
        catch
        {
            // Keep whatever chunks were already embedded so the next search or chat can resume.
            if (cacheInfo is { } saveTarget && vectors.Count > lastSavedCount)
                await SaveCachedIndexAsync(saveTarget.CachePath, cacheIdentity, saveTarget.FullPath, saveTarget.FileInfo,
                    passages, passages.Count, vectors, vectors.Count);
            throw;
        }

        if (vectors.Count != passages.Count) throw new InvalidOperationException($"{config.ProviderDisplayName} returned an incomplete document index.");
        if (cacheInfo is { } finalTarget && vectors.Count > lastSavedCount)
            await SaveCachedIndexAsync(finalTarget.CachePath, cacheIdentity, finalTarget.FullPath, finalTarget.FileInfo,
                passages, passages.Count, vectors, vectors.Count);
        index = new DocumentIndex(passages, vectors);
        _documentIndex[indexKey] = index;
        progress?.Report(new("Index ready", passages.Count, passages.Count, "Document mapped. Finding the best passages…"));
        return index;
    }

    private static string GetCacheIdentity(AiRuntimeConfig config)
    {
        string dimensions = config.Dimensions is int d ? $"|dims:{d}" : string.Empty;
        if (config.Provider == AiProviders.Ollama && string.IsNullOrEmpty(dimensions))
            return config.Model;
        return $"{config.Provider}|{config.Endpoint.TrimEnd('/')}|{config.Model}{dimensions}";
    }

    private static async Task<float[]> EmbedQueryAsync(AiRuntimeConfig config, string query, CancellationToken token)
    {
        // Embed passages and queries as plain text (no model-specific prefixes) to match the
        // benchmarked hybrid (dense + BM25) ranking used here.
        var batch = await EmbedBatchAsync(config, new[] { query }, token);
        return batch.FirstOrDefault() ?? throw new InvalidOperationException($"{config.ProviderDisplayName} returned no query vector.");
    }

    private static async Task<List<float[]>> EmbedBatchAsync(AiRuntimeConfig config, string[] inputs, CancellationToken token)
    {
        if (inputs.Length == 0) return new List<float[]>();
        return config.Provider switch
        {
            AiProviders.Ollama or AiProviders.OllamaCloud => await EmbedOllamaAsync(config, inputs, token),
            AiProviders.OpenAiCompatible => await EmbedOpenAiAsync(config, inputs, token),
            AiProviders.Google => await EmbedGoogleAsync(config, inputs, token),
            _ => throw new InvalidOperationException($"Unsupported provider: {config.Provider}.")
        };
    }

    private static async Task<List<float[]>> EmbedOllamaAsync(AiRuntimeConfig config, string[] inputs, CancellationToken token)
    {
        var request = new OllamaEmbedRequest(config.Model, inputs, Truncate: false,
            Dimensions: config.Dimensions is int d ? d : null);
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, AiModelCatalog.BuildUri(config.Endpoint, "/api/embed"))
        {
            Content = JsonContent.Create(request)
        };
        AiModelCatalog.AddBearer(httpRequest, config.ApiKey);
        using var response = await Client.SendAsync(httpRequest, token);
        if (!response.IsSuccessStatusCode)
        {
            string body = await response.Content.ReadAsStringAsync(token);
            throw new InvalidOperationException(AiHttpErrors.Extract(response, config.ProviderDisplayName, body));
        }
        var result = await response.Content.ReadFromJsonAsync<OllamaEmbedResponse>(cancellationToken: token)
            ?? throw new InvalidOperationException($"{config.ProviderDisplayName} returned an empty embedding response.");
        return result.Embeddings;
    }

    private static async Task<List<float[]>> EmbedOpenAiAsync(AiRuntimeConfig config, string[] inputs, CancellationToken token)
    {
        var payload = new Dictionary<string, object?>
        {
            ["model"] = config.Model,
            ["input"] = inputs
        };
        if (config.Dimensions is int dims) payload["dimensions"] = dims;
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, AiModelCatalog.BuildUri(config.Endpoint, "/embeddings"))
        {
            Content = JsonContent.Create(payload)
        };
        AiModelCatalog.AddBearer(httpRequest, config.ApiKey);
        using var response = await Client.SendAsync(httpRequest, token);
        if (!response.IsSuccessStatusCode)
        {
            string body = await response.Content.ReadAsStringAsync(token);
            throw new InvalidOperationException(AiHttpErrors.Extract(response, config.ProviderDisplayName, body));
        }
        var result = await response.Content.ReadFromJsonAsync<OpenAiEmbedResponse>(cancellationToken: token)
            ?? throw new InvalidOperationException($"{config.ProviderDisplayName} returned an empty embedding response.");
        return result.Data.OrderBy(item => item.Index).Select(item => item.Embedding).ToList();
    }

    private static async Task<List<float[]>> EmbedGoogleAsync(AiRuntimeConfig config, string[] inputs, CancellationToken token)
    {
        string model = config.Model.StartsWith("models/", StringComparison.OrdinalIgnoreCase)
            ? config.Model
            : "models/" + config.Model;
        var requests = inputs.Select(text =>
        {
            var item = new Dictionary<string, object?>
            {
                ["model"] = model,
                ["content"] = new Dictionary<string, object?>
                {
                    ["parts"] = new[] { new Dictionary<string, string> { ["text"] = text } }
                }
            };
            if (config.Dimensions is int dims) item["outputDimensionality"] = dims;
            return item;
        }).ToArray();
        string normalizedModel = config.Model.StartsWith("models/", StringComparison.OrdinalIgnoreCase)
            ? config.Model["models/".Length..]
            : config.Model;
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post,
            AiModelCatalog.BuildUri(config.Endpoint, $"/models/{Uri.EscapeDataString(normalizedModel)}:batchEmbedContents"))
        {
            Content = JsonContent.Create(new Dictionary<string, object?> { ["requests"] = requests })
        };
        httpRequest.Headers.TryAddWithoutValidation("x-goog-api-key", config.ApiKey);
        using var response = await Client.SendAsync(httpRequest, token);
        if (!response.IsSuccessStatusCode)
        {
            string body = await response.Content.ReadAsStringAsync(token);
            throw new InvalidOperationException(AiHttpErrors.Extract(response, config.ProviderDisplayName, body));
        }
        var result = await response.Content.ReadFromJsonAsync<GoogleEmbedResponse>(cancellationToken: token)
            ?? throw new InvalidOperationException($"{config.ProviderDisplayName} returned an empty embedding response.");
        return result.Embeddings.Select(item => item.Values.ToArray()).ToList();
    }

    private static List<SearchHit> RankIndex(DocumentIndex index, string query, float[] queryVector, CancellationToken token)
    {
        return SelectTopPassages(index, query, queryVector, token, ResultsToShow)
            .Select((item, rank) => new SearchHit(item.Passage.Page, rank, item.Passage.Text,
                item.Passage.Start, item.Passage.Text.Length)).ToList();
    }

    private static List<RetrievedPassage> RankPassages(DocumentIndex index, string query, float[] queryVector, CancellationToken token, int maxPassages)
    {
        return SelectTopPassages(index, query, queryVector, token, maxPassages)
            .Select(item => new RetrievedPassage(
                new DocumentPassage(item.Passage.Page, item.Passage.Text, item.Passage.Title),
                item.DenseSimilarity,
                item.DenseRank,
                item.LexicalScore,
                item.LexicalRank,
                item.FusedScore)).ToList();
    }

    private static List<RankedPassage> SelectTopPassages(DocumentIndex index, string query, float[] queryVector, CancellationToken token, int maxResults)
    {
        if (index.Passages.Count == 0 || maxResults <= 0) return new();
        token.ThrowIfCancellationRequested();

        int count = index.Passages.Count;
        // Reciprocal-rank fusion combines dense meaning matches with BM25-style exact-term matches
        // without comparing incomparable raw score scales.
        var denseScores = new double[count];
        for (int i = 0; i < count; i++) denseScores[i] = Cosine(queryVector, index.Vectors[i]);
        var denseOrder = Enumerable.Range(0, count)
            .OrderByDescending(i => denseScores[i])
            .Select((i, rank) => (Index: i, Rank: rank + 1))
            .ToDictionary(x => x.Index, x => x.Rank);
        token.ThrowIfCancellationRequested();
        var lexicalScores = ScoreBm25(index.Passages, query);
        var lexicalOrder = Enumerable.Range(0, count).Where(i => lexicalScores[i] > 0)
            .OrderByDescending(i => lexicalScores[i])
            .Select((i, rank) => (Index: i, Rank: rank + 1))
            .ToDictionary(x => x.Index, x => x.Rank);
        token.ThrowIfCancellationRequested();
        const double rrfConstant = 60;
        var ranked = Enumerable.Range(0, count)
            .Select(i => (Index: i, Score: 1d / (rrfConstant + denseOrder[i]) +
                (lexicalOrder.TryGetValue(i, out int lexicalRank) ? 1d / (rrfConstant + lexicalRank) : 0d)))
            .OrderByDescending(x => x.Score).ToList();

        // Overlapping chunks can both match one passage. Suppress those duplicates so navigation
        // and chat context present distinct places in the document instead of adjacent copies.
        var selected = new List<RankedPassage>();
        foreach (var item in ranked)
        {
            token.ThrowIfCancellationRequested();
            var candidate = index.Passages[item.Index];
            bool duplicatesExisting = selected.Any(existing => existing.Passage.Page == candidate.Page &&
                OverlapRatio(existing.Passage, candidate) >= 0.5);
            if (duplicatesExisting) continue;
            int? lexicalRank = lexicalOrder.TryGetValue(item.Index, out int rank) ? rank : null;
            selected.Add(new RankedPassage(
                candidate,
                denseScores[item.Index],
                denseOrder[item.Index],
                lexicalScores[item.Index],
                lexicalRank,
                item.Score));
            if (selected.Count == maxResults) break;
        }

        return selected;
    }

    private readonly record struct CacheInfo(string CachePath, string FullPath, FileInfo FileInfo);

    /// <summary>
    /// Embedding caches live in a per-model folder under LocalAppData and are keyed by the
    /// document path, size, modification time, and chunker version.
    /// </summary>
    private static CacheInfo? TryGetCacheInfo(IDocumentTextSource source, string model)
    {
        if (string.IsNullOrWhiteSpace(source.FilePath)) return null;
        try
        {
            string fullPath = Path.GetFullPath(source.FilePath);
            var fileInfo = new FileInfo(fullPath);
            if (!fileInfo.Exists) return null;

            string scopeSuffix = string.IsNullOrEmpty(source.ScopeKey) ? string.Empty : $"|scope:{source.ScopeKey}";
            string documentIdentity = $"{ChunkerVersion}|{fullPath.ToUpperInvariant()}|{fileInfo.Length}|{fileInfo.LastWriteTimeUtc.Ticks}{scopeSuffix}";
            string documentHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(documentIdentity)))[..24];

            string modelKey = model.Trim().ToLowerInvariant();
            string modelHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(modelKey)))[..8].ToLowerInvariant();
            string modelSlug = string.Concat(modelKey.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_')).Trim('.');
            if (modelSlug.Length > 48) modelSlug = modelSlug[..48];
            if (string.IsNullOrWhiteSpace(modelSlug)) modelSlug = "model";

            string cachePath = Path.Combine(EmbeddingCacheRoot, $"{modelSlug}-{modelHash}", $"{documentHash}.bin");
            return new CacheInfo(cachePath, fullPath, fileInfo);
        }
        catch
        {
            return null;
        }
    }

    private static async Task SaveCachedIndexAsync(string cachePath, string model, string fullPath, FileInfo fileInfo,
        IReadOnlyList<Passage> passages, int totalCount, IReadOnlyList<float[]> vectors, int vectorCount)
    {
        try
        {
            await Task.Run(() =>
            {
                string? directory = Path.GetDirectoryName(cachePath);
                if (string.IsNullOrEmpty(directory)) return;
                Directory.CreateDirectory(directory);
                string tempPath = $"{cachePath}.{Guid.NewGuid():N}.tmp";
                try
                {
                    using (var file = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.SequentialScan))
                    using (var gzip = new GZipStream(file, CompressionLevel.Fastest))
                    using (var writer = new BinaryWriter(gzip, Encoding.UTF8))
                    {
                        writer.Write(CacheMagic);
                        writer.Write(CacheFormatVersion);
                        writer.Write(ChunkerVersion);
                        writer.Write(model);
                        writer.Write(fullPath);
                        writer.Write(fileInfo.Length);
                        writer.Write(fileInfo.LastWriteTimeUtc.Ticks);
                        writer.Write(totalCount);
                        writer.Write(vectorCount);
                        int dimensions = vectorCount > 0 ? vectors[0].Length : 0;
                        writer.Write(dimensions);

                        for (int i = 0; i < vectorCount; i++)
                        {
                            var passage = passages[i];
                            writer.Write(passage.Page);
                            writer.Write(passage.Start);
                            writer.Write(passage.Text);
                            writer.Write(passage.EmbeddingText);
                            writer.Write(passage.Title);
                        }

                        if (vectorCount > 0 && dimensions > 0)
                        {
                            var buffer = new byte[dimensions * sizeof(float)];
                            for (int i = 0; i < vectorCount; i++)
                            {
                                var vector = vectors[i];
                                if (vector.Length != dimensions) throw new InvalidDataException("Inconsistent vector dimensions.");
                                Buffer.BlockCopy(vector, 0, buffer, 0, buffer.Length);
                                writer.Write(buffer);
                            }
                        }
                    }
                    File.Move(tempPath, cachePath, overwrite: true);
                }
                finally
                {
                    try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                }
            });
        }
        catch
        {
            // Caching is best-effort and must never break a search.
        }
    }

    private static CachedIndex? TryLoadCachedIndex(string cachePath, string model, string fullPath, FileInfo fileInfo)
    {
        if (!File.Exists(cachePath)) return null;
        try
        {
            using var file = new FileStream(cachePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.SequentialScan);
            using var gzip = new GZipStream(file, CompressionMode.Decompress);
            using var reader = new BinaryReader(gzip, Encoding.UTF8);

            var magic = reader.ReadBytes(CacheMagic.Length);
            if (!magic.AsSpan().SequenceEqual(CacheMagic)) throw new InvalidDataException("Bad cache header.");
            if (reader.ReadInt32() != CacheFormatVersion) throw new InvalidDataException("Unsupported cache format.");
            if (!string.Equals(reader.ReadString(), ChunkerVersion, StringComparison.Ordinal)) throw new InvalidDataException("Stale chunker version.");
            if (!string.Equals(reader.ReadString(), model, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Model mismatch.");
            if (!string.Equals(reader.ReadString(), fullPath, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Document path mismatch.");
            if (reader.ReadInt64() != fileInfo.Length) throw new InvalidDataException("Document size mismatch.");
            if (reader.ReadInt64() != fileInfo.LastWriteTimeUtc.Ticks) throw new InvalidDataException("Document timestamp mismatch.");

            int totalCount = reader.ReadInt32();
            int vectorCount = reader.ReadInt32();
            int dimensions = reader.ReadInt32();
            if (totalCount < 0 || vectorCount < 0 || vectorCount > totalCount || totalCount > 2_000_000)
                throw new InvalidDataException("Invalid cache counts.");
            if (vectorCount > 0 && (dimensions <= 0 || dimensions > 32_768))
                throw new InvalidDataException("Invalid vector dimensions.");

            var passages = new List<Passage>(vectorCount);
            for (int i = 0; i < vectorCount; i++)
            {
                int page = reader.ReadInt32();
                int start = reader.ReadInt32();
                string text = reader.ReadString();
                string embeddingText = reader.ReadString();
                string title = reader.ReadString();
                passages.Add(new Passage(page, start, text, embeddingText, title));
            }

            var vectors = new List<float[]>(vectorCount);
            if (vectorCount > 0)
            {
                int byteCount = checked(dimensions * sizeof(float));
                for (int i = 0; i < vectorCount; i++)
                {
                    var bytes = reader.ReadBytes(byteCount);
                    if (bytes.Length != byteCount) throw new EndOfStreamException("Truncated embedding vector.");
                    var vector = new float[dimensions];
                    Buffer.BlockCopy(bytes, 0, vector, 0, byteCount);
                    vectors.Add(vector);
                }
            }

            return new CachedIndex(passages, vectors, totalCount);
        }
        catch
        {
            // Corrupt or incompatible cache files are discarded so they are regenerated on demand.
            try { File.Delete(cachePath); } catch { }
            return null;
        }
    }

    private static double OverlapRatio(Passage a, Passage b)
    {
        int overlap = Math.Max(0, Math.Min(a.Start + a.Text.Length, b.Start + b.Text.Length) - Math.Max(a.Start, b.Start));
        return overlap / (double)Math.Max(1, Math.Min(a.Text.Length, b.Text.Length));
    }

    private static double Cosine(float[] a, float[] b)
    {
        if (a.Length != b.Length) return -1;
        double dot = 0, aa = 0, bb = 0;
        for (int i = 0; i < a.Length; i++) { dot += a[i] * b[i]; aa += a[i] * a[i]; bb += b[i] * b[i]; }
        return aa == 0 || bb == 0 ? -1 : dot / Math.Sqrt(aa * bb);
    }

    private static double[] ScoreBm25(IReadOnlyList<Passage> passages, string query)
    {
        var terms = Tokenize(query).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var tokenized = passages.Select(p => Tokenize(p.EmbeddingText)).ToArray();
        var lengths = tokenized.Select(t => t.Length).ToArray();
        double averageLength = lengths.Length == 0 ? 0 : lengths.Average();
        var documentFrequency = terms.ToDictionary(term => term,
            term => tokenized.Count(tokens => tokens.Contains(term, StringComparer.OrdinalIgnoreCase)), StringComparer.OrdinalIgnoreCase);
        const double k1 = 1.2, b = 0.75;
        var scores = new double[passages.Count];
        for (int i = 0; i < tokenized.Length; i++)
        {
            foreach (string term in terms)
            {
                int tf = tokenized[i].Count(t => string.Equals(t, term, StringComparison.OrdinalIgnoreCase));
                if (tf == 0) continue;
                int df = documentFrequency[term];
                double idf = Math.Log(1 + (passages.Count - df + 0.5) / (df + 0.5));
                double norm = averageLength <= 0 ? 1 : 1 - b + b * lengths[i] / averageLength;
                scores[i] += idf * (tf * (k1 + 1)) / (tf + k1 * norm);
            }
        }
        return scores;
    }

    private static string[] Tokenize(string text) => Regex.Matches(text.ToLowerInvariant(), @"[\p{L}\p{N}]+")
        .Select(m => m.Value).ToArray();

    private static List<Passage> ExtractPassages(IDocumentTextSource source, string documentTitle, CancellationToken token)
    {
        var passages = new List<Passage>();
        string currentTitle = documentTitle;
        for (int page = 0; page < source.PageCount; page++)
        {
            token.ThrowIfCancellationRequested();
            string text = source.GetPageText(page);
            int absolutePage = source.FirstPageIndex + page;
            string? pageHeading = ExtractSectionHeading(text);
            if (!string.IsNullOrWhiteSpace(pageHeading)) currentTitle = $"{documentTitle} — {pageHeading}";
            foreach (var (start, end) in FindParagraphs(text))
                AddParagraphChunks(passages, absolutePage, text, currentTitle, start, end);
        }
        return passages;
    }

    private static string? ExtractSectionHeading(string pageText)
    {
        var lines = pageText.Split('\n').Select(line => Regex.Replace(line, @"\s+", " ").Trim())
            .Where(line => line.Length > 0).Take(24).ToArray();
        for (int i = 0; i < lines.Length; i++)
        {
            if (Regex.IsMatch(lines[i], @"^chapter\s+[\w.-]+\b", RegexOptions.IgnoreCase))
            {
                string heading = lines[i];
                if (i + 1 < lines.Length && lines[i + 1].Length <= 100) heading += " — " + lines[i + 1];
                return heading;
            }
            if (Regex.IsMatch(lines[i], @"^\d+(?:\.\d+)+\s+\S") && lines[i].Length <= 120)
                return lines[i];
        }
        return null;
    }

    private static IEnumerable<(int Start, int End)> FindParagraphs(string text)
    {
        int paragraphStart = -1;
        int lineStart = 0;
        while (lineStart <= text.Length)
        {
            int lineEnd = text.IndexOf('\n', lineStart);
            if (lineEnd < 0) lineEnd = text.Length;
            bool blank = text.Substring(lineStart, lineEnd - lineStart).Trim().Length == 0;
            if (!blank && paragraphStart < 0) paragraphStart = lineStart;
            if (blank && paragraphStart >= 0)
            {
                int end = lineStart;
                while (end > paragraphStart && char.IsWhiteSpace(text[end - 1])) end--;
                if (end > paragraphStart) yield return (paragraphStart, end);
                paragraphStart = -1;
            }
            if (lineEnd == text.Length) break;
            lineStart = lineEnd + 1;
        }
        if (paragraphStart >= 0)
        {
            int end = text.Length;
            while (end > paragraphStart && char.IsWhiteSpace(text[end - 1])) end--;
            if (end > paragraphStart) yield return (paragraphStart, end);
        }
    }

    private static void AddParagraphChunks(List<Passage> passages, int page, string source, string title, int paragraphStart, int paragraphEnd)
    {
        int start = paragraphStart;
        while (start < paragraphEnd)
        {
            while (start < paragraphEnd && char.IsWhiteSpace(source[start])) start++;
            if (start >= paragraphEnd) break;

            int end = Math.Min(start + MaxChunkCharacters, paragraphEnd);
            if (end < paragraphEnd)
            {
                int boundary = FindPreferredBoundary(source, start, end);
                if (boundary > start) end = boundary;
            }
            while (end > start && char.IsWhiteSpace(source[end - 1])) end--;
            string original = source[start..end];
            string embeddingText = Regex.Replace(original, @"\s+", " ").Trim();
            if (embeddingText.Length >= 24) passages.Add(new Passage(page, start, original, embeddingText, title));
            if (end >= paragraphEnd) break;

            int next = Math.Max(start + 1, end - ChunkOverlapCharacters);
            while (next < end && !char.IsWhiteSpace(source[next])) next++;
            while (next < end && char.IsWhiteSpace(source[next])) next++;
            start = next > start ? next : end;
        }
    }

    private static int FindPreferredBoundary(string text, int start, int limit)
    {
        int min = start + MaxChunkCharacters / 2;
        for (int i = limit - 1; i >= min; i--)
        {
            if ((text[i] == '.' || text[i] == '!' || text[i] == '?') && char.IsWhiteSpace(text[i + 1]))
                return i + 1;
        }
        for (int i = limit - 1; i >= min; i--)
            if (char.IsWhiteSpace(text[i])) return i;
        return limit;
    }

    private sealed record RankedPassage(
        Passage Passage,
        double DenseSimilarity,
        int? DenseRank,
        double LexicalScore,
        int? LexicalRank,
        double FusedScore);
    private sealed record Passage(int Page, int Start, string Text, string EmbeddingText, string Title);
    private sealed record DocumentIndex(List<Passage> Passages, List<float[]> Vectors);
    private sealed record CachedIndex(List<Passage> Passages, List<float[]> Vectors, int TotalCount);
    private sealed record OllamaEmbedRequest(
        [property: JsonPropertyName("model")] string Model,
        [property: JsonPropertyName("input")] string[] Input,
        [property: JsonPropertyName("truncate")] bool Truncate,
        [property: JsonPropertyName("dimensions"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Dimensions = null);
    private sealed class OllamaEmbedResponse { [JsonPropertyName("embeddings")] public List<float[]> Embeddings { get; set; } = new(); }
    private sealed class OpenAiEmbedResponse
    {
        [JsonPropertyName("data")] public List<OpenAiEmbedData> Data { get; set; } = new();
    }
    private sealed class OpenAiEmbedData
    {
        [JsonPropertyName("index")] public int Index { get; set; }
        [JsonPropertyName("embedding")] public float[] Embedding { get; set; } = Array.Empty<float>();
    }
    private sealed class GoogleEmbedResponse
    {
        [JsonPropertyName("embeddings")] public List<GoogleEmbedding> Embeddings { get; set; } = new();
    }
    private sealed class GoogleEmbedding
    {
        [JsonPropertyName("values")] public List<float> Values { get; set; } = new();
    }
}

public sealed record EmbeddingProgress(string Stage, int Completed, int Total, string Message);
