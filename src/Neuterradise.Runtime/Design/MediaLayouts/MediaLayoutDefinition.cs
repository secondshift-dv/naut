using Neuterradise.App.Presentation;

namespace Neuterradise.App.Design.MediaLayouts;

public enum MediaMetadataPlacement
{
    HoverOverlay,
    PersistentOverlay,
    Below,
    Side,
    Hidden,
    LiveOverlay,
}

public enum MediaFrameStyle
{
    None,
    Hairline,
    Gallery,
    Double,
    Luminous,
    Neon,
}

/// <summary>
/// One Profile-owned media-card composition. The card tree is fixed; this definition changes only
/// geometry, visibility and styling. It never owns media bytes, queries, paging or hover-video lifetime.
/// </summary>
public sealed record LiveMetadataPresentationPlan(bool Scrim, bool Labels, string? DimensionsColor, string? DurationColor, string? TypeColor,
    string? DimensionsValueColor = null, string? DurationValueColor = null, string? TypeValueColor = null);

public sealed record MediaActionPresentationPlan(bool Visible = true, double? X = null, double? Y = null,
    double? Size = null, string? Background = null, double? Opacity = null, double? Radius = null)
{
    public bool IsVisible => Visible && Opacity != 0;
    public bool HasPosition => X.HasValue && Y.HasValue;
    public static double FitSize(double size, double width, double height) => Math.Max(0, Math.Min(size, Math.Min(width, height)));

    // Coordinates describe the available travel of the whole button, not its center.
    public AnimationBounds Bounds(double width, double height, double buttonSize)
    {
        var size = FitSize(buttonSize, width, height);
        return new((width - size) * (X ?? 0), (height - size) * (Y ?? 0), size, size);
    }
}

public sealed record MediaLayoutDefinition(
    string Id,
    string DisplayName,
    double CardWidth,
    double Aspect,
    double MediaWidthFraction,
    string Fit,
    MediaMetadataPlacement MetadataPlacement,
    IReadOnlyList<string> MetadataFields,
    int MetadataLines,
    MediaFrameStyle FrameStyle,
    double FrameRadius,
    double FrameThickness,
    string FrameColor,
    string SelectedFrameColor,
    double FrameGlow,
    string HoverStyle,
    bool ShowTypeBadge)
{
    public IReadOnlyDictionary<string, ComponentVisualStyle>? Visuals { get; init; }
    public bool ShowDecorativeHeart { get; init; } = true;
    public LiveMetadataPresentationPlan? LiveMetadata { get; init; }
    public MediaAperturePlan? Aperture { get; init; }
    public string? ArtworkOverlayPath { get; init; }
    public string? ArtworkOverlayIdentity { get; init; }
    public IReadOnlyDictionary<string, DropdownPresentationPlan>? Dropdowns { get; init; }
    public PagerPresentationPlan? Pager { get; init; }
    public IReadOnlyDictionary<string, MediaActionPresentationPlan>? MediaActions { get; init; }

    // Shared sizing authority for the authored controls. Legacy cards keep their existing allocations.
    public double GetMediaActionSize(string id, double? themeSize, double width, double height, double? bodyWidth = null, double? bodyHeight = null)
    {
        var live = MetadataPlacement == MediaMetadataPlacement.LiveOverlay;
        MediaActionPresentationPlan? Plan(string key) => MediaActions?.GetValueOrDefault(key);
        double Requested(string key) => Plan(key)?.Size ?? (live && key == "info" && Plan(key)?.HasPosition != true ? 24
            : themeSize ?? (key == "favorite" ? 26 : 28));
        var plan = Plan(id);
        if (plan?.IsVisible == false) return 0;
        var size = Requested(id);
        width = Math.Max(0, Math.Min(width, CardWidth));
        height = Math.Max(0, Math.Min(height, CardHeight));
        if (plan?.HasPosition == true) return MediaActionPresentationPlan.FitSize(size, width, height);
        if (live && id == "info") return MediaActionPresentationPlan.FitSize(size, width, Math.Min(height, GetLiveFooterHeight()));

        var border = live || FrameStyle == MediaFrameStyle.None ? 0 : FrameThickness * 2;
        var footer = live ? GetLiveFooterHeight() : MetadataPlacement == MediaMetadataPlacement.Below ? BelowHeight : 0;
        var innerWidth = Math.Max(0, (MetadataPlacement == MediaMetadataPlacement.Side ? width * MediaWidthFraction : width) - border);
        var innerHeight = Math.Max(0, height - footer - border);
        if (bodyWidth is { } measuredWidth) innerWidth = Math.Min(innerWidth, Math.Max(0, measuredWidth));
        if (bodyHeight is { } measuredHeight) innerHeight = Math.Min(innerHeight, Math.Max(0, measuredHeight));
        var inset = live ? 8 : 12;
        var available = Math.Max(0, innerWidth - inset);
        innerHeight = Math.Max(0, innerHeight - inset);
        bool InTopRow(string key) => Plan(key)?.HasPosition != true && Plan(key)?.IsVisible != false && (!live || key != "info");
        var total = 0d;
        var count = 0;
        foreach (var key in MediaActionIds)
        {
            if (!InTopRow(key)) continue;
            total += Math.Min(Requested(key), innerHeight);
            count++;
        }
        // Native top-row controls share the remaining width; individually positioned controls may overlap by design.
        available = Math.Max(0, available - Math.Max(0, count - 1) * 4);
        if (live && ShowDecorativeHeart)
            available = Math.Max(0, available - (Visuals?.GetValueOrDefault("favorite")?.IconSize ?? 14) - (InTopRow("favorite") ? 2 : 4));
        var scale = total > 0 ? Math.Min(1, available / total) : 0;
        return Math.Min(size, innerHeight) * scale;
    }

    private static readonly string[] MediaActionIds = ["info", "open", "favorite"];

    public double MediaWidth => CardWidth * MediaWidthFraction;

    private ComponentVisualStyle? MetadataVisual => Visuals?.GetValueOrDefault("metadata");
    private double MetadataLineHeight => Math.Max((MetadataVisual?.TextSize ?? 12) * 1.25, (MetadataVisual?.TextSize ?? 12) + 2);
    public double GetLiveFooterHeight() => MetadataVisual is null ? 26 : Math.Max(26, MetadataLineHeight + 8);
    private double BelowHeight => MetadataVisual is null ? 48
        : Math.Max(48, MetadataLineHeight * Math.Max(1, MetadataLines) + 2 * (MetadataVisual.VerticalPadding ?? 6)
            + 2 * (MetadataVisual.BorderWidth ?? FrameThickness) + Math.Max(0, MetadataLines - 1));
    public double CardHeight => MetadataPlacement switch
    {
        MediaMetadataPlacement.Side => Math.Max(150, MediaWidth / Math.Max(0.5, Aspect)),
        MediaMetadataPlacement.Below => (CardWidth / Math.Max(0.5, Aspect)) + BelowHeight,
        MediaMetadataPlacement.LiveOverlay => (CardWidth / Math.Max(0.5, Aspect)) + GetLiveFooterHeight(),
        _ => CardWidth / Math.Max(0.5, Aspect),
    };
}

public static class MediaLayoutCatalog
{
    public const string FallbackLayoutId = "mosaic";

    public static IReadOnlySet<string> BuiltInIds { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "mosaic", "editorial-grid", "workbench",
    };

    public static IReadOnlySet<string> CompatibleLayoutIds { get; } =
        new HashSet<string>(BuiltInIds.Concat(
        [
            "immersive", "clean", "showcase", "wall", "editorial", "compact", "cinematic", "reel",
        ]), StringComparer.Ordinal);

    public static bool IsBuiltInId(string? id) =>
        id is not null && CompatibleLayoutIds.Contains(id);

    // Old durable values are translated to the redesigned layouts; old layouts are not rendered.
    public static string Normalize(string? id) => id switch
    {
        "immersive" or "clean" or "showcase" or "wall" => "mosaic",
        "editorial" or "compact" => "workbench",
        "cinematic" or "reel" => "mosaic",
        _ => IsBuiltInId(id) ? id! : FallbackLayoutId,
    };
}
