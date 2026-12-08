using System.Runtime.InteropServices;

namespace WorkFunny.Engine.Memory;

public interface IEmbeddingBackend
{
    bool IsAvailable { get; }
    int Dimensions { get; }
    Task<float[]?> EmbedAsync(string text, CancellationToken ct = default);
}

/// <summary>
/// Probes {modelsRoot}/bge-small-zh-v1.5 for ONNX weights (model.onnx + vocab.txt or tokenizer.json).
/// Fails open/gracefully with IsAvailable = false and null embeddings when not installed or when no
/// ONNX runtime inference bridge is loaded.
/// </summary>
public sealed class OnnxModelProbeEmbeddingBackend : IEmbeddingBackend
{
    public const string ModelFolderName = "bge-small-zh-v1.5";
    public const int DefaultDimensions = 512;

    private readonly string _modelDir;
    private readonly Func<string, string, float[]?>? _inferenceBridge;

    public OnnxModelProbeEmbeddingBackend(
        string? modelsRoot = null,
        Func<string, string, float[]?>? inferenceBridge = null,
        int dimensions = DefaultDimensions)
    {
        var root = string.IsNullOrWhiteSpace(modelsRoot)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "WorkFunny",
                "models")
            : modelsRoot;

        _modelDir = Path.Combine(root, ModelFolderName);
        _inferenceBridge = inferenceBridge;
        Dimensions = Math.Max(1, dimensions);
    }

    public string ModelDirectory => _modelDir;

    public bool HasModelFiles
    {
        get
        {
            if (!Directory.Exists(_modelDir))
            {
                return false;
            }

            var modelPath = Path.Combine(_modelDir, "model.onnx");
            var vocabPath = Path.Combine(_modelDir, "vocab.txt");
            var tokenizerPath = Path.Combine(_modelDir, "tokenizer.json");
            return File.Exists(modelPath) && (File.Exists(vocabPath) || File.Exists(tokenizerPath));
        }
    }

    public bool IsAvailable => HasModelFiles && _inferenceBridge is not null;

    public int Dimensions { get; }

    public Task<float[]?> EmbedAsync(string text, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!IsAvailable || string.IsNullOrWhiteSpace(text))
        {
            return Task.FromResult<float[]?>(null);
        }

        try
        {
            var vec = _inferenceBridge!(_modelDir, text);
            if (!LocalEmbeddingService.IsValidVector(vec, Dimensions))
            {
                return Task.FromResult<float[]?>(null);
            }

            return Task.FromResult<float[]?>(vec);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return Task.FromResult<float[]?>(null);
        }
    }
}

/// <summary>
/// Local embedding service for hybrid RAG with optional bge-small-zh-v1.5 backend,
/// binary serialization helpers, and cosine similarity calculation.
/// </summary>
public sealed class LocalEmbeddingService : IDisposable
{
    private readonly IEmbeddingBackend _backend;
    private int _disposed;

    public LocalEmbeddingService(string? modelsRoot = null)
        : this(new OnnxModelProbeEmbeddingBackend(modelsRoot))
    {
    }

    public LocalEmbeddingService(IEmbeddingBackend backend)
    {
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
    }

    public IEmbeddingBackend Backend => _backend;
    public bool IsAvailable => Volatile.Read(ref _disposed) == 0 && _backend.IsAvailable;
    public int Dimensions => _backend.Dimensions;

    public string StatusMode => IsAvailable ? "semantic_vector" : "lexical_bm25_fallback";

    public string StatusDescription => IsAvailable
        ? $"Semantic vector inference active ({_backend.GetType().Name}, dim={Dimensions})."
        : _backend is OnnxModelProbeEmbeddingBackend probe && probe.HasModelFiles
            ? "ONNX model files detected on disk, but no ONNX runtime inference bridge is loaded; using deterministic lexical BM25/FTS5 fallback."
            : "No embedding model or inference bridge active; using lexical BM25/FTS5 fallback.";

    public async Task<float[]?> EmbedAsync(string text, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!IsAvailable || string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        try
        {
            var vec = await _backend.EmbedAsync(text, ct).ConfigureAwait(false);
            return IsValidVector(vec, _backend.Dimensions) ? vec : null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    internal static bool IsValidVector(float[]? vec, int expectedDimensions)
    {
        if (vec is null || vec.Length == 0)
        {
            return false;
        }

        if (expectedDimensions > 0 && vec.Length != expectedDimensions)
        {
            return false;
        }

        for (var i = 0; i < vec.Length; i++)
        {
            if (!float.IsFinite(vec[i]))
            {
                return false;
            }
        }

        return true;
    }

    public static byte[] SerializeEmbedding(ReadOnlySpan<float> embedding)
    {
        if (embedding.IsEmpty)
        {
            return [];
        }

        return MemoryMarshal.AsBytes(embedding).ToArray();
    }

    public static float[] DeserializeEmbedding(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty || bytes.Length % sizeof(float) != 0)
        {
            return [];
        }

        return MemoryMarshal.Cast<byte, float>(bytes).ToArray();
    }

    public static double CosineSimilarity(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        if (a.IsEmpty || b.IsEmpty || a.Length != b.Length)
        {
            return 0.0;
        }

        double dot = 0;
        double normA = 0;
        double normB = 0;

        for (var i = 0; i < a.Length; i++)
        {
            var fa = a[i];
            var fb = b[i];
            if (!float.IsFinite(fa) || !float.IsFinite(fb))
            {
                return 0.0;
            }

            double va = fa;
            double vb = fb;
            dot += va * vb;
            normA += va * va;
            normB += vb * vb;
        }

        if (normA <= 0.0 || normB <= 0.0 || !double.IsFinite(normA) || !double.IsFinite(normB))
        {
            return 0.0;
        }

        var sim = dot / (Math.Sqrt(normA) * Math.Sqrt(normB));
        return double.IsFinite(sim) ? Math.Clamp(sim, -1.0, 1.0) : 0.0;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_backend is IDisposable disposable)
        {
            disposable.Dispose();
        }
    }
}
