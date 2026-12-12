using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Neuterradise.App.SystemServices.Cache;
using Neuterradise.App.SystemServices.Database;
using Neuterradise.App.SystemServices.Database.Reads;
using Neuterradise.App.SystemServices.Database.Writes;
using Neuterradise.App.SystemServices.Jobs;
using Neuterradise.App.SystemServices.MediaTools;
using Neuterradise.App.SystemServices.Storage;

namespace Neuterradise.App.Media;

public sealed class VisualFingerprintService(CatalogDb catalog, ExternalToolResolver? tools = null)
{
    public const string JobKind = "VisualFingerprint";
    public const long SeekThresholdMilliseconds = 30_000;
    private const int FrameBytes = VisualFingerprint.FrameWidth * VisualFingerprint.FrameHeight;
    private readonly ExternalToolResolver _tools = tools ?? ExternalToolResolver.ForProduction();
    private readonly BoundedProcessLauncher _launcher = new();

    private async Task<(MediaSource Source, MediaAssetRecord? Thumbnail)?> ReadSourceAsync(Guid id, CancellationToken ct)
    {
        var source = await catalog.MediaReads.GetMediaSourceAsync(id, ct).ConfigureAwait(false);
        if (source is not { IsActive: true, Sha256: not null } || source.MediaType is not (MediaType.Image or MediaType.Video))
            return null;
        var thumb = source.MediaType == MediaType.Image
            ? await catalog.MediaAssetReads.GetOwnedMediaAssetAsync(id, MediaAssetRole.Thumbnail, ct).ConfigureAwait(false)
            : null;
        if (source.MediaType == MediaType.Image && thumb?.State != MediaAssetState.Ready) return null;
        if (source.MediaType == MediaType.Video && source.DurationMilliseconds is not > 0) return null;
        return (source, thumb);
    }

    public async Task<VisualFingerprint?> ReadCachedAsync(Guid id, CancellationToken ct = default)
    {
        var input = await ReadSourceAsync(id, ct).ConfigureAwait(false);
        return input is { } value ? await ReadCachedAsync(value.Source, value.Thumbnail, ct).ConfigureAwait(false) : null;
    }

    private async Task<VisualFingerprint?> ReadCachedAsync(MediaSource source, MediaAssetRecord? thumb, CancellationToken ct)
    {
        await using var connection = await catalog.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT fingerprint FROM media_visual_fingerprints
            WHERE media_id=$id AND source_sha256=$source AND thumbnail_sha256 IS $thumb AND algorithm_version=$version;
            """;
        command.Parameters.AddWithValue("$id", DbGuid.Format(source.MediaId));
        command.Parameters.AddWithValue("$source", source.Sha256!);
        command.Parameters.AddWithValue("$thumb", (object?)thumb?.Sha256 ?? DBNull.Value);
        command.Parameters.AddWithValue("$version", VisualFingerprint.AlgorithmVersion);
        if (await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is not byte[] bytes) return null;
        return DecodeCachedPayload(bytes, source.MediaType, source.DurationMilliseconds);
    }

    internal static VisualFingerprint? DecodeCachedPayload(byte[]? bytes, MediaType type, long? duration)
    {
        if (bytes is null) return null;
        if (type == MediaType.Video)
        {
            if (bytes.Length != 72 || BinaryPrimitives.ReadInt64LittleEndian(bytes) != duration) return null;
            bytes = bytes[8..];
        }
        return VisualFingerprint.Deserialize(bytes, type);
    }

    internal static byte[] EncodeCachedPayload(VisualFingerprint fingerprint, long? duration)
    {
        var bytes = fingerprint.Serialize();
        if (duration is not long ms) return bytes;
        var payload = new byte[bytes.Length + 8];
        BinaryPrimitives.WriteInt64LittleEndian(payload, ms);
        bytes.CopyTo(payload, 8);
        return payload;
    }

    public async Task<VisualFingerprint?> EnsureAsync(Guid id, CancellationToken ct = default)
    {
        var input = await ReadSourceAsync(id, ct).ConfigureAwait(false);
        if (input is not { } value) return null;
        var (source, thumb) = value;
        var existing = await ReadCachedAsync(source, thumb, ct).ConfigureAwait(false);
        if (existing is not null) return existing;
        VisualFingerprint? result;
        if (thumb is not null)
        {
            var path = catalog.Paths.ResolveVaultRelativePath(VaultPathArea.MediaAssets, thumb.RelativePath);
            if (!(await new ManagedFileVerifier().VerifyAsync(path, thumb.ByteLength, thumb.Sha256, ct).ConfigureAwait(false)).IsMatch) return null;
            using var bitmap = TargetSizeDecoder.Decode(path, 320, 320, _tools, backgroundIo: true);
            result = bitmap is null ? null : VisualFingerprint.FromImage(bitmap);
        }
        else
        {
            if (source.DurationMilliseconds is not > 0 || source.ResolveManagedPath(catalog.Paths) is not { } path) return null;
            if (source.ByteLength is not long length || !(await new ManagedFileVerifier().VerifyAsync(path, length, source.Sha256!, ct).ConfigureAwait(false)).IsMatch) return null;
            result = await SampleVideoAsync(path, ct).ConfigureAwait(false);
        }
        if (result is null) return null;

        await using var lease = await catalog.WriteCoordinator.EnterAsync(ct).ConfigureAwait(false);
        await using var connection = await catalog.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO media_visual_fingerprints(media_id,source_sha256,thumbnail_sha256,algorithm_version,fingerprint,updated_at_ms)
            SELECT media_id,$source,$thumb,$version,$fingerprint,$now FROM media m
            WHERE m.media_id=$id AND m.state='ACTIVE' AND m.trashed_at_ms IS NULL AND m.sha256=$source
              AND NOT EXISTS(SELECT 1 FROM canonical_original_health h WHERE h.media_id=m.media_id)
              AND ($duration IS NULL OR EXISTS(SELECT 1 FROM media_metadata md WHERE md.media_id=m.media_id AND md.duration_ms=$duration))
              AND ($thumb IS NULL OR EXISTS(SELECT 1 FROM media_assets a WHERE a.media_id=m.media_id
                  AND a.role='THUMBNAIL' AND a.state='READY' AND a.sha256=$thumb))
            ON CONFLICT(media_id) DO UPDATE SET source_sha256=excluded.source_sha256,
              thumbnail_sha256=excluded.thumbnail_sha256,algorithm_version=excluded.algorithm_version,
              fingerprint=excluded.fingerprint,updated_at_ms=excluded.updated_at_ms;
            """;
        command.Parameters.AddWithValue("$id", DbGuid.Format(id));
        command.Parameters.AddWithValue("$source", source.Sha256!);
        command.Parameters.AddWithValue("$thumb", (object?)thumb?.Sha256 ?? DBNull.Value);
        command.Parameters.AddWithValue("$version", VisualFingerprint.AlgorithmVersion);
        var duration = source.MediaType == MediaType.Video ? source.DurationMilliseconds : null;
        var bytes = EncodeCachedPayload(result, duration);
        command.Parameters.AddWithValue("$duration",(object?)duration ?? DBNull.Value);
        command.Parameters.AddWithValue("$fingerprint", bytes);
        command.Parameters.AddWithValue("$now", DbTime.Format(DateTimeOffset.UtcNow));
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1 ? result : null;
    }

    public async Task QueueAsync(Guid id, CancellationToken ct = default)
    {
        var input = await ReadSourceAsync(id, ct).ConfigureAwait(false);
        if (input is not { } value || await ReadCachedAsync(value.Source, value.Thumbnail, ct).ConfigureAwait(false) is not null) return;
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes($"{JobKind}:{VisualFingerprint.AlgorithmVersion}:{id:D}:{value.Source.Sha256}:{value.Thumbnail?.Sha256}:{value.Source.DurationMilliseconds}"));
        var job = new Guid(digest.AsSpan(0, 16));
        await new JobWrites(catalog).CreateJobAsync(new JobDefinition(job, JobKind, JobLane.Media,
            JobState.Pending, JobPriorityPolicy.PriorityMaintenance, "Media", id, MaxAttempts: 2), ct).ConfigureAwait(false);
    }

    private async Task<VisualFingerprint?> SampleVideoAsync(string path, CancellationToken ct)
    {
        var ffmpeg = _tools.TryResolveExecutablePath(ExternalToolResolver.FfmpegToolId);
        if (ffmpeg is null) return null;
        // All probes and decode attempts share a single wall-clock budget, including the packet scan.
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromMinutes(2));
        var token = budget.Token;
        try
        {
            var timeline = await ReadVideoTimelineAsync(path, token).ConfigureAwait(false);
            if (timeline is not { } actual) return null;
            var durationSeconds = actual.DurationSeconds;
            var interval = durationSeconds / VisualFingerprint.VideoSampleCount;
            var scale = $"scale={VisualFingerprint.FrameWidth}:{VisualFingerprint.FrameHeight}";
            var sampleBytes = FrameBytes * VisualFingerprint.VideoSampleCount;

            List<string> Args(string? seek, string filter, int frames)
            {
                var args = new List<string> { "-hide_banner", "-loglevel", "error", "-nostdin", "-threads", "2", "-xerror" };
                if (seek is not null) args.AddRange(["-ss", seek]);
                args.AddRange(["-i", path, "-map", "0:V:0", "-an", "-sn", "-dn", "-filter_threads", "2", "-vf", filter,
                    "-frames:v", frames.ToString(CultureInfo.InvariantCulture),
                    "-fps_mode", "passthrough", "-pix_fmt", "gray", "-c:v", "rawvideo", "-threads", "1", "-f", "rawvideo", "pipe:1"]);
                return args;
            }

            if (durationSeconds <= SeekThresholdMilliseconds / 1000d)
            {
                var expression = FormattableString.Invariant($"setpts=PTS-STARTPTS,select='gte(t,(selected_n+0.5)*{interval:0.########})',{scale}");
                var raw = await _launcher.RunBinaryAsync(new ProcessRunRequest(ffmpeg,
                    Args(null, expression, VisualFingerprint.VideoSampleCount), Timeout: TimeSpan.FromSeconds(45)),
                    sampleBytes, token).ConfigureAwait(false);
                if (raw?.Length != sampleBytes)
                {
                    // Sparse clips can repeat decoded frames within their timeline, never pad beyond EOF.
                    var fps = FormattableString.Invariant($"setpts=PTS-STARTPTS,fps={VisualFingerprint.VideoSampleCount}/{durationSeconds:0.########}:start_time=0:round=near,{scale}");
                    raw = await _launcher.RunBinaryAsync(new ProcessRunRequest(ffmpeg,
                        Args(null, fps, VisualFingerprint.VideoSampleCount), Timeout: TimeSpan.FromSeconds(45)),
                        sampleBytes, token).ConfigureAwait(false);
                }
                return raw?.Length == sampleBytes ? VisualFingerprint.FromVideoFrames(raw) : null;
            }

            using var samples = new MemoryStream(sampleBytes);
            for (var i = 0; i < VisualFingerprint.VideoSampleCount; i++)
            {
                token.ThrowIfCancellationRequested();
                var timestamp = FormattableString.Invariant($"{Math.Max(0, actual.OffsetSeconds + (i + .5) * interval):0.########}");
                var raw = await _launcher.RunBinaryAsync(new ProcessRunRequest(ffmpeg, Args(timestamp, scale, 1),
                    Timeout: TimeSpan.FromSeconds(15)), FrameBytes, token).ConfigureAwait(false);
                if (raw?.Length != FrameBytes) return null;
                samples.Write(raw);
            }
            return VisualFingerprint.FromVideoFrames(samples.ToArray());
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && budget.IsCancellationRequested)
        {
            return null;
        }
    }

    private static bool TryReadSeconds(string? value, out double seconds) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out seconds)
        && double.IsFinite(seconds) && Math.Abs(seconds) < TimeSpan.MaxValue.TotalSeconds;

    private async Task<(double DurationSeconds, double OffsetSeconds)?> ReadVideoTimelineAsync(string path, CancellationToken ct)
    {
        var ffprobe = _tools.TryResolveExecutablePath(ExternalToolResolver.FfprobeToolId);
        if (ffprobe is null) return null;
        var result = await _launcher.RunAsync(new ProcessRunRequest(ffprobe,
            ["-v", "error", "-select_streams", "V:0", "-show_entries",
                "stream=duration,start_time:format=start_time", "-of", "json", path],
            Timeout: TimeSpan.FromSeconds(15), MaxCapturedCharacters: 16384), ct).ConfigureAwait(false);
        if (result.TimedOut || result.ExitCode != 0) return null;

        static double? ReadSeconds(JsonElement element, string key) =>
            element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value)
            && TryReadSeconds(value.ToString(), out var seconds) ? seconds : null;

        double? formatStart;
        double? streamStart;
        try
        {
            using var document = JsonDocument.Parse(result.StandardOutput);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("streams", out var streams)
                || streams.ValueKind != JsonValueKind.Array || streams.GetArrayLength() != 1)
                return null;
            formatStart = root.TryGetProperty("format", out var format) ? ReadSeconds(format, "start_time") : null;
            streamStart = ReadSeconds(streams[0], "start_time");
            if (ReadSeconds(streams[0], "duration") is double duration && duration > 0 && streamStart.HasValue)
                return (duration, streamStart.Value - (formatStart ?? streamStart.Value));
        }
        catch (JsonException) { return null; }

        // Containers such as Matroska often omit stream duration. Derive the span from actual video
        // packet presentation timestamps, streaming bounded output without decoding or retaining packets.
        var first = double.PositiveInfinity;
        var end = double.NegativeInfinity;
        var packetResult = await _launcher.RunAsync(new ProcessRunRequest(ffprobe,
            ["-v", "error", "-select_streams", "V:0", "-show_entries",
                "packet=pts_time,duration_time", "-of", "compact=p=0:nk=0", path],
            Timeout: TimeSpan.FromSeconds(30), MaxCapturedCharacters: 4096,
            OutputLineReceived: line =>
            {
                double? pts = null;
                double packetDuration = 0;
                foreach (var field in line.Split('|'))
                {
                    if (field.StartsWith("pts_time=", StringComparison.Ordinal) && TryReadSeconds(field[9..], out var timestamp))
                        pts = timestamp;
                    else if (field.StartsWith("duration_time=", StringComparison.Ordinal)
                        && TryReadSeconds(field[14..], out var span) && span > 0)
                        packetDuration = span;
                }
                if (pts is double timestampValue)
                {
                    first = Math.Min(first, timestampValue);
                    end = Math.Max(end, timestampValue + packetDuration);
                }
                return Task.CompletedTask;
            }), ct).ConfigureAwait(false);
        if (packetResult.TimedOut || packetResult.ExitCode != 0 || !double.IsFinite(first) || !double.IsFinite(end) || end <= first)
            return null;
        return (end - first, first - (formatStart ?? streamStart ?? first));
    }
}

public sealed class VisualFingerprintJobHandler(CatalogDb catalog, ExternalToolResolver tools)
    : IJobHandler
{
    public async Task<JobExecutionResult> ExecuteAsync(JobExecutionContext context, CancellationToken ct)
    {
        if (context.Kind != VisualFingerprintService.JobKind || context.Lane != JobLane.Media
            || context.OwnerType != "Media" || context.OwnerId == Guid.Empty)
            return JobExecutionResult.Failed(JobFailureKind.Terminal, "VISUAL_FINGERPRINT_AUTHORITY");
        try
        {
            var fingerprint = await new VisualFingerprintService(catalog, tools).EnsureAsync(context.OwnerId, ct).ConfigureAwait(false);
            return fingerprint is not null ? JobExecutionResult.Succeeded
                : JobExecutionResult.Failed(JobFailureKind.Terminal, "VISUAL_FINGERPRINT_UNAVAILABLE");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return JobExecutionResult.Cancelled();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or NotSupportedException)
        {
            return JobExecutionResult.Failed(JobFailureKind.Retryable, "VISUAL_FINGERPRINT_READ_FAILED");
        }
    }
}
