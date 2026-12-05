using System.Text.Json;
using Neuterradise.App.Shell;
using Neuterradise.App.SystemServices.Database;

namespace Neuterradise.App.Gallery;

public sealed record SavedGalleryFilter(Guid Id, string Name, GalleryOriginState Filter);

public sealed class SavedGalleryFilters(CatalogDb catalog)
{
    private const string Key = "gallery.saved-filters";
    public const int Capacity = 40;

    public static GalleryOriginState Normalize(GalleryOriginState origin) => origin with
    {
        PageIndex = 1, SelectedProfileId = null, AnchorProfileId = null,
        AnchorOffsetDip = 0, AnchorHorizontalOffsetDip = 0,
        PageSize = GalleryPageSizes.Normalize(origin.PageSize),
    };

    public async Task<IReadOnlyList<SavedGalleryFilter>> ReadAsync(CancellationToken ct = default)
    {
        var json = await catalog.SettingsReads.GetSettingValueAsync(Key, ct).ConfigureAwait(false);
        if (json is null) return [];
        return JsonSerializer.Deserialize<SavedGalleryFilter[]>(json)?
            .Where(item => item is not null && item.Id != Guid.Empty && !string.IsNullOrWhiteSpace(item.Name) && item.Filter is not null)
            .DistinctBy(item => item.Id).Take(Capacity).ToArray() ?? [];
    }

    public async Task SaveAsync(IReadOnlyList<SavedGalleryFilter> items, CancellationToken ct = default)
    {
        using var admission = catalog.MutationAdmission.Enter(nameof(SavedGalleryFilters));
        if (items.Count > Capacity || items.Any(item => item.Id == Guid.Empty || string.IsNullOrWhiteSpace(item.Name)
            || item.Name.Length > 80 || item.Filter is null) || items.Select(item => item.Id).Distinct().Count() != items.Count)
            throw new ArgumentException("Invalid saved filters.", nameof(items));
        var normalized = items.Select(item => item with { Name = item.Name.Trim(), Filter = Normalize(item.Filter) }).ToArray();
        await catalog.SettingsWrites.SetSettingAsync(Key, JsonSerializer.Serialize(normalized), ct).ConfigureAwait(false);
    }
}
