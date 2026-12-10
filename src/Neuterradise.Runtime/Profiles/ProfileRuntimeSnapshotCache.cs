using Neuterradise.App.Design.ProfileLayouts;
using Neuterradise.App.Media;
using Neuterradise.App.SystemServices.Database;
using Neuterradise.App.SystemServices.Database.Reads;

namespace Neuterradise.App.Profiles;

/// <summary>
/// Disposable runtime snapshot used to make Profile activation presentation-only.
/// The catalog remains canonical truth; this cache never writes or persists state.
/// </summary>
public sealed record ProfileRuntimeSnapshot(
    Guid ProfileId,
    ProfileDetailReadModel Detail,
    ProfileFolderReadModel? Folder,
    string DefaultLayoutPresetId,
    bool FavoritesOnly,
    ProfileMediaPage InitialMediaPage);

public sealed class ProfileRuntimeSnapshotCache : IAsyncDisposable
{
    public const int MaximumEntries = 24;

    private readonly CatalogDb _catalog;
    private readonly ProfileReads _profileReads;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly object _sync = new();
    private readonly Dictionary<Guid, Task<ProfileRuntimeSnapshot?>> _entries = [];
    private readonly LinkedList<Guid> _lru = [];
    private readonly Dictionary<Guid, LinkedListNode<Guid>> _nodes = [];
    private bool _disposed;
    public ProfileRuntimeSnapshotCache(CatalogDb catalog)
    {
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _profileReads = catalog.ProfileReads;
        _catalog.WriteCoordinator.Invalidated += OnInvalidated;
    }

    public void Warm(Guid profileId)
    {
        if (profileId == Guid.Empty || _disposed)
        {
            return;
        }

        var task = GetOrCreate(profileId);
        _ = task.ContinueWith(
            static completed => _ = completed.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    public async Task<ProfileRuntimeSnapshot?> WarmAsync(
        Guid profileId,
        CancellationToken cancellationToken = default)
    {
        if (profileId == Guid.Empty || _disposed)
        {
            return null;
        }

        var task = GetOrCreate(profileId);
        return cancellationToken.CanBeCanceled
            ? await task.WaitAsync(cancellationToken).ConfigureAwait(false)
            : await task.ConfigureAwait(false);
    }

    public bool TryGetReady(Guid profileId, out ProfileRuntimeSnapshot? snapshot)
    {
        snapshot = null;
        if (profileId == Guid.Empty || _disposed)
        {
            return false;
        }
        lock (_sync)
        {
            if (!_entries.TryGetValue(profileId, out var task)
                || !task.IsCompletedSuccessfully
                || task.Result is not { } ready)
            {
                return false;
            }

            Touch(profileId);
            snapshot = ready;
            return true;
        }
    }

    public void Invalidate(Guid profileId)
    {
        if (profileId == Guid.Empty)
        {
            return;
        }

        lock (_sync)
        {
            _entries.Remove(profileId);
            if (_nodes.Remove(profileId, out var node))
            {
                _lru.Remove(node);
            }
        }
    }

    public void Clear()
    {
        lock (_sync)
        {
            _entries.Clear();
            _nodes.Clear();
            _lru.Clear();
        }
    }

    private Task<ProfileRuntimeSnapshot?> GetOrCreate(Guid profileId)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_entries.TryGetValue(profileId, out var existing))
            {
                // A transient read failure (or an absent Profile later published) must
                // not poison every subsequent navigation until an unrelated invalidation.
                if (!existing.IsFaulted && !existing.IsCanceled
                    && (!existing.IsCompletedSuccessfully || existing.Result is not null))
                {
                    Touch(profileId);
                    return existing;
                }

                _entries.Remove(profileId);
                if (_nodes.Remove(profileId, out var failedNode)) _lru.Remove(failedNode);
            }

            var task = BuildAsync(profileId, _lifetime.Token);
            _entries[profileId] = task;
            Touch(profileId);
            Trim();
            return task;
        }
    }
    private async Task<ProfileRuntimeSnapshot?> BuildAsync(
        Guid profileId,
        CancellationToken cancellationToken)
    {
        var detailTask = _profileReads.GetDetailAsync(profileId, cancellationToken);
        var folderTask = _profileReads.GetFolderAsync(profileId, cancellationToken);
        var favoritesTask = ProfileMediaPreferences.ReadFavoritesForSnapshotAsync(_catalog, profileId, cancellationToken);

        await Task.WhenAll(detailTask, folderTask, favoritesTask).ConfigureAwait(false);
        var detail = detailTask.Result;
        if (detail is null)
        {
            return null;
        }

        var media = await _profileReads.GetMediaPageAsync(
            profileId,
            pageSize: MediaGridViewModel.DefaultPageSize,
            cancellationToken: cancellationToken,
            isFavoriteOnly: favoritesTask.Result).ConfigureAwait(false);

        return new ProfileRuntimeSnapshot(
            profileId,
            detail,
            folderTask.Result,
            ProfileLayoutResolver.FallbackPresetId,
            favoritesTask.Result,
            media);
    }

    private void OnInvalidated(object? sender, CatalogInvalidation invalidation)
    {
        if (_disposed)
        {
            return;
        }

        if (invalidation.DomainKind is CatalogInvalidationDomain.Profile
            or CatalogInvalidationDomain.Appearance)
        {
            if (invalidation.EntityIds.Count == 0)
            {
                Clear();
                return;
            }

            foreach (var profileId in invalidation.EntityIds)
            {
                Invalidate(profileId);
            }
            return;
        }
        // Import domain events describe unit/job/checkpoint status, not published Profile
        // content. Publishing real media separately signals Profile/Media/Appearance.
        // Clearing here made every Import status write evict all warm Profile snapshots.
        if (invalidation.DomainKind is CatalogInvalidationDomain.Media)
        {
            if (invalidation.EntityIds.Count == 0)
                Clear();
            else
                InvalidateAffectedMedia(invalidation.EntityIds);
            return;
        }

        // Category and Tag definition changes publish targeted Profile invalidations for
        // their assignments. The definition event is for list consumers, not all Profiles.
        // Trash events can represent a Profile or Media operation; retain the broad
        // invalidation because their entity IDs do not distinguish those two kinds.
        if (invalidation.DomainKind is CatalogInvalidationDomain.Trash)
            Clear();
    }

    private void InvalidateAffectedMedia(IReadOnlyList<Guid> mediaIds)
    {
        var changed = new HashSet<Guid>(mediaIds);
        lock (_sync)
        {
            for (var node = _lru.First; node is not null;)
            {
                var next = node.Next;
                var profileId = node.Value;
                var task = _entries[profileId];

                // Unfinished reads might be materializing the changed Media right now.
                if (!task.IsCompletedSuccessfully
                    || task.Result is not { } snapshot
                    || ReferencesAnyMedia(snapshot, changed))
                {
                    _entries.Remove(profileId);
                    _nodes.Remove(profileId);
                    _lru.Remove(node);
                }
                node = next;
            }
        }
    }

    private static bool ReferencesAnyMedia(ProfileRuntimeSnapshot snapshot, HashSet<Guid> changed)
    {
        var detail = snapshot.Detail;
        if (detail.CoverMediaId is Guid cover && changed.Contains(cover)
            || detail.BannerMediaId is Guid banner && changed.Contains(banner)
            || detail.FigureMediaId is Guid figure && changed.Contains(figure))
            return true;

        if (detail.BannerEntries is not null
            && detail.BannerEntries.Any(entry => changed.Contains(entry.MediaId)))
            return true;

        return snapshot.FavoritesOnly
            || snapshot.InitialMediaPage.Items.Any(item => changed.Contains(item.MediaId));
    }

    private void Touch(Guid profileId)
    {
        if (_nodes.TryGetValue(profileId, out var existing))
        {
            if (!ReferenceEquals(_lru.First, existing))
            {
                _lru.Remove(existing);
                _lru.AddFirst(existing);
            }
            return;
        }

        _nodes[profileId] = _lru.AddFirst(profileId);
    }

    private void Trim()
    {
        while (_entries.Count > MaximumEntries && _lru.Last is { } last)
        {
            var profileId = last.Value;
            _lru.RemoveLast();
            _nodes.Remove(profileId);
            _entries.Remove(profileId);
        }
    }

    public ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return ValueTask.CompletedTask;
        }

        _disposed = true;
        _catalog.WriteCoordinator.Invalidated -= OnInvalidated;
        _lifetime.Cancel();
        _lifetime.Dispose();
        Clear();
        return ValueTask.CompletedTask;
    }
}
