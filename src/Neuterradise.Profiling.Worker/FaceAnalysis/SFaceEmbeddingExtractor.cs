using System.Runtime.InteropServices;
using OpenCvSharp;

namespace Neuterradise.Profiling.Worker.FaceAnalysis;

public sealed class SFaceEmbeddingExtractor : IFaceEmbeddingAdapter
{
    public const string ModelId = "sface";

    public const string ModelVersion = "2021dec";

    public const string ArtifactFileName = "face_recognition_sface_2021dec.onnx";

    public const string Sha256 = "0ba9fbfa01b5270c96627c4ef784da859931e02f04419c829e83484087c34e79";

    public const int EmbeddingValueCount = 128;

    public const string BaselineEmbeddingSpaceKey = "sface|2021dec|embedding-v1|l2-v1";

    private FaceRecognizerSF? _recognizer;
    private readonly SFaceRecognizerCache? _cache;
    private bool _reusable = true;

    string IFaceEmbeddingAdapter.ModelId => ModelId;

    string IFaceEmbeddingAdapter.ModelVersion => ModelVersion;

    bool IFaceEmbeddingAdapter.IsAvailable => true;

    public SFaceEmbeddingExtractor(string modelPath) : this(modelPath, null) { }

    internal SFaceEmbeddingExtractor(string modelPath, SFaceRecognizerCache? cache)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelPath);
        _cache = cache;
        _recognizer = cache is null ? CreateVerified(modelPath) : cache.Rent(modelPath);
    }

    internal static FaceRecognizerSF CreateVerified(string modelPath)
    {
        var bytes = FaceModelValidator.ReadVerifiedBytes(modelPath, Sha256, "SFace face recognizer");
        return FaceRecognizerSF.Create("onnx", bytes, [], OpenCvSharp.Dnn.Backend.OPENCV, OpenCvSharp.Dnn.Target.CPU);
    }

    public IReadOnlyList<float> ExtractEmbedding(IFaceImage image, FaceDetection detection)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(detection);
        if (image is not OpenCvFaceImage openCvImage)
        {
            throw new ArgumentException("SFaceEmbeddingExtractor requires an OpenCvFaceImage.", nameof(image));
        }

        var recognizer = _recognizer ?? throw new ObjectDisposedException(nameof(SFaceEmbeddingExtractor));
        try
        {
            return Extract(recognizer, openCvImage, detection);
        }
        catch
        {
            _reusable = false;
            throw;
        }
    }

    private static IReadOnlyList<float> Extract(FaceRecognizerSF recognizer, OpenCvFaceImage openCvImage, FaceDetection detection)
    {
        using var faceBox = BuildFaceRow(detection);
        using var aligned = new Mat();
        recognizer.AlignCrop(openCvImage.Mat, faceBox, aligned);

        using var feature = new Mat();
        recognizer.Feature(aligned, feature);

        if (feature.Rows != 1 || feature.Cols != EmbeddingValueCount || feature.Total() != EmbeddingValueCount)
        {
            throw new FaceModelsUnavailableException(
                $"SFace model produced a {feature.Rows}x{feature.Cols} feature instead of exactly 1x{EmbeddingValueCount}.");
        }

        var values = new float[EmbeddingValueCount];
        Marshal.Copy(feature.Data, values, 0, EmbeddingValueCount);

        for (var index = 0; index < values.Length; index++)
        {
            if (float.IsNaN(values[index]) || float.IsInfinity(values[index]))
            {
                throw new FaceModelsUnavailableException($"SFace model produced a non-finite embedding value at index {index}.");
            }
        }

        return values;
    }

    private static Mat BuildFaceRow(FaceDetection detection)
    {
        var row = new float[15];
        row[0] = detection.Bounds.X;
        row[1] = detection.Bounds.Y;
        row[2] = detection.Bounds.Width;
        row[3] = detection.Bounds.Height;

        for (var landmark = 0; landmark < detection.Landmarks.Count && landmark < YuNetFaceDetector.LandmarkCount; landmark++)
        {
            row[4 + (landmark * 2)] = detection.Landmarks[landmark].X;
            row[5 + (landmark * 2)] = detection.Landmarks[landmark].Y;
        }

        row[14] = detection.Confidence;

        var mat = new Mat(1, 15, MatType.CV_32FC1);
        Marshal.Copy(row, 0, mat.Data, row.Length);
        return mat;
    }

    public void Dispose()
    {
        var recognizer = Interlocked.Exchange(ref _recognizer, null);
        if (recognizer is null) return;
        if (_cache is not null && _reusable) _cache.Return(recognizer);
        else recognizer.Dispose();
    }
}

/// <summary>One idle native recognizer per worker. Each request owns its instance exclusively and
/// verifies the deployed model again before reuse; failures and prolonged idle retire native state.</summary>
internal sealed class SFaceRecognizerCache : IDisposable
{
    private static readonly TimeSpan IdleLifetime = TimeSpan.FromSeconds(15);
    private readonly Lock _gate = new();
    private FaceRecognizerSF? _idle;
    private Timer? _timer;
    private long _returnedAt;
    private bool _disposed;

    public FaceRecognizerSF Rent(string modelPath)
    {
        FaceRecognizerSF? cached;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            cached = _idle;
            _idle = null;
            _timer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            if (cached is not null && System.Diagnostics.Stopwatch.GetElapsedTime(_returnedAt) >= IdleLifetime)
            {
                cached.Dispose();
                cached = null;
            }
        }
        if (cached is null) return SFaceEmbeddingExtractor.CreateVerified(modelPath);
        try
        {
            FaceModelValidator.ValidateOrThrow(modelPath, SFaceEmbeddingExtractor.Sha256, "SFace face recognizer");
            return cached;
        }
        catch
        {
            cached.Dispose();
            throw;
        }
    }

    public void Return(FaceRecognizerSF recognizer)
    {
        lock (_gate)
        {
            if (!_disposed && _idle is null)
            {
                _idle = recognizer;
                _returnedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                _timer ??= new Timer(static state => ((SFaceRecognizerCache)state!).Expire(), this,
                    Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                _timer.Change(IdleLifetime, Timeout.InfiniteTimeSpan);
                return;
            }
        }
        recognizer.Dispose();
    }

    private void Expire()
    {
        FaceRecognizerSF? retired;
        lock (_gate)
        {
            if (_disposed || _idle is null) return;
            var remaining = IdleLifetime - System.Diagnostics.Stopwatch.GetElapsedTime(_returnedAt);
            if (remaining > TimeSpan.Zero)
            {
                _timer!.Change(remaining, Timeout.InfiniteTimeSpan);
                return;
            }
            retired = _idle;
            _idle = null;
        }
        retired.Dispose();
    }

    public void Dispose()
    {
        FaceRecognizerSF? retired;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _timer?.Dispose();
            retired = _idle;
            _idle = null;
        }
        retired?.Dispose();
    }
}

public interface IFaceEmbeddingAdapter : IDisposable
{
    string ModelId { get; }

    string ModelVersion { get; }

    bool IsAvailable { get; }

    IReadOnlyList<float> ExtractEmbedding(IFaceImage image, FaceDetection detection);
}
