using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Neuterradise.App.Media;
using Neuterradise.App.Presentation;
using Neuterradise.App.Shell;
using Neuterradise.App.SystemServices;

namespace Neuterradise.App.Ui;

public sealed partial class ProductRoot
{
    private MediaViewer? _mediaViewer;
    private Guid? _comparisonMedia;
    private CancellationTokenSource? _viewerRequest;
    private Action? _restoreViewerWindow;

    internal void CloseMediaViewer()
    {
        _viewerRequest?.Cancel();
        if (_mediaViewer is not { } viewer) return;
        _mediaViewer = null;
        Dialogs.Close(viewer.View, () => RetireViewer(viewer));
    }

    private void RetireViewer(MediaViewer viewer)
    {
        viewer.Dispose();
        var restore = _restoreViewerWindow;
        _restoreViewerWindow = null;
        restore?.Invoke();
    }

    internal void OpenMediaPreview(Guid? profileId, MediaGridViewModel grid, Guid id)
    {
        if (profileId is not { } profile || !InteractionAvailable) return;
        _viewerRequest?.Cancel();
        OpenViewer([id], false, grid.CaptureState(profile));
    }

    internal void OpenSlideshow(Guid? profileId, MediaGridViewModel grid)
    {
        if (profileId is not { } profile || !InteractionAvailable) return;
        var selected = grid.Cards.Where(item => grid.Selection.IsSelected(item.MediaId)).Select(item => item.MediaId).ToArray();
        var query = new MediaGridQuery(profile, Sort: grid.Sort);
        var filtered = query with { Relation = grid.RelationFilter, Type = grid.TypeFilter, IsFavoriteOnly = grid.IsFavoriteOnly };
        FrameworkElement? dialog = null;
        void Start(MediaGridQuery source, Guid[]? ids = null)
        {
            if (dialog is null) return;
            Dialogs.Close(dialog);
            dialog = null;
            RunViewer(source, ids);
        }
        var body = UI.V(8, UI.Text(UI.T("Interaction.Slideshow", "Slideshow"), "section-title"),
            UI.Button(UI.T("Interaction.AllMedia", "All media"), () => Start(query)),
            UI.Button(UI.T("Gallery.Favorites", "Favorites"), () => Start(query with { IsFavoriteOnly = true })),
            UI.Button(UI.T("Interaction.FilteredMedia", "Current filter"), () => Start(filtered)));
        if (selected.Length > 0) body.Children.Add(UI.Button(UI.T("Interaction.SelectedMedia", "Selected media"), () => Start(filtered, selected)));
        body.Children.Add(UI.Button(UI.T("Common.Close", "Close"), () => { if (dialog is not null) Dialogs.Close(dialog); }));
        dialog = Dialogs.Show(body, 420, () => dialog = null, dismissOnScrim: true);
    }

    private void RunViewer(MediaGridQuery query, Guid[]? selection) =>
        _services.RunUserAction(OpenViewerAsync(query, selection), "Interaction.Viewer",
            UI.T("Inspector.PreviewUnavailable", "Preview unavailable"));

    private async Task OpenViewerAsync(MediaGridQuery query, Guid[]? selection)
    {
        if (!InteractionAvailable || _viewerRequest is not null) return;
        var route = _services.Navigation.CurrentRoute;
        using var request = new CancellationTokenSource();
        _viewerRequest = request;
        try
        {
            var ids = selection?.ToList() ?? [];
            if (selection is null)
            {
                var provider = new MediaGridProvider(_services.Catalog);
                string? cursor = null;
                do
                {
                    var page = await provider.GetProfileMediaAsync(query with { Cursor = cursor, PageSize = MediaGridProvider.MaxPageSize }, request.Token);
                    ids.AddRange(page.Items.Select(item => item.MediaId));
                    if (!page.HasMore) break;
                    if (page.NextCursor is null || page.NextCursor == cursor) throw new InvalidDataException("Media pagination did not advance.");
                    cursor = page.NextCursor;
                } while (true);
            }
            request.Token.ThrowIfCancellationRequested();
            if (!InteractionAvailable || route != _services.Navigation.CurrentRoute) return;
            ids = ids.Distinct().ToList();
            if (ids.Count == 0)
            {
                _services.Toast(UI.T("Interaction.NoMedia", "No matching media."));
                return;
            }
            OpenViewer(ids, true);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        finally { if (ReferenceEquals(_viewerRequest, request)) _viewerRequest = null; }
    }

    private void OpenViewer(List<Guid> ids, bool slideshow, MediaOriginState? origin = null)
    {
        HoverVideoCoordinator.Shared.StopAll();
        var viewer = new MediaViewer(_services, ids, 0, slideshow, CloseMediaViewer, origin);
        _mediaViewer = viewer;
        Dialogs.ShowImmersive(viewer.View, () =>
        {
            if (ReferenceEquals(_mediaViewer, viewer)) _mediaViewer = null;
            RetireViewer(viewer);
        });
        if (slideshow)
        {
            var restoreScroll = (_current as ProfileSurface)?.CaptureMediaViewport();
            try
            {
                var restoreWindow = WindowChrome.EnterFullscreen(_services.Window);
                _restoreViewerWindow = () => { restoreWindow(); restoreScroll?.Invoke(); };
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.TraceWarning("Fullscreen presenter unavailable: {0}", ex.GetType().Name);
            }
        }
        viewer.Start();
    }

    internal void CompareMedia(Guid id)
    {
        if (!InteractionAvailable || id == Guid.Empty) return;
        if (_comparisonMedia is null || _comparisonMedia == id)
        {
            _comparisonMedia = id;
            _services.Toast(UI.T("Interaction.CompareMediaChoose", "Choose Compare on another media item."));
            return;
        }
        var first = _comparisonMedia.Value;
        CompareMedia(first, id);
    }

    internal void CompareMedia(Guid first, Guid id)
    {
        if (!InteractionAvailable || first == Guid.Empty || id == Guid.Empty || first == id) return;
        _services.RunUserAction(CompareMediaAsync(first, id), "Interaction.CompareMedia", UI.T("Inspector.PreviewUnavailable", "Preview unavailable"));
    }

    private async Task CompareMediaAsync(Guid a, Guid b)
    {
        var route = _services.Navigation.CurrentRoute;
        var resources = new MediaResourceAuthority(_services.Catalog);
        var media = await Task.WhenAll(resources.ResolveViewerMediaAsync(a), resources.ResolveViewerMediaAsync(b));
        if (!InteractionAvailable || route != _services.Navigation.CurrentRoute) return;
        _comparisonMedia = null;
        if (media.Any(item => item is null))
        {
            _services.Toast(UI.T("Interaction.NoMedia", "No matching media."));
            return;
        }
        FrameworkElement Panel(ViewerMedia item) => UI.V(8,
            new SkImageView { Height = 250, Source = ImageRef.FromPath(item.Thumbnail, 960), Transform = MediaTransformState.Default with { Fit = "fit" } },
            UI.WrappedText(item.Name, "control"));
        FrameworkElement? dialog = null;
        dialog = Dialogs.Show(UI.V(10, UI.Text(UI.T("Interaction.Compare", "Compare"), "section-title"),
            UI.Grid("auto", "*,*", Panel(media[0]!).Margin(0, 0, 6, 0).At(0, 0), Panel(media[1]!).Margin(6, 0, 0, 0).At(0, 1)),
            UI.Button(UI.T("Common.Close", "Close"), () => { if (dialog is not null) Dialogs.Close(dialog); })), 950, () => { }, dismissOnScrim: true);
    }
}
