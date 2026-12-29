using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Neuterradise.App.Gallery;
using Neuterradise.App.Presentation;
using Neuterradise.App.Shell;
using Neuterradise.App.SystemServices;
using Neuterradise.App.SystemServices.Storage;

namespace Neuterradise.App.Ui;

public sealed partial class ProductRoot
{
    private bool _focusMode;
    internal bool ShowsCardCustomize(string? packId) => !_focusMode && _shellNavigation.ShowsCustomize(CustomizeSurface.Card, packId);
    private bool InteractionAvailable => _customization is null && !Dialogs.HasOpenDialog && !_services.Overlay.HasOverlay;

    internal bool IsInteractionShortcut(uint key) => key >= 'A' && key <= 'Z'
        && new[] { _shellNavigation.Shortcuts.Palette, _shellNavigation.Shortcuts.History, _shellNavigation.Shortcuts.Focus }.Contains(((char)key).ToString());

    internal bool TryHandleInteractionShortcut(uint key)
    {
        if (!InteractionAvailable || !IsInteractionShortcut(key)) return false;
        var letter = ((char)key).ToString();
        if (letter == _shellNavigation.Shortcuts.Palette) ShowCommandPalette();
        else if (letter == _shellNavigation.Shortcuts.History) ShowProfileHistory();
        else if (letter == _shellNavigation.Shortcuts.Focus) return ToggleFocusMode();
        return true;
    }

    private bool ToggleFocusMode()
    {
        if (!NavigationScenePlan.AllowsChromeHiding(_services.Navigation.CurrentRoute)) return false;
        _focusMode = !_focusMode;
        foreach (var gallery in _topLevel.Values.OfType<GallerySurface>()) gallery.RefreshCustomizeVisibility();
        ApplyNavigationScene();
        return true;
    }

    private void AddInteractionActions(MenuFlyout menu)
    {
        void Add(string label, Action action)
        {
            var item = new MenuFlyoutItem { Text = label };
            item.Click += (_, _) => { if (InteractionAvailable) action(); };
            menu.Items.Add(item);
        }
        Add(UI.T("Interaction.Palette", "Command palette") + "  Ctrl+" + _shellNavigation.Shortcuts.Palette, ShowCommandPalette);
        Add(UI.T("Interaction.History", "Profile history") + "  Ctrl+" + _shellNavigation.Shortcuts.History, ShowProfileHistory);
        Add(UI.T("Interaction.Focus", "Focus mode") + "  Ctrl+" + _shellNavigation.Shortcuts.Focus, () => ToggleFocusMode());
        Add(UI.T("Interaction.Random", "Random Profile"), RandomProfile);
        Add(UI.T("Interaction.Collections", "Smart collections"), OpenCollections);
    }

    private void OpenProfileFromShell(Guid id)
    {
        if (_current is GallerySurface gallery && _services.Navigation.CurrentRoute is GalleryRoute)
            _services.Navigation.UpdateCurrentRoute(new GalleryRoute(gallery.CaptureOrigin()));
        _services.Navigation.Navigate(new ProfileRoute(id));
    }

    private void RandomProfile() => _services.RunUserAction(OpenRandomProfileAsync(), "Interaction.Random", UI.T("Gallery.RefreshFailed", "Gallery could not be refreshed."));

    private async Task OpenRandomProfileAsync()
    {
        var route = _services.Navigation.CurrentRoute;
        var query = _current?.Model is GalleryViewModel gallery ? gallery.BuildQuery() : new GalleryQuery();
        var first = await _services.Catalog.GalleryReads.GetGalleryPageAsync(query with { PageIndex = 1 });
        if (route != _services.Navigation.CurrentRoute || !InteractionAvailable) return;
        if (first.TotalCount == 0) { _services.Toast(UI.T("Interaction.Empty", "No matching Profiles.")); return; }
        var offset = Random.Shared.NextInt64(first.TotalCount);
        var pageIndex = (int)(offset / first.PageSize) + 1;
        var page = pageIndex == 1 ? first : await _services.Catalog.GalleryReads.GetGalleryPageAsync(query with { PageIndex = pageIndex });
        if (route != _services.Navigation.CurrentRoute || !InteractionAvailable) return;
        var index = (int)(offset % first.PageSize);
        if (index < page.Items.Count) OpenProfileFromShell(page.Items[index].ProfileId);
        else _services.Toast(UI.T("Interaction.Empty", "No matching Profiles."));
    }

    private void ShowCommandPalette()
    {
        if (!InteractionAvailable) return;
        var input = UI.Input(UI.T("Interaction.Palette", "Command palette"), string.Empty);
        var results = UI.V(4);
        FrameworkElement? dialog = null;
        var generation = 0;
        Action? firstAction = null;
        CancellationTokenSource? pending = null;
        void Retire() { generation++; pending?.Cancel(); }
        void Run(Action action)
        {
            if (dialog is null) return;
            Dialogs.Close(dialog, Retire);
            dialog = null;
            action();
        }
        var commands = new (string Label, Action Action)[]
        {
            (UI.T("Nav.Home", "Home"), () => NavigateTop(new HomeRoute())),
            (UI.T("Nav.Gallery", "Gallery"), () => NavigateTop(new GalleryRoute())),
            (UI.T("Nav.Insights", "Insights"), () => NavigateTop(new InsightsRoute())),
            (UI.T("Nav.Import", "Import"), () => NavigateTop(new ImportRoute())),
            (UI.T("Nav.Settings", "Settings"), () => NavigateTop(new SettingsRoute())),
            (UI.T("Interaction.History", "Profile history"), ShowProfileHistory),
            (UI.T("Interaction.Focus", "Focus mode"), () => ToggleFocusMode()),
            (UI.T("Interaction.Random", "Random Profile"), RandomProfile),
            (UI.T("Interaction.Collections", "Smart collections"), OpenCollections),
        };
        async Task UpdateAsync()
        {
            pending?.Cancel();
            using var request = new CancellationTokenSource();
            pending = request;
            var epoch = ++generation;
            var text = input.Text.Trim();
            results.Children.Clear();
            firstAction = null;
            void AddResult(string label, Action action)
            {
                firstAction ??= action;
                results.Children.Add(UI.Button(label, () => Run(action), ButtonKind.Ghost));
            }
            try
            {
                foreach (var command in commands.Where(item => item.Label.Contains(text, StringComparison.CurrentCultureIgnoreCase)))
                    AddResult(command.Label, command.Action);
                if (text.Length == 0) return;
                await Task.Delay(150, request.Token);
                var matches = await _services.Catalog.GalleryReads.GetSearchSuggestionsAsync(text, cancellationToken: request.Token);
                if (epoch != generation || dialog is null) return;
                foreach (var match in matches.Where(item => item.ProfileId.HasValue))
                    AddResult(match.Text, () => OpenProfileFromShell(match.ProfileId!.Value));
            }
            catch (OperationCanceledException) when (request.IsCancellationRequested) { }
            finally { if (ReferenceEquals(pending, request)) pending = null; }
        }
        dialog = Dialogs.Show(UI.V(8, input, results), 560, Retire, dismissOnScrim: true);
        input.KeyDown += (_, args) =>
        {
            if (args.Key == Windows.System.VirtualKey.Down && results.Children.FirstOrDefault() is Button first)
            {
                first.Focus(FocusState.Programmatic);
                args.Handled = true;
            }
            else if (args.Key == Windows.System.VirtualKey.Enter && firstAction is { } action)
            {
                Run(action);
                args.Handled = true;
            }
        };
        input.TextChanged += (_, _) => _services.RunUserAction(UpdateAsync(), "Interaction.Palette", UI.T("Gallery.RefreshFailed", "Gallery could not be refreshed."));
        _services.RunUserAction(UpdateAsync(), "Interaction.Palette", UI.T("Gallery.RefreshFailed", "Gallery could not be refreshed."));
        input.Focus(FocusState.Programmatic);
    }

    private void ShowProfileHistory()
    {
        if (!InteractionAvailable) return;
        _services.RunUserAction(ShowProfileHistoryAsync(), "Interaction.History", UI.T("Gallery.RefreshFailed", "Gallery could not be refreshed."));
    }

    private async Task ShowProfileHistoryAsync()
    {
        var route = _services.Navigation.CurrentRoute;
        var ids = _services.Navigation.RecentProfiles.ToArray();
        var list = UI.V(4, UI.Text(UI.T("Interaction.History", "Profile history"), "section-title"));
        FrameworkElement? dialog = null;
        foreach (var id in ids)
        {
            var profile = await _services.Catalog.GalleryReads.GetGalleryProfileSummaryAsync(id);
            if (profile is null) continue;
            list.Children.Add(UI.Button(profile.DisplayName, () =>
            {
                if (dialog is not null) Dialogs.Close(dialog);
                OpenProfileFromShell(id);
            }, ButtonKind.Ghost));
        }
        if (route != _services.Navigation.CurrentRoute || !InteractionAvailable) return;
        if (list.Children.Count == 1) list.Children.Add(UI.Text(UI.T("Interaction.Empty", "No matching Profiles."), "caption"));
        dialog = Dialogs.Show(list, 480, () => { }, dismissOnScrim: true);
    }
}
