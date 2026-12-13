using System.Windows.Input;
using Neuterradise.App.Ui.Figure;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Neuterradise.App.Design.ProfileLayouts;
using Neuterradise.App.Media;
using Neuterradise.App.Presentation;
using Neuterradise.App.Profiles;

namespace Neuterradise.App.Ui;

/// <summary>
/// Stable visual authority for the Profile header. Profile and Customization feed the same
/// layout, Cover, Banner and appearance state into this view so preview and committed rendering
/// cannot drift into separate implementations.
/// </summary>
public sealed record ProfileHeaderViewState(
    ProfileLayoutDefinition Layout,
    ImageRef? CoverSource,
    string? BannerVideoPath,
    ProfileAppearanceOverrides Appearance,
    FramePlan Frame,
    Func<FrameworkElement> IdentityFactory,
    bool ReducedMotion,
    PresentationContext? Context = null,
    FrameworkElement? FigureView = null,
    double FigureSize = 300,
    IReadOnlyList<ProfileTagAssignment>? Tags = null,
    Func<FrameworkElement>? DetailsFactory = null, ImageRef? BannerPoster = null,
    bool IndependentModules = false, ArtworkPlan? BannerArtwork = null,
    MediaResourceAuthority? BannerAuthority = null, Guid? BannerPrimaryMediaId = null, bool FocusedBanner = false, MediaTransformState? FocusedTransform = null, EffectPlan? FocusedEffect = null, bool Paper = false, FigurePresentationPlan? FigurePresentation = null,
    MediaAperturePlan? BannerAperture = null, ComponentVisualStyle? TagStyle = null);

public static class ProfileIdentityView
{
    internal static FrameworkElement ArrangeTools(ProfileToolsPresentationPlan? plan, IReadOnlyDictionary<string, Button> buttons)
    {
        if (plan is null) return new VariableWrap(8, buttons.Values.Cast<UIElement>().ToArray());
        Panel panel = plan.Orientation == "column" ? UI.V(plan.Spacing) : new VariableWrap(plan.Spacing);
        var overflow = UI.V(plan.Spacing);
        foreach (var id in plan.OrderedActions())
        {
            if (!buttons.TryGetValue(id, out var button)) continue;
            if (plan.Styles?.ContainsKey(id) == true && plan.StyleFor(id) is { } local)
                ThemeRuntime.Current.SetButtonScope(button, local);
            if (plan.Hidden.Contains(id, StringComparer.Ordinal))
            {
                overflow.Children.Add(button);
                continue;
            }
            if (plan.IconOnly.Contains(id, StringComparer.Ordinal) && button.Content is Panel content
                && content.Children.OfType<IconView>().FirstOrDefault() is { } icon)
            {
                content.Children.Remove(icon);
                button.Content = icon;
                button.Tip(Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(button));
            }
            panel.Children.Add(button);
        }
        if (overflow.Children.Count > 0)
        {
            var label = UI.T("SurfaceText.More.actions.3E0C81A7", "More actions");
            var more = UI.IconButton("icon.action.more", label, null);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(more, label);
            var scroll = UI.Scroll(overflow);
            scroll.MaxHeight = 400;
            var flyout = new Flyout { Content = scroll };
            foreach (var button in overflow.Children.OfType<Button>()) button.Click += (_, _) => flyout.Hide();
            more.Flyout = flyout;
            panel.Children.Add(more);
            if (plan.Style is { } overflowStyle) ThemeRuntime.Current.SetButtonScope(overflow, overflowStyle);
        }
        if (plan.Style is { } style) ThemeRuntime.Current.SetButtonScope(panel, style);
        return panel;
    }

    internal static FrameworkElement? PreviewTools(ProfileToolsPresentationPlan? plan, bool showMedia)
    {
        if (plan is null) return null;
        var buttons = new Dictionary<string, Button>(StringComparer.Ordinal)
        {
            ["back"] = UI.Button(UI.T("Common.Back", "Back"), kind: ButtonKind.Ghost, icon: "icon.action.back"),
            ["edit"] = UI.Button(UI.T("Profile.Edit", "Edit details"), icon: "icon.action.edit"),
            ["private-note"] = UI.Button(UI.T("Profile.PrivateNote", "Private note"), icon: "icon.action.note"),
            ["add-media"] = UI.Button(UI.T("Profile.AddMedia", "Add media"), kind: ButtonKind.Primary, icon: "icon.media.add"),
            ["open-folder"] = UI.Button(UI.T("Profile.OpenFolder", "Open folder"), kind: ButtonKind.Ghost, icon: "icon.action.open-folder"),
        };
        if (showMedia) buttons["jump-media"] = UI.Button(UI.T("Profile.JumpToMedia", "Go to Media"), kind: ButtonKind.Ghost, icon: "icon.navigation.gallery");
        return ArrangeTools(plan, buttons);
    }
    public static FrameworkElement Create(
        string name, string? category, IReadOnlyList<string> tags, int? rating, bool isFavorite,
        ProfileLayoutIdentityAlignment alignment, Action<int>? onRating = null, ICommand? favoriteCommand = null,
        string? favoriteTooltip = null,
        FrameworkElement? actions = null, FrameworkElement? status = null,
        IReadOnlyList<ProfileTagAssignment>? assignedTags = null, bool showTags = true, bool paper = false,
        IReadOnlyDictionary<string, ComponentVisualStyle>? visuals = null, IdentityPresentationPlan? presentation = null)
    {
        var nameStyle = visuals?.GetValueOrDefault("name");
        var categoryStyle = visuals?.GetValueOrDefault("category");
        var nameView = UI.Text(name, "hero", paper ? "accent" : null, maxLines: 2).Tip(name);
        if (nameStyle is not null)
            ThemeRuntime.Current.ApplyType(nameView, "hero", nameStyle.TextColor ?? (paper ? "textAccent" : null), nameStyle.TextSize,
                nameStyle.TextWeight, nameStyle.FontRole);
        nameView.TextAlignment = alignment switch
        {
            ProfileLayoutIdentityAlignment.Center => TextAlignment.Center,
            ProfileLayoutIdentityAlignment.Right => TextAlignment.Right,
            _ => TextAlignment.Left,
        };
        TextBlock[] nameStrokes = [];
        FrameworkElement nameElement = nameView;
        if (nameStyle?.OutlineColor is { } outline)
            nameElement = UI.OutlinedText(nameView, "hero", outline, nameStyle.OutlineWidth ?? 1, 1, out nameStrokes,
                nameStyle.TextSize, nameStyle.TextWeight, nameStyle.FontRole);
        var taxonomy = new VariableWrap(6);
        if (!string.IsNullOrWhiteSpace(category))
        {
            var categoryView = UI.Text(category, "micro", "textPrimary");
            if (categoryStyle is not null)
                ThemeRuntime.Current.ApplyType(categoryView, "micro", categoryStyle.TextColor ?? "textPrimary", categoryStyle.TextSize,
                    categoryStyle.TextWeight, categoryStyle.FontRole);
            FrameworkElement categoryElement = categoryView;
            if (categoryStyle?.OutlineColor is { } categoryOutline)
                categoryElement = UI.OutlinedText(categoryView, "micro", categoryOutline, categoryStyle.OutlineWidth ?? 1, 1, out _,
                    categoryStyle.TextSize, categoryStyle.TextWeight, categoryStyle.FontRole);
            var categoryChip = new Border
            {
                Child = categoryElement,
                Padding = new Thickness(7, 2, 7, 2),
                CornerRadius = new CornerRadius(5),
                BorderBrush = ThemeRuntime.Current.Brush("borderDefault"),
                BorderThickness = new Thickness(1),
                Background = ThemeRuntime.Current.Brush("transparent"),
                VerticalAlignment = VerticalAlignment.Center,
            };
            UI.ApplyComponentChrome(categoryChip, categoryStyle);
            taxonomy.Children.Add(categoryChip);
        }

        if (showTags && assignedTags is { Count: > 0 })
            taxonomy.Children.Add(TagCapsules.Create(assignedTags, style: visuals?.GetValueOrDefault("tagChip")));
        var ratingStyle = visuals?.GetValueOrDefault("rating");
        var favoriteStyle = visuals?.GetValueOrDefault("favorite");
        var stars = UI.H(3);
        for (var i = 1; i <= 5; i++)
        {
            if (onRating is null)
            {
                var glyph = new IconView("icon.profile.rating", 18,
                    (rating ?? 0) >= i ? "warning" : "textMuted") { Selected = (rating ?? 0) >= i };
                glyph.ApplyComponentStyle(ratingStyle, 18);
                stars.Children.Add(glyph);
                continue;
            }

            var value = i;
            var star = UI.IconButton("icon.profile.rating", UI.F("Profile.RateN", "Rate {0} of 5", value), () => onRating(value), 28);
            ((IconView)star.Content).ColorToken = (rating ?? 0) >= value ? "warning" : "textMuted";
            ((IconView)star.Content).Selected = (rating ?? 0) >= value;
            if (ratingStyle is not null)
                ((IconView)star.Content).ApplyComponentStyle(ratingStyle, ((IconView)star.Content).Width);
            stars.Children.Add(star);
        }

        FrameworkElement favorite;
        if (favoriteCommand is null)
        {
            favorite = new IconView("icon.profile.favorite", 20, isFavorite ? "danger" : "textMuted") { Selected = isFavorite };
        }
        else
        {
            var favoriteButton = UI.IconButton("icon.profile.favorite", favoriteTooltip ?? UI.T("Card.Favorite", "Favorite"), null, 32, favoriteCommand);
            ((IconView)favoriteButton.Content).ColorToken = isFavorite ? "danger" : "textMuted";
            ((IconView)favoriteButton.Content).Selected = isFavorite;
            favorite = favoriteButton;
        }
        if (favoriteStyle is not null)
        {
            var glyph = favorite is Button button ? (IconView)button.Content : (IconView)favorite;
            glyph.ApplyComponentStyle(favoriteStyle, glyph.Width);
        }
        stars.VerticalAlignment = VerticalAlignment.Center;
        favorite.VerticalAlignment = VerticalAlignment.Center;
        var stackedPreferences = presentation?.Preferences == "column";
        var preferences = stackedPreferences ? UI.V(4, stars, favorite) : UI.H(10, stars, favorite);
        stars.Visibility = !paper && onRating is null && rating is not > 0 ? Visibility.Collapsed : Visibility.Visible;
        favorite.Visibility = !paper && favoriteCommand is null && !isFavorite ? Visibility.Collapsed : Visibility.Visible;
        preferences.Visibility = stars.Visibility == Visibility.Collapsed && favorite.Visibility == Visibility.Collapsed
            ? Visibility.Collapsed : Visibility.Visible;
        taxonomy.Visibility = taxonomy.Children.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        var nameFirst = presentation?.Order switch
        {
            "name-first" => true,
            "category-first" => false,
            _ => paper,
        };
        var spacing = presentation?.Spacing ?? (paper ? 6 : 8);
        var content = nameFirst ? UI.V(spacing, nameElement, taxonomy, preferences, actions, status)
            : UI.V(spacing, taxonomy, nameElement, preferences, actions, status);
        content.SizeChanged += (_, args) =>
        {
            var size = nameStyle?.TextSize ?? ThemeRuntime.Current.TypeStyle("hero").Size;
            if (nameStyle is not null)
            {
                var compact = args.NewSize.Width < 420 ? Math.Min(28, size) : nameStyle.TextSize;
                ThemeRuntime.Current.ApplyType(nameView, "hero", nameStyle.TextColor ?? (paper ? "textAccent" : null),
                    compact, nameStyle.TextWeight, nameStyle.FontRole);
                foreach (var stroke in nameStrokes)
                    ThemeRuntime.Current.ApplyType(stroke, "hero", nameStyle.OutlineColor, compact, nameStyle.TextWeight, nameStyle.FontRole);
            }
            else nameView.FontSize = args.NewSize.Width < 420 ? Math.Min(28, size) : size;
        };
        if (alignment == ProfileLayoutIdentityAlignment.Center)
        {
            nameView.TextAlignment = TextAlignment.Center;
            taxonomy.HorizontalAlignment = HorizontalAlignment.Center;
            preferences.HorizontalAlignment = HorizontalAlignment.Center;
            if (actions is not null) actions.HorizontalAlignment = HorizontalAlignment.Center;
            content.HorizontalAlignment = HorizontalAlignment.Center;
        }
        else if (alignment == ProfileLayoutIdentityAlignment.Right)
        {
            nameView.TextAlignment = TextAlignment.Right;
            taxonomy.HorizontalAlignment = HorizontalAlignment.Right;
            preferences.HorizontalAlignment = HorizontalAlignment.Right;
            if (actions is not null) actions.HorizontalAlignment = HorizontalAlignment.Right;
            content.HorizontalAlignment = HorizontalAlignment.Right;
        }
        if (stackedPreferences)
        {
            stars.HorizontalAlignment = favorite.HorizontalAlignment = alignment switch
            {
                ProfileLayoutIdentityAlignment.Center => HorizontalAlignment.Center,
                ProfileLayoutIdentityAlignment.Right => HorizontalAlignment.Right,
                _ => HorizontalAlignment.Left,
            };
        }
        var panel = new Border
        {
            Child = content, Padding = new Thickness(presentation?.Padding ?? 12),
            VerticalAlignment = VerticalAlignment.Center,
            Background = ThemeRuntime.Current.Brush(paper ? "transparent" : "canvas"),
            BorderBrush = ThemeRuntime.Current.Brush("borderSubtle"),
            BorderThickness = presentation?.BorderWidth is { } borderWidth ? new Thickness(borderWidth)
                : paper ? new Thickness(0) : new Thickness(0, 0, 0, 1),
            CornerRadius = new CornerRadius(presentation?.Radius ?? 0),
        };
        if (presentation is { } authored && (authored.Background is not null || authored.Border is not null))
            ThemeRuntime.Current.TrackThemeElement(panel, element =>
            {
                var theme = ThemeRuntime.Current;
                if (authored.Background is { } background) element.Background = theme.ScopedBrush(element, background);
                if (authored.Border is { } border) element.BorderBrush = theme.ScopedBrush(element, border);
            });
        return panel;
    }
}

internal sealed class ProfileBannerFrame : Border
{
    private double _defaultHeight;
    private bool _sceneGeometry;

    public void SetDefaultHeight(double height)
    {
        _defaultHeight = height;
        Height = _sceneGeometry ? double.NaN : height;
    }

    public void UseSceneGeometry(bool enabled)
    {
        _sceneGeometry = enabled;
        Height = enabled ? double.NaN : _defaultHeight;
    }
}

public sealed class ProfileHeaderView : Grid, IDisposable
{
    private readonly ProfileBannerFrame _bannerFrame = new();
    private readonly Grid _bannerRegion = new();
    private readonly SkImageView _bannerPoster = new() { PlaceholderToken = "surface1" };
    private readonly Border _bannerScrim = new() { IsHitTestVisible = false };
    private readonly Border _bannerFramingSurface = new()
    {
        Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0)),
        IsHitTestVisible = false,
    };
    private readonly ContentControl _identityHost = new();
    private readonly ContentControl _tagOverlay = new()
    {
        HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
        IsHitTestVisible = false,
    };
    private readonly ContentControl _detailsHost = new();
    private readonly ContentControl _figureRegion = new()
    {
        HorizontalContentAlignment = HorizontalAlignment.Stretch,
        VerticalContentAlignment = VerticalAlignment.Stretch,
    };
    private readonly SkVideoView _bannerVideo = new()
    {
        Visibility = Visibility.Collapsed,
    };
    private readonly Grid _primaryBannerMedia = new();
    private readonly AnimationViewport _primaryBannerViewport;
    private readonly PrimaryBannerEffect _primaryBannerEffect;
    private readonly FrameworkElement _bannerEffect;
    private readonly EffectView _focusedMediaEffect;
    private ArtworkCompositionView? _artwork;
    private ProfileHeaderViewState? _state;
    private int _identityLayoutBucket = -1;
    private double _geometryWidth = -1;
    private bool _active = true;
    private bool _disposed;
    private CoverFrameView? _coverView;

    public event Action<FrameworkElement?>? CoverFramingSurfaceChanged;
    public FrameworkElement? CoverFramingSurface => _coverView;
    public FrameworkElement BannerFramingSurface => _bannerFramingSurface;
    public FrameworkElement? BannerModule => _bannerFrame.Visibility == Visibility.Visible ? _bannerFrame : null;
    public FrameworkElement? CoverModule => _coverView?.Align(HorizontalAlignment.Center, VerticalAlignment.Center);

    public void RefreshDetails()
    {
        if (_state?.Layout.Id == "chronicle" && _state.DetailsFactory is { } details)
            _detailsHost.Content = details();
    }

    public (double X, double Y) GetBannerPanDelta(double deltaX, double deltaY)
    {
        if (!_primaryBannerMedia.IsLoaded || _primaryBannerMedia.ActualWidth <= 0
            || _primaryBannerMedia.ActualHeight <= 0) return (0, 0);
        var transform = _bannerFramingSurface.TransformToVisual(_primaryBannerMedia);
        var origin = transform.TransformPoint(new Windows.Foundation.Point(0, 0));
        var end = transform.TransformPoint(new Windows.Foundation.Point(deltaX, deltaY));
        var x = end.X - origin.X;
        var y = end.Y - origin.Y;
        return _bannerVideo.Visibility == Visibility.Visible && _bannerVideo.HasFrame
            ? _bannerVideo.FocalDeltaForDrag(x, y)
            : _bannerPoster.FocalDeltaForDrag(x, y);
    }

    public void UpdateBannerTransform(ProfileAppearanceOverrides appearance, MediaTransformState? focusedTransform)
    {
        if (_state is not { FocusedBanner: true } state) return;
        _state = state with { Appearance = appearance, FocusedTransform = focusedTransform };
        ApplyBannerTransform();
    }

    public void UpdateFraming(ProfileAppearanceOverrides appearance)
    {
        if (_state is null) return;
        _state = _state with { Appearance = appearance };
        _artwork?.UpdateSlotAppearance(appearance);
        UpdateBannerMediaEffect();
        if (_coverView is not null) _coverView.Transform = MediaTransformState.FromCover(appearance);
        ApplyBannerTransform();
        PresentationEffects.RefreshTree(_bannerRegion);
    }

    public void UpdateFocusedBanner(MediaTransformState transform, EffectPlan? effect)
    {
        if (_state is not { FocusedBanner: true } state) return;
        _state = state with { FocusedTransform = transform, FocusedEffect = effect };
        UpdateBannerMediaEffect();
        ApplyBannerTransform();
        PresentationEffects.RefreshTree(_bannerRegion);
    }

    public ProfileHeaderView()
    {
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        _primaryBannerViewport = new(_primaryBannerMedia, UpdateBannerState);
        _primaryBannerMedia.Loaded += (_, _) => { _primaryBannerViewport.Attach(); UpdateBannerState(); };
        _primaryBannerMedia.Unloaded += (_, _) =>
        {
            _primaryBannerViewport.Detach();
            DispatcherQueue?.TryEnqueue(() => { if (!_disposed && !_primaryBannerMedia.IsLoaded) PauseBanner(); });
        };
        _primaryBannerMedia.SizeChanged += (_, _) => UpdateBannerState();
        _primaryBannerMedia.Children.Add(_bannerPoster);
        _primaryBannerMedia.Children.Add(_bannerVideo);
        _primaryBannerEffect = new PrimaryBannerEffect(_primaryBannerMedia);
        _bannerVideo.FrameReady += () => _bannerVideo.Visibility = Visibility.Visible;
        _bannerVideo.Failed += () => _bannerVideo.Visibility = Visibility.Collapsed;
        _bannerEffect = PresentationEffects.View(PresentationSlots.BannerEffect,
            () => _state?.Context is { } context && context.Profile is { } profile
                ? context with { Profile = profile with { Overrides = _state.Appearance } } : PresentationContext.Global);
        _focusedMediaEffect = PresentationEffects.View(PresentationSlots.BannerEffect, () => PresentationContext.Global,
            preview: () => _state?.FocusedEffect);
        PresentationEffects.SetActivityScope(_bannerRegion, () => _active);
        ComposeBanner(null);
        _bannerRegion.Background = ThemeRuntime.Current.Brush("transparent");

        Loaded += (_, _) =>
        {
            if (_disposed) return;
            Neuterradise.App.SystemServices.Resources.ResourceGovernor.Shared.Changed += OnGovernorChanged;
            UpdateBannerState();
        };
        Unloaded += (_, _) =>
        {
            Neuterradise.App.SystemServices.Resources.ResourceGovernor.Shared.Changed -= OnGovernorChanged;
            // Customize can detach and reattach this header in one dispatcher turn. An Unloaded
            // callback from the old host must not stop a decoder already resumed by the new host.
            DispatcherQueue?.TryEnqueue(() =>
            {
                if (!_disposed && !IsLoaded) ClearBanner();
            });
        };
        _bannerFrame.Loaded += (_, _) => UpdateBannerState();
        _bannerFrame.Unloaded += (_, _) => DispatcherQueue?.TryEnqueue(() =>
        {
            if (!_disposed && !_bannerFrame.IsLoaded) ClearBanner();
        });
        _bannerFrame.Child = _bannerRegion;
        Grid.SetColumnSpan(_bannerFrame, 2);
        Children.Add(_bannerFrame);
        Grid.SetRow(_identityHost, 1);
        Grid.SetColumnSpan(_identityHost, 2);
        Children.Add(_identityHost);
        SizeChanged += (_, _) =>
        {
            var width = ActualWidth > 0 ? ActualWidth : 1200;
            // Height changes are an output of this geometry, never a new responsive input.
            if (Math.Abs(width - _geometryWidth) < 1) return;
            ApplyGeometry(IdentityLayoutBucket(width) != _identityLayoutBucket);
        };
    }
    private void ComposeBanner(ArtworkPlan? plan)
    {
        _artwork?.SetActive(false);
        _bannerRegion.Children.Clear();
        SurfaceComposer.Detach(_primaryBannerMedia);
        SurfaceComposer.Detach(_bannerEffect);
        SurfaceComposer.Detach(_bannerScrim);
        if (plan is null)
        {
            _artwork = null;
            _bannerRegion.Children.Add(_primaryBannerMedia);
            _bannerRegion.Children.Add(_bannerEffect);
            _bannerRegion.Children.Add(_bannerScrim);
        }
        else
        {
            _artwork = new ArtworkCompositionView(plan, role => role switch
            {
                "artwork" => _primaryBannerMedia,
                "scrim" => _bannerScrim,
                "effect" => _bannerEffect,
                _ => null,
            });
            _artwork.SetActive(_active);
            _bannerRegion.Children.Add(_artwork);
        }
        _bannerRegion.Children.Add(_bannerFramingSurface);
        _bannerRegion.Children.Add(_tagOverlay);
    }

    public void Apply(ProfileHeaderViewState state, bool rebuildIdentity = true)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(state);

        var previousState = _state;
        var identityAppearanceChanged = previousState?.Frame != state.Frame
            || previousState?.Appearance != state.Appearance;
        var figureChanged = !ReferenceEquals(previousState?.FigureView, state.FigureView);
        var figureGeometryChanged = previousState?.FigurePresentation != state.FigurePresentation;
        var layoutChanged = previousState is null || previousState.Layout != state.Layout
            || previousState.IndependentModules != state.IndependentModules
            || previousState.FocusedBanner != state.FocusedBanner || previousState.Paper != state.Paper;
        if (layoutChanged)
        {
            SurfaceComposer.Detach(_bannerFrame);
            _bannerFrame.UseSceneGeometry(false);
            if (!state.IndependentModules)
            {
                Children.Insert(0, _bannerFrame);
            }
        }
        if (figureChanged && previousState?.FigureView is ProfileFigureView previous)
        {
            previous.SetActive(false);
        }

        _state = state;
        if (previousState?.BannerArtwork != state.BannerArtwork) ComposeBanner(state.BannerArtwork);
        _artwork?.SetBannerContext(state.BannerAuthority, state.Context?.ProfileId, state.BannerVideoPath, state.BannerPrimaryMediaId, state.Appearance);
        _bannerPoster.Aperture = state.FocusedBanner ? null : state.BannerAperture;
        _bannerVideo.Aperture = state.FocusedBanner ? null : state.BannerAperture;
        _bannerPoster.Source = state.BannerPoster;
        UpdateBannerMediaEffect();
        PresentationEffects.RefreshTree(_bannerRegion);
        if (layoutChanged || figureChanged || figureGeometryChanged)
        {
            _identityLayoutBucket = -1;
        }

        Visibility = Visibility.Visible;
        var width = ActualWidth > 0 ? ActualWidth : 1200;
        ApplyGeometry(rebuildIdentity
            || identityAppearanceChanged
            || layoutChanged
            || figureChanged
            || figureGeometryChanged
            || IdentityLayoutBucket(width) != _identityLayoutBucket);
    }

    private void UpdateBannerMediaEffect()
    {
        var state = _state;
        _primaryBannerEffect.Update(state?.FocusedTransform is null ? state?.Appearance : null);
        if (state?.FocusedTransform is not null && state.FocusedEffect is not null)
        {
            if (!_primaryBannerMedia.Children.Contains(_focusedMediaEffect))
                _primaryBannerMedia.Children.Add(_focusedMediaEffect);
            _focusedMediaEffect.Refresh();
        }
        else _primaryBannerMedia.Children.Remove(_focusedMediaEffect);
    }

    public void SetActive(bool active)
    {
        if (_disposed)
        {
            return;
        }

        var changed = _active != active;
        _active = active;
        _artwork?.SetActive(active);
        _figureRegion.Visibility = active && _state?.FigureView is not null
            ? Visibility.Visible : Visibility.Collapsed;

        // Always forward the requested state. A retained Figure lease may have been temporarily
        // hidden by an XAML reparent without changing the header's logical active flag.
        if (_state?.FigureView is ProfileFigureView figure) figure.SetActive(active);
        if (changed) UpdateBannerState();
    }

    public void Clear()
    {
        if (_disposed)
        {
            return;
        }

        if (_state?.FigureView is ProfileFigureView figure) figure.SetActive(false);
        _state = null;
        _bannerPoster.Aperture = null;
        _bannerVideo.Aperture = null;
        UpdateBannerMediaEffect();
        ComposeBanner(null);
        _figureRegion.Content = null;
        _figureRegion.Visibility = Visibility.Collapsed;
        _identityHost.Content = null;
        _bannerFrame.Visibility = Visibility.Collapsed;
        ClearBanner();
    }

    private void ApplyGeometry(bool rebuildIdentity = false)
    {
        if (_state is not { } state)
        {
            return;
        }

        var layout = state.Layout;
        var theme = ThemeRuntime.Current;
        var width = ActualWidth > 0 ? ActualWidth : 1200;
        _geometryWidth = width;
        var pagePadding = UI.PagePadding(width);
        var height = layout.Height switch
        {
            ProfileLayoutHeight.Low => 180.0,
            ProfileLayoutHeight.Medium => 240.0,
            _ => 300.0,
        };
        if (width < 960)
        {
            height *= 0.8;
        }
        height = Math.Min(height, width < 960 ? 180.0 : width < 1200 ? 220.0 : 280.0);

        var showBanner = (state.IndependentModules || layout.BannerMode != ProfileLayoutBannerMode.None)
            && (!string.IsNullOrWhiteSpace(state.BannerVideoPath) || state.BannerPoster is not null || ((state.Paper || state.FocusedBanner) && state.BannerArtwork is not null));
        _tagOverlay.Visibility = showBanner && !state.IndependentModules && layout.Id == "portrait" ? Visibility.Visible : Visibility.Collapsed;
        _tagOverlay.Margin = new Thickness(pagePadding, 16, pagePadding, 16);
        _tagOverlay.MaxWidth = CanOverlayFigure(layout, showBanner, state.FigureView is not null, width)
            ? Math.Max(0, width * 0.5 - pagePadding * 2)
            : Math.Max(0, width - pagePadding * 2);
        _tagOverlay.Content = state.FocusedBanner ? null : TagCapsules.Create(state.Tags ?? [], width < 600 ? 2 : 4, state.TagStyle);
        var wideSplit = !state.IndependentModules && showBanner && layout.BannerMode == ProfileLayoutBannerMode.Split && width >= 960;
        var splitBannerOnLeft = layout.Id != "split-right";

        _bannerFrame.Visibility = showBanner ? Visibility.Visible : Visibility.Collapsed;
        _bannerFrame.Width = double.NaN;
        _bannerFrame.HorizontalAlignment = HorizontalAlignment.Stretch;
        _bannerFrame.VerticalAlignment = VerticalAlignment.Stretch;
        _identityHost.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        _identityHost.VerticalContentAlignment = wideSplit ? VerticalAlignment.Center : VerticalAlignment.Stretch;

        if (wideSplit)
        {
            RowDefinitions[1].Height = new GridLength(0);
            Grid.SetRow(_bannerFrame, 0);
            Grid.SetColumn(_bannerFrame, splitBannerOnLeft ? 0 : 1);
            Grid.SetColumnSpan(_bannerFrame, 1);
            Grid.SetRow(_identityHost, 0);
            Grid.SetColumn(_identityHost, splitBannerOnLeft ? 1 : 0);
            Grid.SetColumnSpan(_identityHost, 1);

            _bannerFrame.Height = double.NaN;
            _bannerFrame.MinHeight = height;
            _identityHost.MinHeight = height;
            _bannerFrame.Margin = splitBannerOnLeft
                ? new Thickness(pagePadding, 12, 6, 8)
                : new Thickness(6, 12, pagePadding, 8);
            _bannerFrame.CornerRadius = new CornerRadius(theme.Tokens.Number("radiusHero", 20));
        }
        else
        {
            RowDefinitions[1].Height = GridLength.Auto;
            Grid.SetRow(_bannerFrame, 0);
            Grid.SetColumn(_bannerFrame, 0);
            Grid.SetColumnSpan(_bannerFrame, 2);
            Grid.SetRow(_identityHost, 1);
            Grid.SetColumn(_identityHost, 0);
            Grid.SetColumnSpan(_identityHost, 2);

            _bannerFrame.MinHeight = 0;
            _identityHost.MinHeight = 0;
            _bannerFrame.SetDefaultHeight(showBanner ? (state.Paper && state.IndependentModules ? double.NaN : height) : 0);
            var contained = layout.BannerMode == ProfileLayoutBannerMode.Contained
                || (layout.BannerMode == ProfileLayoutBannerMode.Split && width < 960);
            _bannerFrame.Margin = contained && !state.IndependentModules
                ? new Thickness(pagePadding, 12, pagePadding, 0)
                : new Thickness(0);
            _bannerFrame.CornerRadius = new CornerRadius(
                contained ? theme.Tokens.Number("radiusHero", 20) : 0);
        }
        var scrimAlpha = layout.Overlay switch
        {
            ProfileLayoutOverlay.Soft => 0.45,
            ProfileLayoutOverlay.Medium => 0.7,
            _ => 0.9,
        };
        var scrim = new LinearGradientBrush
        {
            StartPoint = new Windows.Foundation.Point(0.5, layout.Fade == ProfileLayoutFade.Full ? 0 : 1),
            EndPoint = new Windows.Foundation.Point(0.5, 0.2),
        };
        var scrimColor = theme.Color("heroScrimStrong");
        scrim.GradientStops.Add(new GradientStop
        {
            Color = Windows.UI.Color.FromArgb(
                (byte)Math.Clamp(scrimColor.A * scrimAlpha, 0, 255),
                scrimColor.R,
                scrimColor.G,
                scrimColor.B),
            Offset = 0,
        });
        scrim.GradientStops.Add(new GradientStop
        {
            Color = Windows.UI.Color.FromArgb(0, scrimColor.R, scrimColor.G, scrimColor.B),
            Offset = 1,
        });
        _bannerScrim.Background = scrim;
        _bannerScrim.Visibility = layout.Fade == ProfileLayoutFade.None
            ? Visibility.Collapsed
            : Visibility.Visible;

        if (state.IndependentModules || state.BannerArtwork is not null) _bannerFrame.CornerRadius = new CornerRadius(0);
        if (state.FocusedBanner)
        {
            _tagOverlay.Visibility = Visibility.Collapsed;
            _identityHost.Visibility = Visibility.Collapsed;
            _identityHost.Content = null;
            _detailsHost.Content = null;
            _figureRegion.Content = null;
            _coverView = null;
            RowDefinitions[0].Height = new GridLength(1, GridUnitType.Star);
            RowDefinitions[1].Height = new GridLength(0);
            _bannerFrame.Margin = new Thickness(0);
            _bannerFrame.Height = double.NaN;
            _bannerFrame.MinHeight = 0;
            _bannerFrame.CornerRadius = new CornerRadius(0);
        }
        else
        {
            _identityHost.Visibility = Visibility.Visible;
            RowDefinitions[0].Height = GridLength.Auto;
            if (rebuildIdentity) UpdateIdentity(width);
            if (!state.IndependentModules && state.FigureView is not null && state.FigurePresentation is { Width: not null } figurePlan)
            {
                var available = wideSplit ? width * 0.5 : width;
                _figureRegion.MaxWidth = figurePlan.FitWidth(available, UI.PagePadding(available),
                    available >= 960 || CanOverlayFigure(layout, showBanner, true, width));
            }
        }
        ApplyBannerTransform();
        UpdateBannerState();
    }

    private void UpdateIdentity(double width)
    {
        if (_state is not { } state)
        {
            return;
        }

        var layout = state.Layout;
        if (_detailsHost.Parent is Panel oldDetailsParent) oldDetailsParent.Children.Remove(_detailsHost);
        if (layout.Id != "chronicle") _detailsHost.Content = null;
        // Reflow the same native Figure host instead of multiplying viewports.
        if (_figureRegion.Parent is Panel oldParent) oldParent.Children.Remove(_figureRegion);
        Grid.SetRowSpan(_figureRegion, 1);
        Grid.SetColumnSpan(_figureRegion, 1);
        RowDefinitions[1].MinHeight = 0;
        _figureRegion.Content = state.FigureView;
        if (state.FigureView is ProfileFigureView figure) figure.SetActive(_active);
        _figureRegion.Visibility = _active && state.FigureView is not null
            ? Visibility.Visible : Visibility.Collapsed;
        var coverSize = layout.CoverSize switch
        {
            ProfileLayoutCoverSize.Small => 80.0,
            ProfileLayoutCoverSize.Medium => 104.0,
            ProfileLayoutCoverSize.Large => 132.0,
            _ => 160.0,
        };
        if (width < 960)
        {
            coverSize *= 0.8;
        }

        CoverFrameView? coverVisual = null;
        if (state.IndependentModules || layout.CoverPlacement != ProfileLayoutCoverPlacement.None)
        {
            coverVisual = state.IndependentModules ? _coverView ?? new CoverFrameView() : new CoverFrameView();
            coverVisual.Source = state.CoverSource;
            coverVisual.Transform = MediaTransformState.FromCover(state.Appearance);
            coverVisual.Plan = state.Frame;
            coverVisual.Appearance = CardDataFactory.AppearanceFor(state.Appearance, state.Frame, state.ReducedMotion) with
            {
                DetailLevel = layout.CoverDetailLevel,
            };
            coverVisual.FrameMode = layout.CoverDetailLevel == Design.CoverFrames.CoverFrameDetailLevel.Hidden
                ? "none"
                : layout.CoverDetailLevel == Design.CoverFrames.CoverFrameDetailLevel.Compact ? "lite" : "full";
            if (!state.Paper || !ReferenceEquals(coverVisual, _coverView))
                coverVisual.Width = coverVisual.Height = coverSize;
        }
        _coverView = coverVisual;
        CoverFramingSurfaceChanged?.Invoke(coverVisual);
        FrameworkElement? cover = coverVisual;
        var identity = state.IdentityFactory()
            ?? throw new InvalidOperationException("Profile identity factory returned no visual.");
        if (state.IndependentModules)
        {
            _identityHost.Content = identity;
            _identityLayoutBucket = IdentityLayoutBucket(width);
            return;
        }
        var hasBanner = layout.BannerMode != ProfileLayoutBannerMode.None
            && (!string.IsNullOrWhiteSpace(state.BannerVideoPath) || state.BannerPoster is not null);
        var overlap = hasBanner && layout.CoverPlacement is
            ProfileLayoutCoverPlacement.BottomLeftOverlap or ProfileLayoutCoverPlacement.BottomCenterOverlap;
        var center = layout.CoverPlacement is
                ProfileLayoutCoverPlacement.BottomCenterOverlap or ProfileLayoutCoverPlacement.InlineCenter
            || layout.IdentityAlignment == ProfileLayoutIdentityAlignment.Center;
        var coverRight = layout.CoverPlacement == ProfileLayoutCoverPlacement.Right;

        FrameworkElement band;
        if (cover is null)
        {
            band = identity;
        }
        else if (center || width < 520)
        {
            band = UI.V(8, cover.Align(HorizontalAlignment.Center), identity);
            identity.HorizontalAlignment = HorizontalAlignment.Center;
        }
        else
        {
            var grid = UI.Grid("auto", coverRight ? "*,auto" : "auto,*");
            grid.Children.Add(cover.Margin(coverRight ? 12 : 0, 0, coverRight ? 0 : 12, 0)
                .At(0, coverRight ? 1 : 0));
            grid.Children.Add(identity.Align(vertical: VerticalAlignment.Bottom)
                .At(0, coverRight ? 0 : 1));
            band = grid;
        }

        var wideSplit = hasBanner && layout.BannerMode == ProfileLayoutBannerMode.Split && width >= 960;
        var identityWidth = wideSplit ? width * 0.5 : width;
        if (state.FigureView is not null)
        {
            var figureWidth = Math.Min(Math.Max(1, identityWidth - 2 * UI.PagePadding(identityWidth)),
                Math.Clamp(identityWidth * 0.3, 240, Math.Clamp(state.FigureSize, 240, 300)));
            if (state.FigurePresentation is { Width: not null } figurePlan)
                figureWidth = figurePlan.FitWidth(identityWidth, UI.PagePadding(identityWidth), identityWidth >= 960);
            _figureRegion.Height = state.FigurePresentation?.Height ?? figureWidth + (identityWidth < 760 ? 24 : 48);
            // A native child has no intrinsic XAML size. Auto width lets its retained scene or
            // Thumbnail become the next measure input, feeding header reflow back into itself.
            _figureRegion.Width = state.FigurePresentation?.Width ?? figureWidth;
            _figureRegion.MaxWidth = state.FigurePresentation?.Width is not null ? figureWidth : 360;
            _figureRegion.HorizontalAlignment = HorizontalAlignment.Center;
            _figureRegion.Margin = new Thickness(0);
            var bannerFigureOverlay = CanOverlayFigure(layout, hasBanner, true, width);
            if (bannerFigureOverlay)
            {
                // Figure and actions must occupy disjoint grid columns even while Figure spans
                // both Banner and identity rows. A full-width identity host can cover the
                // native viewport despite the Figure itself having a bounded width.
                Grid.SetColumnSpan(_identityHost, 1);
                var top = Math.Max(0, _bannerFrame.Height - _figureRegion.Height * 0.62);
                RowDefinitions[1].MinHeight = Math.Max(0,
                    top + _figureRegion.Height - _bannerFrame.Height) + 16;
                Grid.SetRow(_figureRegion, 0);
                Grid.SetRowSpan(_figureRegion, 2);
                Grid.SetColumn(_figureRegion, 1);
                _figureRegion.HorizontalAlignment = HorizontalAlignment.Right;
                _figureRegion.VerticalAlignment = VerticalAlignment.Top;
                _figureRegion.Margin = new Thickness(0, top, UI.PagePadding(identityWidth), 0);
                Children.Add(_figureRegion);
            }
            else if (identityWidth >= 960)
            {
                var composition = UI.Grid("auto", "*,auto");
                composition.ColumnSpacing = 16;
                if (layout.Id == "chronicle" && state.DetailsFactory is not null)
                {
                    _detailsHost.Content = state.DetailsFactory();
                    AlignChronicleDetails(identityWidth - 2 * UI.PagePadding(identityWidth) - figureWidth - 16);
                    band = UI.V(12, band, _detailsHost);
                }
                composition.Children.Add(band.Align(vertical: layout.Id == "chronicle"
                    ? VerticalAlignment.Bottom : VerticalAlignment.Stretch).At(0, 0));
                composition.Children.Add(_figureRegion.Align(vertical: layout.Id == "chronicle"
                    ? VerticalAlignment.Bottom : VerticalAlignment.Center).At(0, 1));
                band = composition;
            }
            else
            {
                if (layout.Id == "chronicle" && state.DetailsFactory is not null)
                {
                    _detailsHost.Content = state.DetailsFactory();
                    AlignChronicleDetails(identityWidth - 2 * UI.PagePadding(identityWidth));
                    band = UI.V(12, band, _detailsHost, _figureRegion);
                }
                else
                {
                    band = UI.V(8, band, _figureRegion);
                }
            }
        }
        if (state.FigureView is null && layout.Id == "chronicle" && state.DetailsFactory is not null)
        {
            _detailsHost.Content = state.DetailsFactory();
            AlignChronicleDetails(identityWidth - 2 * UI.PagePadding(identityWidth));
            band = UI.V(12, band, _detailsHost);
        }
        var padding = UI.PagePadding(identityWidth);
        if (wideSplit)
        {
            var bannerOnLeft = layout.Id != "split-right";
            band.Margin = bannerOnLeft
                ? new Thickness(12, 16, 24, 16)
                : new Thickness(24, 16, 12, 16);
            band.MaxWidth = 720;
            band.VerticalAlignment = VerticalAlignment.Center;
        }
        else
        {
            band.Margin = new Thickness(padding, overlap ? -coverSize * 0.45 : 10, padding, 8);
            if (CanOverlayFigure(layout, hasBanner, state.FigureView is not null, width))
            {
                band.MaxWidth = Math.Max(1, width * 0.5 - padding * 2);
                band.HorizontalAlignment = HorizontalAlignment.Stretch;
            }
            else
            {
                band.MaxWidth = layout.ContentWidth == ProfileLayoutContentWidth.Wide ? 1440 : 1000;
                band.HorizontalAlignment = HorizontalAlignment.Center;
            }
        }
        _identityHost.Content = band;
        _identityLayoutBucket = IdentityLayoutBucket(width);
    }

    private static bool CanOverlayFigure(ProfileLayoutDefinition layout, bool hasBanner, bool hasFigure, double width) =>
        hasFigure && hasBanner && width >= 960 && layout.BannerMode != ProfileLayoutBannerMode.Split
        && layout.CoverPlacement == ProfileLayoutCoverPlacement.BottomLeftOverlap
        && layout.IdentityAlignment == ProfileLayoutIdentityAlignment.Left;

    private void AlignChronicleDetails(double identityRegionWidth)
    {
        // The paired panels share the axis of the Cover/name column, not the full Profile.
        _detailsHost.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        _detailsHost.HorizontalAlignment = HorizontalAlignment.Center;
        _detailsHost.Width = Math.Min(600, Math.Max(1, identityRegionWidth));
    }

    private static int IdentityLayoutBucket(double width) =>
        width < 520 ? 0
        : width < 640 ? 1
        : width < 760 ? 2
        : width < 960 ? 3
        : width < 1200 ? 4
        : width < 1280 ? 5
        : width < 1520 ? 6
        : 7;

    private void UpdateBannerState()
    {
        if (_disposed) return;
        if (_state is not { } state || string.IsNullOrWhiteSpace(state.BannerVideoPath))
        {
            ClearBanner();
            return;
        }

        if (!_active || state.ReducedMotion || !_primaryBannerViewport.IsVisible()
            || (!state.IndependentModules && state.Layout.BannerMode == ProfileLayoutBannerMode.None)
            || !Neuterradise.App.SystemServices.Resources.ResourceGovernor.Shared.IsPrimaryVideoAllowed)
        {
            PauseBanner();
            return;
        }

        // Unload already retires a detached frame after the reparent window has closed.
        if (state.IndependentModules && !_bannerFrame.IsLoaded) return;

        PlayBanner(state.BannerVideoPath);
    }

    private void OnGovernorChanged(object? sender, EventArgs args) => UiDispatch.Run(() =>
    {
        if (!_disposed) UpdateBannerState();
    });

    private void PlayBanner(string path)
    {
        if (!string.Equals(_bannerVideo.SourcePath, path, StringComparison.OrdinalIgnoreCase))
            _bannerVideo.Visibility = Visibility.Collapsed;
        _bannerVideo.SetActive(true);
        _bannerVideo.Play(path, loop: true);
        _bannerVideo.Visibility = _bannerVideo.HasFrame ? Visibility.Visible : Visibility.Collapsed;
    }

    private void PauseBanner()
    {
        _bannerVideo.SetActive(false);
        _bannerVideo.Visibility = Visibility.Collapsed;
    }

    private void ClearBanner()
    {
        _bannerVideo.Stop();
        _bannerVideo.Visibility = Visibility.Collapsed;
    }

    private void ApplyBannerTransform()
    {
        if (_state is not { } state)
        {
            return;
        }

        var transform = state.FocusedTransform ?? MediaTransformState.FromBanner(state.Appearance);
        _bannerVideo.SetPresentation(transform);
        _bannerPoster.Transform = transform;
    }
    public new void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Neuterradise.App.SystemServices.Resources.ResourceGovernor.Shared.Changed -= OnGovernorChanged;
        _active = false;
        if (_state?.FigureView is ProfileFigureView figure) figure.SetActive(false);
        _state = null;
        _figureRegion.Content = null;
        _identityHost.Content = null;
        _detailsHost.Content = null;
        _artwork?.SetActive(false);
        _primaryBannerViewport.Detach();
        _bannerVideo.Dispose();
        _bannerPoster.Source = null;
        _bannerRegion.Children.Clear();
    }
}
