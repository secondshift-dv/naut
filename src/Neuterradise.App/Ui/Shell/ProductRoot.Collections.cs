using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Neuterradise.App.Gallery;
using Neuterradise.App.Media;
using Neuterradise.App.Shell;
using Neuterradise.App.Presentation;
using Neuterradise.App.SystemServices;

namespace Neuterradise.App.Ui;

public sealed partial class ProductRoot
{
    private bool _collectionsBusy;
    private Guid? _comparisonProfile;

    internal void OpenCollections() => _services.RunUserAction(ShowCollectionsAsync(), "Interaction.Collections",
        UI.T("Gallery.RefreshFailed", "Gallery could not be refreshed."));

    private async Task ShowCollectionsAsync()
    {
        if (!InteractionAvailable || _collectionsBusy) return;
        _collectionsBusy = true;
        var route = _services.Navigation.CurrentRoute;
        try
        {
            var repository = new SavedGalleryFilters(_services.Catalog);
            var saved = (await repository.ReadAsync()).ToList();
            if (!InteractionAvailable || route != _services.Navigation.CurrentRoute) return;
            var current = _current is GallerySurface gallery ? gallery.CaptureOrigin() : null;
            var blank = new GalleryOriginState(null, null, null, false, null, null, false, false, false,
                null, null, false, GalleryProfileKindFilter.NormalOnly, GallerySortOrder.DisplayNameAsc, 1, GalleryPageSizes.Default);
            var body = UI.V(8, UI.Text(UI.T("Interaction.Collections", "Smart collections"), "section-title"));
            FrameworkElement? dialog = null;
            var mutating = false;
            var list = UI.V(4);
            void Close()
            {
                if (dialog is not null) Dialogs.Close(dialog);
                dialog = null;
            }
            void Open(GalleryOriginState filter)
            {
                if (mutating || dialog is null) return;
                Close();
                var origin = SavedGalleryFilters.Normalize(filter);
                if (_services.Navigation.CurrentRoute is GalleryRoute)
                    _services.Navigation.Replace(new GalleryRoute(origin));
                else NavigateTop(new GalleryRoute(origin));
            }
            body.Children.Add(UI.Wrap(4,
                UI.Button(UI.T("Gallery.Favorites", "Favorites"), () => Open(blank with { FavoritesOnly = true })),
                UI.Button(UI.T("Interaction.TopRated", "Top rated"), () => Open(blank with { MinRating = 4, SortOrder = GallerySortOrder.RatingDesc })),
                UI.Button(UI.T("Gallery.HasImages", "Images"), () => Open(blank with { HasImages = true })),
                UI.Button(UI.T("Gallery.HasVideos", "Videos"), () => Open(blank with { HasVideos = true })),
                UI.Button(UI.T("Gallery.HasModels", "3D models"), () => Open(blank with { HasModels = true }))));
            var heading = UI.Text(string.Empty, "control");
            body.Children.Add(heading);
            var input = UI.Input(UI.T("Interaction.FilterName", "Filter name"), string.Empty);
            input.MaxLength = 80;
            var add = UI.Button(UI.T("Interaction.SaveFilter", "Save current filter"));
            void UpdateSave() => add.IsEnabled = !mutating && current is not null
                && saved.Count < SavedGalleryFilters.Capacity && !string.IsNullOrWhiteSpace(input.Text);
            input.TextChanged += (_, _) => UpdateSave();
            UpdateSave();
            var status = UI.WrappedText(string.Empty, "caption");
            async Task PersistAsync(List<SavedGalleryFilter> next)
            {
                if (mutating || dialog is null) return;
                mutating = true;
                add.IsEnabled = false;
                list.IsHitTestVisible = false;
                try
                {
                    await repository.SaveAsync(next);
                    saved = next;
                    input.Text = string.Empty;
                    Render();
                }
                finally
                {
                    mutating = false;
                    list.IsHitTestVisible = true;
                    UpdateSave();
                }
            }
            void Render()
            {
                heading.Text = $"{UI.T("Interaction.Saved", "Saved filters")} ({saved.Count}/{SavedGalleryFilters.Capacity})";
                list.Children.Clear();
                foreach (var entry in saved)
                {
                    var open = UI.Button(entry.Name, () => Open(entry.Filter), ButtonKind.Ghost);
                    var remove = UI.Button(UI.T("Common.Remove", "Remove"), () =>
                        _services.RunUserAction(PersistAsync(saved.Where(item => item.Id != entry.Id).ToList()),
                            "Interaction.RemoveFilter", UI.T("Customize.ApplyFailed", "Could not apply. Nothing was changed.")));
                    list.Children.Add(UI.Grid("auto", "*,auto", open.At(0, 0), remove.At(0, 1)));
                }
                status.Text = saved.Count == 0 ? UI.T("Interaction.NoFilters", "No saved filters.") : string.Empty;
            }
            add.Click += (_, _) =>
            {
                if (current is null || string.IsNullOrWhiteSpace(input.Text) || saved.Count >= SavedGalleryFilters.Capacity) return;
                _services.RunUserAction(PersistAsync([.. saved, new SavedGalleryFilter(Guid.NewGuid(), input.Text.Trim(), current)]),
                    "Interaction.SaveFilter", UI.T("Customize.ApplyFailed", "Could not apply. Nothing was changed."));
            };
            body.Children.Add(list);
            body.Children.Add(status);
            if (current is not null) { body.Children.Add(input); body.Children.Add(add); }
            body.Children.Add(UI.Button(UI.T("Common.Close", "Close"), Close));
            Render();
            dialog = Dialogs.Show(body, 600, () => dialog = null, dismissOnScrim: false);
        }
        finally { _collectionsBusy = false; }
    }

    internal void CompareProfile(Guid id)
    {
        if (!InteractionAvailable || id == Guid.Empty) return;
        if (_comparisonProfile is null || _comparisonProfile == id)
        {
            _comparisonProfile = id;
            _services.Toast(UI.T("Interaction.CompareChoose", "Choose Compare on another Profile."));
            return;
        }
        var first = _comparisonProfile.Value;
        _services.RunUserAction(ShowProfileComparisonAsync(first, id), "Interaction.Compare", UI.T("Gallery.RefreshFailed", "Gallery could not be refreshed."));
    }

    private async Task ShowProfileComparisonAsync(Guid first, Guid second)
    {
        var route = _services.Navigation.CurrentRoute;
        var a = await _services.Catalog.GalleryReads.GetGalleryProfileSummaryAsync(first);
        var b = await _services.Catalog.GalleryReads.GetGalleryProfileSummaryAsync(second);
        if (a is null || b is null)
        {
            _comparisonProfile = null;
            _services.Toast(UI.T("Interaction.Empty", "No matching Profiles."));
            return;
        }
        var resources = new MediaResourceAuthority(_services.Catalog);
        var covers = await Task.WhenAll(resources.ResolveSelectedProfileCoverAsync(first), resources.ResolveSelectedProfileCoverAsync(second));
        if (!InteractionAvailable || route != _services.Navigation.CurrentRoute) return;
        _comparisonProfile = null;
        FrameworkElement? dialog = null;
        FrameworkElement Panel(GalleryProfileSummary profile, MediaAssetResource cover)
        {
            var image = new SkImageView { Height = 180, Source = ImageRef.FromPath(cover.PhysicalPath, 640) };
            return UI.V(8, image, UI.WrappedText(profile.DisplayName, "section-title"),
                UI.WrappedText(profile.CategoryName ?? string.Empty, "body"),
                UI.WrappedText(string.Join(", ", profile.Tags), "caption"),
                UI.Text(UI.T("Gallery.MinRating", "Rating") + ": " + (profile.Rating?.ToString() ?? "-"), "body"),
                UI.Text(UI.T("Gallery.Favorites", "Favorites") + ": " + (profile.IsFavorite ? "★" : "—"), "body"),
                UI.Text(UI.T("Gallery.Filters.Media", "Media") + ": " + profile.ActiveOwnedMediaCount, "body"),
                UI.WrappedText(profile.Overview ?? string.Empty, "body"),
                UI.Button(UI.T("Gallery.OpenProfile", "Open Profile"), () =>
                {
                    if (dialog is not null) Dialogs.Close(dialog);
                    OpenProfileFromShell(profile.ProfileId);
                }));
        }
        dialog = Dialogs.Show(UI.V(10, UI.Text(UI.T("Interaction.Compare", "Compare"), "section-title"),
            UI.Grid("auto", "*,*", Panel(a, covers[0]).Margin(0, 0, 6, 0).At(0, 0), Panel(b, covers[1]).Margin(6, 0, 0, 0).At(0, 1)),
            UI.Button(UI.T("Common.Close", "Close"), () => { if (dialog is not null) Dialogs.Close(dialog); })),
            950, () => { }, dismissOnScrim: true);
    }
}
