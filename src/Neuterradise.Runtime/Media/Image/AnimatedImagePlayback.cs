using System.Buffers.Binary;
using System.Diagnostics;
using Neuterradise.App.SystemServices.Cache;
using Neuterradise.App.SystemServices.MediaTools;
using Neuterradise.App.SystemServices.Resources;
using SkiaSharp;

namespace Neuterradise.App.Media.Image;

/// <summary>Bounded image animation sessions shared by render surfaces. Each returned image belongs to the caller.</summary>
public sealed class AnimatedImagePlayback : IDisposable
{
    private static readonly SemaphoreSlim ExplicitAdmission = new(1, 1);
    private static readonly SemaphoreSlim DecorativeDecode = new(2, 2);
    private static readonly Lock AdmissionSync = new();
    private static readonly List<DecorationReservation> Decorations = [];
    private static TaskCompletionSource _decorationsDrained = CompletedSignal();
    private static ResourceGovernor? _observedGovernor;
    private static int _explicitRequests;
    private const long DecorationBudgetBytes = 96L * 1024 * 1024;
    private sealed record DecorationReservation(CancellationTokenSource Playback, long Bytes);
    private DecorationReservation? _decoration;
    public static event EventHandler? AdmissionAvailable;
    private const int MaximumFrames = 240;
    private const long MaximumInputBytes = 256L * 1024 * 1024;
    private const long MaximumWebpScratchBytes = 16L * 1024 * 1024;
    private readonly JpegXlImage? _jxl;
    private readonly SKCodec? _codec;
    private readonly SKBitmap? _bitmap;
    private readonly SKCodecFrameInfo[]? _frames;
    private readonly int _width, _height, _frameCount;
    private readonly ulong _loopCount;
    private int _index;
    private ulong _loops;
    private bool _disposed;

    private AnimatedImagePlayback(JpegXlImage image)
    {
        if (!image.Info.Animated || image.Frames.Count < 2)
            throw new InvalidDataException("JPEG XL does not contain a playable animation.");
        _jxl = image;
        _width = image.Width;
        _height = image.Height;
        _frameCount = image.Frames.Count;
        _loopCount = image.Info.LoopCount;
    }

    private AnimatedImagePlayback(string path, int maximumEdge)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length is < 12 or > MaximumInputBytes)
            throw new InvalidDataException("WebP exceeds the animation input limit.");
        // SKCodec owns the path-based stream; retain the codec across successive frames.
        var codec = SKCodec.Create(path) ?? throw new InvalidDataException("WebP animation cannot be opened.");
        SKBitmap? bitmap = null;
        try
        {
            var info = codec.Info;
            var frames = ReadWebpFrames(codec);
            var count = frames.Length;
            var repetitions = codec.RepetitionCount;
            _loopCount = repetitions < 0 ? 0UL : (ulong)repetitions + 1;
            (_width, _height) = TargetSizeDecoder.TargetDimensions(info.Width, info.Height, maximumEdge, maximumEdge);
            bitmap = new SKBitmap(new SKImageInfo(info.Width, info.Height, SKColorType.Bgra8888, SKAlphaType.Premul));
            if (bitmap.GetPixels() == IntPtr.Zero)
                throw new InvalidDataException("WebP animation scratch allocation failed.");
            _codec = codec;
            _bitmap = bitmap;
            _frames = frames;
            _frameCount = count;
        }
        catch
        {
            bitmap?.Dispose();
            codec.Dispose();
            throw;
        }
    }

    private static SKCodecFrameInfo[] ReadWebpFrames(SKCodec codec)
    {
        var info = codec.Info;
        if (codec.EncodedFormat != SKEncodedImageFormat.Webp || info.Width <= 0 || info.Height <= 0
            || (long)info.Width * info.Height * 4 > MaximumWebpScratchBytes)
            throw new InvalidDataException("WebP animation exceeds the source pixel budget or has an invalid format.");
        var count = codec.FrameCount;
        if (count is < 2 or > MaximumFrames)
            throw new InvalidDataException("WebP animation exceeds the frame limit or is not animated.");
        var frames = codec.FrameInfo;
        if (frames.Length != count)
            throw new InvalidDataException("WebP animation frame metadata is incomplete.");
        return frames;
    }

    private static void DecodeWebpFrame(SKCodec codec, SKBitmap bitmap, SKCodecFrameInfo frame, int index)
    {
        var options = index > 0 && frame.RequiredFrame == index - 1
            ? new SKCodecOptions(index, index - 1) : new SKCodecOptions(index);
        if (codec.GetPixels(bitmap.Info, bitmap.GetPixels(), options) != SKCodecResult.Success)
            throw new InvalidDataException("WebP animation frame could not be decoded.");
    }

    private static int ValidateWebpContainer(Stream stream)
    {
        // A tolerant codec can report only the complete prefix of a truncated animation.
        // Require the declared RIFF extent and all padded chunk boundaries before decoding.
        Span<byte> header = stackalloc byte[12];
        stream.ReadExactly(header);
        if (!header[..4].SequenceEqual("RIFF"u8) || !header[8..].SequenceEqual("WEBP"u8)
            || 8L + BinaryPrimitives.ReadUInt32LittleEndian(header[4..8]) != stream.Length)
            throw new InvalidDataException("WebP animation has an invalid RIFF extent.");

        var frameCount = 0;
        while (stream.Position < stream.Length)
        {
            if (stream.Length - stream.Position < 8)
                throw new InvalidDataException("WebP animation chunk header is truncated.");
            stream.ReadExactly(header[..8]);
            var length = BinaryPrimitives.ReadUInt32LittleEndian(header[4..8]);
            var end = stream.Position + length + (length & 1);
            if (end > stream.Length)
                throw new InvalidDataException("WebP animation chunk exceeds its container.");
            if (header[..4].SequenceEqual("ANMF"u8))
            {
                if (length < 16 || ++frameCount > MaximumFrames)
                    throw new InvalidDataException("WebP animation has an invalid frame chunk or frame count.");
            }
            stream.Position = end;
        }
        return frameCount;
    }

    // Pack intake is stricter than Vault playback and verifies every frame, not just its poster.
    public static void ValidatePackWebp(string path)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length is < 12 or > 40L * 1024 * 1024)
            throw new InvalidDataException("Decorative WebP exceeds the pack input limit.");
        var frameCount = ValidateWebpContainer(stream);
        using var codec = SKCodec.Create(path) ?? throw new InvalidDataException("WebP animation cannot be opened.");
        var frames = ReadWebpFrames(codec);
        if (frames.Length != frameCount)
            throw new InvalidDataException("WebP animation frame metadata does not cover every declared frame.");
        var info = codec.Info;
        if ((long)info.Width * info.Height * 4 * frames.Length > 256L * 1024 * 1024)
            throw new InvalidDataException("WebP animation exceeds the pack cumulative pixel budget.");
        using var bitmap = new SKBitmap(new SKImageInfo(info.Width, info.Height, SKColorType.Bgra8888, SKAlphaType.Premul));
        if (bitmap.GetPixels() == IntPtr.Zero)
            throw new InvalidDataException("WebP animation scratch allocation failed.");
        for (var index = 0; index < frames.Length; index++)
            DecodeWebpFrame(codec, bitmap, frames[index], index);
    }

    public static bool Supports(string? format) =>
        string.Equals(format, "JPEG XL", StringComparison.OrdinalIgnoreCase)
        || string.Equals(format, "JXL", StringComparison.OrdinalIgnoreCase)
        || string.Equals(format, "WEBP", StringComparison.OrdinalIgnoreCase);

    public static async Task<AnimatedImagePlayback> OpenAsync(string path, string format, int maximumEdge,
        CancellationToken cancellationToken = default)
    {
        if (!Supports(format)) throw new InvalidDataException("Unsupported animation format.");
        maximumEdge = Math.Clamp(maximumEdge, 1, 4096);
        lock (AdmissionSync)
        {
            _explicitRequests++;
            foreach (var decoration in Decorations) decoration.Playback.Cancel();
        }
        var acquired = false;
        try
        {
            await ExplicitAdmission.WaitAsync(cancellationToken).ConfigureAwait(false);
            acquired = true;
            Task drained;
            lock (AdmissionSync) drained = _decorationsDrained.Task;
            await drained.WaitAsync(cancellationToken).ConfigureAwait(false);
            return await Task.Run(() =>
            {
                using var work = ResourceGovernor.Shared.EnterForegroundDiskWork();
                cancellationToken.ThrowIfCancellationRequested();
                return string.Equals(format, "WEBP", StringComparison.OrdinalIgnoreCase)
                    ? new AnimatedImagePlayback(path, maximumEdge)
                    : new AnimatedImagePlayback(JpegXlDecoder.Decode(path, maximumEdge, maximumEdge, true, cancellationToken));
            }, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            ReleaseExplicit(acquired);
            throw;
        }
    }

    public static async Task<AnimatedImagePlayback?> TryOpenDecorativeAsync(string path, int maximumEdge,
        CancellationTokenSource playback)
    {
        maximumEdge = Math.Clamp(maximumEdge, 1, 384);
        DecorationReservation reservation;
        lock (AdmissionSync)
        {
            var governor = ResourceGovernor.Shared;
            if (playback.IsCancellationRequested || _explicitRequests != 0 || Decorations.Count >= governor.DecorativeImageLimit)
                return null;
            // Reserve the compressed input, maximum scratch bitmap and three bounded display buffers.
            // This is an admission estimate, not a native allocator limit.
            var length = new FileInfo(path).Length;
            if (length is < 12 or > 40L * 1024 * 1024)
                throw new InvalidDataException("Decorative WebP exceeds the pack input limit.");
            var bytes = length + MaximumWebpScratchBytes + 12L * maximumEdge * maximumEdge;
            if (Decorations.Sum(item => item.Bytes) + bytes > DecorationBudgetBytes) return null;
            if (Decorations.Count == 0)
            {
                _decorationsDrained = new(TaskCreationOptions.RunContinuationsAsynchronously);
                _observedGovernor = governor;
                governor.Changed += OnGovernorChanged;
            }
            reservation = new(playback, bytes);
            Decorations.Add(reservation);
        }
        try
        {
            await DecorativeDecode.WaitAsync(playback.Token).ConfigureAwait(false);
            try
            {
                var session = await Task.Run(() =>
                {
                    playback.Token.ThrowIfCancellationRequested();
                    return new AnimatedImagePlayback(path, maximumEdge);
                }, playback.Token).ConfigureAwait(false);
                session._decoration = reservation;
                return session;
            }
            finally { DecorativeDecode.Release(); }
        }
        catch
        {
            ReleaseDecoration(reservation);
            throw;
        }
    }

    private static TaskCompletionSource CompletedSignal()
    {
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        signal.SetResult();
        return signal;
    }

    private static void OnGovernorChanged(object? sender, EventArgs args)
    {
        lock (AdmissionSync)
        {
            var limit = ResourceGovernor.Shared.DecorativeImageLimit;
            // Retire newest reservations first; cancelled sessions keep their budget until disposed.
            for (var index = Decorations.Count - 1; index >= limit; index--)
                Decorations[index].Playback.Cancel();
        }
    }

    private static void ReleaseExplicit(bool acquired)
    {
        lock (AdmissionSync) _explicitRequests--;
        if (acquired) ExplicitAdmission.Release();
        AdmissionAvailable?.Invoke(null, EventArgs.Empty);
    }

    private static void ReleaseDecoration(DecorationReservation reservation)
    {
        lock (AdmissionSync)
        {
            Decorations.Remove(reservation);
            if (Decorations.Count == 0)
            {
                if (_observedGovernor is { } governor) governor.Changed -= OnGovernorChanged;
                _observedGovernor = null;
                _decorationsDrained.TrySetResult();
            }
        }
        AdmissionAvailable?.Invoke(null, EventArgs.Empty);
    }

    // Calls are sequential; disposal must follow completion of the outstanding read.
    // The caller owns each presented image. One prepared frame is retained while waiting.
    public async Task<bool> PlayAsync(Action<SKImage> present, CancellationToken token, Func<bool>? eligible = null)
    {
        ArgumentNullException.ThrowIfNull(present);
        AnimationDisplayFrame? pending = null;
        try
        {
            pending = await ReadNextAsync(token);
            var clock = Stopwatch.StartNew();
            var deadline = TimeSpan.Zero;
            while (pending is not null)
            {
                token.ThrowIfCancellationRequested();
                if (eligible?.Invoke() == false) return false;
                var duration = pending.Duration;
                // Preserve dependent WebP frame order while reducing decode and presentation frequency.
                if (_decoration is not null && ResourceGovernor.Shared.IsPresentationConstrained)
                    duration = TimeSpan.FromMilliseconds(Math.Max(66, duration.TotalMilliseconds));
                // Correct ordinary timer overshoot without a catch-up burst after a long stall.
                var now = clock.Elapsed;
                deadline += duration;
                if (deadline <= now)
                    deadline = now + duration;
                present(pending.Image);
                pending = null;
                pending = await ReadNextAsync(token);
                var remaining = deadline - clock.Elapsed;
                while (remaining > TimeSpan.Zero)
                {
                    await Task.Delay(Math.Max(1, (int)Math.Ceiling(remaining.TotalMilliseconds)), token);
                    remaining = deadline - clock.Elapsed;
                }
            }
            token.ThrowIfCancellationRequested();
            return true;
        }
        finally { pending?.Image.Dispose(); }
    }

    public async Task<AnimationDisplayFrame?> ReadNextAsync(CancellationToken cancellationToken = default)
    {
        if (_decoration is not { } reservation)
            return await Task.Run(() => ReadNext(cancellationToken), cancellationToken).ConfigureAwait(false);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, reservation.Playback.Token);
        await DecorativeDecode.WaitAsync(linked.Token).ConfigureAwait(false);
        try { return await Task.Run(() => ReadNext(linked.Token), linked.Token).ConfigureAwait(false); }
        finally { DecorativeDecode.Release(); }
    }

    private AnimationDisplayFrame? ReadNext(CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        token.ThrowIfCancellationRequested();
        if (_loopCount != 0 && _loops >= _loopCount) return null;

        SKImage image;
        TimeSpan duration;
        if (_jxl is { } jxl)
        {
            var frame = jxl.Frames[_index];
            using var bitmap = TargetSizeDecoder.CreateRgbaBitmap(_width, _height, frame.Rgba);
            bitmap.SetImmutable();
            image = SKImage.FromBitmap(bitmap);
            duration = frame.Duration;
        }
        else
        {
            using var work = _decoration is null ? ResourceGovernor.Shared.EnterForegroundDiskWork() : null;
            var codec = _codec!;
            var bitmap = _bitmap!;
            var frame = _frames![_index];
            DecodeWebpFrame(codec, bitmap, frame, _index);
            if (bitmap.Width == _width && bitmap.Height == _height
                && codec.EncodedOrigin is SKEncodedOrigin.TopLeft or SKEncodedOrigin.Default)
            {
                // Mutable bitmap is retained as the codec's previous frame; the display image is a copy.
                image = SKImage.FromBitmap(bitmap);
            }
            else
            {
                var resized = bitmap.Resize(new SKImageInfo(_width, _height, SKColorType.Bgra8888, SKAlphaType.Premul),
                    new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear))
                    ?? throw new InvalidDataException("WebP animation resize failed.");
                using var oriented = TargetSizeDecoder.ApplyOrigin(resized, codec.EncodedOrigin);
                oriented.SetImmutable();
                image = SKImage.FromBitmap(oriented);
            }
            duration = TimeSpan.FromMilliseconds(frame.Duration);
        }
        if (token.IsCancellationRequested)
        {
            image.Dispose();
            token.ThrowIfCancellationRequested();
        }
        if (++_index == _frameCount)
        {
            _index = 0;
            _loops++;
        }
        return new AnimationDisplayFrame(image, TimeSpan.FromMilliseconds(Math.Clamp(duration.TotalMilliseconds, 20, 60000)));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _bitmap?.Dispose();
        _codec?.Dispose();
        if (_decoration is { } decoration) ReleaseDecoration(decoration);
        else ReleaseExplicit(true);
    }
}

public sealed record AnimationDisplayFrame(SKImage Image, TimeSpan Duration);
