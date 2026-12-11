using System.Buffers.Binary;
using System.Numerics;
using SkiaSharp;

namespace Neuterradise.App.Media;

public sealed class VisualFingerprint
{
    public const int AlgorithmVersion = 2;
    public const int VideoSampleCount = 8;
    public const int FrameWidth = 160;
    public const int FrameHeight = 90;
    private const int DctSize = 32;
    private const int HistogramBins = 64;
    private static readonly double[,] Basis = CreateBasis();
    private readonly ulong[] _hashes;
    private readonly float[]? _histogram;

    private VisualFingerprint(ulong[] hashes, float[]? histogram)
    {
        _hashes = hashes;
        _histogram = histogram;
    }

    public ulong SortKey => _hashes[0];

    public static VisualFingerprint FromImage(SKBitmap image)
    {
        using var graySource = image.Resize(new SKImageInfo(DctSize, DctSize),
            new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear))
            ?? throw new InvalidDataException("Image fingerprint resize failed.");
        var pixels = graySource.Pixels;
        Span<double> gray = stackalloc double[DctSize * DctSize];
        for (var i = 0; i < pixels.Length; i++)
            gray[i] = pixels[i].Red * .299 + pixels[i].Green * .587 + pixels[i].Blue * .114;
        using var colorSource = image.Resize(new SKImageInfo(64, 64),
            new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear))
            ?? throw new InvalidDataException("Image histogram resize failed.");
        var histogram = new float[HistogramBins];
        foreach (var pixel in colorSource.Pixels)
        {
            var r = pixel.Red / 255f;
            var g = pixel.Green / 255f;
            var b = pixel.Blue / 255f;
            var max = Math.Max(r, Math.Max(g, b));
            var min = Math.Min(r, Math.Min(g, b));
            var delta = max - min;
            var saturation = max == 0 ? 0 : delta / max;
            var hue = delta == 0 ? 0 : max == r ? (g - b) / delta : max == g ? (b - r) / delta + 2 : (r - g) / delta + 4;
            if (hue < 0) hue += 6;
            var hueBin = Math.Min(15, (int)(hue * (16f / 6)));
            var satBin = Math.Min(3, (int)(saturation * 4));
            histogram[hueBin * 4 + satBin]++;
        }
        for (var i = 0; i < histogram.Length; i++)
            histogram[i] = MathF.Sqrt(histogram[i] / (64 * 64));
        return new VisualFingerprint([Hash(gray)], histogram);
    }

    public static VisualFingerprint FromVideoFrames(ReadOnlySpan<byte> frames)
    {
        const int frameBytes = FrameWidth * FrameHeight;
        if (frames.Length == 0 || frames.Length % frameBytes != 0 || frames.Length / frameBytes > VideoSampleCount)
            throw new InvalidDataException("Video fingerprint has an invalid frame count.");
        var hashes = new ulong[frames.Length / frameBytes];
        Span<double> gray = stackalloc double[DctSize * DctSize];
        for (var f = 0; f < hashes.Length; f++)
        {
            var data = frames.Slice(f * frameBytes, frameBytes);
            for (var y = 0; y < DctSize; y++)
            for (var x = 0; x < DctSize; x++)
            {
                var x0 = x * FrameWidth / DctSize;
                var x1 = (x + 1) * FrameWidth / DctSize;
                var y0 = y * FrameHeight / DctSize;
                var y1 = (y + 1) * FrameHeight / DctSize;
                var sum = 0;
                for (var py = y0; py < y1; py++)
                for (var px = x0; px < x1; px++)
                    sum += data[py * FrameWidth + px];
                gray[y * DctSize + x] = (double)sum / ((x1 - x0) * (y1 - y0));
            }
            hashes[f] = Hash(gray);
        }
        return new VisualFingerprint(hashes, null);
    }

    private static ulong Hash(ReadOnlySpan<double> gray)
    {
        Span<double> horizontal = stackalloc double[DctSize * 8];
        for (var y = 0; y < DctSize; y++)
        for (var u = 0; u < 8; u++)
        {
            double sum = 0;
            for (var x = 0; x < DctSize; x++) sum += gray[y * DctSize + x] * Basis[u, x];
            horizontal[y * 8 + u] = sum;
        }
        Span<double> values = stackalloc double[64];
        for (var v = 0; v < 8; v++)
        for (var u = 0; u < 8; u++)
        {
            double sum = 0;
            for (var y = 0; y < DctSize; y++) sum += horizontal[y * 8 + u] * Basis[v, y];
            values[v * 8 + u] = Math.Abs(sum) < 1e-8 ? 0 : sum;
        }
        Span<double> sorted = stackalloc double[63];
        values[1..].CopyTo(sorted);
        sorted.Sort();
        var median = sorted[31];
        ulong result = 0;
        for (var i = 1; i < 64; i++)
            if (values[i] > median) result |= 1UL << i;
        return result;
    }

    private static double[,] CreateBasis()
    {
        var basis = new double[8, DctSize];
        for (var u = 0; u < 8; u++)
        for (var x = 0; x < DctSize; x++)
            basis[u, x] = Math.Cos(Math.PI * (x + .5) * u / DctSize) * (u == 0 ? Math.Sqrt(1d / DctSize) : Math.Sqrt(2d / DctSize));
        return basis;
    }

    public double Similarity(VisualFingerprint other)
    {
        if (_histogram is not null && other._histogram is not null)
        {
            double affinity = 0;
            for (var i = 0; i < HistogramBins; i++) affinity += _histogram[i] * other._histogram[i];
            return .8 * (1 - BitOperations.PopCount(_hashes[0] ^ other._hashes[0]) / 64d)
                + .2 * Math.Clamp(affinity, 0, 1);
        }
        if (_histogram is not null || other._histogram is not null)
            throw new ArgumentException("Different media fingerprint families cannot be compared.", nameof(other));
        Span<int> otherMin = stackalloc int[VideoSampleCount];
        otherMin.Fill(64);
        var firstSum = 0;
        foreach (var a in _hashes)
        {
            var best = 64;
            for (var j = 0; j < other._hashes.Length; j++)
            {
                var distance = BitOperations.PopCount(a ^ other._hashes[j]);
                best = Math.Min(best, distance);
                otherMin[j] = Math.Min(otherMin[j], distance);
            }
            firstSum += best;
        }
        var secondSum = 0;
        for (var j = 0; j < other._hashes.Length; j++) secondSum += otherMin[j];
        return 1 - (firstSum / (double)_hashes.Length + secondSum / (double)other._hashes.Length) / 128;
    }

    public byte[] Serialize()
    {
        var bytes = new byte[_hashes.Length * 8 + (_histogram is null ? 0 : HistogramBins * 4)];
        for (var i = 0; i < _hashes.Length; i++) BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(i * 8), _hashes[i]);
        if (_histogram is not null)
            for (var i = 0; i < HistogramBins; i++) BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(8 + i * 4), _histogram[i]);
        return bytes;
    }

    public static VisualFingerprint? Deserialize(byte[] bytes, MediaType type)
    {
        if (type == MediaType.Image && bytes.Length == 8 + HistogramBins * 4)
        {
            var histogram = new float[HistogramBins];
            for (var i = 0; i < HistogramBins; i++)
            {
                var value = BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(8 + i * 4));
                if (!float.IsFinite(value) || value < 0 || value > 1) return null;
                histogram[i] = value;
            }
            return new VisualFingerprint([BinaryPrimitives.ReadUInt64LittleEndian(bytes)], histogram);
        }
        if (type != MediaType.Video || bytes.Length != VideoSampleCount * 8) return null;
        var hashes = new ulong[bytes.Length / 8];
        for (var i = 0; i < hashes.Length; i++) hashes[i] = BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(i * 8));
        return new VisualFingerprint(hashes, null);
    }

    public static IReadOnlyList<Guid> Order(IReadOnlyList<(Guid Id, VisualFingerprint Fingerprint)> input, CancellationToken ct = default)
    {
        if (input.Count == 0) return [];
        // A content-derived start and stable identity tie-breaker make the result independent of import order.
        var remaining = input.OrderBy(item => item.Fingerprint.SortKey).ThenBy(item => item.Id).ToList();
        var current = remaining[0];
        var ordered = new List<Guid>(remaining.Count) { current.Id };
        remaining.RemoveAt(0);
        while (remaining.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var bestIndex = 0;
            var best = double.NegativeInfinity;
            for (var i = 0; i < remaining.Count; i++)
            {
                var score = current.Fingerprint.Similarity(remaining[i].Fingerprint);
                if (score > best) { best = score; bestIndex = i; }
            }
            current = remaining[bestIndex];
            ordered.Add(current.Id);
            remaining.RemoveAt(bestIndex);
        }
        return ordered;
    }
}
