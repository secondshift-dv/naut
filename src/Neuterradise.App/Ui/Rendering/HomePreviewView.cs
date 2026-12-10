using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Neuterradise.App.Media;
using Neuterradise.App.Presentation;

namespace Neuterradise.App.Ui;

/// <summary>
/// Read-only Home presentation preview. It consumes the same compiled Home plans and real Profile
/// presentation data as the live surface; it owns no presentation state and writes nothing.
/// </summary>
public sealed class HomePreviewView : Grid
{
    private readonly bool _compact;
    private readonly bool _showRecently;
    private readonly CardData? _data;
    private readonly HomeLayoutPlan _layout;
    private readonly SpotlightPlan _spotlight;

    public HomePreviewView(
        HomeLayoutPlan layout,
        BackdropPlan backdropPlan,
        SpotlightPlan spotlight,
        CardData? data,
        bool compact, bool showRecently = true)
    {
        _layout = layout;
        _spotlight = spotlight;
        _data = data;
        _compact = compact;
        _showRecently = showRecently;
        Background = ThemeRuntime.Current.Brush("canvas");
        IsHitTestVisible = false;
        MinHeight = compact ? 118 : 340;

        var backdrop = new BackdropView
        {
            Plan = backdropPlan,
            IsSurfaceActive = !compact,
            AmbientImagePath = data?.Banner?.Path ?? data?.Cover?.Path,
        };
        if (layout.ViewportStage && layout.Surface is { } stage)
        {
            var view = new Grid { Width = 1000, Height = 1000 / stage.CanvasAspect };
            backdrop.StageAspect = stage.CanvasAspect;
            Children.Add(backdrop);
            view.Children.Add(SurfaceComposer.Build(stage, id => id == "featured" ? BuildHero()
                : BuildRail(layout.Rails.FirstOrDefault(r => r.Id == id) ?? new HomeRailPlan(id, true, "compact", 3)), 1000));
            Children.Add(new Viewbox { Stretch = Microsoft.UI.Xaml.Media.Stretch.Uniform, Child = view });
            return;
        }
        Children.Add(backdrop);

        if (layout.Surface is { } surface)
        {
            FrameworkElement? Region(string id) => id == "featured" ? BuildHero()
                : id == "activity" && !_showRecently ? null : BuildRail(
                HomeRailPolicy.Resolve(layout).FirstOrDefault(r => r.Id == id) ?? new HomeRailPlan(id, true, "compact", 3));
            var content = SurfaceComposer.Build(surface, Region, 1000);
            if (surface.Modular) Children.Add(content);
            else
            {
                content.Width = 1000;
                Children.Add(new Viewbox { Stretch = Microsoft.UI.Xaml.Media.Stretch.Uniform, Child = content });
            }
            return;
        }

        var composition = new Grid { MinHeight = MinHeight };
        var heroShare = Math.Clamp(layout.HeroFraction, 0.32, 0.52);
        composition.RowDefinitions.Add(new RowDefinition
        {
            Height = new GridLength(heroShare, GridUnitType.Star),
        });
        composition.RowDefinitions.Add(new RowDefinition
        {
            Height = new GridLength(1 - heroShare, GridUnitType.Star),
        });
        Children.Add(composition);

        composition.Children.Add(BuildHero().At(0, 0));
        composition.Children.Add(BuildRails().At(1, 0));
    }
    private FrameworkElement BuildHero()
    {
        var theme = ThemeRuntime.Current;
        var geometry = _spotlight.GeometryFor(_compact ? 720 : 1000, _layout.HeroPlacement);
        var split = geometry is SpotlightGeometry.ArtworkLeft or SpotlightGeometry.IdentityLeft;
        var stacked = geometry is SpotlightGeometry.ArtworkAbove or SpotlightGeometry.IdentityAbove;
        var separated = split || stacked;
        var image = new SkImageView
        {
            Source = _data?.Banner ?? _data?.Cover,
            Transform = _data?.Banner is not null
                ? _data.BannerTransform
                : _data?.CoverTransform ?? MediaTransformState.Default,
            PlaceholderToken = "surface2",
            Aperture = _spotlight.Aperture,
            Height = _compact ? 138 : 260,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            IsHitTestVisible = false,
        };
        FrameworkElement artwork = _spotlight.Artwork is { } plan ? PreviewArtwork(plan, image) : image;
        var identity = _data is null ? EmptyHero() : BuildIdentity(_data, _spotlight.Surface is null && !separated);
        if (_spotlight.Surface is { } surface)
        {
            artwork.Height = double.NaN;
            var pagination = UI.Text("01 / 02", "micro", "textSecondary");
            return SurfaceComposer.Build(surface, id => id switch
            {
                "artwork" => artwork,
                "identity" => identity,
                "pagination" when _spotlight.Pagination != "none" => pagination,
                _ => null,
            }, _compact ? 480 : 1000);
        }
        var footer = UI.V(_compact ? 3 : 8, identity);
        footer.VerticalAlignment = separated ? VerticalAlignment.Center : VerticalAlignment.Stretch;
        if (_spotlight.Pagination != "none")
        {
            footer.Children.Add(UI.Text(
                "?  01 / 02  ?", "micro", separated ? "textSecondary" : "onHeroSecondary")
                .Align(HorizontalAlignment.Right));
        }
        var footerPanel = new Border
        {
            Child = footer,
            Background = theme.Brush(separated ? "surface2" : "transparent"),
            BorderBrush = theme.Brush(separated ? "borderSubtle" : "transparent"),
            BorderThickness = new Thickness(separated ? 1 : 0),
            Padding = new Thickness(_compact ? 8 : 18),
            VerticalAlignment = separated ? VerticalAlignment.Stretch : VerticalAlignment.Bottom,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };

        FrameworkElement composition;
        if (split)
        {
            var identityFirst = geometry == SpotlightGeometry.IdentityLeft;
            var identityShare = _spotlight.IdentityShare;
            var first = identityFirst ? identityShare : 1 - identityShare;
            var splitGrid = new Grid();
            splitGrid.ColumnDefinitions.Add(new ColumnDefinition
                { Width = new GridLength(first, GridUnitType.Star) });
            splitGrid.ColumnDefinitions.Add(new ColumnDefinition
                { Width = new GridLength(1 - first, GridUnitType.Star) });
            splitGrid.Children.Add(artwork.At(0, identityFirst ? 1 : 0));
            splitGrid.Children.Add(footerPanel.At(0, identityFirst ? 0 : 1));
            composition = splitGrid;
        }
        else if (stacked)
        {
            var identityFirst = geometry == SpotlightGeometry.IdentityAbove;
            var stackGrid = new Grid();
            stackGrid.RowDefinitions.Add(new RowDefinition
                { Height = identityFirst ? GridLength.Auto : new GridLength(1, GridUnitType.Star) });
            stackGrid.RowDefinitions.Add(new RowDefinition
                { Height = identityFirst ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
            stackGrid.Children.Add(artwork.At(identityFirst ? 1 : 0, 0));
            stackGrid.Children.Add(footerPanel.At(identityFirst ? 0 : 1, 0));
            composition = stackGrid;
        }
        else
        {
            var layer = new Grid();
            layer.Children.Add(artwork);
            var strength = Math.Clamp(_spotlight.ScrimStrength, 0, 1);
            var bottomShade = new LinearGradientBrush
            {
                StartPoint = new Windows.Foundation.Point(0.5, 1),
                EndPoint = new Windows.Foundation.Point(0.5, 0),
            };
            var shade = theme.Color("heroScrimStrong");
            bottomShade.GradientStops.Add(new GradientStop
            {
                Color = Windows.UI.Color.FromArgb(
                    (byte)Math.Clamp(shade.A * strength * 0.82, 0, 255),
                    shade.R, shade.G, shade.B),
                Offset = 0,
            });
            bottomShade.GradientStops.Add(new GradientStop
            {
                Color = Windows.UI.Color.FromArgb(0, shade.R, shade.G, shade.B),
                Offset = 0.58,
            });
            bottomShade.GradientStops.Add(new GradientStop
            {
                Color = Windows.UI.Color.FromArgb(0, shade.R, shade.G, shade.B),
                Offset = 1,
            });
            if (_spotlight.Artwork is null) layer.Children.Add(new Border
            {
                Background = bottomShade,
                IsHitTestVisible = false,
            });
            layer.Children.Add(footerPanel);
            composition = layer;
        }
        return new Border
        {
            Child = composition,
            CornerRadius = new CornerRadius(
                _layout.HeroPlacement == "inset" ? (_compact ? 6 : 12) : 0),
            Margin = _layout.HeroPlacement == "inset"
                ? new Thickness(_compact ? 5 : 12, _compact ? 4 : 10,
                    _compact ? 5 : 12, 0)
                : new Thickness(0),
            BorderBrush = _layout.HeroPlacement == "inset"
                ? theme.Brush("borderSubtle")
                : theme.Brush("transparent"),
            BorderThickness = new Thickness(_layout.HeroPlacement == "inset" ? 1 : 0),
        };
    }

    private FrameworkElement PreviewArtwork(ArtworkPlan plan, SkImageView image)
    {
        var height = image.Height;
        image.Height = double.NaN;
        var media = new Grid { Children = { image } };
        var artwork = new ArtworkCompositionView(plan, role => role switch
        {
            "artwork" => media,
            "scrim" => HomeSurface.ArtworkScrim(_spotlight.ScrimStrength),
            "effect" when _data is { } data => PresentationEffects.View(PresentationSlots.BannerEffect,
                () => new PresentationContext("home", data.ProfileId)),
            _ => null,
        }) { Height = height };
        return artwork;
    }

    private FrameworkElement EmptyHero()
    {
        return UI.Text(
                UI.T("Customize.NoSample", "Add a Profile to see a live preview here."),
                _compact ? "micro" : "body-muted", "textSecondary", 2)
            .Align(HorizontalAlignment.Left, VerticalAlignment.Center);
    }

    private FrameworkElement BuildIdentity(CardData data, bool onArtwork)
    {
        if (_spotlight.Composition == "marquee")
            return HomeSurface.BuildMarquee(_spotlight.Marquee, data.Name,
                string.Join(" \u00b7 ", new[] { data.Category, data.TextFor(SemanticSlots.ProfileMediaCount) }
                    .Where(static value => !string.IsNullOrWhiteSpace(value))), true, visuals: _spotlight.Visuals);
        var name = UI.Text(data.Name, _compact ? "micro" : _spotlight.Composition == "editorial" ? "section-title" : "body-strong",
            onArtwork ? "onHeroPrimary" : "textPrimary", 2);
        var meta = UI.Text(
            string.Join(" \u00b7 ", new[] { data.Category, data.TextFor(SemanticSlots.ProfileMediaCount) }
                .Where(static value => !string.IsNullOrWhiteSpace(value))),
            "micro", onArtwork ? "onHeroSecondary" : "textSecondary", 1);
        var overview = _spotlight.ShowOverview
            && !string.IsNullOrWhiteSpace(data.Overview) && !_compact
                ? UI.Text(data.Overview, "caption",
                    onArtwork ? "onHeroSecondary" : "textSecondary", 2)
                : null;
        void ApplyText(TextBlock? block, string component, string role, string fallback, double max)
        {
            if (block is not null && _spotlight.Visuals?.GetValueOrDefault(component) is { } style)
                ThemeRuntime.Current.ApplyType(block, role, style.TextColor ?? fallback,
                    style.TextSize is { } size ? Math.Min(size, max) : null, style.TextWeight, style.FontRole);
        }
        ApplyText(name, "name", _compact ? "micro" : "section-title", onArtwork ? "onHeroPrimary" : "textPrimary", _compact ? 14 : 64);
        ApplyText(meta, "metadata", "micro", onArtwork ? "onHeroSecondary" : "textSecondary", _compact ? 12 : 24);
        ApplyText(overview, "overview", "caption", onArtwork ? "onHeroSecondary" : "textSecondary", 24);
        var details = _spotlight.Composition switch
        {
            "cinema" => UI.V(4, name),
            "editorial" => UI.V(_compact ? 4 : 12, meta, name, overview),
            _ => UI.V(4, name, TagCapsules.Create(data.AssignedTags, _compact ? 2 : 4), meta, overview),
        };
        if (!_spotlight.ShowCover || data.Cover is null
            || _spotlight.Composition is "cinema" or "editorial")
            return details;

        var identity = UI.Grid("auto", "auto,*",
            new CoverFrameView
            {
                Source = data.Cover,
                Transform = data.CoverTransform,
                Appearance = data.Appearance, Plan = data.Frame,
                Width = _compact ? 30 : 80,
                Height = _compact ? 30 : 80,
                IsHitTestVisible = false,
            }.At(0, 0),
            details.At(0, 1));
        identity.ColumnSpacing = _compact ? 5 : 10;
        return identity;
    }

    private FrameworkElement BuildRails()
    {
        var rails = UI.V(_compact ? 2 : 5);
        foreach (var rail in HomeRailPolicy.Resolve(_layout)
                     .Where(rail => _showRecently || rail.Id != HomeRailPolicy.ActivityId)
                     .Take(_compact ? 3 : 6))
        {
            rails.Children.Add(BuildRail(rail));
        }

        if (rails.Children.Count == 0)
        {
            rails.Children.Add(HomeReadability.Heading(
                UI.T("Customize.HomePreview.NoRails", "No Home rails in this layout."),
                "micro", _compact ? 4 : 8));
        }

        rails.Margin = _compact
            ? new Thickness(6, 3, 6, 4)
            : new Thickness(14, 8, 14, 10);
        return rails;
    }

    private FrameworkElement BuildRail(HomeRailPlan rail)
    {
        if (rail.Style == "hud") return HomeReadability.Hud("?", "?", "?", "?");
        var title = rail.Id switch
        {
            "recent" => UI.T("Home.Rail.Recent", "Continue"),
            "favorites" => UI.T("Home.Rail.Favorites", "Favorites"),
            "profiles" => UI.T("Home.Rail.Profiles", "Profiles"),
            "activity" => UI.T("Home.Rail.Activity", "Recently"),
            "statistics" => UI.T("Home.Rail.Vault", "Vault"),
            "attention" => UI.T("Home.Rail.Attention", "Needs your attention"),
            "imports" => UI.T("Home.Rail.Imports", "Importing"),
            "discovery" => UI.T("Home.Connection.Featured", "Connected"),
            _ => rail.Id.Replace('-', ' '),
        };

        var row = UI.H(rail.Gap is { } gap ? gap * (_compact ? .3 : .6)
            : (_compact ? 3 : 6) * (rail.Style == "cover-only" ? rail.CoverScale : 1));
        var count = Math.Clamp(rail.MaxItems, 1, _compact ? 3 : 4);
        for (var index = 0; index < count; index++)
        {
            row.Children.Add(
                _data is not null
                && (rail.Id is "recent" or "favorites" or "profiles")
                    ? BuildProfileTile(rail, _data)
                    : BuildUtilityTile(rail, index));
        }

        if (rail.Style == "cover-only") return row;
        return UI.V(
            _compact ? 1 : 3,
            HomeReadability.Heading(title, "micro", _compact ? 4 : 8),
            row);
    }
    private FrameworkElement BuildProfileTile(HomeRailPlan rail, CardData data)
    {
        var width = rail.Style is "strip" or "compact" ? 156d : 98d;
        if (rail.Style == "cover-only") width *= rail.CoverScale;
        var height = rail.Style == "cover-only" ? width : rail.Style is "strip" or "compact" ? 72d : 138d;
        var tile = new HomeProfileTile(rail.Style, width, height, plan: rail);
        tile.Bind(data.ProfileId, data.Name, data.Cover?.Path, data.TextFor(SemanticSlots.ProfileMediaCount), data.IsFavorite);
        if (data.Frame is { } frame) tile.Apply(frame, data.Appearance, data.CoverTransform);
        if (!_compact) return tile;
        return new Viewbox { Width = rail.Style is "strip" or "compact" ? 58 : 32 * (rail.Style == "cover-only" ? rail.CoverScale : 1), Child = tile };
    }

    private FrameworkElement BuildUtilityTile(HomeRailPlan rail, int index)
    {
        var value = rail.Id == "statistics"
            ? (index + 1).ToString()
            : string.Empty;
        var content = string.IsNullOrEmpty(value)
            ? (FrameworkElement)new IconView(
                rail.Id == "activity" ? "icon.navigation.history"
                : rail.Id == "attention" ? "icon.status.warning"
                : rail.Id == "imports" ? "icon.navigation.import"
                : rail.Id == "discovery" ? "icon.profile.related"
                : "icon.profile.person",
                _compact ? 9 : 13)
            : HomeReadability.Text(value, rail.Style == "poster" && !_compact ? "control" : "micro");

        var tile = rail.Id == "statistics"
            ? HomeReadability.Region(content, _compact ? 3 : rail.Style == "poster" ? 10 : 6)
            : UI.Surface(
                content,
                rail.Style == "poster" ? Material.Glass : Material.Raised,
                _compact ? 4 : rail.Style == "poster" ? 10 : 7,
                _compact ? 3 : rail.Style == "poster" ? 10 : 6);

        (tile.Width, tile.Height) = rail.Style switch
        {
            "poster" => _compact ? (38, 28) : (72, 54),
            "tile" => _compact ? (31, 23) : (54, 38),
            "compact" => _compact ? (24, 18) : (42, 28),
            _ => _compact ? (27, 20) : (46, 30),
        };
        return tile;
    }
}
