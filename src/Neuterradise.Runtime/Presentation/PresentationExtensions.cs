using System.Text.Json;
using SkiaSharp;
using Neuterradise.App.Shell;
using Neuterradise.App.SystemServices.Storage;

namespace Neuterradise.App.Presentation;

public sealed record SurfaceNode(string Kind, string? Semantic, double Spacing, double Padding,
    IReadOnlyList<string> Columns, IReadOnlyList<SurfaceNode> Children)
{
    public bool Modular { get; init; }
    public IReadOnlyList<string> Rows { get; init; } = [];
    public NodeLayout Placement { get; init; } = new();
    public SurfaceNode? Narrow { get; init; }
    public double Breakpoint { get; init; } = 800;
    public ArtworkPlacement? CanvasPlacement { get; init; }
    public double CanvasAspect { get; init; } = 1;
    public string? AssetPath { get; init; }
    public string? Fill { get; init; }
    public double Opacity { get; init; } = 1;
    public SceneMotionPlan? Motion { get; init; }
    public SceneButtonStyle? ButtonStyle { get; init; }
    public double? BannerAspect { get; init; }
    public SceneChromePlan? Chrome { get; init; }
    public MediaAperturePlan? Aperture { get; init; }

    public bool HasRegion(string id) => Semantic == id || Children.Any(child => child.HasRegion(id));
}

public sealed record SceneButtonStyle(
    string? Fill, string? HoverFill, string? PressedFill, string? SelectedFill, string? DisabledFill,
    string? Foreground, string? DisabledForeground, string? Border, string? Focus,
    double? Radius, double? BorderWidth, double? HorizontalPadding, double? VerticalPadding, double? FontSize);

public sealed record DropdownPresentationPlan(SceneButtonStyle? Style, string? PopupFill, string? PopupBorder,
    string? ItemForeground, string? GlyphColor, string? FontRole, int? TextWeight);

public sealed record PagerPresentationPlan(SceneButtonStyle? Style, string? SelectedForeground, double? Size,
    double? Spacing, string Alignment)
{
    public double ButtonSize => Size ?? 28;
    public double Gap => Spacing ?? 4;
    public double CompactWidth() => Math.Max(450, 11 * ButtonSize + 10 * Gap + 24);
}

public sealed record ProfileToolsPresentationPlan(string Orientation, double Spacing, IReadOnlyList<string> Order,
    IReadOnlyList<string> Hidden, IReadOnlyList<string> IconOnly, SceneButtonStyle? Style)
{
    public IReadOnlyDictionary<string, SceneButtonStyle>? Styles { get; init; }
    public static IReadOnlyList<string> ActionIds { get; } = Array.AsReadOnly(new[] { "back", "edit", "private-note", "add-media", "open-folder", "jump-media" });

    public SceneButtonStyle? StyleFor(string id)
    {
        if (Styles?.GetValueOrDefault(id) is not { } local) return Style;
        if (Style is not { } shared) return local;
        return new(local.Fill ?? shared.Fill, local.HoverFill ?? shared.HoverFill, local.PressedFill ?? shared.PressedFill,
            local.SelectedFill ?? shared.SelectedFill, local.DisabledFill ?? shared.DisabledFill,
            local.Foreground ?? shared.Foreground, local.DisabledForeground ?? shared.DisabledForeground,
            local.Border ?? shared.Border, local.Focus ?? shared.Focus, local.Radius ?? shared.Radius,
            local.BorderWidth ?? shared.BorderWidth, local.HorizontalPadding ?? shared.HorizontalPadding,
            local.VerticalPadding ?? shared.VerticalPadding, local.FontSize ?? shared.FontSize);
    }
    public IEnumerable<string> OrderedActions() => Order.Concat(ActionIds.Where(id => !Order.Contains(id, StringComparer.Ordinal)));
}

public sealed record SceneChromePlan(string? Fill, string? Border, double? BorderWidth, double? Radius,
    string Horizontal, string Vertical, double? MaxWidth, double? MinHeight, bool Clip, double? Opacity, int? Order, string Orientation);

public sealed record SceneKeyframe(double Time, double X, double Y, double Scale, double Rotation, double Opacity);
public sealed record SceneMotionPlan(double Seconds, bool Loop, IReadOnlyList<SceneKeyframe> Keyframes);

public sealed record TypographyFace(string Family, string? AssetPath);
public sealed record TypographyPlan(TypographyFace Display, TypographyFace Heading, TypographyFace Body, TypographyFace Mono)
{
    public IReadOnlyDictionary<string, TypeStyle> Styles { get; init; } = new Dictionary<string, TypeStyle>();
}

public sealed record SemanticIconSkin(string Path, string? SelectedPath, double StrokeWidth);

public sealed record ComponentVisualStyle(SemanticIconSkin? Icon, double? IconSize, string? IconColor,
    string? SelectedColor, double? TextSize, string? TextColor)
{
    public int? TextWeight { get; init; }
    public string? FontRole { get; init; }
    public string? OutlineColor { get; init; }
    public double? OutlineWidth { get; init; }
    public string? Fill { get; init; }
    public string? Border { get; init; }
    public double? Radius { get; init; }
    public double? BorderWidth { get; init; }
    public double? HorizontalPadding { get; init; }
    public double? VerticalPadding { get; init; }
}

public readonly record struct NavigationOverlayPlacement(double? Width, double Left, double Top, double ContentInset = 0);

public sealed record NavigationScenePlan(SurfaceNode Scene, string Dock, double Extent, bool Immersive)
{
    public bool OverlayHome { get; init; }
    public bool OverlayGallery { get; init; }
    public bool OverlayProfile { get; init; }
    public bool? OverlaySettings { get; init; }
    public bool? OverlayImport { get; init; }

    public static bool AllowsChromeHiding(AppRoute route) => route is HomeRoute or GalleryRoute or ProfileRoute;

    // Omission preserves native navigation on the protected workspaces; false opts into docked custom navigation.
    public bool SupportsCustomNavigator(AppRoute route) => route switch
    {
        SettingsRoute => OverlaySettings.HasValue,
        ImportRoute => OverlayImport.HasValue,
        _ => AllowsChromeHiding(route),
    };

    public NavigationScenePlan? SelectForRoute(AppRoute route, bool native, double shellWidth) =>
        !native && SupportsCustomNavigator(route) && shellWidth >= 640 ? this : null;

    public static bool ChromeVisible(AppRoute route, ShellVisibility visibility, bool edge, bool reveal, bool focus, bool customizationOpen) =>
        !AllowsChromeHiding(route) || customizationOpen || !focus && (reveal || visibility == ShellVisibility.Visible || visibility == ShellVisibility.AutoHide && edge);

    public static bool FitsControls(AnimationBounds allocation, IReadOnlyList<AnimationBounds> controls)
    {
        const double tolerance = 2;
        if (!allocation.HasArea || controls.Count == 0) return false;
        for (var index = 0; index < controls.Count; index++)
        {
            var control = controls[index];
            if (!(control.Width >= 24 && control.Height >= 24
                && control.X >= allocation.X - tolerance && control.Y >= allocation.Y - tolerance
                && control.X + control.Width <= allocation.X + allocation.Width + tolerance
                && control.Y + control.Height <= allocation.Y + allocation.Height + tolerance)) return false;
            for (var other = 0; other < index; other++)
            {
                var overlap = control.Intersect(controls[other]);
                if (overlap.Width > tolerance && overlap.Height > tolerance) return false;
            }
        }
        return true;
    }

    public bool FitsViewport(AppRoute route, NavigationOverlayPlacement? overlay, double width, double height)
    {
        var side = Dock is "left" or "right";
        var remaining = side ? width - Extent : height - Extent - (overlay?.Top ?? 0);
        // Protected workspaces must retain enough room for their native controls and scrolling.
        return width >= 640 && height > 0 && (side ? remaining >= 480 : remaining >= (AllowsChromeHiding(route) ? 0 : 160));
    }

    public bool UsesOverlay(AppRoute route) => Dock == "top" && (route switch
    {
        HomeRoute => OverlayHome,
        GalleryRoute => OverlayGallery,
        ProfileRoute => OverlayProfile,
        SettingsRoute => OverlaySettings == true,
        ImportRoute => OverlayImport == true,
        _ => false,
    });

    public NavigationOverlayPlacement? ResolveOverlay(AppRoute route, bool customizationOpen,
        double? stageAspect, double areaWidth, double areaHeight, double shellWidth)
    {
        if (customizationOpen || !UsesOverlay(route)) return null;
        if (route is SettingsRoute or ImportRoute) return new NavigationOverlayPlacement(null, 0, 0, Extent);
        if (route is not HomeRoute || stageAspect is not > 0) return new NavigationOverlayPlacement(null, 0, 0);
        var stageWidth = areaWidth > 0 && areaHeight > 0
            ? Math.Min(areaWidth, areaHeight * stageAspect.Value) : shellWidth;
        var stageHeight = stageWidth / stageAspect.Value;
        return new NavigationOverlayPlacement(Math.Max(0, stageWidth * 0.82),
            Math.Max(0, (areaWidth - stageWidth) / 2 + stageWidth * 0.025),
            Math.Max(0, (areaHeight - stageHeight) / 2));
    }
}

public sealed record ControlSkinPlan(double Radius, double BorderWidth, double HorizontalPadding, double VerticalPadding,
    double Height, double ScrollbarWidth, string Fill, string HoverFill, string PressedFill, string Border, string Focus)
{
    public string Material { get; init; } = "flat";
    public string Edge { get; init; } = "all";
    public double Relief { get; init; } = 0;
    public double ThumbWidth { get; init; } = 20;
    public double ThumbHeight { get; init; } = 20;
    public IReadOnlyDictionary<string, ControlSkinPlan> Families { get; init; } = new Dictionary<string, ControlSkinPlan>();
    public IReadOnlyDictionary<string, SemanticIconSkin> Icons { get; init; } = new Dictionary<string, SemanticIconSkin>();
    public double? PassiveChipHeight { get; init; }
    public double? IconButtonSize { get; init; }
    public string? SelectedFill { get; init; }
    public bool SelectedUnderline { get; init; }
    public double BreadcrumbStripeOpacity { get; init; }
    public NavigationScenePlan? Navigation { get; init; }
    public ControlSkinPlan For(string family) => Families.TryGetValue(family, out var plan) ? plan : this;
}

public sealed record EffectPlan(IReadOnlySet<string> Targets, string Channel, BackdropPlan Environment, bool InteractionOnly)
{
    public bool Supports(string slot) => Targets.Contains("all") || Targets.Contains(slot);
}

public sealed partial class PresentationCompiler
{
    private static SurfaceNode? CompileSurface(JsonElement spec, SpecContext context, string kind)
    {
        var hasScene = spec.TryGetProperty("scene", out var root);
        if (hasScene)
        {
            if (context.ContractVersion < 4)
                context.Error("scene", "Scene graphs require Presentation Contract 4.");
            if (spec.TryGetProperty("surface", out _))
                context.Error("scene", "Declare scene or legacy surface, not both.");
        }
        else if (!spec.TryGetProperty("surface", out root)) return null;
        if (root.ValueKind != JsonValueKind.Object)
        {
            context.Error("scene", "A composition root must be an object.");
            return null;
        }
        var world = context.ContractVersion >= 4;
        var spotlight = kind == DefinitionKinds.SpotlightStyle;
        var navigation = kind == DefinitionKinds.ControlSkin;
        var modular = spotlight || navigation || context.Bool(root, "modular", false);
        if (spotlight && context.ContractVersion < 3)
            context.Error("surface", "Independent Spotlight regions require Presentation Contract 3.");
        if (modular && context.ContractVersion < 2)
            context.Error("surface.modular", "Modular surfaces require Presentation Contract 2.");
        string[] semantics = kind == DefinitionKinds.HomeLayout
            ? ["featured", "recent", "favorites", "profiles", "activity", "statistics", "attention", "imports", "discovery", "local-navigation"]
            : ["identity", "overview", "related", "faces", "recent-media", "media", "actions", "review", "statistics"];
        if (spotlight) semantics = ["artwork", "identity", "pagination"];
        if (navigation) semantics = ["vault", "home", "gallery", "import", "settings", "activity", "customize"];
        if (modular && kind == DefinitionKinds.ProfileLayout)
            semantics = [.. semantics, "banner", "cover", "figure", "tags", "profile-tools"];

        var used = new HashSet<string>(StringComparer.Ordinal);
        var count = 0;
        var animatedCount = 0;
        SurfaceNode? Read(JsonElement node, int depth)
        {
            if (++count > MaxCompositionNodes || depth > MaxCompositionDepth)
            {
                context.Error("surface", "Surface composition exceeds the node or nesting budget.");
                return null;
            }
            string[] types = modular
                ? ["stack", "grid", "columns", "panel", "overlay", "spacer", "divider", "semantic"]
                : ["stack", "columns", "panel", "overlay", "spacer", "divider", "semantic"];
            if (world && modular) types = [.. types, "canvas", "image", "shape"];
            if (context.ContractVersion >= 5 && modular) types = [.. types, "animated-image"];
            var type = context.Enum(node, "type", types, "stack");
            string? semantic = null;
            if (type == "semantic")
            {
                semantic = context.Enum(node, "id", semantics, semantics[0]);
                if (!used.Add(semantic)) context.Error("surface", $"Semantic region '{semantic}' may appear only once per arrangement.");
            }
            var children = new List<SurfaceNode>();
            if (node.TryGetProperty("children", out var array) && array.ValueKind == JsonValueKind.Array)
            {
                if (type is "semantic" or "spacer" or "divider" or "image" or "animated-image" or "shape")
                    context.Error("surface.children", "A leaf region cannot contain children.");
                foreach (var child in array.EnumerateArray())
                    if (Read(child, depth + 1) is { } parsed) children.Add(parsed);
            }

            var columns = context.Tracks(node, "columns");
            var rows = modular ? context.Tracks(node, "rows") : [];
            if (type == "grid" && (rows.Count == 0 || columns.Count == 0 || children.Any(child =>
                child.Placement.Row + child.Placement.RowSpan > rows.Count
                || child.Placement.Column + child.Placement.ColumnSpan > columns.Count)))
                context.Error("surface.grid", "A grid must declare tracks and contain all child placements.");

            if (node.TryGetProperty("position", out _) && (!world || !modular))
                context.Error("position", "Canvas placement requires a modular Contract 4 surface.");
            var motion = ReadSceneMotion(node, context, type);
            if (motion is not null || type == "animated-image") animatedCount++;
            if (type == "animated-image" && !context.Definition.Performance.ContinuousAnimation)
                context.Error("surface.animated-image", "Animated images require declared continuousAnimation.");
            if (type == "canvas" && (children.Count == 0 || children.Any(child => child.CanvasPlacement is null)))
                context.Error("surface.canvas", "Canvas children require explicit normalized position.");
            if (type != "canvas" && children.Any(child => child.CanvasPlacement is not null))
                context.Error("surface.position", "Position belongs to a direct canvas child.");
            // Scrollable collections retain their native scrolling and virtualization boundary.
            if (type == "canvas" && children.Any(child => child.HasRegion("media") || child.HasRegion("faces")
                || child.HasRegion("recent-media")))
                context.Error("surface.canvas", "Scrollable Profile collections belong outside finite canvas stages.");
            var hasSize = node.TryGetProperty("width", out _) || node.TryGetProperty("height", out _);
            var bannerRegion = world && modular && kind == DefinitionKinds.ProfileLayout && semantic == "banner";
            double? bannerAspect = null;
            if (node.TryGetProperty("bannerAspect", out _))
            {
                if (!bannerRegion) context.Error("bannerAspect", "Banner aspect requires a Contract 4 independent Profile banner.");
                else if (node.TryGetProperty("height", out _) || node.TryGetProperty("position", out _))
                    context.Error("bannerAspect", "Use aspect or explicit height/canvas placement, not both.");
                else bannerAspect = context.Number(node, "bannerAspect", 2, 0.25, 8);
            }
            var buttonStyle = ReadSceneButtonStyle(node, context, world && modular && type is not ("image" or "animated-image" or "shape" or "spacer" or "divider"));
            var chrome = ReadSceneChrome(node, context, modular, type, semantic, children);
            var aperture = ReadAperture(node, context);
            if (aperture is not null && (!modular || type is not ("image" or "animated-image")))
                context.Error("scene.aperture", "Scene aperture requires a modular decorative image.");
            if (type != "overlay" && children.Any(child => child.Chrome?.Order is not null))
                context.Error("scene.chrome.order", "Layer order belongs to a direct overlay child.");
            if (type == "overlay" && children.Any(child => child.Chrome?.Order is not null) && children.Any(child => child.HasRegion("figure")))
                context.Error("scene.chrome.order", "Native Figure does not support authored overlay ordering.");
            if (hasSize && (context.ContractVersion < 3 || !modular))
                context.Error("surface", "Region dimensions require a modular Presentation Contract 3 surface.");
            return new SurfaceNode(type, semantic, context.Number(node, "spacing", 12, 0, 64),
                context.Number(node, "padding", 0, 0, 64), columns, children)
            {
                Modular = modular,
                Rows = rows,
                CanvasPlacement = world && modular ? ReadArtworkPlacement(node, "position", context, 0, canvas: true) : null,
                CanvasAspect = type == "canvas" ? context.Number(node, "aspect", 1.6, 0.25, 6) : 1,
                AssetPath = type is "image" or "animated-image" ? context.Asset(context.String(node, "asset", ""),
                    type == "animated-image" ? PackAssetKind.AnimatedImage : PackAssetKind.Image, "surface.image") : null,
                Fill = type == "shape" ? context.Color(node, "fill", "token:surface2") : null,
                Opacity = type is "image" or "animated-image" or "shape" ? context.Number(node, "opacity", 1, 0, 1) : 1,
                Motion = motion,
                ButtonStyle = buttonStyle,
                BannerAspect = bannerAspect,
                Chrome = chrome,
                Aperture = aperture,
                Placement = modular ? new NodeLayout(
                    Width: node.TryGetProperty("width", out _) ? context.Number(node, "width", 320, semantic == "figure" ? 200 : 48, bannerRegion ? 4096 : 1440) : null,
                    Height: node.TryGetProperty("height", out _) ? context.Number(node, "height", 320, semantic == "figure" ? 240 : 24, bannerRegion ? 4096 : 960) : null,
                    Row: (int)context.Number(node, "row", 0, 0, 7),
                    Column: (int)context.Number(node, "column", 0, 0, 7),
                    StretchHeight: world && semantic == "figure" && context.Bool(node, "stretchHeight", false),
                    RowSpan: (int)context.Number(node, "rowSpan", 1, 1, 8),
                    ColumnSpan: (int)context.Number(node, "columnSpan", 1, 1, 8)) : new(),
            };
        }

        SurfaceNode? ReadArrangement(JsonElement source)
        {
            used.Clear();
            animatedCount = 0;
            var result = Read(source, 0);
            if (animatedCount > Math.Min(MaxBackdropLayers, context.Definition.Performance.MaxAnimatedLayers))
                context.Error("scene.motion", "Scene animation exceeds its declared layer budget.");
            if (result?.CanvasPlacement is not null) context.Error("surface.position", "The arrangement root cannot be a positioned child.");
            if (result?.Chrome?.Order is not null) context.Error("scene.chrome.order", "The arrangement root cannot have layer order.");
            string[] required = navigation ? semantics : spotlight ? ["artwork", "identity"] : kind == DefinitionKinds.HomeLayout
                ? modular ? ["featured"] : ["featured", "activity", "statistics"]
                : modular ? ["identity", "media"] : ["identity", "overview", "media", "related", "faces", "actions", "review"];
            foreach (var semantic in required.Where(s => !used.Contains(s)))
                context.Error("surface", $"Required region '{semantic}' is missing.");
            return result;
        }

        var wide = ReadArrangement(root);
        if (!root.TryGetProperty("narrow", out var narrow)) return wide;
        if (!modular)
        {
            context.Error("surface.narrow", "An alternate arrangement requires a modular surface.");
            return wide;
        }
        var compact = ReadArrangement(narrow);
        return wide is null ? null : wide with
        {
            Narrow = compact,
            Breakpoint = context.Number(root, "breakpoint", 800, 320, 1920),
        };
    }

    private static SceneButtonStyle? ReadSceneButtonStyle(JsonElement node, SpecContext context, bool allowed)
    {
        if (!node.TryGetProperty("buttonStyle", out var style)) return null;
        if (!allowed || style.ValueKind != JsonValueKind.Object)
        {
            context.Error("buttonStyle", "Scoped button styling requires a modular Contract 4 semantic or container.");
            return null;
        }
        foreach (var field in style.EnumerateObject())
            if (field.Name is not ("fill" or "hoverFill" or "pressedFill" or "selectedFill" or "disabledFill" or "foreground" or "disabledForeground" or "border" or "focus" or "radius" or "borderWidth" or "horizontalPadding" or "verticalPadding" or "fontSize"))
                context.Error("buttonStyle", $"Unsupported field '{field.Name}'.");
        string? Color(string key) => style.TryGetProperty(key, out _) ? context.Color(style, key, "token:surface3") : null;
        double? Number(string key, double minimum, double maximum) => style.TryGetProperty(key, out _)
            ? context.Number(style, key, minimum, minimum, maximum) : null;
        return new(Color("fill"), Color("hoverFill"), Color("pressedFill"), Color("selectedFill"), Color("disabledFill"),
            Color("foreground"), Color("disabledForeground"), Color("border"), Color("focus"),
            Number("radius", 0, 64), Number("borderWidth", 0, 3), Number("horizontalPadding", 0, 24),
            Number("verticalPadding", 0, 12), Number("fontSize", 8, 32));
    }

    private static SceneMotionPlan? ReadSceneMotion(JsonElement node, SpecContext context, string type)
    {
        if (!node.TryGetProperty("motion", out var motion)) return null;
        if (context.ContractVersion < 4 || type is not ("image" or "shape") || motion.ValueKind != JsonValueKind.Object)
        {
            context.Error("scene.motion", "Contract 4 motion is limited to decorative image and shape leaves.");
            return null;
        }
        if (!motion.TryGetProperty("keyframes", out var frames) || frames.ValueKind != JsonValueKind.Array
            || frames.GetArrayLength() is < 2 or > 32)
        {
            context.Error("scene.motion", "A timeline requires 2 to 32 keyframes.");
            return null;
        }
        var loop = context.Bool(motion, "loop", false);
        if (loop && !context.Definition.Performance.ContinuousAnimation)
            context.Error("scene.motion", "Looping motion requires declared continuousAnimation.");
        var keyframes = new List<SceneKeyframe>();
        foreach (var frame in frames.EnumerateArray())
        {
            if (frame.ValueKind != JsonValueKind.Object || !frame.TryGetProperty("time", out _))
            {
                context.Error("scene.motion", "Each keyframe requires normalized time.");
                continue;
            }
            var time = context.Number(frame, "time", 0, 0, 1);
            if (keyframes.Count > 0 && time <= keyframes[^1].Time)
                context.Error("scene.motion", "Keyframe times must strictly increase.");
            keyframes.Add(new(time, context.Number(frame, "x", 0, -1, 1),
                context.Number(frame, "y", 0, -1, 1), context.Number(frame, "scale", 1, 0.1, 3),
                context.Number(frame, "rotation", 0, -720, 720), context.Number(frame, "opacity", 1, 0, 1)));
        }
        if (keyframes.Count < 2 || keyframes[0].Time != 0 || keyframes[^1].Time != 1)
            context.Error("scene.motion", "Timeline endpoints must be 0 and 1.");
        return new(context.Number(motion, "seconds", 4, 0.25, 120), loop, keyframes);
    }

    private static string ReadIdentityPlacement(JsonElement spec, SpecContext context)
    {
        if (!spec.TryGetProperty("identityPlacement", out _)) return "legacy";
        if (context.ContractVersion < 2)
            context.Error("identityPlacement", "Spotlight identity placement requires Presentation Contract 2.");
        return context.Enum(spec, "identityPlacement", ["beside", "below", "overlay"], "below");
    }

    private static ArtworkPlacement? ReadArtworkPlacement(JsonElement layer, string property, SpecContext context, int order, bool canvas = false, double minSize = 0.05)
    {
        if (!layer.TryGetProperty(property, out var value)) return null;
        if (context.ContractVersion < 3 || value.ValueKind != JsonValueKind.Object)
        {
            context.Error(property, "Artwork placement must be an object and requires Presentation Contract 3.");
            return null;
        }
        return new ArtworkPlacement(
            context.Number(value, "x", 0, -1, 1),
            context.Number(value, "y", 0, -1, 1),
            context.Number(value, "width", 1, minSize, 2),
            context.Number(value, "height", 1, minSize, 2),
            context.Enum(value, "horizontal", ["left", "center", "right"], "left"),
            context.Enum(value, "vertical", ["top", "center", "bottom"], "top"),
            (int)context.Number(value, "order", order, 0, canvas ? MaxCompositionNodes - 1 : MaxBackdropLayers - 1));
    }

    private static ArtworkPlan? CompileArtwork(JsonElement spec, SpecContext context, string name)
    {
        if (!spec.TryGetProperty(name, out var artwork)) return null;
        if (context.ContractVersion < 2)
            context.Error(name, "Artwork composition requires Presentation Contract 2.");
        if (artwork.ValueKind != JsonValueKind.Object
            || !artwork.TryGetProperty("layers", out var layers) || layers.ValueKind != JsonValueKind.Array
            || layers.GetArrayLength() is < 1 or > MaxBackdropLayers)
        {
            context.Error(name, "Artwork declares between one and eight ordered layers.");
            return null;
        }

        if (artwork.TryGetProperty("breakpoint", out _) && context.ContractVersion < 3)
            context.Error(name, "Artwork breakpoints require Presentation Contract 3.");

        ArtworkRotation? Rotation(JsonElement node)
        {
            if (!node.TryGetProperty("rotation", out var rotation)) return null;
            if (rotation.ValueKind != JsonValueKind.Object)
            {
                context.Error(name, "Rotation must be an object.");
                return null;
            }
            return new(context.Number(rotation, "seconds", 16, 2, 120),
                context.Number(rotation, "pivotX", 0.5, 0, 1), context.Number(rotation, "pivotY", 0.5, 0, 1),
                context.Enum(rotation, "direction", ["clockwise", "counterclockwise"], "clockwise") == "clockwise");
        }

        string? maskPath = null;
        if (artwork.TryGetProperty("mask", out _))
        {
            var mask = context.String(artwork, "mask", "");
            if (!context.Manifest.Assets.Any(asset => asset.Id == mask
                && string.Equals(Path.GetExtension(asset.Path), ".png", StringComparison.OrdinalIgnoreCase)))
                context.Error(name, "The alpha mask must reference a PNG asset.");
            maskPath = context.Asset(mask, PackAssetKind.Image, name);
        }

        var plans = new List<ArtworkLayer>();
        var roles = new HashSet<string>(StringComparer.Ordinal);
        var banners = new HashSet<int>();
        var bannerSlots = new HashSet<string>(StringComparer.Ordinal);
        foreach (var layer in layers.EnumerateArray())
        {
            if (layer.ValueKind != JsonValueKind.Object)
            {
                context.Error(name, "An artwork layer must be an object.");
                continue;
            }
            var kind = context.Enum(layer, "type", context.ContractVersion >= 5
                ? ["artwork", "image", "animated-image", "scrim", "effect", "banner"]
                : context.ContractVersion >= 4 ? ["artwork", "image", "scrim", "effect", "banner"]
                : ["artwork", "image", "scrim", "effect"], "artwork");
            if (kind is not ("image" or "banner" or "animated-image") && !roles.Add(kind))
                context.Error(name, $"Artwork layer '{kind}' appears more than once.");
            var path = kind is "image" or "animated-image" ? context.Asset(context.String(layer, "asset", ""),
                kind == "animated-image" ? PackAssetKind.AnimatedImage : PackAssetKind.Image, name) : null;
            if (kind == "animated-image" && !context.Definition.Performance.ContinuousAnimation)
                context.Error(name, "Animated images require declared continuousAnimation.");
            var index = kind == "banner" ? (int)context.Number(layer, "sourceIndex", 1, 1, MaxBackdropLayers - 1) : 0;
            string? slotId = null;
            if (kind == "banner")
            {
                slotId = context.OptionalString(layer, "slotId") ?? $"banner-{index}";
                if (!banners.Add(index) || !BannerSlotState.IsValidSlotId(slotId) || !bannerSlots.Add(slotId))
                    context.Error(name, "Additional Banner layers require distinct source indices and valid, distinct slot IDs.");
            }
            plans.Add(new(kind, path, Rotation(layer),
                ReadArtworkPlacement(layer, "placement", context, plans.Count),
                ReadArtworkPlacement(layer, "narrow", context, plans.Count), index, slotId));
        }
        if (!roles.Contains("artwork")) context.Error(name, "The artwork layer is required.");
        var groupRotation = Rotation(artwork);
        var animated = plans.Count(layer => layer.Rotation is not null) + plans.Count(layer => layer.Kind == "animated-image") + (groupRotation is null ? 0 : 1);
        if (animated > context.Definition.Performance.MaxAnimatedLayers)
            context.Error(name, "Artwork motion exceeds its declared animation budget.");
        return new(maskPath, groupRotation, plans,
            artwork.TryGetProperty("aspect", out _) ? context.Number(artwork, "aspect", 1,
                context.ContractVersion >= 4 && name == "bannerArtwork" ? 0.25 : 0.5,
                context.ContractVersion >= 4 ? name == "bannerArtwork" ? 8 : 6 : 4) : null,
            artwork.TryGetProperty("breakpoint", out _) && context.ContractVersion >= 3
                ? context.Number(artwork, "breakpoint", 800, 320, 1920) : 800);
    }

    private static TypographyPlan CompileTypography(JsonElement spec, SpecContext context)
    {
        TypographyFace Face(string name, string fallback)
        {
            if (!spec.TryGetProperty(name, out var face) || face.ValueKind != JsonValueKind.Object)
            {
                context.Error(name, "A typography style declares display, heading, body and mono faces.");
                return new(fallback, null);
            }
            var family = context.String(face, "family", fallback);
            if (family.Length > 64 || family.Any(c => char.IsControl(c) || c is '/' or '\\' or ':' or '#' or '{' or '}' or ','))
                context.Error(name, "Font families must be plain names; asset references carry local font paths.");
            var path = face.TryGetProperty("asset", out var asset) && asset.ValueKind == JsonValueKind.String
                ? context.Asset(asset.GetString()!, PackAssetKind.Font, name) : null;
            return new(family, path);
        }
        var plan = new TypographyPlan(Face("display", "Segoe UI"), Face("heading", "Segoe UI"), Face("body", "Segoe UI"), Face("mono", "Consolas"));
        if (!spec.TryGetProperty("styles", out var styles)) return plan;
        if (context.ContractVersion < 4 || styles.ValueKind != JsonValueKind.Object)
        {
            context.Error("styles", "Semantic typography styles require Contract 4.");
            return plan;
        }
        var overrides = new Dictionary<string, TypeStyle>(StringComparer.Ordinal);
        foreach (var property in styles.EnumerateObject())
        {
            if (!TokenAuthority.Foundations.TypeStyles.TryGetValue(property.Name, out var basis)
                || property.Value.ValueKind != JsonValueKind.Object)
            {
                context.Error("styles", $"Unknown or invalid typography style '{property.Name}'.");
                continue;
            }
            var value = property.Value;
            overrides[property.Name] = basis with
            {
                FontRole = context.Enum(value, "font", ["display", "heading", "body", "mono"], basis.FontRole),
                Size = context.Number(value, "size", basis.Size, 8, 96),
                Weight = (int)context.Number(value, "weight", basis.Weight, 100, 900),
                LineHeight = context.Number(value, "lineHeight", basis.LineHeight, 8, 144),
                ColorRole = context.Color(value, "color", basis.ColorRole.StartsWith("token:") ? basis.ColorRole : "token:" + basis.ColorRole),

            };
        }
        return plan with { Styles = overrides };
    }

    private static ControlSkinPlan CompileControlSkin(JsonElement spec, SpecContext context)
    {
        var fallback = ReadControlSkin(spec, context);
        var families = new Dictionary<string, ControlSkinPlan>(StringComparer.Ordinal);
        if (spec.TryGetProperty("families", out var source))
        {
            if (source.ValueKind != JsonValueKind.Object) context.Error("families", "Control families must be an object.");
            else foreach (var property in source.EnumerateObject())
            {
                if (property.Name is not ("button" or "icon-button" or "chip" or "tab" or "input" or "toggle" or "slider" or "scrollbar")
                    && !(context.ContractVersion >= 4 && property.Name is ("chrome" or "navigation" or "breadcrumb")))
                    context.Error("families", $"Unknown control family '{property.Name}'.");
                else if (property.Value.ValueKind != JsonValueKind.Object)
                    context.Error("families", "A control family must declare an object.");
                else families[property.Name] = ReadControlSkin(property.Value, context, fallback);
            }
        }
        var icons = new Dictionary<string, SemanticIconSkin>(StringComparer.Ordinal);
        if (spec.TryGetProperty("icons", out var iconSource))
        {
            if (context.ContractVersion < 4 || iconSource.ValueKind != JsonValueKind.Object)
                context.Error("icons", "Semantic icon skinning requires Contract 4.");
            else foreach (var property in iconSource.EnumerateObject())
            {
                if (!IconCatalog.IsKnownKey(property.Name) || property.Value.ValueKind != JsonValueKind.Object)
                {
                    context.Error("icons", $"Unknown or invalid icon '{property.Name}'.");
                    continue;
                }
                var data = context.String(property.Value, "path", "");
                var selected = context.OptionalString(property.Value, "selectedPath");
                if (!ValidIcon(data) || (selected is not null && !ValidIcon(selected)))
                {
                    context.Error("icons", $"Invalid or unbounded vector path for '{property.Name}'.");
                    continue;
                }
                icons[property.Name] = new(data, selected, context.Number(property.Value, "strokeWidth", IconCatalog.StrokeWidth, 0.25, 6));
            }
        }
        NavigationScenePlan? navigation = null;
        if (spec.TryGetProperty("navigation", out var nav))
        {
            if (context.ContractVersion < 4 || nav.ValueKind != JsonValueKind.Object)
                context.Error("navigation", "Navigation scenes require Contract 4.");
            else if (CompileSurface(nav, context, DefinitionKinds.ControlSkin) is { } scene)
                navigation = new(scene, context.Enum(nav, "dock", ["top", "bottom", "left", "right"], "top"),
                    context.Number(nav, "extent", 120, 48, 240), context.Bool(nav, "immersive", false))
                {
                    OverlayHome = context.Bool(nav, "overlayHome", false),
                    OverlayGallery = context.Bool(nav, "overlayGallery", false),
                    OverlayProfile = context.Bool(nav, "overlayProfile", false),
                    OverlaySettings = ReadProtectedNavigatorOption(nav, context, "overlaySettings"),
                    OverlayImport = ReadProtectedNavigatorOption(nav, context, "overlayImport"),
                };
            else context.Error("navigation", "Navigation requires a scene.");
        }
        var stripeOpacity = 0.0;
        if (spec.TryGetProperty("breadcrumbStripeOpacity", out _))
        {
            if (context.ContractVersion < 4) context.Error("breadcrumbStripeOpacity", "Breadcrumb stripes require Contract 4.");
            else stripeOpacity = context.Number(spec, "breadcrumbStripeOpacity", 0, 0, 0.25);
        }
        return fallback with { Families = families, Icons = icons, Navigation = navigation, BreadcrumbStripeOpacity = stripeOpacity };
    }

    private static bool? ReadProtectedNavigatorOption(JsonElement nav, SpecContext context, string name)
    {
        if (!nav.TryGetProperty(name, out var value)) return null;
        if (context.ContractVersion < 5 || value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || nav.EnumerateObject().Count(property => property.NameEquals(name)) != 1)
        {
            context.Error("navigation." + name, "Expected a single Contract 5 boolean.");
            return null;
        }
        return value.GetBoolean();
    }

    private static bool ValidIcon(string data)
    {
        if (data.Length is < 1 or > 4096 || !IconCatalog.IsSafePathData(data)) return false;
        using var path = SKPath.ParseSvgPathData(data);
        if (path is null || path.IsEmpty || path.PointCount > 256) return false;
        var bounds = path.Bounds;
        return float.IsFinite(bounds.Left) && float.IsFinite(bounds.Right)
            && float.IsFinite(bounds.Top) && float.IsFinite(bounds.Bottom)
            && bounds.Left >= 0 && bounds.Top >= 0 && bounds.Right <= 24 && bounds.Bottom <= 24;
    }

    private static JsonElement? Contract5Object(JsonElement spec, SpecContext context, string name, params string[] fields)
    {
        if (!spec.TryGetProperty(name, out var value)) return null;
        if (context.ContractVersion < 5 || value.ValueKind != JsonValueKind.Object)
        {
            context.Error(name, "Expected a Contract 5 object.");
            return null;
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
            if (!fields.Contains(property.Name, StringComparer.Ordinal) || !seen.Add(property.Name))
                context.Error(name, $"Unsupported or duplicate property '{property.Name}'.");
        return value;
    }

    private static IReadOnlyDictionary<string, Neuterradise.App.Design.MediaLayouts.MediaActionPresentationPlan>? ReadMediaActions(JsonElement spec, SpecContext context)
    {
        if (Contract5Object(spec, context, "mediaActions", "info", "open", "favorite") is not { } values) return null;
        var result = new Dictionary<string, Neuterradise.App.Design.MediaLayouts.MediaActionPresentationPlan>(StringComparer.Ordinal);
        foreach (var property in values.EnumerateObject())
        {
            if (Contract5Object(values, context, property.Name, "visible", "x", "y", "size", "background", "opacity", "radius") is not { } value) continue;
            if (value.TryGetProperty("visible", out var visible) && visible.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                context.Error("mediaActions." + property.Name + ".visible", "Expected a boolean.");
            double? Number(string name, double fallback, double min, double max) => value.TryGetProperty(name, out _)
                ? context.Number(value, name, fallback, min, max) : null;
            var x = Number("x", 0, 0, 1);
            var y = Number("y", 0, 0, 1);
            if (x.HasValue != y.HasValue) context.Error("mediaActions." + property.Name, "Position requires both x and y.");
            var background = value.TryGetProperty("background", out var color)
                ? color.ValueKind == JsonValueKind.String && color.GetString() == "transparent" ? "#00000000"
                    : context.Color(value, "background", "token:mediaOverlay") : null;
            result[property.Name] = new(context.Bool(value, "visible", true), x, y,
                Number("size", 28, 16, 40), background, Number("opacity", 1, 0, 1), Number("radius", 6, 0, 20));
        }
        return result.Count == 0 ? null : result;
    }

    private static IReadOnlyDictionary<string, DropdownPresentationPlan>? ReadDropdowns(JsonElement spec, SpecContext context, string[] keys)
    {
        if (Contract5Object(spec, context, "dropdowns", keys) is not { } values) return null;
        var result = new Dictionary<string, DropdownPresentationPlan>(StringComparer.Ordinal);
        foreach (var property in values.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.Object)
            {
                context.Error("dropdowns", "Expected a dropdown style object.");
                continue;
            }
            var value = property.Value;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var field in value.EnumerateObject())
                if (!seen.Add(field.Name) || field.Name is not ("buttonStyle" or "popupFill" or "popupBorder" or "itemForeground" or "glyphColor" or "fontRole" or "textWeight"))
                    context.Error("dropdowns", $"Unsupported or duplicate field '{field.Name}'.");
            string? Color(string key) => value.TryGetProperty(key, out _) ? context.Color(value, key, "token:textPrimary") : null;
            var weight = value.TryGetProperty("textWeight", out _) ? context.Number(value, "textWeight", 400, 100, 900) : (double?)null;
            if (weight is { } w && w != Math.Truncate(w)) context.Error("dropdowns.textWeight", "Expected an integer.");
            result[property.Name] = new(ReadSceneButtonStyle(value, context, true), Color("popupFill"), Color("popupBorder"),
                Color("itemForeground"), Color("glyphColor"),
                value.TryGetProperty("fontRole", out _) ? context.Enum(value, "fontRole", ["display", "heading", "body", "mono"], "body") : null, (int?)weight);
        }
        return result;
    }

    private static PagerPresentationPlan? ReadPager(JsonElement spec, SpecContext context)
    {
        if (Contract5Object(spec, context, "pager", "buttonStyle", "selectedForeground", "size", "spacing", "alignment") is not { } value)
            return null;
        var style = ReadSceneButtonStyle(value, context, true);
        var size = value.TryGetProperty("size", out _) ? context.Number(value, "size", 28, 28, 40) : (double?)null;
        if (style is not null && ((style.HorizontalPadding ?? 4) > 8 || (style.VerticalPadding ?? 0) > 4
            || (style.FontSize ?? 12) * 1.25 + 2 * (style.VerticalPadding ?? 0) + 2 * (style.BorderWidth ?? 1) > (size ?? 28)))
            context.Error("pager.buttonStyle", "Button text and padding must fit within the bounded pager size.");
        return new(style,
            value.TryGetProperty("selectedForeground", out _) ? context.Color(value, "selectedForeground", "token:textOnAccent") : null,
            size,
            value.TryGetProperty("spacing", out _) ? context.Number(value, "spacing", 4, 0, 12) : null,
            context.Enum(value, "alignment", ["left", "center", "right"], "center"));
    }

    private static ProfileToolsPresentationPlan? ReadProfileTools(JsonElement spec, SpecContext context)
    {
        if (Contract5Object(spec, context, "tools", "orientation", "spacing", "order", "hidden", "iconOnly", "buttonStyle", "styles") is not { } value)
            return null;
        IReadOnlyList<string> ReadIds(string name)
        {
            if (!value.TryGetProperty(name, out var array)) return [];
            if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() > ProfileToolsPresentationPlan.ActionIds.Count)
            {
                context.Error("tools." + name, "Expected a bounded array of Profile tool ids.");
                return [];
            }
            var ids = new List<string>();
            foreach (var entry in array.EnumerateArray())
            {
                var id = entry.ValueKind == JsonValueKind.String ? entry.GetString() : null;
                if (id is null || !ProfileToolsPresentationPlan.ActionIds.Contains(id, StringComparer.Ordinal) || ids.Contains(id, StringComparer.Ordinal))
                    context.Error("tools." + name, "Unknown or duplicate Profile tool id.");
                else ids.Add(id);
            }
            return ids;
        }
        Dictionary<string, SceneButtonStyle>? styles = null;
        if (Contract5Object(value, context, "styles", ProfileToolsPresentationPlan.ActionIds.ToArray()) is { } entries)
        {
            styles = new(StringComparer.Ordinal);
            foreach (var entry in entries.EnumerateObject())
            {
                if (entry.Value.ValueKind != JsonValueKind.Object || entry.Value.EnumerateObject().Count() != 1
                    || !entry.Value.TryGetProperty("buttonStyle", out _))
                    context.Error("tools.styles", "Each tool style must contain only buttonStyle.");
                else if (ReadSceneButtonStyle(entry.Value, context, true) is { } style)
                    styles[entry.Name] = style;
            }
        }
        return new(context.Enum(value, "orientation", ["wrap", "column"], "wrap"),
            context.Number(value, "spacing", 8, 0, 24), ReadIds("order"), ReadIds("hidden"), ReadIds("iconOnly"),
            ReadSceneButtonStyle(value, context, true)) { Styles = styles };
    }

    private static SceneChromePlan? ReadSceneChrome(JsonElement node, SpecContext context, bool modular, string type,
        string? semantic, IReadOnlyList<SurfaceNode> children)
    {
        if (Contract5Object(node, context, "chrome", "fill", "border", "borderWidth", "radius", "horizontal", "vertical",
            "maxWidth", "minHeight", "clip", "opacity", "order", "orientation") is not { } value) return null;
        if (!modular || type is "spacer" or "divider") context.Error("scene.chrome", "Chrome requires a modular visual region.");
        bool HasSemantic(SurfaceNode child) => child.Semantic is not null || child.Children.Any(HasSemantic);
        var interactive = semantic is not null || children.Any(HasSemantic);
        string[] nativeRegions = ["figure", "media", "faces", "recent-media", "featured", "recent", "favorites", "profiles", "discovery", "artwork"];
        var native = nativeRegions.Contains(semantic, StringComparer.Ordinal) ||
            children.Any(child => nativeRegions.Any(child.HasRegion));
        if (value.TryGetProperty("clip", out var clip) && clip.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            context.Error("scene.chrome.clip", "Expected a boolean.");
        if (interactive && (context.Bool(value, "clip", false) || value.TryGetProperty("opacity", out _)))
            context.Error("scene.chrome", "Clipping and opacity are limited to decorative subtrees.");
        if (native && (value.TryGetProperty("maxWidth", out _) || value.TryGetProperty("minHeight", out _) || value.TryGetProperty("horizontal", out _) || value.TryGetProperty("vertical", out _)
            || value.TryGetProperty("borderWidth", out _) || value.TryGetProperty("radius", out _)))
            context.Error("scene.chrome", "Native and virtualized regions retain their existing geometry.");
        var orientation = context.Enum(value, "orientation", ["vertical", "wrap"], "vertical");
        if (value.TryGetProperty("orientation", out _) && (type != "stack" || native))
            context.Error("scene.chrome.orientation", "Wrap requires a stack without native Figure or virtualized collections.");
        double? Number(string key, double min, double max) => value.TryGetProperty(key, out _) ? context.Number(value, key, min, min, max) : null;
        string? Color(string key) => value.TryGetProperty(key, out _) ? context.Color(value, key, "token:surface1") : null;
        var order = Number("order", 0, 48);
        if (order is { } o && (o != Math.Truncate(o) || interactive))
            context.Error("scene.chrome.order", "Expected an integer order for a decorative overlay child.");
        return new(Color("fill"), Color("border"), Number("borderWidth", 0, 6), Number("radius", 0, 64),
            context.Enum(value, "horizontal", ["stretch", "left", "center", "right"], "stretch"),
            context.Enum(value, "vertical", ["stretch", "top", "center", "bottom"], "stretch"),
            Number("maxWidth", 48, 1920), Number("minHeight", 0, 480), context.Bool(value, "clip", false),
            Number("opacity", 0, 1), (int?)order, orientation);
    }

    private static MediaAperturePlan? ReadAperture(JsonElement spec, SpecContext context, string name = "aperture")
    {
        if (Contract5Object(spec, context, name, "shape", "radius", "inset", "mask") is not { } value) return null;
        var shape = context.Enum(value, "shape", MediaAperturePlan.Shapes, "rect");
        if (shape != "rounded" && value.TryGetProperty("radius", out _))
            context.Error("aperture.radius", "Radius requires a rounded aperture.");
        var hasMask = value.TryGetProperty("mask", out _);
        string? maskPath = null;
        string? maskIdentity = null;
        if (hasMask)
        {
            var mask = context.String(value, "mask", "");
            if (!context.Manifest.Assets.Any(asset => asset.Id == mask && asset.Kind == PackAssetKind.Image
                && string.Equals(Path.GetExtension(asset.Path), ".png", StringComparison.OrdinalIgnoreCase)))
                context.Error("aperture.mask", "The alpha mask must reference a PNG Image asset in this pack.");
            maskPath = context.Asset(mask, PackAssetKind.Image, "aperture.mask");
            maskIdentity = $"aperture:{context.Manifest.PackId}:{context.ContentHash}:{mask}";
        }
        return new(shape, context.Number(value, "radius", 0, 0, 96), context.Number(value, "inset", 0, 0, .3))
        {
            HasMask = hasMask, MaskPath = maskPath, MaskIdentity = maskIdentity,
        };
    }

    private static IdentityPresentationPlan? ReadIdentityPresentation(JsonElement spec, SpecContext context)
    {
        if (Contract5Object(spec, context, "identity", "order", "preferences", "spacing", "padding", "background", "border", "borderWidth", "radius") is not { } value)
            return null;
        double? Number(string key, double min, double max) => value.TryGetProperty(key, out _) ? context.Number(value, key, min, min, max) : null;
        string? Color(string key) => value.TryGetProperty(key, out _) ? context.Color(value, key, "token:canvas") : null;
        return new(context.Enum(value, "order", ["legacy", "name-first", "category-first"], "legacy"),
            context.Enum(value, "preferences", ["row", "column"], "row"),
            Number("spacing", 0, 32), Number("padding", 0, 48), Color("background"), Color("border"),
            Number("borderWidth", 0, 6), Number("radius", 0, 64));
    }

    private static FigurePresentationPlan? ReadFigurePresentation(JsonElement spec, SpecContext context)
    {
        if (Contract5Object(spec, context, "figure", "width", "height", "showControls", "showReset") is not { } value) return null;
        foreach (var name in new[] { "showControls", "showReset" })
            if (value.TryGetProperty(name, out var flag) && flag.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                context.Error("figure." + name, "Expected a boolean.");
        return new(value.TryGetProperty("width", out _) ? context.Number(value, "width", 300, 200, 1200) : null,
            value.TryGetProperty("height", out _) ? context.Number(value, "height", 320, 180, 1200) : null,
            context.Bool(value, "showControls", true), context.Bool(value, "showReset", true));
    }

    private static IReadOnlyDictionary<string, ComponentVisualStyle>? ReadComponentVisuals(JsonElement spec, SpecContext context, bool media,
        IReadOnlyCollection<string>? textOnly = null, double nameMaxSize = 64)
    {
        if (!spec.TryGetProperty("visuals", out var source)) return null;
        if (context.ContractVersion < (textOnly is null ? 4 : 5) || source.ValueKind != JsonValueKind.Object)
        {
            context.Error("visuals", "Component visuals require a Contract 4 object.");
            return null;
        }
        var result = new Dictionary<string, ComponentVisualStyle>(StringComparer.Ordinal);
        foreach (var property in source.EnumerateObject())
        {
            var header = textOnly is null && !media && property.Name is ("tags" or "media" or "overview" or "related");
            var v5 = context.ContractVersion >= 5;
            var identityText = textOnly is null && !media && v5 && property.Name is ("name" or "category");
            var chip = textOnly is null && !media && v5 && property.Name is ("category" or "tagChip");
            var metadata = media && v5 && property.Name == "metadata";
            var caption = textOnly?.Contains(property.Name, StringComparer.Ordinal) == true;
            var text = header || identityText || chip || metadata || caption;
            var selectable = textOnly is null && (property.Name == "favorite" || (!media && property.Name == "rating"));
            if (!(text || selectable || (media && property.Name is ("open" or "info"))) || property.Value.ValueKind != JsonValueKind.Object)
            {
                context.Error("visuals", $"Unknown or invalid component '{property.Name}'.");
                continue;
            }
            var value = property.Value;
            if (v5 && result.ContainsKey(property.Name))
                context.Error("visuals", $"Duplicate component '{property.Name}'.");
            var fields = v5 ? new HashSet<string>(StringComparer.Ordinal) : null;
            foreach (var field in value.EnumerateObject())
            {
                if (fields is not null && !fields.Add(field.Name))
                    context.Error("visuals", $"Duplicate field '{field.Name}' for '{property.Name}'.");
                if (!((!identityText && !chip && !metadata && !caption) && field.Name is ("path" or "strokeWidth" or "iconSize" or "iconColor")
                    || (selectable && field.Name is ("selectedPath" or "selectedColor"))
                    || (text && field.Name is ("textSize" or "textColor"))
                    || (v5 && text && field.Name is ("fontRole" or "textWeight"))
                    || (identityText && field.Name is ("outlineColor" or "outlineWidth"))
                    || ((chip || metadata) && field.Name is ("fill" or "border" or "radius" or "borderWidth" or "horizontalPadding" or "verticalPadding"))))
                    context.Error("visuals", $"Unsupported field '{field.Name}' for '{property.Name}'.");
            }
            if (value.TryGetProperty("outlineWidth", out _) && !value.TryGetProperty("outlineColor", out _))
                context.Error("visuals", "outlineWidth requires outlineColor.");
            SemanticIconSkin? icon = null;
            if (value.TryGetProperty("path", out _))
            {
                var path = context.String(value, "path", "");
                var selected = context.OptionalString(value, "selectedPath");
                if (!ValidIcon(path) || (selected is not null && !ValidIcon(selected)))
                    context.Error("visuals", $"Invalid vector path for '{property.Name}'.");
                else icon = new(path, selected, context.Number(value, "strokeWidth", IconCatalog.StrokeWidth, 0.25, 6));
            }
            else if (value.TryGetProperty("selectedPath", out _) || value.TryGetProperty("strokeWidth", out _))
                context.Error("visuals", "A vector path is required with selectedPath or strokeWidth.");
            string? Color(string key) => value.TryGetProperty(key, out _) ? context.Color(value, key, "token:textPrimary") : null;
            double? Number(string key, double min, double max) => value.TryGetProperty(key, out _)
                ? context.Number(value, key, min, min, max) : null;
            var weight = Number("textWeight", 100, 900);
            if (weight is { } w && w != Math.Truncate(w)) context.Error("visuals.textWeight", "Text weight must be an integer.");
            result[property.Name] = new(icon, Number("iconSize", 8, 24), Color("iconColor"), Color("selectedColor"),
                Number("textSize", 8, property.Name == "name" ? nameMaxSize : property.Name == "count" ? 14 : 24), Color("textColor"))
            {
                TextWeight = (int?)weight,
                FontRole = value.TryGetProperty("fontRole", out _) ? context.Enum(value, "fontRole", ["display", "heading", "body", "mono"], "body") : null,
                OutlineColor = Color("outlineColor"), OutlineWidth = Number("outlineWidth", .5, 2),
                Fill = Color("fill"), Border = Color("border"), Radius = Number("radius", 0, 48),
                BorderWidth = Number("borderWidth", 0, 4), HorizontalPadding = Number("horizontalPadding", 0, 24),
                VerticalPadding = Number("verticalPadding", 0, 12),
            };
        }
        return result;
    }

    private static ControlSkinPlan ReadControlSkin(JsonElement spec, SpecContext context, ControlSkinPlan? fallback = null) => new ControlSkinPlan(
        context.Number(spec, "radius", fallback?.Radius ?? 6, 0, context.ContractVersion >= 4 ? 64 : 24), context.Number(spec, "borderWidth", fallback?.BorderWidth ?? 1, 0, 3),
        context.Number(spec, "horizontalPadding", fallback?.HorizontalPadding ?? 10, 4, 24), context.Number(spec, "verticalPadding", fallback?.VerticalPadding ?? 5, 2, 12),
        context.Number(spec, "height", fallback?.Height ?? 30, 24, context.ContractVersion >= 4 ? 96 : 48), context.Number(spec, "scrollbarWidth", fallback?.ScrollbarWidth ?? 8, 6, 16),
        context.Color(spec, "fill", fallback?.Fill ?? "token:surface3"), context.Color(spec, "hoverFill", fallback?.HoverFill ?? "token:surfaceHover"),
        context.Color(spec, "pressedFill", fallback?.PressedFill ?? "token:surfacePressed"), context.Color(spec, "border", fallback?.Border ?? "token:borderDefault"),
        context.Color(spec, "focus", fallback?.Focus ?? "token:focus"))
    {
        Material = context.Enum(spec, "material", ["flat", "bevel", "inset", "luminous"], fallback?.Material ?? "flat"),
        Edge = context.Enum(spec, "edge", ["all", "bottom", "leading"], fallback?.Edge ?? "all"),
        Relief = context.Number(spec, "relief", fallback?.Relief ?? 0, 0, 0.45),
        ThumbWidth = context.Number(spec, "thumbWidth", fallback?.ThumbWidth ?? 20, 12, 28),
        ThumbHeight = context.Number(spec, "thumbHeight", fallback?.ThumbHeight ?? 20, 12, 28),
        PassiveChipHeight = context.ContractVersion >= 4 && spec.TryGetProperty("passiveHeight", out _)
            ? context.Number(spec, "passiveHeight", 20, 12, 96) : fallback?.PassiveChipHeight,
        IconButtonSize = context.ContractVersion >= 4 && spec.TryGetProperty("iconButtonSize", out _)
            ? context.Number(spec, "iconButtonSize", 28, 24, 96) : fallback?.IconButtonSize,
        SelectedUnderline = context.ContractVersion >= 4 && context.Bool(spec, "selectedUnderline", fallback?.SelectedUnderline ?? false),
        SelectedFill = context.ContractVersion >= 4 && spec.TryGetProperty("selectedFill", out _)
            ? context.Color(spec, "selectedFill", "token:surfaceSelected") : fallback?.SelectedFill,
    };

    private static EffectPlan? CompileEffect(JsonElement spec, SpecContext context)
    {
        var targets = context.StringList(spec, "targets").ToHashSet(StringComparer.Ordinal);
        if (targets.Count == 0 || targets.Any(t => t != "all" && !PresentationEffectTargets.IsKnown(t)))
            context.Error("targets", "Effects declare compatible engine attachment targets.");
        var environment = CompileBackdrop(spec, context, deriveEffectVariants: true);
        if (environment?.Variants.Values.Any(v => v.Layers.Any(l => l.Kind is "image" or "video" or "lottie")) == true)
            context.Error("variants", "Effects use engine primitives; media sources belong to Backdrops.");
        if (environment?.Variants.Values.Any(v => v.Layers.Count > 3 || v.Layers.Sum(l => l.Count) > 80) == true)
            context.Error("variants", "An effect stack may contain at most three layers and eighty particles.");
        if (environment?.Variants.Values.Any(v => v.Layers.Sum(l => l.Opacity) > 0.6) == true)
            context.Error("variants", "Combined effect opacity must not exceed 0.6; content must remain readable.");
        if (environment is not null) environment = PresentationVisualPolicy.PreserveEffectContinuity(environment);
        return environment is null ? null : new EffectPlan(targets,
            context.Enum(spec, "channel", ["environment", "particles", "lighting", "surface", "interaction"], "environment"),
            environment, context.Bool(spec, "interactionOnly", false));
    }
}
