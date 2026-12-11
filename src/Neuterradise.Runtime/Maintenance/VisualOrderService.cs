using System.Text.Json;
using Neuterradise.App.Media;
using Neuterradise.App.SystemServices.Database;
using Neuterradise.App.SystemServices.Resources;
using Neuterradise.App.SystemServices.Storage;

namespace Neuterradise.App.Maintenance;

public sealed record VisualOrderItem(Guid MediaId, string SourceSha256, int Rank = 0);
public sealed record VisualOrderGroup(Guid OwnerId, MediaType Type, VisualOrderItem[] Items);
public sealed record VisualOrderState(VisualOrderGroup[] Groups, int Prepared, int Skipped, int Applied)
{
    public bool Pending => Groups.Length > 0;
}

public sealed class VisualOrderService(CatalogDb catalog, VisualFingerprintService? fingerprints = null)
{
    public const string StateKey = "storage.visual_order.v1";
    public const int MaximumGroupSize = 4096;
    private readonly VisualFingerprintService _fingerprints = fingerprints ?? new(catalog);
    private readonly ManagedPathPlanner _planner = new(catalog.Paths.Root);

    public async Task<VisualOrderState?> ReadStateAsync(CancellationToken ct = default)
    {
        var setting = await catalog.SettingsReads.GetSettingAsync(StateKey, ct).ConfigureAwait(false);
        if (setting is null) return null;
        try
        {
            var state = JsonSerializer.Deserialize<VisualOrderState>(setting.ValueJson);
            if (state is null || state.Groups is null || state.Prepared < 0 || state.Skipped < 0 || state.Applied < 0)
                return null;
            if (state.Groups.Any(group => group is null || group.OwnerId == Guid.Empty
                || group.Type is not (MediaType.Image or MediaType.Video)
                || group.Items is null || group.Items.Length is < 1 or > MaximumGroupSize
                || group.Items.Any(item => item is null || item.MediaId == Guid.Empty || item.SourceSha256 is null
                    || item.SourceSha256.Length != 64 || item.Rank < 0 || item.Rank > 999999)
                || group.Items.Select(item => item.MediaId).Distinct().Count() != group.Items.Length
                || group.Items.Select((item,index) => item.Rank == 0 ? index+1 : item.Rank).Distinct().Count() != group.Items.Length))
                return null;
            if (state.Groups.Select(g => (g.OwnerId, g.Type)).Distinct().Count() != state.Groups.Length)
                return null;
            return state;
        }
        catch (JsonException) { return null; }
    }

    private Task SaveAsync(VisualOrderState state, CancellationToken ct) =>
        catalog.SettingsWrites.SetSettingAsync(StateKey, JsonSerializer.Serialize(state), ct);

    public async Task<VisualOrderState> PrepareAsync(IProgress<(int Processed, int Total)>? progress = null,
        CancellationToken ct = default)
    {
        using var admission = catalog.MutationAdmission.Enter(nameof(PrepareAsync));
        if ((await ReadStateAsync(ct).ConfigureAwait(false)) is { Pending: true })
            await SaveAsync(new VisualOrderState([], 0, 0, 0), CancellationToken.None).ConfigureAwait(false);
        var media = await ReadActiveAsync(ct).ConfigureAwait(false);
        var groups = new List<VisualOrderGroup>();
        var processed = 0;
        var skipped = 0;
        progress?.Report((0, media.Length));
        foreach (var group in media.GroupBy(m => (m.OwnerProfileId, m.MediaType))
            .OrderBy(g => g.Key.OwnerProfileId).ThenBy(g => g.Key.MediaType))
        {
            ct.ThrowIfCancellationRequested();
            var items = group.ToArray();
            if (group.Key.OwnerProfileId is not Guid owner || items.Length > MaximumGroupSize)
            {
                skipped += items.Length;
                processed += items.Length;
                progress?.Report((processed, media.Length));
                continue;
            }

            var values = new List<(Guid Id, VisualFingerprint Fingerprint)>(items.Length);
            foreach (var item in items)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (!Eligible(item) || !Available(item)) continue;
                    var fingerprint = await _fingerprints.ReadCachedAsync(item.MediaId, ct).ConfigureAwait(false);
                    if (fingerprint is null)
                    {
                        using var permit = await ResourceGovernor.Shared.AcquireAsync(ResourceClass.MediaDerivation, ct).ConfigureAwait(false);
                        await ResourceGovernor.Shared.YieldBackgroundDiskAsync(ct).ConfigureAwait(false);
                        fingerprint = await _fingerprints.EnsureAsync(item.MediaId, ct).ConfigureAwait(false);
                    }
                    if (fingerprint is not null) values.Add((item.MediaId, fingerprint));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException
                    or ArgumentException or NotSupportedException)
                {
                    System.Diagnostics.Trace.TraceWarning("Visual fingerprint unavailable for {0}: {1}", item.MediaId, e.GetType().Name);
                }
                finally
                {
                    processed++;
                    progress?.Report((processed, media.Length));
                }
            }
            skipped += items.Length - values.Count;
            if (values.Count == 0) continue;
            using var cpu = await ResourceGovernor.Shared.AcquireAsync(ResourceClass.CpuHeavy, ct).ConfigureAwait(false);
            var order = VisualFingerprint.Order(values, ct);
            var byId = items.ToDictionary(m => m.MediaId);
            var selected = order.ToHashSet();
            var reserved = ReservedRanks(items.Where(m => !selected.Contains(m.MediaId)));
            var rank = 0;
            var planned = order.Select(id =>
            {
                do { rank++; } while (reserved.Contains(rank));
                return new VisualOrderItem(id,byId[id].Sha256!,rank);
            }).ToArray();
            if (planned.All(item => IsAtRank(byId[item.MediaId], item.Rank))) continue;
            groups.Add(new VisualOrderGroup(owner, group.Key.MediaType, planned));
        }
        ct.ThrowIfCancellationRequested();
        var state = new VisualOrderState(groups.ToArray(), groups.Sum(g => g.Items.Length), skipped, 0);
        try
        {
            await SaveAsync(state, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return state;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // SQLite may have committed just before cancellation was observed.
            await SaveAsync(new VisualOrderState([], 0, 0, 0), CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    // Called under the exclusive startup Vault lock after recovery, never while live media jobs or UI readers are active.
    public async Task ApplyPendingAsync(IProgress<(int Processed, int Total)>? progress, CancellationToken ct)
    {
        var state = await ReadStateAsync(ct).ConfigureAwait(false);
        if (state is not { Pending: true }) return;
        var current = (await ReadActiveAsync(ct).ConfigureAwait(false))
            .GroupBy(m => (m.OwnerProfileId, m.MediaType)).ToDictionary(g => g.Key, g => g.ToArray());
        var naming = new ManagedMediaNamingMigration(catalog);
        var applied = 0;
        var skipped = state.Skipped;
        var processed = 0;
        var total = state.Groups.Sum(g => g.Items.Length);
        progress?.Report((0, total));
        foreach (var group in state.Groups)
        {
            ct.ThrowIfCancellationRequested();
            if (!current.TryGetValue((group.OwnerId, group.Type), out var members))
            {
                skipped += group.Items.Length;
                processed += group.Items.Length;
                progress?.Report((processed, total));
                continue;
            }
            var byId = members.ToDictionary(m => m.MediaId);
            var selected = group.Items.Select(item => item.MediaId).ToHashSet();
            var reserved = ReservedRanks(members.Where(m => !selected.Contains(m.MediaId)));
            for (var i = 0; i < group.Items.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                var item = group.Items[i];
                var rank = item.Rank == 0 ? i+1 : item.Rank;
                if (!reserved.Contains(rank) && byId.TryGetValue(item.MediaId,out var media)
                    && media.Sha256 == item.SourceSha256 && Eligible(media) && Available(media)
                    && await naming.OrderPlacementAsync(media.MediaId, media.MediaType, media.OwnerDisplayName!, rank, ct)
                    .ConfigureAwait(false)) applied++;
                else skipped++;
                progress?.Report((++processed, total));
            }
        }
        await SaveAsync(new VisualOrderState([], state.Prepared, skipped, applied), ct).ConfigureAwait(false);
    }

    public async Task CancelPendingAsync(CancellationToken ct = default)
    {
        using var admission = catalog.MutationAdmission.Enter(nameof(CancelPendingAsync));
        var state = await ReadStateAsync(ct).ConfigureAwait(false);
        if (state is { Pending: true })
            await SaveAsync(new VisualOrderState([], 0, 0, 0), ct).ConfigureAwait(false);
    }

    private async Task<HealthMediaItem[]> ReadActiveAsync(CancellationToken ct) =>
        (await catalog.HealthReads.GetHealthMediaItemsAsync(cancellationToken: ct).ConfigureAwait(false))
        .Where(m => m.State == MediaState.Active && !m.IsTrashed && m.MediaType is MediaType.Image or MediaType.Video)
        .ToArray();

    private bool IsAtRank(HealthMediaItem media, int rank) =>
        _planner.EnumerateMediaNames(media.CurrentManagedRelativePath!, media.OwnerDisplayName!, media.MediaId,
            media.MediaType, "." + media.Extension, visualRank: rank)
        .Any(name => string.Equals(name, media.CurrentManagedFileName, StringComparison.Ordinal));

    private static HashSet<int> ReservedRanks(IEnumerable<HealthMediaItem> media) => media
        .Select(m => ManagedPathPlanner.ReadVisualRank(m.CurrentManagedFileName,m.MediaType)).OfType<int>().ToHashSet();

    private bool Available(HealthMediaItem media)
    {
        try
        {
            var path = catalog.Paths.ResolveVaultRelativePath($"{media.CurrentManagedRelativePath}/{media.CurrentManagedFileName}");
            return File.Exists(path) && new FileInfo(path).Length == media.ByteLength;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    private bool Eligible(HealthMediaItem media)
    {
        if (media is not { HasStablePublishedOwner: true, OriginalHealthStatus: null,
            Sha256: not null, OwnerProfileId: not null, OwnerManagedRelativePath: not null,
            OwnerDisplayName: not null, CurrentManagedRelativePath: not null,
            CurrentManagedFileName: not null } || string.IsNullOrWhiteSpace(media.Extension)) return false;
        var directory = media.OwnerManagedRelativePath + "/Media/" + (media.MediaType == MediaType.Image ? "Images" : "Videos");
        if (!string.Equals(directory, media.CurrentManagedRelativePath, StringComparison.OrdinalIgnoreCase)) return false;
        var plain = _planner.EnumerateMediaNames(directory, media.OwnerDisplayName, media.MediaId, media.MediaType, "." + media.Extension);
        var ranked = _planner.EnumerateMediaNames(directory, media.OwnerDisplayName, media.MediaId, media.MediaType, "." + media.Extension,
            visualRank: ManagedPathPlanner.ReadVisualRank(media.CurrentManagedFileName, media.MediaType));
        return plain.Concat(ranked).Any(name => string.Equals(name, media.CurrentManagedFileName, StringComparison.Ordinal));
    }
}
