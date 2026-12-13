using System.Text.Json;
using System.Security.Cryptography;
using Neuterradise.App.Media;
using Neuterradise.App.SystemServices.Database;
using Neuterradise.App.SystemServices.Resources;
using Neuterradise.App.SystemServices.Storage;

namespace Neuterradise.App.Maintenance;

public sealed record VisualOrderItem(Guid MediaId, string SourceSha256, int Rank = 0);
public sealed record VisualOrderGroup(Guid OwnerId, MediaType Type, VisualOrderItem[] Items, string? InputSignature = null);
public sealed record VisualOrderReceipt(Guid OwnerId, MediaType Type, string Signature);
public sealed record VisualOrderState(VisualOrderGroup[] Groups, int Prepared, int Skipped, int Applied,
    VisualOrderReceipt[]? Completed = null)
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
                || (group.InputSignature is not null && !ValidSignature(group.InputSignature))
                || group.Items is null || group.Items.Length is < 1 or > MaximumGroupSize
                || group.Items.Any(item => item is null || item.MediaId == Guid.Empty || item.SourceSha256 is null
                    || item.SourceSha256.Length != 64 || item.Rank < 0 || item.Rank > 999999)
                || group.Items.Select(item => item.MediaId).Distinct().Count() != group.Items.Length
                || group.Items.Select((item,index) => item.Rank == 0 ? index+1 : item.Rank).Distinct().Count() != group.Items.Length))
                return null;
            if (state.Groups.Select(g => (g.OwnerId, g.Type)).Distinct().Count() != state.Groups.Length)
                return null;
            // Old states lack receipts. Invalid optional evidence must not discard a valid pending plan.
            if (state.Completed is { } receipts && (receipts.Any(r => r is null || r.OwnerId == Guid.Empty
                || r.Type is not (MediaType.Image or MediaType.Video) || !ValidSignature(r.Signature))
                || receipts.Select(r => (r.OwnerId, r.Type)).Distinct().Count() != receipts.Length))
                state = state with { Completed = null };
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
        using var presentationWork = ResourceGovernor.Shared.EnterPresentationWork();
        var previous = await ReadStateAsync(ct).ConfigureAwait(false);
        var retained = previous?.Completed ?? [];
        if (previous is { Pending: true })
            await SaveAsync(new VisualOrderState([], 0, 0, 0, retained), CancellationToken.None).ConfigureAwait(false);
        var media = await ReadActiveAsync(ct).ConfigureAwait(false);
        var receipts = retained.ToDictionary(r => (r.OwnerId, r.Type));
        var completed = new List<VisualOrderReceipt>();
        var dirty = new List<HealthMediaItem[]>();
        var groups = new List<VisualOrderGroup>();
        var processed = 0;
        var skipped = 0;
        foreach (var group in media.GroupBy(m => (m.OwnerProfileId, m.MediaType))
            .OrderBy(g => g.Key.OwnerProfileId).ThenBy(g => g.Key.MediaType))
        {
            ct.ThrowIfCancellationRequested();
            var items = group.ToArray();
            if (group.Key.OwnerProfileId is not Guid owner || items.Length > MaximumGroupSize)
            {
                skipped += items.Length;
                continue;
            }
            if (receipts.TryGetValue((owner, group.Key.MediaType), out var receipt)
                && GroupSignature(items, includePlacement: true) == receipt.Signature
                && items.All(item => { ct.ThrowIfCancellationRequested(); return Available(item); }))
                completed.Add(receipt);
            else
                dirty.Add(items);
        }
        var total = dirty.Sum(items => items.Length);
        progress?.Report((0, total));
        foreach (var items in dirty)
        {
            ct.ThrowIfCancellationRequested();
            var owner = items[0].OwnerProfileId!.Value;
            var type = items[0].MediaType;
            var values = new List<(Guid Id, VisualFingerprint Fingerprint)>(items.Length);
            foreach (var item in items)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (!Eligible(item) || !Available(item)) continue;
                    var fingerprint = VisualFingerprintService.DecodeCachedPayload(item.VisualInputs?.CachedPayload,
                        item.MediaType, item.VisualInputs?.DurationMilliseconds);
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
                    progress?.Report((processed, total));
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
            // Bind receipts to the exact fingerprints used, including newly prepared ones.
            // Partial groups remain dirty so unavailable originals and derivatives can be retried.
            HealthMediaItem[]? expected = null;
            if (values.Count == items.Length)
            {
                var byFingerprint = values.ToDictionary(v => v.Id, v => v.Fingerprint);
                expected = items.Select(item => item with
                {
                    VisualInputs = item.VisualInputs! with
                    {
                        CachedPayload = VisualFingerprintService.EncodeCachedPayload(byFingerprint[item.MediaId],
                            item.VisualInputs!.DurationMilliseconds)
                    }
                }).ToArray();
            }
            if (planned.All(item => IsAtRank(byId[item.MediaId], item.Rank)))
            {
                if (expected is not null)
                    completed.Add(new VisualOrderReceipt(owner, type, GroupSignature(expected, includePlacement: true)));
                continue;
            }
            groups.Add(new VisualOrderGroup(owner, type, planned,
                expected is null ? null : GroupSignature(expected, includePlacement: false)));
        }
        ct.ThrowIfCancellationRequested();
        var state = new VisualOrderState(groups.ToArray(), groups.Sum(g => g.Items.Length), skipped, 0, completed.ToArray());
        try
        {
            await SaveAsync(state, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return state;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // SQLite may have committed just before cancellation was observed.
            await SaveAsync(new VisualOrderState([], 0, 0, 0, retained), CancellationToken.None).ConfigureAwait(false);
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
        var completed = (state.Completed ?? []).ToDictionary(r => (r.OwnerId, r.Type));
        var fullyApplied = new List<VisualOrderGroup>();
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
            // Exclude placement names from the input signature so interrupted renames can resume.
            if (group.InputSignature is not null && GroupSignature(members, includePlacement: false) != group.InputSignature)
            {
                skipped += group.Items.Length;
                processed += group.Items.Length;
                progress?.Report((processed, total));
                continue;
            }
            var before = applied;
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
            if (group.InputSignature is not null && applied - before == group.Items.Length)
                fullyApplied.Add(group);
        }
        if (fullyApplied.Count > 0)
        {
            // Startup owns the exclusive Vault lock. Record committed names, not speculative targets.
            var settled = (await ReadActiveAsync(ct).ConfigureAwait(false))
                .GroupBy(m => (m.OwnerProfileId, m.MediaType)).ToDictionary(g => g.Key, g => g.ToArray());
            foreach (var group in fullyApplied)
            {
                if (!settled.TryGetValue((group.OwnerId, group.Type), out var members)
                    || GroupSignature(members, includePlacement: false) != group.InputSignature) continue;
                var byId = members.ToDictionary(m => m.MediaId);
                if (group.Items.All(item => byId.TryGetValue(item.MediaId, out var media) && IsAtRank(media, item.Rank)))
                    completed[(group.OwnerId, group.Type)] = new VisualOrderReceipt(group.OwnerId, group.Type,
                        GroupSignature(members, includePlacement: true));
            }
        }
        await SaveAsync(new VisualOrderState([], state.Prepared, skipped, applied, completed.Values.ToArray()), ct).ConfigureAwait(false);
    }

    public async Task CancelPendingAsync(CancellationToken ct = default)
    {
        using var admission = catalog.MutationAdmission.Enter(nameof(CancelPendingAsync));
        var state = await ReadStateAsync(ct).ConfigureAwait(false);
        if (state is { Pending: true })
            await SaveAsync(new VisualOrderState([], 0, 0, 0, state.Completed), ct).ConfigureAwait(false);
    }

    private async Task<HealthMediaItem[]> ReadActiveAsync(CancellationToken ct) =>
        (await catalog.HealthReads.GetHealthMediaItemsAsync(cancellationToken: ct, visualOrderOnly: true)
            .ConfigureAwait(false)).ToArray();

    private static bool ValidSignature(string? value) =>
        value is { Length: 64 } && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static string GroupSignature(HealthMediaItem[] members, bool includePlacement) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Version = VisualFingerprint.AlgorithmVersion,
            Members = members.OrderBy(m => m.MediaId).Select(m => new
            {
                m.MediaId, m.MediaType, m.OwnerProfileId, m.OwnerDisplayName, m.OwnerManagedRelativePath,
                m.CurrentManagedRelativePath, Name = includePlacement ? m.CurrentManagedFileName : null,
                m.Extension, m.Sha256, m.ByteLength, m.OriginalHealthStatus, m.HasStablePublishedOwner,
                m.VisualInputs
            })
        })));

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
