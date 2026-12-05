using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Neuterradise.App.Design.CoverFrames;
using Neuterradise.App.Design.ProfileLayouts;
using Neuterradise.App.Design.Themes;
using Neuterradise.App.Gallery;
using Neuterradise.App.Home;
using Neuterradise.App.Media;
using Neuterradise.App.Localization;
using Neuterradise.App.Presentation;
using Neuterradise.App.Profiles;
using Neuterradise.App.Settings;
using Neuterradise.App.Shell;
using Neuterradise.App.SystemServices.Cache;
using Neuterradise.App.SystemServices.Database;
using Neuterradise.App.SystemServices.Database.Reads;
using Neuterradise.App.SystemServices.Operations;

namespace Neuterradise.App.Ui;

public sealed partial class CustomizationCenter
{
    private TextBlock? _framingFeedback;
    private bool _framingFeedbackBanner;
    private uint? _framingPointerId;
    private string? _additionalBannerSlotId;

    private IReadOnlyList<ArtworkLayer> AdditionalBannerLayers()
    {
        var profile = _session.ResolveCompiled(PresentationSlots.ProfileLayout).PlanAs<ProfileLayoutPlan>().BannerArtwork;
        var home = _services.Presentation.ResolveCompiled(PresentationSlots.HomeSpotlight, new PresentationContext("home"))
            .PlanAs<SpotlightPlan>().Artwork;
        return (profile?.Layers ?? []).Concat(home?.Layers ?? [])
            .Where(layer => layer.Kind == "banner").DistinctBy(layer => layer.BannerSlotId).ToArray();
    }

    private ArtworkLayer? ActiveAdditionalBanner() => _additionalBannerSlotId is { } id
        ? AdditionalBannerLayers().FirstOrDefault(layer => layer.BannerSlotId == id) : null;

    private BannerSlotAppearance ActiveBannerAppearance() => _additionalBannerSlotId is { } id
        ? BannerSlotState.Get(_session.ProfileWorking?.Overrides.BannerSlotsJson, id) : BannerSlotAppearance.Default;

    private CustomizationBannerCandidate? ActiveBannerCandidate()
    {
        if (ActiveAdditionalBanner() is not { } layer || _subject is null) return null;
        var state = ActiveBannerAppearance();
        var members = _subject.BannerCandidates.Where(candidate => candidate.IsMember);
        return state.MediaId is { } media ? members.FirstOrDefault(candidate => candidate.MediaId == media)
            : members.Where(candidate => candidate.MediaId != _session.ProfileWorking?.Sources?.BannerMediaId)
                .Skip(layer.BannerIndex - 1).FirstOrDefault();
    }

    private void EditAdditionalBanner(Func<BannerSlotAppearance, BannerSlotAppearance> edit)
    {
        if (_additionalBannerSlotId is not { } id) return;
        _session.EditBanner(appearance => appearance with
        {
            BannerSlotsJson = BannerSlotState.Write(appearance.BannerSlotsJson, id,
                edit(BannerSlotState.Get(appearance.BannerSlotsJson, id))),
        });
    }

    private sealed record CustomizationMediaChoice(
        Guid MediaId,
        string? Preview,
        string Name,
        bool Recommended,
        bool VideoFrame,
        long? Timestamp,
        bool Current,
        double FocusX,
        double FocusY);

    // ---------------------------------------------------------------- Cover / Banner

    private bool IsBanner(SlotDescriptor descriptor) => descriptor.Editor == EditorKind.BannerEditor;

    private bool IsCanonical(SlotDescriptor descriptor) => descriptor.Id is PresentationSlots.ProfileCover or PresentationSlots.ProfileBanner;

    private FrameworkElement MediaEditor(SlotDescriptor descriptor)
    {
        if (_session.ProfileWorking is null)
        {
            return UI.Text(UI.T("Customize.ChooseProfileHint", "Choose a Profile above to edit this for that Profile."), "body-muted");
        }

        var banner = IsBanner(descriptor);
        _framingFeedbackBanner = banner;
        _framingFeedback = UI.Text(string.Empty, "micro", "textSecondary");
        UpdateFramingFeedback();
        var role = banner ? UI.T("Customize.Role.Banner", "Banner") : UI.T("Customize.Role.Cover", "Cover");
        var editor = UI.V(10,
            _framingFeedback,
            UI.Guidance(
                UI.F("Customize.Media.AdjustTitle", "Adjust {0}", role),
                UI.T("Customize.Media.AdjustDescription", "Use the mouse wheel over the large preview to zoom. Drag the preview to reposition it. Changes remain a preview until you choose Save changes.")));

        if (banner)
        {
            var layers = AdditionalBannerLayers();
            if (_additionalBannerSlotId is not null && !layers.Any(layer => layer.BannerSlotId == _additionalBannerSlotId))
                _additionalBannerSlotId = null;
            if (layers.Count > 0)
            {
                var slots = UI.Wrap(6);
                void Select(string? id)
                {
                    _additionalBannerSlotId = id;
                    RenderPreview();
                    RenderEditor();
                }
                slots.Children.Add(UI.Tab(UI.T("Customize.Role.Banner", "Banner") + " 1", _additionalBannerSlotId is null, () => Select(null)));
                for (var index = 0; index < layers.Count; index++)
                {
                    var id = layers[index].BannerSlotId;
                    slots.Children.Add(UI.Tab(UI.T("Customize.Role.Banner", "Banner") + " " + (index + 2),
                        _additionalBannerSlotId == id, () => Select(id)));
                }
                editor.Children.Insert(0, slots);
                if (_additionalBannerSlotId is not null)
                {
                    var rotation = new Slider { Minimum = -180, Maximum = 180, StepFrequency = 1, Value = ActiveBannerAppearance().Rotation };
                    rotation.ValueChanged += (_, args) =>
                    {
                        _framingEdit = _framingTransformOnly = true;
                        try { EditAdditionalBanner(value => value with { Rotation = args.NewValue }); }
                        finally { _framingTransformOnly = _framingEdit = false; }
                    };
                    editor.Children.Add(UI.V(4, UI.Text(UI.T("Customize.Banner.Rotation", "Rotation"), "caption"), rotation));
                    editor.Children.Add(UI.Button(UI.T("Customize.Banner.Automatic", "Automatic source"),
                        () => EditAdditionalBanner(value => value with { MediaId = null }), ButtonKind.Secondary));
                }
            }
        }
        if (IsCanonical(descriptor))
        {
            editor.Children.Add(_subject is null
                ? UI.Text(UI.T("Customize.Loading.ProfileMedia", "Loading Profile media…"), "body-muted")
                : Candidates(banner));
        }

        return editor;
    }

    private FrameworkElement Candidates(bool banner)
    {
        var working = _session.ProfileWorking;
        var sources = working?.Sources;
        var selectedBanner = banner && _additionalBannerSlotId is not null ? ActiveBannerCandidate()?.MediaId : sources?.BannerMediaId;
        var items = (banner
            ? _subject!.BannerCandidates.Where(candidate => candidate.IsMember).Select(c => new CustomizationMediaChoice(
                c.MediaId,
                c.PreviewPath,
                c.DisplayTitle,
                c.IsRecommended,
                false,
                null,
                c.MediaId == selectedBanner,
                c.SuggestedFocusX,
                c.SuggestedFocusY))
            : _subject!.CoverCandidates.Select(c => new CustomizationMediaChoice(
                c.MediaId,
                c.PreviewPath,
                c.FileName,
                c.IsRecommended,
                c.SourceKind == CoverVisualSourceKind.VideoFrame,
                c.TimestampMilliseconds,
                c.MediaId == sources?.CoverMediaId
                    && c.TimestampMilliseconds == working?.Overrides.CoverVideoTimestampMilliseconds,
                c.SuggestedCropX,
                c.SuggestedCropY)))
            .ToList();

        FrameworkElement BuildGrid(IReadOnlyList<CustomizationMediaChoice> choices)
        {
            var row = new Grid { ColumnSpacing = 6, RowSpacing = 6 };
            var thumbnails = new List<SkImageView>();
            foreach (var candidate in choices)
            {
                var thumb = new SkImageView
                {
                    Source = ImageRef.FromPath(candidate.Preview, 240),
                    Height = banner ? 72 : 96,
                    CornerRadiusValue = 8,
                    PlaceholderToken = "surface2",
                };
                thumbnails.Add(thumb);
                var tile = UI.Surface(
                    UI.V(
                        4,
                        thumb,
                        UI.Text(candidate.Name, "micro", maxLines: 1),
                        banner && candidate.Current
                            ? UI.Badge(UI.T("Import.Selected", "Selected"), "accent")
                            : candidate.Recommended
                            ? UI.Badge(UI.T("Customize.Recommended", "Suggested"), "accent")
                            : null),
                    Material.Raised,
                    10,
                    6);
                tile.BorderThickness = new Thickness(candidate.Current ? 2 : 1);
                tile.BorderBrush = ThemeRuntime.Current.Brush(candidate.Current ? "borderSelected" : "borderSubtle");
                var value = candidate;
                UI.DisableTextSelection(tile);
                tile.Tapped += (_, _) => SelectSource(
                    banner,
                    value.MediaId,
                    value.VideoFrame,
                    value.Timestamp,
                    value.Preview,
                    value.FocusX,
                    value.FocusY);
                row.Children.Add(tile);
            }

            void Reflow(double width)
            {
                var columns = Math.Clamp((int)Math.Floor((width + 6) / (banner ? 136 : 110)), 1, 5);
                if (row.ColumnDefinitions.Count != columns)
                {
                    row.ColumnDefinitions.Clear();
                    row.RowDefinitions.Clear();
                    for (var column = 0; column < columns; column++)
                        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    for (var index = 0; index < row.Children.Count; index++)
                    {
                        if (index % columns == 0)
                            row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                        Grid.SetRow(row.Children[index], index / columns);
                        Grid.SetColumn(row.Children[index], index % columns);
                    }
                }

                var artworkWidth = Math.Max(48, (width - (columns - 1) * 6) / columns - 14);
                foreach (var thumbnail in thumbnails)
                    thumbnail.Height = banner ? artworkWidth * 9 / 16 : artworkWidth;
            }

            Reflow(600);
            row.SizeChanged += (_, _) =>
            {
                if (row.ActualWidth > 0) Reflow(row.ActualWidth);
            };
            return row;
        }

        var root = UI.V(12);
        var suggested = items.Where(candidate => !banner && candidate.Recommended).ToList();
        if (suggested.Count > 0)
        {
            root.Children.Add(UI.Section(
                UI.T("Customize.SuggestedMedia", "Suggested"),
                UI.T("Customize.SuggestedMediaNote", "Recommended media for this Profile."),
                BuildGrid(suggested)));
        }

        const int pageSize = 24;
        var browseHost = new StackPanel { Spacing = 8 };
        var currentIndex = items.FindIndex(static candidate => candidate.Current);
        var page = currentIndex < 0 ? 0 : currentIndex / pageSize;

        void RenderBrowsePage()
        {
            browseHost.Children.Clear();
            if (items.Count == 0)
            {
                browseHost.Children.Add(UI.Text(
                    banner ? UI.T("Banner.CollectionEmpty", "Your Banner Collection is empty. Choose Add as Banner to prepare a video.")
                        : UI.T("Customize.NoEligibleMedia", "No Profile media is available for this choice."),
                    "body-muted"));
                return;
            }

            var pageCount = Math.Max(1, (items.Count + pageSize - 1) / pageSize);
            page = Math.Clamp(page, 0, pageCount - 1);
            var pageItems = items.Skip(page * pageSize).Take(pageSize).ToList();
            browseHost.Children.Add(BuildGrid(pageItems));

            if (pageCount > 1)
            {
                var previous = UI.Button(
                    UI.T("Common.Previous", "Previous"),
                    () =>
                    {
                        if (page <= 0) return;
                        page--;
                        RenderBrowsePage();
                    },
                    ButtonKind.Ghost);
                previous.IsEnabled = page > 0;
                var next = UI.Button(
                    UI.T("Common.Next", "Next"),
                    () =>
                    {
                        if (page >= pageCount - 1) return;
                        page++;
                        RenderBrowsePage();
                    },
                    ButtonKind.Ghost);
                next.IsEnabled = page < pageCount - 1;
                var navigation = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    HorizontalAlignment = HorizontalAlignment.Center,
                };
                navigation.Children.Add(previous);
                navigation.Children.Add(UI.Text(
                    UI.F("Customize.MediaPage", "{0} / {1}", page + 1, pageCount),
                    "caption",
                    "textSecondary"));
                navigation.Children.Add(next);
                browseHost.Children.Add(navigation);
            }
        }

        RenderBrowsePage();
        root.Children.Add(UI.Section(
            banner ? UI.T("Banner.Collection", "Banner Collection")
                : UI.T("Customize.CoverBrowseAll", "Browse all"),
            UI.T(
                "Customize.SourceNote",
                "Choosing new media only changes the preview; the source and its framing are saved together when you choose Save changes."),
            browseHost));
        if (banner)
        {
            root.Children.Add(BannerEffectsEditor(false));
            root.Children.Add(BannerEffectsEditor(true));
            root.Children.Add(UI.Button(UI.T("Banner.Add", "Add as Banner"), ShowBannerPicker, ButtonKind.Primary));
        }
        return root;
    }

    private FrameworkElement BannerEffectsEditor(bool scene)
    {
        var row = UI.Wrap(6);
        var slotId = _additionalBannerSlotId ?? BannerSlotState.PrimarySlotId;
        var slotState = BannerSlotState.Get(_session.ProfileWorking?.Overrides.BannerSlotsJson, slotId);
        void EditSlot(Func<BannerSlotAppearance, BannerSlotAppearance> edit) =>
            _session.EditBanner(appearance => appearance with
            {
                BannerSlotsJson = BannerSlotState.Write(appearance.BannerSlotsJson, slotId,
                    edit(BannerSlotState.Get(appearance.BannerSlotsJson, slotId))),
            });
        DefinitionRef? SelectedEffect() => scene ? _session.Resolve(PresentationSlots.BannerEffect).Definition
            : BannerSlotState.Get(_session.ProfileWorking?.Overrides.BannerSlotsJson, slotId).Effect
                ?? DefinitionRef.BuiltIn("builtin.neuterradise.effect.none");
        var builtIns = new[] { "none", "film", "glitter", "shimmer" };
        var choices = builtIns.Select(id => (Reference: DefinitionRef.BuiltIn("builtin.neuterradise.effect." + id),
            Label: UI.T("Banner.Effect." + id, id)))
            .Concat(_services.Presentation.DefinitionsOf(DefinitionKinds.Effect)
                .Where(definition => definition.Origin != PackOrigin.BuiltIn
                    && PresentationRuntime.SupportsBannerEffect(definition))
                .Select(definition => (Reference: definition.Ref, Label: definition.Name)));
        void RenderChoices()
        {
            row.Children.Clear();
            var selectedEffect = SelectedEffect();
            foreach (var (reference, label) in choices)
            {
                var selected = selectedEffect == reference;
                row.Children.Add(UI.Tab((selected ? "\u2713 " : string.Empty) + label, selected, () =>
                {
                    _framingEdit = true;
                    try
                    {
                        if (!scene)
                            EditSlot(value => value with { EffectPackId = reference.PackId, EffectDefinitionId = reference.DefinitionId });
                        else _session.Select(PresentationSlots.BannerEffect, ScopeKind.Profile, reference);
                    }
                    finally { _framingEdit = false; }
                    RenderChoices();
                }));
            }
        }
        RenderChoices();
        var intensity = new Slider { Minimum = 0, Maximum = 100, StepFrequency = 1,
            Value = (scene ? _session.ProfileWorking?.Overrides.BannerEffectIntensity ?? .2 : slotState.EffectIntensity) * 100 };
        intensity.ValueChanged += (_, args) =>
        {
            _framingEdit = true;
            try
            {
                if (!scene) EditSlot(value => value with { EffectIntensity = args.NewValue / 100 });
                else _session.EditBanner(appearance => appearance with { BannerEffectIntensity = args.NewValue / 100 });
            }
            finally { _framingEdit = false; }
        };
        return UI.V(6, UI.Text(scene ? UI.T("Banner.SceneEffects", "Banner Scene Effect") : UI.T("Banner.Effects", "Banner Media Effect"), "caption"), row,
            UI.Text(UI.T("Banner.Intensity", "Effect Intensity"), "caption"), intensity);
    }

    private void ShowBannerPicker()
    {
        if (_subject is null || _session.Context.ProfileId is not { } profileId) return;
        var choices = _subject.BannerCandidates.ToArray();
        var body = UI.V(10);
        FrameworkElement? dialog = null;
        var page = 0;
        void Close() { if (dialog is not null) _services.Root!.Dialogs.Close(dialog); }
        void Render()
        {
            body.Children.Clear();
            body.Children.Add(UI.Text(UI.T("Banner.Add", "Add as Banner"), "section-title"));
            if (choices.Length == 0) body.Children.Add(UI.WrappedText(UI.T("Banner.PickerEmpty", "No prepared videos are available for this Profile.")));
            var tiles = new VariableWrap(8);
            foreach (var choice in choices.Skip(page * 24).Take(24))
            {
                var candidate = choice;
                var tile = UI.Button(candidate.DisplayTitle, null);
                tile.Width = 160;
                tile.Content = UI.V(4, new SkImageView { Source = ImageRef.FromPath(candidate.PreviewPath, 240), Height = 90 },
                    UI.Text(candidate.DisplayTitle, "caption", maxLines: 2),
                    candidate.IsMember ? UI.Text(UI.T("Banner.Member", "Already in collection"), "micro") : null);
                tile.Click += async (_, _) =>
                {
                    Close();
                    if (candidate.IsMember)
                    {
                        SelectSource(true, candidate.MediaId, false, null, candidate.PreviewPath, .5, .5);
                        return;
                    }
                    await AddBannerAsync(profileId, candidate);
                };
                tiles.Children.Add(tile);
            }
            body.Children.Add(tiles);
            var pages = Math.Max(1, (choices.Length + 23) / 24);
            var previous = UI.Button(UI.T("Common.Previous", "Previous"), () => { page--; Render(); });
            previous.IsEnabled = page > 0;
            var next = UI.Button(UI.T("Common.Next", "Next"), () => { page++; Render(); });
            next.IsEnabled = page + 1 < pages;
            body.Children.Add(UI.Wrap(6, previous, next, UI.Button(UI.T("Import.Close", "Close"), Close)));
        }
        Render();
        dialog = _services.Root!.Dialogs.Show(body, 720, Close);
    }

    private async Task AddBannerAsync(Guid profileId, CustomizationBannerCandidate candidate)
    {
        var status = UI.WrappedText(UI.T("Banner.Progress.Preparing", "Preparing"));
        var progress = new ProgressBar { IsIndeterminate = true, Minimum = 0, Maximum = 100 };
        var body = UI.V(10, UI.Text(candidate.DisplayTitle, "section-title"), status, progress);
        var closed = false;
        FrameworkElement? dialog = null;
        void Close() { closed = true; if (dialog is not null) _services.Root!.Dialogs.Close(dialog); }
        body.Children.Add(UI.Button(UI.T("Import.Close", "Close"), Close));
        dialog = _services.Root!.Dialogs.Show(body, 440, Close);
        try
        {
            var jobId = await new ProfileBannerOperations(_services.Catalog).AddAsync(profileId, candidate.MediaId);
            while (jobId is { } id && !_closed)
            {
                var job = await new SchedulerReads(_services.Catalog).GetJobAsync(id);
                if (job is null) throw new InvalidDataException("BANNER_JOB_UNAVAILABLE");
                if (job.State is Neuterradise.App.SystemServices.Jobs.JobState.FailedTerminal or Neuterradise.App.SystemServices.Jobs.JobState.Cancelled)
                    throw new InvalidDataException(job.ErrorCode ?? "BANNER_PREPARATION_FAILED");
                if (job.State == Neuterradise.App.SystemServices.Jobs.JobState.Succeeded) break;
                status.Text = UI.T("Banner.Progress." + (job.Stage is "Encoding" or "Finalizing" ? job.Stage : "Preparing"), "Preparing");
                progress.IsIndeterminate = job.ProgressTotal <= 0;
                if (job.ProgressTotal > 0) progress.Value = Math.Min(99, job.ProgressCompleted * 100d / job.ProgressTotal);
                await Task.Delay(250);
            }
            if (_closed) return;
            var ready = await new ProfileBannerOperations(_services.Catalog).ResolveRenditionAsync(profileId, candidate.MediaId);
            if (ready is null) throw new InvalidDataException("BANNER_NOT_READY");
            progress.IsIndeterminate = false;
            progress.Value = 100;
            status.Text = UI.T("Banner.Progress.Ready", "Ready");
            var snapshot = await LoadSubjectSnapshotAsync(profileId, _subjectGeneration);
            if (snapshot is not null && !_closed)
            {
                _subject = snapshot;
                RenderAll();
            }
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or ArgumentException)
        {
            if (closed) return;
            progress.IsIndeterminate = false;
            status.Text = UI.T("Banner.AddFailed", "Banner could not be prepared. Check the original and try again.");
            body.Children.Add(UI.Button(UI.T("Banner.Retry", "Retry"), async () => { Close(); await AddBannerAsync(profileId, candidate); }));
        }
    }
    /// <summary>
    /// Previews one Cover or Banner source without mutating the other role.
    /// Nothing is written until Save changes commits the preview; Cancel or Reset restores the committed source.
    /// </summary>
    private void SelectSource(
        bool banner,
        Guid assetId,
        bool videoFrame,
        long? timestamp,
        string? previewPath,
        double suggestedX,
        double suggestedY)
    {
        if (banner)
        {
            if (_additionalBannerSlotId is not null)
            {
                EditAdditionalBanner(value => value with { MediaId = assetId, FocusX = suggestedX, FocusY = suggestedY });
                return;
            }
            _bannerSource = ImageRef.FromPath(previewPath, 1600) ?? _bannerSource;
            _bannerVideoPath = _subject?.BannerCandidates
                .FirstOrDefault(candidate => candidate.MediaId == assetId)
                ?.PlaybackPath;
            _session.SelectBannerSource(assetId, suggestedX, suggestedY);
        }
        else
        {
            _coverSource = ImageRef.FromPath(previewPath, 800) ?? _coverSource;
            _session.SelectCoverSource(assetId, videoFrame, timestamp, suggestedX, suggestedY);
        }

    }
    private void AttachFraming(FrameworkElement? surface, bool banner)
    {
        if (surface is null)
        {
            return;
        }

        var active = banner ? _slot == PresentationSlots.ProfileBanner : _slot == PresentationSlots.ProfileCover;
        surface.Tag = banner ? "profile-banner-framing" : "profile-cover-framing";
        surface.IsHitTestVisible = active;
        if (!active)
        {
            return;
        }

        if (surface is Border border)
            border.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0));
        surface.PointerPressed -= FramingPointerPressed;
        surface.PointerMoved -= FramingPointerMoved;
        surface.PointerReleased -= FramingPointerReleased;
        surface.PointerCanceled -= FramingPointerReleased;
        surface.PointerCaptureLost -= FramingPointerReleased;
        surface.RemoveHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler(FramingPointerWheelChanged));
        surface.PointerPressed += FramingPointerPressed;
        surface.PointerMoved += FramingPointerMoved;
        surface.PointerReleased += FramingPointerReleased;
        surface.PointerCanceled += FramingPointerReleased;
        surface.PointerCaptureLost += FramingPointerReleased;
        surface.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler(FramingPointerWheelChanged), true);
    }

    private void OnCoverFramingSurfaceChanged(FrameworkElement? surface) => AttachFraming(surface, false);

    private void FramingPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not FrameworkElement surface || !e.GetCurrentPoint(surface).Properties.IsLeftButtonPressed) return;
        _dragging = surface.CapturePointer(e.Pointer);
        if (_dragging) _session.BeginEditGroup();
        _framingPointerId = _dragging ? e.Pointer.PointerId : null;
        _dragPoint = e.GetCurrentPoint(surface).Position;
        UpdateFramingFeedback();
        e.Handled = _dragging;
    }

    private void FramingPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging || _framingPointerId != e.Pointer.PointerId || sender is not FrameworkElement surface) return;
        var point = e.GetCurrentPoint(surface).Position;
        var deltaX = point.X - _dragPoint.X;
        var deltaY = point.Y - _dragPoint.Y;
        var banner = string.Equals(surface.Tag as string, "profile-banner-framing", StringComparison.Ordinal);
        if (banner)
        {
            var pan = _profilePreviewHeader.GetBannerPanDelta(deltaX, deltaY);
            EditFraming(true, null, pan.X, pan.Y);
        }
        else if (surface is CoverFrameView cover)
        {
            var pan = cover.FocalDeltaForDrag(deltaX, deltaY);
            EditFraming(false, null, pan.X, pan.Y);
        }
        _dragPoint = point;
        e.Handled = true;
    }

    private void FramingPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_framingPointerId != e.Pointer.PointerId) return;
        var wasDragging = _dragging;
        _dragging = false;
        _session.EndEditGroup();
        _framingPointerId = null;
        if (sender is FrameworkElement surface && wasDragging) surface.ReleasePointerCapture(e.Pointer);
        UpdateFramingFeedback();
    }

    private void FramingPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not FrameworkElement surface) return;
        var banner = string.Equals(surface.Tag as string, "profile-banner-framing", StringComparison.Ordinal);
        var zoom = banner ? _additionalBannerSlotId is not null ? ActiveBannerAppearance().Zoom
            : _session.ProfileWorking?.Overrides.BannerZoom ?? 1 : _session.ProfileWorking?.Overrides.Zoom ?? 1;
        EditFraming(banner, zoom + e.GetCurrentPoint(surface).Properties.MouseWheelDelta / 120.0 * 0.05, null, null);
        e.Handled = true;
    }

    private void EditFraming(bool banner, double? zoom, double? dx, double? dy)
    {
        if (_session.ProfileWorking is not { } working) return;
        _framingEdit = true;
        _framingTransformOnly = true;
        try
        {
            if (banner && _additionalBannerSlotId is not null)
            {
                var value = ActiveBannerAppearance();
                var next = value with
                {
                    Zoom = Math.Clamp(zoom ?? value.Zoom, 1, 2),
                    FocusX = Math.Clamp(value.FocusX + (dx ?? 0), 0, 1),
                    FocusY = Math.Clamp(value.FocusY + (dy ?? 0), 0, 1),
                };
                if (next != value) EditAdditionalBanner(_ => next);
            }
            else
            {
                var value = working.Overrides;
                var next = banner ? value with
                {
                    BannerZoom = Math.Clamp(zoom ?? value.BannerZoom, 1, 2),
                    BannerFocusX = Math.Clamp(value.BannerFocusX + (dx ?? 0), 0, 1),
                    BannerFocusY = Math.Clamp(value.BannerFocusY + (dy ?? 0), 0, 1),
                } : value with
                {
                    Zoom = Math.Clamp(zoom ?? value.Zoom, 1, 4),
                    CropX = Math.Clamp(value.CropX + (dx ?? 0), 0, 1),
                    CropY = Math.Clamp(value.CropY + (dy ?? 0), 0, 1),
                };
                if (next != value)
                {
                    if (banner) _session.EditBanner(_ => next);
                    else _session.EditCover(_ => next);
                }
            }
        }
        finally { _framingTransformOnly = _framingEdit = false; }
    }

    private void UpdateFramingFeedback()
    {
        if (_framingFeedback is null || _session.ProfileWorking?.Overrides is not { } appearance) return;
        var secondary = _framingFeedbackBanner && _additionalBannerSlotId is not null ? ActiveBannerAppearance() : null;
        var zoom = secondary?.Zoom ?? (_framingFeedbackBanner ? appearance.BannerZoom : appearance.Zoom);
        var x = secondary?.FocusX ?? (_framingFeedbackBanner ? appearance.BannerFocusX : appearance.CropX);
        var y = secondary?.FocusY ?? (_framingFeedbackBanner ? appearance.BannerFocusY : appearance.CropY);
        _framingFeedback.Text = $"{zoom:P0} · X {x:P0} · Y {y:P0}";
        if (_dragging) _framingFeedback.Text += " · " + UI.T("Customize.Media.Dragging", "Dragging");
    }

}
