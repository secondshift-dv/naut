using System.ComponentModel;
using System.IO;
using Microsoft.UI.Xaml;
using ToggleButton = Microsoft.UI.Xaml.Controls.Primitives.ToggleButton;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Neuterradise.App.Design.CoverFrames;
using Neuterradise.App.Design.ProfileLayouts;
using Neuterradise.App.Media;
using Neuterradise.App.Presentation;
using Neuterradise.App.Profiles;
using Neuterradise.App.Shell;
using Neuterradise.App.SystemServices.Resources;
using Neuterradise.App.SystemServices.Cache;
using Neuterradise.App.SystemServices.MediaTools;
using SkiaSharp;

namespace Neuterradise.App.Ui;

public sealed class InspectorPanel : IDisposable
{
    private readonly AppServices _services;
    private readonly MediaDetailViewModel _vm;
    private readonly Disposables _bag = new();
    private readonly StackPanel _tab = UI.V(8);
    private readonly Grid _preview = new() { Height = 200 };
    private readonly VariableWrap _imageControls = UI.Wrap(4);
    private readonly TextBlock _zoomText = UI.Text("100%", "caption");
    private readonly Button _animationButton;
    private CancellationTokenSource? _animation;
    private string? _previewIdentity;
    private readonly TextBlock _title = UI.Text(null, "body-strong", maxLines: 1);
    private readonly Dictionary<string, Button> _tabs = [];
    private readonly Button _favorite;
    private readonly Button _deleteMedia;
    private bool _deletingMedia;
    private readonly InspectorPhonePlan? _phone;

    public InspectorPanel(AppServices services, MediaDetailViewModel vm, Action close, PresentationContext context)
    {
        _services = services;
        _vm = vm;
        var theme = services.Presentation.ResolvePlan<ThemePlan>(PresentationSlots.Theme, PresentationContext.Global);
        _phone = theme.InspectorPhone;

        _imageControls.Children.Add(UI.IconButton("icon.action.chevron", UI.T("Inspector.ZoomOut", "Zoom out"), null, 28, _vm.ZoomOutCommand));
        _imageControls.Children.Add(_zoomText.Align(vertical: VerticalAlignment.Center));
        _imageControls.Children.Add(UI.IconButton("icon.action.add", UI.T("Inspector.ZoomIn", "Zoom in"), null, 28, _vm.ZoomInCommand));
        _imageControls.Children.Add(UI.Button(UI.T("Inspector.Fit", "Fit"), null, ButtonKind.Ghost, command: _vm.FitCommand));
        _imageControls.Children.Add(UI.Button(UI.T("Inspector.ActualSize", "Actual size"), null, ButtonKind.Ghost, command: _vm.ActualSizeCommand));
        _animationButton = UI.Button(UI.T("Inspector.PlayAnimation", "Play animation"), ToggleAnimation, ButtonKind.Ghost);
        _imageControls.Children.Add(_animationButton);

        var tabs = UI.Grid("auto", "*,*");
        tabs.ColumnSpacing = 4;
        foreach (var name in new[] { "Info", "People" })
        {
            var tabName = name;
            var button = UI.Button(TabLabel(name), () => _vm.SelectTabCommand.Execute(tabName), ButtonKind.Ghost);
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            _tabs.Add(name, button);
            tabs.Children.Add(button.At(0, tabs.Children.Count));
        }

        _favorite = UI.IconButton("icon.action.favorite", _vm.FavoriteToggleTooltip, null, 28, _vm.ToggleFavoriteCommand);
        var header = UI.Grid("auto", "*,auto",
            UI.V(2,
                UI.Text(UI.T("Inspector.Title", "Media info"), "micro", "textMuted"),
                _title).At(0, 0),
            UI.IconButton("icon.action.close", UI.T("Common.Close", "Close"), close, 28).At(0, 1));
        var previous = UI.IconButton("icon.action.back", UI.T("Common.Previous", "Previous"), null, 28, _vm.PreviousCommand);
        var next = UI.IconButton("icon.action.back", UI.T("Common.Next", "Next"), null, 28, _vm.NextCommand);
        if (next.Content is IconView nextIcon)
        {
            nextIcon.RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5);
            nextIcon.RenderTransform = new ScaleTransform { ScaleX = -1 };
        }
        var navigation = UI.Grid("auto", "*,auto",
            UI.H(4, previous, next).At(0, 0),
            _favorite.At(0, 1));
        _deleteMedia = UI.Button(
            UI.T("Inspector.MoveToTrash", "Delete media…"),
            () => _services.RunUserAction(
                ConfirmMoveToTrashAsync(),
                "Inspector.MoveToTrash",
                UI.T("Inspector.MoveToTrashFailed", "The media could not be moved to Trash.")),
            ButtonKind.Destructive,
            "icon.action.delete");
        _deleteMedia.HorizontalAlignment = HorizontalAlignment.Stretch;

        var previewFrame = UI.Surface(_preview, Material.Grounded, 10, 0);
        previewFrame.BorderBrush = ThemeRuntime.Current.Brush("borderSubtle");
        _imageControls.HorizontalAlignment = HorizontalAlignment.Center;
        View = _phone is not null
            ? BuildPhone(theme, header, previewFrame, navigation, tabs)
            : new Border
        {
            Child = UI.Grid("auto,auto,auto,auto,auto,auto,*", "*",
                header.Margin(12, 12, 12, 8).At(0),
                previewFrame.Margin(12, 0, 12, 6).At(1),
                _imageControls.Margin(12, 0, 12, 6).At(2),
                navigation.Margin(12, 0, 12, 8).At(3),
                tabs.Margin(12, 0, 12, 8).At(4),
                _deleteMedia.Margin(12, 0, 12, 8).At(5),
                UI.Scroll(_tab).Margin(12, 0, 12, 12).At(6)),
            Background = ThemeRuntime.Current.Brush("surface1"),
            BorderBrush = ThemeRuntime.Current.Brush("borderDefault"),
            BorderThickness = new Thickness(1, 0, 0, 0),
        };
        if (theme.Inspector is { } inspector && View is Border panel)
        {
            var palette = ThemeRuntime.Current;
            if (inspector.Background is { } background) panel.Background = palette.Brush(background);
            if (inspector.Border is { } border) panel.BorderBrush = palette.Brush(border);
            if (inspector.PreviewFill is { } fill) previewFrame.Background = palette.Brush(fill);
            if (inspector.PreviewBorder is { } previewBorder) previewFrame.BorderBrush = palette.Brush(previewBorder);
            if (inspector.PreviewRadius is { } radius) previewFrame.CornerRadius = new CornerRadius(radius);
        }
        View.SizeChanged += (_, args) => _preview.Height = theme.Inspector?.PreviewHeight(args.NewSize.Height) ?? (_phone is null
            ? Math.Clamp(args.NewSize.Height * 0.30, 64, 220)
            : Math.Clamp(args.NewSize.Height * 0.30, 100, 210));
        _preview.SizeChanged += (_, _) => UpdateImagePreviewTransform();
        _preview.IsTabStop = true;
        _preview.DoubleTapped += (_, args) =>
        {
            if (_imageControls.Visibility != Visibility.Visible) return;
            if (_vm.IsActualSize || Math.Abs(_vm.ZoomLevel - 1) > .001) _vm.Fit();
            else _vm.ActualSize();
            args.Handled = true;
        };
        _preview.KeyDown += (_, args) =>
        {
            var command = args.Key switch
            {
                Windows.System.VirtualKey.Left => _vm.PreviousCommand,
                Windows.System.VirtualKey.Right => _vm.NextCommand,
                _ => null,
            };
            if (command?.CanExecute(null) == true) { command.Execute(null); args.Handled = true; }
        };
        _preview.Tapped += (_, _) => _preview.Focus(FocusState.Pointer);
        View.Unloaded += (_, _) => StopAnimation();
        ReducedMotionAuthority.Changed += OnReducedMotionChanged;
        ResourceGovernor.Shared.Changed += OnPlaybackBudgetChanged;
        _bag.Add(Observe.Props(_vm, Render));
    }

    public FrameworkElement View { get; }

    private Border BuildPhone(ThemePlan themePlan, FrameworkElement header, Border previewFrame,
        FrameworkElement navigation, Grid tabs)
    {
        var phone = themePlan.InspectorPhone!;
        var theme = ThemeRuntime.Current;
        var camera = new Border
        {
            Width = 10, Height = 10, CornerRadius = new CornerRadius(5),
            BorderBrush = theme.Brush("#FF606172"), BorderThickness = new Thickness(1),
            Background = theme.Brush("#FF222537"),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new Border
            {
                Width = 4, Height = 4, CornerRadius = new CornerRadius(2),
                Background = theme.Brush("#FF566385"),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            },
        };
        var brand = new SkImageView
        {
            Source = ImageRef.FromPath(phone.BrandArtwork, 96, themePlan.ArtworkIdentity + ":inspector-brand"),
            Width = 50, Height = 19, PlaceholderToken = "transparent", IsHitTestVisible = false,
            Transform = MediaTransformState.Default with { Fit = "fit" },
        };
        var island = new Border
        {
            Width = 106, Height = 25, CornerRadius = new CornerRadius(13),
            Background = theme.Brush("#FF09080D"),
            Child = UI.H(12, camera, brand).Align(HorizontalAlignment.Center, VerticalAlignment.Center),
            HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 5, 0, 8),
            IsHitTestVisible = false,
        };

        // Reuse the real commands and tab selection. App icons are decoration, not a second action model.
        tabs.Children.Clear();
        var openLabel = UI.T("Inspector.Open", "Open with default app");
        var viewer = UI.Button(openLabel, null, ButtonKind.Ghost, command: _vm.OpenInDefaultAppCommand);
        var apps = UI.Grid("auto,auto", "*,*",
            PhoneApp(viewer, openLabel, "icon.media.image", "#FF6944AD", "#FFFFFFFF").At(0, 0),
            PhoneApp(_tabs["Info"], TabLabel("Info"), "icon.status.info", "#FF9855C5", "#FFFFFFFF").At(0, 1),
            PhoneApp(_tabs["People"], TabLabel("People"), "icon.profile.related", "#FFFF9B50", "#FF21152E").At(1, 0),
            PhoneApp(_deleteMedia, UI.T("Inspector.MoveToTrash", "Delete media"), "icon.action.delete", "#FFB83C62", "#FFFFFFFF").At(1, 1));
        apps.RowSpacing = 4;
        apps.ColumnSpacing = 6;

        previewFrame.CornerRadius = new CornerRadius(16);
        previewFrame.Background = theme.Brush("#FF110D1B");
        var summary = new Border
        {
            CornerRadius = new CornerRadius(16),
            Background = theme.Brush("surface2"),
            BorderBrush = theme.Brush("borderSubtle"), BorderThickness = new Thickness(1),
            Padding = new Thickness(10), Child = _tab,
        };
        var body = UI.V(8, previewFrame, _imageControls, navigation, apps, summary);
        var gesture = new Border
        {
            Width = 86, Height = 4, CornerRadius = new CornerRadius(2),
            Background = theme.Brush("textMuted"), Opacity = .75,
            Margin = new Thickness(0, 8, 0, 6), HorizontalAlignment = HorizontalAlignment.Center,
            IsHitTestVisible = false,
        };
        var screen = new Border
        {
            CornerRadius = new CornerRadius(25), Background = theme.Brush("canvas"),
            Padding = new Thickness(10, 4, 10, 3),
            Child = UI.Grid("auto,auto,*,auto", "*",
                island.At(0), header.Margin(0, 0, 0, 8).At(1),
                UI.Scroll(body).At(2), gesture.At(3)),
        };
        return new Border
        {
            Margin = new Thickness(8, 5, 8, 5),
            CornerRadius = new CornerRadius(32), Padding = new Thickness(5),
            BorderBrush = theme.Brush(phone.Rim), BorderThickness = new Thickness(2),
            Background = theme.Brush(phone.Bezel),
            Child = screen,
        };
    }

    private static string TabLabel(string name) => name == "People"
        ? UI.T("Breadcrumb.People", "People")
        : UI.T("SurfaceText.Info.170322A3", "Info");

    private static Button PhoneApp(Button button, string label, string icon, string fill, string ink)
    {
        var theme = ThemeRuntime.Current;
        var glyph = new Border
        {
            Width = 38, Height = 38, CornerRadius = new CornerRadius(11),
            Background = theme.Brush(fill),
            Child = new IconView(icon, 22, ink).Align(HorizontalAlignment.Center, VerticalAlignment.Center),
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        var caption = UI.Text(label, "caption", "textPrimary", 2);
        caption.TextAlignment = TextAlignment.Center;
        var content = UI.V(3, glyph, caption);
        content.HorizontalAlignment = HorizontalAlignment.Center;
        content.IsHitTestVisible = false;
        button.Content = content;
        button.MinHeight = 74;
        button.HorizontalAlignment = HorizontalAlignment.Stretch;
        button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, label);
        button.Tip(label);
        return button;
    }

    private void Render()
    {
        _title.Text = _vm.FileName;
        _title.Tip(_vm.FileName);
        _favorite.Tip(_vm.FavoriteToggleTooltip);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_favorite, _vm.FavoriteToggleTooltip);
        _deleteMedia.IsEnabled = _vm.CanMoveToTrash && !_deletingMedia;
        if (_favorite.Content is IconView favoriteIcon)
        {
            favoriteIcon.ColorToken = _vm.IsFavorite ? "#FF9A45" : "textMuted";
            favoriteIcon.Selected = _vm.IsFavorite;
        }
        foreach (var (name, button) in _tabs)
        {
            DetailLayout.Select(button, _vm.ActiveTab == name);
        }
        _zoomText.Text = _vm.ZoomText;

        var previewIdentity = string.Join("|", _vm.MediaType, _vm.PreviewFilePath, _vm.PresentationPreviewPath, _vm.HasHoverFile);
        if (!string.Equals(_previewIdentity, previewIdentity, StringComparison.Ordinal))
        {
            StopAnimation();
            _previewIdentity = previewIdentity;
            _preview.Children.Clear();
            if (_vm.PresentationPreviewPath is { } thumbnailPath)
            {
                _preview.Children.Add(new SkImageView
                {
                    Source = new ImageRef(thumbnailPath, 1200),
                    Transform = MediaTransformState.Default with { Fit = "fit" },
                    CornerRadiusValue = 10,
                    PlaceholderToken = "surface2",
                });
            }

            if (_preview.Children.Count == 0)
            {
                var icon = _vm.MediaType switch
                {
                    MediaType.Video => "icon.media.video",
                    MediaType.Model => "icon.media.model",
                    _ => "icon.media.image",
                };
                _preview.Children.Add(UI.Surface(UI.V(8,
                    new IconView(icon, 38, "textMuted").Align(HorizontalAlignment.Center),
                    UI.Text(_vm.FileName, "control", maxLines: 1).Align(HorizontalAlignment.Center),
                    UI.Text(UI.T("Inspector.PreviewUnavailable", "Preview unavailable"), "caption", "textMuted").Align(HorizontalAlignment.Center)), Material.Raised, 10, 16));
            }
        }

        UpdateImagePreviewTransform();
        _tab.Children.Clear();
        _tab.Children.Add(_vm.ActiveTab switch
        {
            "People" => DetailLayout.Heading(UI.T("Inspector.Guidance.People.Title", "People & associations"),
                UI.T("Inspector.Guidance.People.Detail", "Shows the owning Profile and other Profiles linked to or detected in this media."), "icon.profile.related"),
            _ => DetailLayout.Heading(UI.T("Inspector.Guidance.Summary.Title", "Media summary"),
                null, "icon.media.image"),
        });

        switch (_vm.ActiveTab)
        {
            case "People":
                if (_vm.IsPeopleLoading)
                {
                    _tab.Children.Add(UI.Text(UI.T("Inspector.LoadingPeople", "Loading people…"), "body-muted"));
                    break;
                }

                _tab.Children.Add(UI.Grid("auto", "*,auto",
                    Row(UI.T("Inspector.Owner", "Profile"), _vm.PrimaryProfileName).At(0, 0),
                    UI.Button(
                        UI.T("Common.Edit", "Edit"),
                        () => _services.RunUserAction(
                            OpenProfilePickerAsync(changePrimary: true),
                            "Inspector.ChangePrimaryProfile",
                            UI.T("Inspector.ProfilePickerFailed", "Profiles could not be loaded.")),
                        ButtonKind.Ghost).At(0, 1)));

                _tab.Children.Add(UI.Text(UI.T("Inspector.Associations", "Associations"), "body-strong").Margin(0, 8, 0, 0));
                foreach (var person in _vm.PeopleInMedia)
                {
                    _tab.Children.Add(UI.Grid("auto", "*,auto",
                        Row(person.DisplayName, MediaSurfaceText.AppearanceBasis(person.AppearanceBasis)).At(0, 0),
                        UI.IconButton(
                            "icon.action.delete",
                            UI.T("Inspector.RemoveAssociation", "Remove association"),
                            null,
                            26,
                            _vm.RemoveAssociationCommand,
                            (person.ProfileId, ProfileMediaRelation.Appears)).At(0, 1)));
                }
                foreach (var linked in _vm.LinkedProfiles)
                {
                    _tab.Children.Add(UI.Grid("auto", "*,auto",
                        Row(linked.DisplayName, UI.T("Inspector.ManualAssociation", "Associated")).At(0, 0),
                        UI.IconButton(
                            "icon.action.delete",
                            UI.T("Inspector.RemoveAssociation", "Remove association"),
                            null,
                            26,
                            _vm.RemoveAssociationCommand,
                            (linked.ProfileId, ProfileMediaRelation.Manual)).At(0, 1)));
                }
                _tab.Children.Add(UI.Button(
                    UI.T("Inspector.AddAssociation", "Add person association"),
                    () => _services.RunUserAction(
                        OpenProfilePickerAsync(changePrimary: false),
                        "Inspector.AddAssociation",
                        UI.T("Inspector.ProfilePickerFailed", "Profiles could not be loaded.")),
                    ButtonKind.Ghost,
                    "icon.action.add"));
                break;

            default:
                _tab.Children.Add(Row(UI.T("Inspector.FileName", "Filename"), _vm.FileName));
                _tab.Children.Add(Row(UI.T("Inspector.SourceFileName", "Source filename"), _vm.OriginalName));
                _tab.Children.Add(Row(UI.T("Inspector.Type", "Type"), MediaSurfaceText.Type(_vm.MediaType)));
                switch (_vm.Info)
                {
                    case ImageMediaInfo image:
                        _tab.Children.Add(Row(UI.T("Inspector.Format", "Format"), image.Format));
                        if (image.IsAnimated)
                            _tab.Children.Add(Row(UI.T("Inspector.Animation", "Animation"), UI.T("Common.Yes", "Yes")));
                        if (image.PixelWidth > 0 && image.PixelHeight > 0)
                        {
                            _tab.Children.Add(Row(UI.T("Inspector.Dimensions", "Dimensions"), $"{image.PixelWidth}×{image.PixelHeight}"));
                        }
                        break;
                    case VideoMediaInfo video:
                        _tab.Children.Add(Row(UI.T("Inspector.Format", "Format"), video.Container));
                        if (video.PixelWidth > 0 && video.PixelHeight > 0)
                        {
                            _tab.Children.Add(Row(UI.T("Inspector.Dimensions", "Dimensions"), $"{video.PixelWidth}×{video.PixelHeight}"));
                        }
                        if (video.Duration > TimeSpan.Zero)
                        {
                            _tab.Children.Add(Row(UI.T("Inspector.Duration", "Duration"), video.Duration.ToString(@"h\:mm\:ss")));
                        }
                        _tab.Children.Add(Row(
                            UI.T("Inspector.Codec", "Codec"),
                            string.Join(" · ", new[] { video.VideoCodec, video.AudioCodec }.Where(static value => !string.IsNullOrWhiteSpace(value)))));
                        break;
                    case ModelMediaInfo model:
                        _tab.Children.Add(Row(UI.T("Inspector.Format", "Format"), model.Format));
                        var preparation = model.FigurePreparation switch
                        {
                            ModelFigurePreparation.Ready => UI.T("Inspector.Figure.Ready", "Prepared"),
                            ModelFigurePreparation.Pending => UI.T("Inspector.Figure.Pending", "Not prepared yet"),
                            ModelFigurePreparation.NeedsRepair => UI.T("Inspector.Figure.Repair", "Needs repair"),
                            ModelFigurePreparation.Failed => UI.T("Inspector.Figure.Failed", "Preparation failed"),
                            ModelFigurePreparation.DependenciesMissing => UI.T("Inspector.Figure.Dependencies", "Required components unavailable"),
                            _ => UI.T("Inspector.Figure.Unsupported", "Not supported for this format"),
                        };
                        _tab.Children.Add(Row(UI.T("Inspector.Figure", "3D Figure"), preparation));
                        if (model.MeshCount is { } meshes)
                        {
                            _tab.Children.Add(Row(UI.T("Inspector.Meshes", "Meshes"), meshes.ToString(System.Globalization.CultureInfo.CurrentCulture)));
                        }
                        if (model.MaterialCount is { } materials)
                        {
                            _tab.Children.Add(Row(UI.T("Inspector.Materials", "Materials"), materials.ToString(System.Globalization.CultureInfo.CurrentCulture)));
                        }
                        break;
                }
                _tab.Children.Add(Row(UI.T("Inspector.Size", "Size"), _vm.ByteLengthText));
                _tab.Children.Add(Row(UI.T("Inspector.Added", "Added"), _vm.AddedToLibraryAtText));
                _tab.Children.Add(Row(UI.T("Inspector.Favorite", "Favorite"), _vm.IsFavorite ? UI.T("Common.Yes", "Yes") : UI.T("Common.No", "No")));
                _tab.Children.Add(Row(UI.T("Inspector.Status", "Status"), _vm.StatusText));
                if (_vm.Detail is { } detail)
                {
                    if (!string.IsNullOrWhiteSpace(detail.CurrentLibraryLocation))
                        _tab.Children.Add(Row(UI.T("Inspector.Field.VaultLocationCurrent", "Vault location"), detail.CurrentLibraryLocation));
                    if (!string.IsNullOrWhiteSpace(detail.TargetLibraryLocation))
                        _tab.Children.Add(Row(UI.T("Inspector.Field.PendingTargetLocation", "Pending location"), detail.TargetLibraryLocation));
                }
                if (_vm.HasActionFeedback)
                {
                    _tab.Children.Add(UI.WrappedText(MediaSurfaceText.InspectorFeedback(_vm.ActionFeedbackMessage), "caption", "accent"));
                }
                break;
        }
    }

    private async Task ConfirmMoveToTrashAsync()
    {
        if (_deletingMedia || !_vm.CanMoveToTrash) return;
        var mediaId = _vm.MediaId;
        var name = _vm.FileName;
        if (!await _services.ConfirmAsync(
                UI.T("Inspector.MoveToTrashTitle", "Move media to Trash?"),
                UI.F("Inspector.MoveToTrashBody", "Move {0} to Trash? It will be removed from Profile links and Cover, Banner and Figure selections. Its Face data stays with the recoverable media record. Restore it from Settings → Trash Bin within 30 days.", name),
                UI.T("Inspector.MoveToTrash", "Delete media…"),
                destructive: true).ConfigureAwait(true))
            return;
        if (_vm.MediaId != mediaId || !_vm.CanMoveToTrash || _deletingMedia) return;
        _deletingMedia = true;
        _deleteMedia.IsEnabled = false;
        try
        {
            await _vm.MoveToTrashAsync().ConfigureAwait(true);
        }
        finally
        {
            _deletingMedia = false;
            _deleteMedia.IsEnabled = _vm.CanMoveToTrash;
        }
    }

    private async Task OpenProfilePickerAsync(bool changePrimary)
    {
        IReadOnlyList<ProfilePickerItem> candidates = await _vm
            .GetProfilePickerCandidatesAsync(_vm.OwnerProfile?.ProfileId)
            .ConfigureAwait(true);

        if (!changePrimary && _vm.PeopleInMedia.Count > 0)
        {
            var existing = _vm.PeopleInMedia.Select(person => person.ProfileId).ToHashSet();
            candidates = candidates.Where(candidate => !existing.Contains(candidate.ProfileId)).ToArray();
        }

        var request = new ProfilePickerOverlayRequest(
            candidates,
            picked =>
            {
                if (changePrimary)
                {
                    _vm.ChangePrimaryProfileCommand.Execute(picked.ProfileId);
                }
                else
                {
                    _vm.AddAssociationCommand.Execute((picked.ProfileId, ProfileMediaRelation.Appears));
                }
            },
            title: changePrimary
                ? UI.T("Inspector.ChangePrimaryProfile", "Change primary Profile")
                : UI.T("Inspector.AddAssociation", "Add person association"),
            prompt: changePrimary
                ? UI.T("Inspector.ChangePrimaryProfilePrompt", "Choose the new primary Profile for this media item:")
                : UI.T("Inspector.AddAssociationPrompt", "Choose a Profile that appears in this media item:"));

        _services.Overlay.Push(request);
    }

    private void UpdateImagePreviewTransform()
    {
        var image = _preview.Children.OfType<SkImageView>().FirstOrDefault();
        _imageControls.Visibility = _vm.MediaType == MediaType.Image && image is not null
            ? Visibility.Visible : Visibility.Collapsed;
        var animated = _vm.Info is ImageMediaInfo { IsAnimated: true, Format: "JPEG XL" } && _vm.PreviewFilePath is not null;
        _animationButton.Visibility = animated ? Visibility.Visible : Visibility.Collapsed;
        _animationButton.IsEnabled = animated && CanPlayAnimation;
        if (_vm.MediaType == MediaType.Image && image is not null)
        {
            ApplyImagePreviewTransform(image);
        }
    }

    private void ToggleAnimation()
    {
        if (_animation is not null)
        {
            StopAnimation();
            return;
        }
        if (!CanPlayAnimation || _vm.PreviewFilePath is not { } path
            || _preview.Children.OfType<SkImageView>().FirstOrDefault() is not { } image)
            return;

        var playback = new CancellationTokenSource();
        _animation = playback;
        _animationButton.Content = UI.T("Inspector.StopAnimation", "Stop animation");
        _services.RunUserAction(PlayAnimationAsync(path, image, playback),
            "Inspector.PlayAnimation", UI.T("Inspector.AnimationUnavailable", "This animation could not be played."));
    }

    private async Task PlayAnimationAsync(string path, SkImageView surface, CancellationTokenSource playback)
    {
        var token = playback.Token;
        try
        {
            JpegXlImage image;
            using (ResourceGovernor.Shared.EnterForegroundDiskWork())
                image = await Task.Run(() => JpegXlDecoder.Decode(path, 384, 384, readAnimation: true, token), token);
            if (!image.Info.Animated || image.Frames.Count < 2)
                throw new InvalidDataException("JPEG XL did not contain a playable animation.");

            for (uint loop = 0; image.Info.LoopCount == 0 || loop < image.Info.LoopCount; loop++)
            {
                foreach (var frame in image.Frames)
                {
                    token.ThrowIfCancellationRequested();
                    using var bitmap = TargetSizeDecoder.CreateRgbaBitmap(image.Width, image.Height, frame.Rgba);
                    surface.SetAnimationFrame(SKImage.FromBitmap(bitmap));
                    await Task.Delay(frame.Duration < TimeSpan.FromMilliseconds(20)
                        ? TimeSpan.FromMilliseconds(20) : frame.Duration, token);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        finally
        {
            if (ReferenceEquals(_animation, playback)) StopAnimation();
            playback.Dispose();
        }
    }

    private void OnReducedMotionChanged(object? sender, EventArgs args)
    {
        if (!CanPlayAnimation) StopAnimation();
        UpdateImagePreviewTransform();
    }

    private static bool CanPlayAnimation => !ReducedMotionAuthority.IsReduced && ResourceGovernor.Shared.IsPrimaryVideoAllowed;

    private void OnPlaybackBudgetChanged(object? sender, EventArgs args) =>
        UiDispatch.Run(() =>
        {
            if (View.IsLoaded) OnReducedMotionChanged(sender, args);
        });

    private void StopAnimation()
    {
        if (_animation is not { } playback) return;
        _animation = null;
        playback.Cancel();
        _preview.Children.OfType<SkImageView>().FirstOrDefault()?.SetAnimationFrame(null);
        _animationButton.Content = UI.T("Inspector.PlayAnimation", "Play animation");
    }

    private void ApplyImagePreviewTransform(SkImageView image)
    {
        var scale = _vm.IsActualSize ? GetActualImageScale() : _vm.ZoomLevel;
        image.Transform = MediaTransformState.Default with
        {
            Fit = "fit",
            Zoom = Math.Max(1.0, scale),
        };

        image.RenderTransform = scale < 1.0
            ? new ScaleTransform { ScaleX = scale, ScaleY = scale }
            : null;
        image.RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5);
    }

    private double GetActualImageScale()
    {
        if (_vm.Info is not ImageMediaInfo image || image.PixelWidth <= 0 || image.PixelHeight <= 0)
        {
            return 1.0;
        }

        var slotWidth = _preview.ActualWidth > 1 ? _preview.ActualWidth : 360.0;
        var slotHeight = _preview.ActualHeight > 1 ? _preview.ActualHeight : 260.0;
        var fittedScale = Math.Min(slotWidth / image.PixelWidth, slotHeight / image.PixelHeight);
        return fittedScale > 0 ? 1.0 / fittedScale : 1.0;
    }

    private static FrameworkElement Row(string label, string? value) =>
        DetailLayout.Property(label, value);

    public void Dispose()
    {
        ReducedMotionAuthority.Changed -= OnReducedMotionChanged;
        ResourceGovernor.Shared.Changed -= OnPlaybackBudgetChanged;
        StopAnimation();
        _bag.Dispose();
    }
}
