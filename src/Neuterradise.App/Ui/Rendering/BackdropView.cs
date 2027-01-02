using CommunityToolkit.WinUI.Lottie;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Neuterradise.App.Presentation;
using Neuterradise.App.Shell;
using Neuterradise.App.SystemServices.Cache;
using Neuterradise.App.SystemServices.Resources;
using SkiaSharp;
using Uno.WinUI.Graphics2DSK;

namespace Neuterradise.App.Ui;

/// <summary>
/// The living backdrop (document 01 §13): a compiled <see cref="BackdropPlan"/> rendered as bounded
/// declarative layers. Procedural layers are drawn by Skia; video and Lottie layers are real elements
/// in the same stack. The active variant follows the ResourceGovernor tier and Reduced Motion; the
/// frame clock only runs while the owning surface is active, the window is visible and the variant is
/// animated. Nothing here is interpreted from JSON — the plan was compiled once.
/// </summary>
public sealed class BackdropView : Grid
{
    private BackdropPlan? _plan;
    private double? _stageAspect;
    public double? StageAspect
    {
        get => _stageAspect;
        set
        {
            if (_stageAspect == value) return;
            _stageAspect = value;
            foreach (var canvas in _canvases) canvas.Invalidate();
            foreach (var video in _videos) video.BackdropStageAspect = value;
        }
    }
    private VisualTier _tier = VisualTier.Full;
    private VisualTier _scheduledTier = VisualTier.Full;
    private PresentationVisualPriority _visualPriority = PresentationVisualPriority.Surface;
    private Microsoft.UI.Xaml.Controls.ScrollViewer? _previewViewport;
    private bool _isPreview;
    private bool _active;
    private bool _clockRunning;
    private long _lastFrame;
    private readonly long _started = Environment.TickCount64;
    private string? _ambientPath;
    private string? _ambientVideoPath;
    public bool ReadabilityGuard { get; set; }
    public string? AmbientVideoPath
    {
        get => _ambientVideoPath;
        set { if (_ambientVideoPath == value) return; _ambientVideoPath = value; Rebuild(); }
    }
    private ArgbColor? _mediaTint;
    private SKImage? _ambientImage;
    internal object NativeResourceGate { get; } = new();
    private int _ambientGeneration;
    private (double X, double Y) _pointer = (0.5, 0.5);
    private readonly List<BackdropCanvas> _canvases = [];
    private readonly List<SkVideoView> _videos = [];
    private readonly List<AnimatedVisualPlayer> _players = [];

    public PresentationVisualPriority VisualPriority
    {
        get => _visualPriority;
        set { if (_visualPriority == value) return; _visualPriority = value; UpdateSchedule(); }
    }

    public void SetPreviewSelected(bool selected) => VisualPriority = selected
        ? PresentationVisualPriority.SelectedPreview : PresentationVisualPriority.VisiblePreview;

    public static BackdropView Preview(BackdropPlan plan, double height,
        PresentationVisualPriority priority = PresentationVisualPriority.SettingsPreview)
    {
        var view = new BackdropView { Plan = plan, Height = height, VisualPriority = priority, _isPreview = true };
        view.SizeChanged += (_, _) => view.RefreshPreviewVisibility();
        return view;
    }

    private void RefreshPreviewVisibility()
    {
        if (!_isPreview || !IsLoaded) return;
        if (_previewViewport is null)
            for (var parent = VisualTreeHelper.GetParent(this); parent is not null; parent = VisualTreeHelper.GetParent(parent))
                if (parent is ScrollViewer scroll)
                {
                    _previewViewport = scroll;
                    scroll.ViewChanged += OnPreviewViewportChanged;
                    break;
                }
        var visible = ActualWidth > 0 && ActualHeight > 0 && PresentationEffects.IsTreeActive(this);
        for (DependencyObject? current = this; current is FrameworkElement framework; current = VisualTreeHelper.GetParent(current))
            visible &= framework.Visibility == Visibility.Visible && framework.Opacity > 0;
        if (_previewViewport is { } viewport)
        {
            try
            {
                var bounds = TransformToVisual(viewport).TransformBounds(new Windows.Foundation.Rect(0, 0, ActualWidth, ActualHeight));
                visible &= bounds.Bottom > 0 && bounds.Right > 0 && bounds.X < viewport.ActualWidth && bounds.Y < viewport.ActualHeight;
            }
            catch (InvalidOperationException) { visible = false; }
        }
        IsSurfaceActive = visible;
    }

    internal void RefreshActivity() { if (_isPreview) RefreshPreviewVisibility(); }

    private void OnPreviewViewportChanged(object? sender, ScrollViewerViewChangedEventArgs args) => RefreshPreviewVisibility();
    private void UpdateSchedule() => PresentationVisualScheduler.Update(this,
        _active && IsLoaded && _plan?.Variants.Values.Any(variant => variant.IsAnimated) == true);
    internal void ApplyScheduledTier(VisualTier tier)
    {
        if (_scheduledTier == tier) return;
        _scheduledTier = tier;
        ApplyTier();
    }

    public BackdropView()
    {
        IsHitTestVisible = false;
        Loaded += (_, _) =>
        {
            ResourceGovernor.Shared.Changed += OnGovernorChanged;
            ThemeRuntime.Current.Changed += OnThemeChanged;
            ReducedMotionAuthority.Changed += OnMotionChanged;
            _tier = CurrentTier();
            Rebuild();
            RefreshPreviewVisibility();
            UpdateSchedule();
            if (!string.IsNullOrWhiteSpace(_ambientPath))
            {
                var generation = ++_ambientGeneration;
                TaskObserver.Observe(
                    LoadAmbientAsync(_ambientPath, generation),
                    "BackdropView.LoadAmbientAsync");
            }
        };
        Unloaded += (_, _) =>
        {
            ResourceGovernor.Shared.Changed -= OnGovernorChanged;
            ThemeRuntime.Current.Changed -= OnThemeChanged;
            ReducedMotionAuthority.Changed -= OnMotionChanged;
            StopClock();
            PresentationVisualScheduler.Update(this, false);
            if (_previewViewport is not null) _previewViewport.ViewChanged -= OnPreviewViewportChanged;
            _previewViewport = null;
            StopVideos(releaseSources: true);
            foreach (var player in _players) player.Pause();
            RetireCanvases();
            ++_ambientGeneration;
            lock (NativeResourceGate)
                Interlocked.Exchange(ref _ambientImage, null)?.Dispose();
            _mediaTint = null;
        };
    }

    /// <summary>Warms the bounded procedural resources and draw paths supplied by startup.</summary>
    internal static void PrewarmEffects(IEnumerable<BackdropPlan> plans) => BackdropCanvas.Prewarm(plans);

    /// <summary>The compiled plan. Changing it rebuilds the layer stack once; per-frame work only reads it.</summary>
    public BackdropPlan? Plan
    {
        get => _plan;
        set
        {
            if (ReferenceEquals(_plan, value))
            {
                return;
            }

            _plan = value;
            Rebuild();
            UpdateSchedule();
        }
    }

    /// <summary>Owning surface visibility. Inactive surfaces keep their last frame and stop the clock.</summary>
    public bool IsSurfaceActive
    {
        get => _active;
        set
        {
            if (_active == value) return;
            _active = value;
            UpdateSchedule();
            UpdateClock();
            if (!value)
            {
                StopVideos();
            }
            else if (_videos.Any(video => video.SourcePath is null))
            {
                Rebuild();
            }
            else
            {
                StartVideos();
            }
            foreach (var player in _players) { if (value && _tier != VisualTier.Fallback) player.Resume(); else player.Pause(); }
        }
    }

    /// <summary>Living media: the Spotlight/Profile artwork used by "media-*" layers.</summary>
    public string? AmbientImagePath
    {
        get => _ambientPath;
        set
        {
            if (string.Equals(_ambientPath, value, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _ambientPath = value;
            var generation = ++_ambientGeneration;
            if (!IsLoaded) return;

            TaskObserver.Observe(
                LoadAmbientAsync(value, generation),
                "BackdropView.LoadAmbientAsync");
        }
    }

    public ArgbColor? MediaTint => _mediaTint;

    public event Action<ArgbColor?>? MediaTintChanged;

    public double ElapsedSeconds => _tier == VisualTier.Fallback || _plan?.For(_tier).Static == true || !_active
        ? 0 : (Environment.TickCount64 - _started) / 1000.0;

    /// <summary>Pointer position over the owning surface (0..1) for depth parallax.</summary>
    public void SetPointer(double x, double y)
    {
        _pointer = (Math.Clamp(x, 0, 1), Math.Clamp(y, 0, 1));
    }

    internal (double X, double Y) Pointer => _pointer;

    internal SKImage? AmbientImage => _ambientImage;

    internal VisualTier Tier => _tier;

    private async Task LoadAmbientAsync(string? path, int generation)
    {
        SKImage? image = null;
        ArgbColor? tint = null;
        if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
        {
            (image, tint) = await Task.Run(() =>
            {
                using var bitmap = TargetSizeDecoder.Decode(path, 960);
                if (bitmap is null)
                {
                    return ((SKImage?)null, (ArgbColor?)null);
                }

                return (SKImage.FromBitmap(bitmap), SampleTint(bitmap));
            }).ConfigureAwait(false);
        }

        try
        {
            UiDispatch.Run(() =>
            {
                if (generation != _ambientGeneration)
                {
                    image?.Dispose();
                    return;
                }

                lock (NativeResourceGate)
                {
                    var previous = _ambientImage;
                    _ambientImage = image;
                    _mediaTint = tint;
                    foreach (var canvas in _canvases) canvas.OnAmbientChanged();
                    previous?.Dispose();
                }
                MediaTintChanged?.Invoke(tint);
            });
        }
        catch (InvalidOperationException)
        {
            image?.Dispose();
        }
    }

    /// <summary>
    /// A small readability-safe palette sample : average colour with saturation/brightness
    /// clamped so tinted glass never undermines text contrast.
    /// </summary>
    private static ArgbColor SampleTint(SKBitmap bitmap)
    {
        using var tiny = bitmap.Resize(new SKImageInfo(8, 8, SKColorType.Bgra8888, SKAlphaType.Premul), new SKSamplingOptions(SKFilterMode.Linear));
        if (tiny is null)
        {
            return default;
        }

        long r = 0, g = 0, b = 0;
        var count = 0;
        for (var y = 0; y < tiny.Height; y++)
        {
            for (var x = 0; x < tiny.Width; x++)
            {
                var c = tiny.GetPixel(x, y);
                r += c.Red;
                g += c.Green;
                b += c.Blue;
                count++;
            }
        }

        var color = new SKColor((byte)(r / count), (byte)(g / count), (byte)(b / count));
        color.ToHsl(out var h, out var s, out var l);
        var clamped = SKColor.FromHsl(h, Math.Clamp(s, 20, 60), Math.Clamp(l, 28, 52));
        return new ArgbColor(0xFF, clamped.Red, clamped.Green, clamped.Blue);
    }

    private void OnGovernorChanged(object? sender, EventArgs e) => UiDispatch.Run(ApplyTier);

    private void OnThemeChanged() => UiDispatch.Run(() =>
    {
        if (!IsLoaded) return;
        foreach (var canvas in _canvases) canvas.Prepare();
    });

    private void OnMotionChanged(object? sender, EventArgs e) => UiDispatch.Run(ApplyTier);

    private VisualTier CurrentTier()
    {
        if (ReducedMotionAuthority.IsReduced || ResourceGovernor.Shared.IsMemoryPressure)
        {
            return VisualTier.Fallback;
        }

        var governorTier = ResourceGovernor.Shared.Tier switch
        {
            PresentationTier.Full => VisualTier.Full,
            PresentationTier.Reduced => VisualTier.Reduced,
            _ => VisualTier.Fallback,
        };
        return (VisualTier)Math.Max((int)governorTier, (int)_scheduledTier);
    }

    private void ApplyTier()
    {
        var tier = CurrentTier();
        if (tier != _tier)
        {
            _tier = tier;
            Rebuild();
        }
        else
        {
            UpdateClock();
            if (ResourceGovernor.Shared.Tier == PresentationTier.Suspended) StopVideos();
            else StartVideos();
        }
    }

    private void Rebuild()
    {
        if (!IsLoaded) return;

        StopClock();
        var previousVideos = _videos.ToList();
        var previousCanvases = _canvases.ToList();
        var nextChildren = new List<UIElement>();
        _canvases.Clear();
        _videos.Clear();
        foreach (var player in _players) player.Pause();
        _players.Clear();
        if (_plan is null)
        {
            Children.Clear();
            foreach (var video in previousVideos) video.Dispose();
            foreach (var canvas in previousCanvases) canvas.Retire();
            return;
        }

        _tier = CurrentTier();
        var variant = _plan.For(_tier);
        // Older installed video packs may omit static variants. Render one bounded frame through
        // the existing decoder without rewriting their manifest or creating persistent derivatives.
        if (variant.Layers.Count == 0 && _plan.For(VisualTier.Full).Layers.Any(layer => layer.Kind == "video"))
            variant = _plan.For(VisualTier.Full) with { Static = true };
        var segment = new List<BackdropLayer>();

        void Flush()
        {
            if (segment.Count == 0)
            {
                return;
            }

            var canvas = previousCanvases.FirstOrDefault(candidate => candidate.Matches(segment));
            if (canvas is null) canvas = new BackdropCanvas(this, [.. segment]);
            else previousCanvases.Remove(canvas);
            _canvases.Add(canvas);
            nextChildren.Add(canvas);
            segment.Clear();
        }

        foreach (var layer in variant.Layers)
        {
            if (layer.Kind == "video")
            {
                Flush();
                if ((layer.AssetPath ?? (layer.Source == "media-banner" ? AmbientVideoPath : null)) is { } videoPath)
                {
                    var video = previousVideos.FirstOrDefault(candidate => string.Equals(candidate.SourcePath, videoPath, StringComparison.OrdinalIgnoreCase));
                    if (video is null) video = new SkVideoView { Purpose = VideoPurpose.Backdrop };
                    else previousVideos.Remove(video);
                    video.Opacity = layer.Opacity;
                    video.BackdropStageAspect = StageAspect;
                    video.Play(videoPath, loop: true, still: _tier != VisualTier.Full || variant.Static, resourceIdentity: layer.AssetIdentity);
                    video.SetActive(_active && ResourceGovernor.Shared.Tier != PresentationTier.Suspended);
                    _videos.Add(video);
                    nextChildren.Add(video);
                }

                continue;
            }

            if (layer.Kind == "lottie")
            {
                Flush();
                if (_tier != VisualTier.Fallback && layer.AssetPath is { } lottiePath)
                {
                    var player = new AnimatedVisualPlayer
                    {
                        Source = new LottieVisualSource { UriSource = new Uri(lottiePath) },
                        AutoPlay = _active,
                        Stretch = Stretch.UniformToFill,
                        Opacity = layer.Opacity,
                    };
                    nextChildren.Add(player);
                    _players.Add(player);
                }

                continue;
            }

            segment.Add(layer);
        }

        Flush();
        foreach (var video in previousVideos) video.Dispose();
        foreach (var canvas in previousCanvases) canvas.Retire();
        if (ReadabilityGuard && variant.Layers.Any(l => l.Kind is "image" or "video"))
            nextChildren.Add(new Border { Background = ThemeRuntime.Current.Brush("canvas"), Opacity = 0.78, IsHitTestVisible = false });
        // Keep matching layers attached: transient Unloaded events can retire a valid video frame.
        for (var index = 0; index < nextChildren.Count; index++)
        {
            var child = nextChildren[index];
            if (index < Children.Count && ReferenceEquals(Children[index], child)) continue;
            if (Children.Contains(child)) Children.Remove(child);
            Children.Insert(index, child);
        }
        while (Children.Count > nextChildren.Count) Children.RemoveAt(Children.Count - 1);
        StartVideos();
        UpdateClock();
    }

    private void RetireCanvases()
    {
        foreach (var canvas in _canvases)
        {
            canvas.Retire();
        }

        _canvases.Clear();
    }

    private void StartVideos()
    {
        if (!_active || ResourceGovernor.Shared.Tier == PresentationTier.Suspended)
        {
            return;
        }

        foreach (var video in _videos)
        {
            video.SetActive(true);
        }
    }

    private void StopVideos(bool releaseSources = false)
    {
        foreach (var video in _videos)
        {
            if (releaseSources)
            {
                video.Stop();
            }
            else
            {
                video.SetActive(false);
            }
        }
    }

    private void UpdateClock()
    {
        var variant = _plan?.For(_tier);
        var animated = variant is { Static: false } && variant.Layers.Any(layer =>
            layer.Kind is "particles" or "fog" or "light-sweep" or "searchlight" or "directional-glow" or "foil" || layer.Amplitude > 0);
        var allowed = _active && IsLoaded && animated && _tier != VisualTier.Fallback
            && ResourceGovernor.Shared.Tier != PresentationTier.Suspended;
        if (allowed && !_clockRunning)
        {
            _clockRunning = true;
            PresentationVisualScheduler.StartClock(OnFrame);
        }
        else if (!allowed)
        {
            StopClock();
            foreach (var canvas in _canvases)
            {
                canvas.Invalidate();
            }
        }
    }

    private void StopClock()
    {
        if (_clockRunning)
        {
            _clockRunning = false;
            PresentationVisualScheduler.StopClock(OnFrame);
        }
    }

    private void OnFrame(long now)
    {
        // Scroll reduces drawing frequency without rebuilding layers or changing particle trajectories.
        var interval = _tier == VisualTier.Full && !ResourceGovernor.Shared.IsPresentationConstrained ? 33 : 66;
        if (now - _lastFrame < interval)
        {
            return;
        }

        _lastFrame = now;
        foreach (var canvas in _canvases)
        {
            canvas.Invalidate();
        }
    }
}

internal static class BackdropViewport
{
    internal static SKRect Fit(SKRect viewport, double? aspect)
    {
        if (aspect is not > 0) return viewport;
        var width = Math.Min(viewport.Width, (float)(viewport.Height * aspect.Value));
        var height = width / (float)aspect.Value;
        return SKRect.Create(viewport.MidX - width / 2, viewport.MidY - height / 2, width, height);
    }

    // Keep the authored stage's central image geometry. Reflect only the surrounding source tiles
    // so neither still nor video needs another decoder, texture or differently scaled composition.
    internal static void DrawExtended<T>(SKCanvas canvas, T image, SKRect destination, SKRect viewport,
        SKPaint paint, Action<SKCanvas, T, SKRect, SKPaint> draw)
    {
        if (destination.Width <= 0 || destination.Height <= 0) return;
        var firstX = Math.Clamp((int)Math.Floor((viewport.Left - destination.Left) / destination.Width), -16, 16);
        var lastX = Math.Clamp((int)Math.Ceiling((viewport.Right - destination.Left) / destination.Width) - 1, -16, 16);
        var firstY = Math.Clamp((int)Math.Floor((viewport.Top - destination.Top) / destination.Height), -16, 16);
        var lastY = Math.Clamp((int)Math.Ceiling((viewport.Bottom - destination.Top) / destination.Height) - 1, -16, 16);
        canvas.Save();
        canvas.ClipRect(viewport);
        for (var y = firstY; y <= lastY; y++)
        for (var x = firstX; x <= lastX; x++)
        {
            var tile = SKRect.Create(destination.Left + x * destination.Width, destination.Top + y * destination.Height,
                destination.Width, destination.Height);
            if ((x & 1) == 0 && (y & 1) == 0) draw(canvas, image, tile, paint);
            else
            {
                canvas.Save();
                canvas.Translate(tile.MidX, tile.MidY);
                canvas.Scale((x & 1) == 0 ? 1 : -1, (y & 1) == 0 ? 1 : -1);
                canvas.Translate(-tile.MidX, -tile.MidY);
                draw(canvas, image, tile, paint);
                canvas.Restore();
            }
        }
        canvas.Restore();
    }
}

/// <summary>Draws one contiguous run of procedural backdrop layers.</summary>
internal sealed class BackdropCanvas : SKCanvasElement
{
    internal bool Matches(IEnumerable<BackdropLayer> layers) => !_retired && _layers.SequenceEqual(layers);
    private static readonly Lazy<SKImage> NoiseTexture = new(() => CreateNoise(96, grain: true));
    private static readonly Lazy<SKImage> FogTexture = new(() => CreateNoise(128, grain: false));

    private readonly BackdropView _owner;
    private readonly BackdropLayer[] _layers;
    private readonly SKPaint[] _paints;
    private readonly Dictionary<BackdropLayer, ImageLease> _images = [];
    private readonly Dictionary<BackdropLayer, SKImage?> _blurred = [];
    private readonly Dictionary<BackdropLayer, Particle[]> _particles = [];
    private readonly Dictionary<BackdropLayer, SKShader> _bokehShaders = [];
    private SKPath? _sparklePath;
    private SKPath? _wavePath;
    private PreparedColors[] _colors = [];
    private int _generation;
    private bool _retired;

    public static void Prewarm(IEnumerable<BackdropPlan> plans)
    {
        var variants = plans.SelectMany(plan => plan.Variants.Values).ToArray();
        if (variants.SelectMany(variant => variant.Layers).Any(layer => layer.Kind == "noise")) _ = NoiseTexture.Value;
        if (variants.SelectMany(variant => variant.Layers).Any(layer => layer.Kind == "fog")) _ = FogTexture.Value;

        var owner = new BackdropView();
        using var surface = SKSurface.Create(new SKImageInfo(192, 108));
        foreach (var variant in variants)
        {
            var layers = variant.Layers.Where(layer => layer.Kind is not "video" and not "lottie").ToArray();
            if (layers.Length == 0) continue;
            var canvas = new BackdropCanvas(owner, layers);
            try
            {
                canvas.RenderOverride(surface.Canvas, new Windows.Foundation.Size(192, 108));
                surface.Canvas.Clear(SKColors.Transparent);
            }
            finally { canvas.Retire(); }
        }
    }

    public BackdropCanvas(BackdropView owner, BackdropLayer[] layers)
    {
        _owner = owner;
        _layers = layers;
        _paints = [.. layers.Select(layer => new SKPaint { IsAntialias = true, BlendMode = Blend(layer.Blend) })];
        IsHitTestVisible = false;
        Prepare();
        foreach (var layer in layers.Where(l => l.Kind == "image" && l.AssetPath is not null))
        {
            TaskObserver.Observe(
                LoadMediaAsync(layer),
                "BackdropCanvas.LoadMediaAsync");
        }
    }

    /// <summary>Resolves token colours once per theme; never per frame.</summary>
    public void Prepare()
    {
        lock (_owner.NativeResourceGate) PrepareResources();
        if (!_retired) Invalidate();
    }

    private void PrepareResources()
    {
        if (_retired) return;
        foreach (var paint in _paints) ClearPaintResources(paint);
        var tokens = ThemeRuntime.Current.Tokens;
        _colors = [.. _layers.Select(layer => new PreparedColors(
            layer.Color is null ? null : SkiaColor.From(layer.Kind == "calm-tint"
                ? PresentationVisualPolicy.CalmTint(tokens.Resolve("token:canvas"), tokens.Resolve(layer.Color))
                : tokens.Resolve(layer.Color)),
            layer.Color2 is null ? null : SkiaColor.From(tokens.Resolve(layer.Color2)),
            layer.Stops?.Select(stop => SkiaColor.From(tokens.Resolve(stop.Color)))
                .Select(color => color.WithAlpha((byte)(color.Alpha * layer.Opacity))).ToArray(),
            layer.Stops?.Select(stop => (float)stop.Offset).ToArray()))];

        foreach (var shader in _bokehShaders.Values) shader.Dispose();
        _bokehShaders.Clear();
        if (_layers.Any(l => l.Kind == "particles" && l.ParticleShape == "sparkle"))
            _sparklePath ??= new SKPath();
        if (_layers.Any(l => l.Kind == "wave-field"))
            _wavePath ??= new SKPath();
        for (var index = 0; index < _layers.Length; index++)
        {
            var layer = _layers[index];
            if (layer.Kind != "particles" || layer.ParticleShape != "bokeh") continue;
            var color = _colors[index].Color ?? SKColors.White;
            // Keep tint and radial geometry immutable; per-particle opacity is supplied by the paint.
            _bokehShaders[layer] = SKShader.CreateRadialGradient(new SKPoint(0, 0), 1,
                [color.WithAlpha(255), color.WithAlpha(0)], null, SKShaderTileMode.Clamp);
        }

        foreach (var particleLayer in _layers.Where(l => l.Kind == "particles" && !_particles.ContainsKey(l)))
        {
            var random = new Random(particleLayer.Motion?.Seed ?? 4242);
            _particles[particleLayer] = [.. Enumerable.Range(0, particleLayer.Count).Select(_ => new Particle(
                (float)random.NextDouble(), (float)random.NextDouble(),
                (float)(particleLayer.SizeMin + (random.NextDouble() * (particleLayer.SizeMax - particleLayer.SizeMin))),
                (float)(0.3 + random.NextDouble()), (float)(random.NextDouble() * Math.PI * 2)))];
        }

    }

    public void OnAmbientChanged()
    {
        lock (_owner.NativeResourceGate) InvalidateAmbientResources();
        if (!_retired) Invalidate();
    }

    private void InvalidateAmbientResources()
    {
        if (_retired) return;
        foreach (var layer in _layers.Where(l => l.Source is not null))
        {
            if (_blurred.Remove(layer, out var image))
            {
                image?.Dispose();
            }
        }

    }

    private async Task LoadMediaAsync(BackdropLayer layer)
    {
        var generation = _generation;
        var lease = await (layer.AssetIdentity is { } identity
            ? DerivedImageLoader.Shared.LoadAsync(identity, layer.AssetPath, 1920)
            : DerivedImageLoader.Shared.LoadAsync(layer.AssetPath, 1920)).ConfigureAwait(false);
        if (lease is null) return;
        try
        {
            UiDispatch.Run(() =>
            {
                lock (_owner.NativeResourceGate)
                {
                    if (_retired || generation != _generation)
                    {
                        lease.Dispose();
                        return;
                    }
                    if (_images.Remove(layer, out var previous)) previous?.Dispose();
                    _images[layer] = lease;
                    if (_blurred.Remove(layer, out var blurred)) blurred?.Dispose();
                }
                Invalidate();
            });
        }
        catch (InvalidOperationException)
        {
            lease.Dispose();
        }
    }

    public void Retire()
    {
        lock (_owner.NativeResourceGate) RetireResources();
    }

    private void RetireResources()
    {
        if (_retired)
        {
            return;
        }

        _retired = true;
        _generation++;
        foreach (var image in _blurred.Values)
        {
            image?.Dispose();
        }

        foreach (var lease in _images.Values)
        {
            lease.Dispose();
        }

        _blurred.Clear();
        _images.Clear();
        foreach (var paint in _paints)
        {
            ClearPaintResources(paint);
            paint.Dispose();
        }
        foreach (var shader in _bokehShaders.Values) shader.Dispose();
        _bokehShaders.Clear();
        _sparklePath?.Dispose();
        _sparklePath = null;
        _wavePath?.Dispose();
        _wavePath = null;
    }

    private static void ClearPaintResources(SKPaint paint)
    {
        paint.Shader = null;
        paint.ColorFilter = null;
        paint.ImageFilter = null;
    }

    protected override void RenderOverride(SKCanvas canvas, Windows.Foundation.Size area)
    {
        lock (_owner.NativeResourceGate) RenderLayers(canvas, area);
    }

    private void RenderLayers(SKCanvas canvas, Windows.Foundation.Size area)
    {
        if (_retired) return;
        var w = (float)area.Width;
        var h = (float)area.Height;
        if (!float.IsFinite(w) || !float.IsFinite(h) || w <= 0 || h <= 0)
        {
            return;
        }

        var t = _owner.ElapsedSeconds;
        const double parallax = 1;
        var (px, py) = _owner.Pointer;
        var rect = new SKRect(0, 0, w, h);

        for (var i = 0; i < _layers.Length; i++)
        {
            var layer = _layers[i];
            var colors = i < _colors.Length ? _colors[i] : default;
            var paint = _paints[i];
            ClearPaintResources(paint);
            paint.IsAntialias = true;
            paint.Color = SKColors.White;
            paint.Style = SKPaintStyle.Fill;
            paint.StrokeCap = SKStrokeCap.Butt;
            paint.StrokeWidth = 1;
            paint.BlendMode = Blend(layer.Blend);
            var wave = Math.Sin(2 * Math.PI * t / Math.Max(2, layer.Period));
            var wave2 = Math.Cos(2 * Math.PI * t / Math.Max(2, layer.Period * 1.3));
            var depthX = (float)((px - 0.5) * layer.Depth * 60 * parallax);
            var depthY = (float)((py - 0.5) * layer.Depth * 40 * parallax);

            using var restore = layer.Motion is null ? null : new SKAutoCanvasRestore(canvas);
            if (layer.Motion is { Mask: not "none" } mask)
            {
                var bounds = SKRect.Create((float)(w * (layer.CenterX - layer.Radius)),
                    (float)(h * (layer.CenterY - layer.Radius)), (float)(2 * layer.Radius * w), (float)(2 * layer.Radius * h));
                if (mask.Mask == "circle")
                {
                    using var oval = new SKPath();
                    oval.AddOval(bounds);
                    canvas.ClipPath(oval, SKClipOperation.Intersect, true);
                }
                else canvas.ClipRect(bounds);
            }

            switch (layer.Kind)
            {
                case "searchlight":
                case "directional-glow":
                case "foil":
                {
                    var motion = layer.Motion!;
                    var offset = motion.Offset(t, layer.Period, layer.Speed);
                    var tint = colors.Color ?? SKColors.White;
                    var alpha = (byte)Math.Clamp(tint.Alpha * layer.Opacity * (1 - layer.Amplitude * (1 - offset)), 0, 255);
                    var core = tint.WithAlpha(alpha);
                    var clear = tint.WithAlpha(0);
                    // Project the entire source plane, including the pivot, like Gallery viewport artwork.
                    canvas.Scale(w, h);
                    canvas.Translate((float)layer.CenterX, (float)layer.CenterY);
                    canvas.RotateDegrees((float)(layer.Angle + (layer.Kind == "foil" ? 0 : motion.Swing * offset)));
                    var length = (float)layer.Radius;
                    var half = (float)layer.Width / 2;
                    if (layer.Kind == "foil")
                    {
                        var x = (float)(offset * length);
                        using var stripe = SKShader.CreateLinearGradient(new SKPoint(x-half,0), new SKPoint(x+half,0),
                            [clear, core, (colors.Color2 ?? tint).WithAlpha(alpha), clear], null, SKShaderTileMode.Clamp);
                        paint.Shader = stripe;
                        canvas.DrawRect(x-half, -2, 2*half, 4, paint);
                    }
                    else
                    {
                        using var cone = new SKPath();
                        cone.MoveTo(0, 0);
                        cone.LineTo(-length, -half);
                        cone.LineTo(-length, half);
                        cone.Close();
                        var spread = (float)(Math.Atan2(half, length) * 180 / Math.PI);
                        using var edges = SKShader.CreateSweepGradient(SKPoint.Empty,
                            [clear, core, core, clear], [0f, (float)motion.Feather*.49f, 1-(float)motion.Feather*.49f, 1f],
                            SKShaderTileMode.Clamp, 180-spread, 180+spread);
                        using var fade = SKShader.CreateLinearGradient(SKPoint.Empty, new SKPoint(-length,0),
                            [SKColors.White, SKColors.White.WithAlpha((byte)(255*(1-motion.Falloff)))], null, SKShaderTileMode.Clamp);
                        using var beam = SKShader.CreateCompose(edges, fade, SKBlendMode.DstIn);
                        canvas.RotateDegrees(180);
                        paint.Shader = beam;
                        canvas.DrawPath(cone, paint);
                        if (layer.Kind == "searchlight" && _owner.Tier == VisualTier.Full)
                        {
                            using var pool = SKShader.CreateRadialGradient(new SKPoint(-length,0), half, [core,clear], null, SKShaderTileMode.Clamp);
                            paint.Shader = pool;
                            canvas.DrawCircle(-length,0,half,paint);
                            using var source = SKShader.CreateRadialGradient(SKPoint.Empty,half*.18f,[core,clear],null,SKShaderTileMode.Clamp);
                            paint.Shader = source;
                            canvas.DrawCircle(0,0,half*.18f,paint);
                        }
                    }
                    ClearPaintResources(paint);
                    break;
                }

                case "gradient":
                {
                    if (colors.Stops is not { Length: > 0 } stops)
                    {
                        break;
                    }

                    var angle = (layer.Angle + (wave * layer.Amplitude * 90)) * Math.PI / 180;
                    var dx = (float)Math.Cos(angle) * Math.Max(w, h) / 2;
                    var dy = (float)Math.Sin(angle) * Math.Max(w, h) / 2;
                    using var gradientShader = SKShader.CreateLinearGradient(new SKPoint((w / 2) - dx, (h / 2) - dy), new SKPoint((w / 2) + dx, (h / 2) + dy),
                        stops, colors.Offsets, SKShaderTileMode.Clamp);
                    paint.Shader = gradientShader;
                    try { canvas.DrawRect(rect, paint); }
                    finally { ClearPaintResources(paint); }
                    break;
                }

                case "radial-glow":
                {
                    var color = colors.Color ?? SKColors.White;
                    var cx = (float)(layer.CenterX + (wave * layer.Amplitude)) * w + depthX;
                    var cy = (float)(layer.CenterY + (wave2 * layer.Amplitude)) * h + depthY;
                    var pulse = layer.Amplitude > 0 ? 1 + (0.25 * wave * layer.Amplitude * 4) : 1;
                    var radius = (float)(layer.Radius * Math.Max(w, h));
                    using var glowShader = SKShader.CreateRadialGradient(new SKPoint(cx, cy), radius,
                        [color.WithAlpha((byte)Math.Clamp(color.Alpha * layer.Opacity * pulse, 0, 255)), color.WithAlpha(0)], null, SKShaderTileMode.Clamp);
                    paint.Shader = glowShader;
                    try { canvas.DrawRect(rect, paint); }
                    finally { ClearPaintResources(paint); }
                    break;
                }

                case "image":
                {
                    var image = ResolveImage(layer);
                    if (image is null)
                    {
                        break;
                    }

                    var stage = BackdropViewport.Fit(rect, _owner.StageAspect);
                    var scale = (float)(layer.Scale * (1 + (layer.Amplitude * 0.5 * (1 + wave))));
                    var baseScale = Math.Max(stage.Width / image.Width, stage.Height / image.Height) * scale;
                    var iw = image.Width * baseScale;
                    var ih = image.Height * baseScale;
                    var ox = stage.MidX - iw / 2 + (float)(wave2 * layer.Amplitude * stage.Width * 0.5) + depthX;
                    var oy = stage.MidY - ih / 2 + (float)(wave * layer.Amplitude * stage.Height * 0.3) + depthY;
                    paint.Color = SKColors.White.WithAlpha((byte)(255 * layer.Opacity));
                    var destination = SKRect.Create(ox, oy, iw, ih);
                    if (_owner.StageAspect is not null)
                        BackdropViewport.DrawExtended(canvas, image, destination, rect, paint,
                            static (target, source, bounds, brush) => target.DrawImage(source, bounds,
                                new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear), brush));
                    else canvas.DrawImage(image, destination, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear), paint);
                    break;
                }

                case "fog":
                {
                    var texture = FogTexture.Value;
                    var color = colors.Color ?? SKColors.White;
                    var shift = (float)(t * layer.Speed * 12);
                    var matrix = SKMatrix.CreateScale((float)(layer.Scale * 6), (float)(layer.Scale * 6)).PostConcat(SKMatrix.CreateTranslation(shift + depthX, (shift * 0.3f) + depthY));
                    using var fogShader = SKShader.CreateImage(texture, SKShaderTileMode.Repeat, SKShaderTileMode.Repeat, matrix);
                    using var fogTint = SKColorFilter.CreateBlendMode(color.WithAlpha((byte)(255 * layer.Opacity)), SKBlendMode.SrcIn);
                    paint.Shader = fogShader;
                    paint.ColorFilter = fogTint;
                    try { canvas.DrawRect(rect, paint); }
                    finally { ClearPaintResources(paint); }
                    break;
                }

                case "particles":
                {
                    var color = colors.Color ?? SKColors.White;
                    foreach (var particle in _particles[layer])
                    {
                        var travel = (float)(t * layer.Speed * 0.16 * particle.Speed);
                        var y = (particle.Y + (layer.Direction is "down" or "diagonal" ? travel : layer.Direction is "still" or "left" or "right" ? 0 : -travel)) % 1f;
                        if (y < 0)
                        {
                            y += 1;
                        }

                        var x = particle.X + (float)(Math.Sin((t * 0.3 * particle.Speed) + particle.Phase) * layer.Drift);
                        if (layer.Direction == "diagonal") x = (x + travel * 0.4f) % 1;
                        if (layer.Direction == "radial")
                        {
                            var radius = (particle.Y + travel) % 1;
                            x = 0.5f + (float)Math.Cos(particle.Phase) * radius * 0.5f;
                            y = 0.5f + (float)Math.Sin(particle.Phase) * radius * 0.5f;
                        }
                        if (layer.Direction is "left" or "right")
                            x = (x + (layer.Direction == "left" ? -travel : travel)) % 1;
                        x = (x % 1 + 1) % 1;
                        if (layer.SpawnRegion == "upper") y *= .35f;
                        else if (layer.SpawnRegion == "lower") y = .65f + y * .35f;
                        else if (layer.SpawnRegion == "edges") x = x < .5f ? x * .3f : .85f + (x - .5f) * .3f;
                        var twinkle = 1 - layer.Twinkle + (layer.Twinkle * Math.Sin((t * 1.4 * particle.Speed) + particle.Phase));
                        paint.Color = color.WithAlpha((byte)Math.Clamp(color.Alpha * layer.Opacity * twinkle, 0, 255));
                        var particleX = (x * w) + (depthX * 1.5f);
                        var particleY = (y * h) + (depthY * 1.5f);
                        if (layer.ParticleShape == "pixel")
                            canvas.DrawRect(SKRect.Create(particleX, particleY, particle.Size * 2, particle.Size * 2), paint);
                        else if (layer.ParticleShape == "sparkle")
                        {
                            var size = particle.Size * 2;
                            var star = _sparklePath!;
                            star.Rewind();
                            star.MoveTo(particleX, particleY - size);
                            star.LineTo(particleX + size * .22f, particleY - size * .22f);
                            star.LineTo(particleX + size, particleY);
                            star.LineTo(particleX + size * .22f, particleY + size * .22f);
                            star.LineTo(particleX, particleY + size);
                            star.LineTo(particleX - size * .22f, particleY + size * .22f);
                            star.LineTo(particleX - size, particleY);
                            star.LineTo(particleX - size * .22f, particleY - size * .22f);
                            star.Close();
                            canvas.DrawPath(star, paint);
                        }
                        else if (layer.ParticleShape == "bokeh")
                        {
                            // Reuse the prepared radial shader, transforming the canvas rather than
                            // allocating an SKShader wrapper for each particle on every frame.
                            var radius = particle.Size * 3;
                            paint.Shader = _bokehShaders[layer];
                            paint.Color = SKColors.White.WithAlpha(paint.Color.Alpha);
                            canvas.Save();
                            try
                            {
                                canvas.Translate(particleX, particleY);
                                canvas.Scale(radius, radius);
                                canvas.DrawCircle(0, 0, 1, paint);
                            }
                            finally
                            {
                                canvas.Restore();
                                ClearPaintResources(paint);
                            }
                        }
                        else if (layer.ParticleShape == "line") canvas.DrawLine(particleX, particleY, particleX - particle.Size * 2, particleY - particle.Size * 6, paint);
                        else if (layer.ParticleShape is "petal" or "leaf" or "diamond")
                        {
                            canvas.Save();
                            canvas.RotateDegrees((float)(particle.Phase * 57.3 + t * 16), particleX, particleY);
                            if (layer.ParticleShape == "diamond") canvas.DrawRect(SKRect.Create(particleX - particle.Size, particleY - particle.Size, particle.Size * 2, particle.Size * 2), paint);
                            else canvas.DrawOval(particleX, particleY, particle.Size, particle.Size * (layer.ParticleShape == "leaf" ? 2 : .6f), paint);
                            canvas.Restore();
                        }
                        else
                        {
                            paint.Style = layer.ParticleShape == "ring" ? SKPaintStyle.Stroke : SKPaintStyle.Fill;
                            canvas.DrawCircle(particleX, particleY, particle.Size, paint);
                            paint.Style = SKPaintStyle.Fill;
                        }
                    }

                    break;
                }

                case "noise":
                {
                    var phase = layer.Amplitude > 0 ? Math.Floor(t * layer.Speed * 8) : 0;
                    using var noiseShader = SKShader.CreateImage(NoiseTexture.Value, SKShaderTileMode.Repeat, SKShaderTileMode.Repeat,
                        SKMatrix.CreateTranslation((float)(phase * 17 % 96), (float)(phase * 31 % 96)));
                    paint.Shader = noiseShader;
                    paint.Color = SKColors.White.WithAlpha((byte)(255 * layer.Opacity));
                    paint.BlendMode = SKBlendMode.Overlay;
                    try { canvas.DrawRect(rect, paint); }
                    finally { ClearPaintResources(paint); }
                    break;
                }

                case "grid-field":
                {
                    paint.Color = (colors.Color ?? SKColors.White).WithAlpha((byte)(255 * layer.Opacity));
                    paint.StrokeWidth = 1;
                    var step = (float)(36 * layer.Scale);
                    for (var x = 0f; x <= w; x += step) canvas.DrawLine(x, 0, x, h, paint);
                    for (var y = 0f; y <= h; y += step) canvas.DrawLine(0, y, w, y, paint);
                    break;
                }
                case "wave-field":
                {
                    var color = colors.Color ?? SKColors.White;
                    var path = _wavePath!;
                    var motion = (float)(t * Math.Max(0, layer.Speed));
                    var scale = (float)Math.Clamp(layer.Scale, 0.25, 3);
                    var amplitude = Math.Min(h * 0.12f, 54f) * scale;
                    paint.Style = SKPaintStyle.Stroke;
                    paint.StrokeCap = SKStrokeCap.Round;
                    for (var band = 0; band < 9; band++)
                    {
                        var depth = band / 8f;
                        var phase = band * 0.53f;
                        var center = h * (0.12f + band * 0.098f);
                        var drift = motion * (0.47f + depth * 0.38f);
                        var strength = (float)(0.26 + layer.Amplitude * (0.70 - 0.22 * depth));
                        paint.Color = color.WithAlpha((byte)Math.Clamp(
                            color.Alpha * layer.Opacity * (0.26 + 0.62 * (1 - depth)), 0, 255));
                        paint.StrokeWidth = 0.9f + (1 - depth) * 1.45f;
                        path.Rewind();
                        for (var step = 0; step <= 64; step++)
                        {
                            var progress = step / 64f;
                            var envelope = 0.25f + 0.75f * (float)Math.Sin(Math.PI * progress);
                            var broad = (float)Math.Sin(progress * Math.PI * 2.65 + phase - drift);
                            var ripple = (float)Math.Sin(progress * Math.PI * 5.4 - phase * 0.8f + drift * 0.55f);
                            var y = center + amplitude * strength * envelope * (broad + ripple * 0.23f);
                            var x = progress * w;
                            if (step == 0) path.MoveTo(x, y); else path.LineTo(x, y);
                        }
                        canvas.DrawPath(path, paint);
                    }
                    break;
                }

                case "vignette":
                {
                    using var vignetteShader = SKShader.CreateRadialGradient(new SKPoint(w / 2, h / 2), Math.Max(w, h) * 0.75f,
                        [SKColors.Black.WithAlpha(0), SKColors.Black.WithAlpha((byte)(255 * layer.Opacity))], [0.45f, 1f], SKShaderTileMode.Clamp);
                    paint.Shader = vignetteShader;
                    try { canvas.DrawRect(rect, paint); }
                    finally { ClearPaintResources(paint); }
                    break;
                }

                case "light-sweep":
                {
                    var color = colors.Color ?? SKColors.White;
                    // Freezing at the cycle origin leaves the entire sweep outside the viewport.
                    var frozen = _owner.Tier == VisualTier.Fallback || _owner.Plan?.For(_owner.Tier).Static == true;
                    var progress = frozen ? 0.5f : (float)((t * Math.Max(0.1, layer.Speed) / Math.Max(2, layer.Period)) % 1.0);
                    var band = (float)layer.Width;
                    var position = (progress * (1 + (band * 2))) - band;
                    var angle = layer.Angle * Math.PI / 180;
                    var span = Math.Max(w, h);
                    var ax = (float)Math.Cos(angle) * span;
                    var ay = (float)Math.Sin(angle) * span;
                    using var sweepShader = SKShader.CreateLinearGradient(new SKPoint(0, 0), new SKPoint(ax, ay),
                        [color.WithAlpha(0), color.WithAlpha((byte)(color.Alpha * layer.Opacity)), color.WithAlpha(0)],
                        [Math.Clamp(position - band, 0, 1), Math.Clamp(position, 0, 1), Math.Clamp(position + band, 0, 1)], SKShaderTileMode.Clamp);
                    paint.Shader = sweepShader;
                    paint.BlendMode = SKBlendMode.Plus;
                    try { canvas.DrawRect(rect, paint); }
                    finally { ClearPaintResources(paint); }
                    break;
                }

                case "calm-tint":
                case "scrim":
                {
                    // Scrim is a flat bounded colour wash. The old zero-angle gradient had identical
                    // start/end points, which made calm backdrops effectively invisible.
                    var color = colors.Color ?? SKColors.Black;
                    paint.Color = color.WithAlpha((byte)Math.Clamp(color.Alpha * layer.Opacity, 0, 255));
                    canvas.DrawRect(rect, paint);
                    break;
                }

                case "media-tint":
                {
                    if (_owner.MediaTint is not { } tint)
                    {
                        break;
                    }

                    paint.Color = SkiaColor.From(tint, layer.Opacity);
                    paint.BlendMode = SKBlendMode.SoftLight;
                    canvas.DrawRect(rect, paint);
                    break;
                }
            }
            ClearPaintResources(paint);
        }
    }

    private SKImage? ResolveImage(BackdropLayer layer)
    {
        var source = layer.AssetPath is not null
            ? _images.GetValueOrDefault(layer)?.Image as SKImage
            : _owner.AmbientImage;
        if (source is null)
        {
            return null;
        }

        if (layer.Blur <= 0)
        {
            return source;
        }

        // Blur once and reuse: the animated frame only transforms a pre-blurred image .
        if (!_blurred.TryGetValue(layer, out var blurred) || blurred is null)
        {
            var scale = 0.5f;
            var info = new SKImageInfo(Math.Max(1, (int)(source.Width * scale)), Math.Max(1, (int)(source.Height * scale)));
            using var surface = SKSurface.Create(info);
            using var blurFilter = SKImageFilter.CreateBlur((float)layer.Blur * scale, (float)layer.Blur * scale, SKShaderTileMode.Clamp);
            using var paint = new SKPaint { ImageFilter = blurFilter };
            surface.Canvas.DrawImage(source, new SKRect(0, 0, info.Width, info.Height), new SKSamplingOptions(SKFilterMode.Linear), paint);
            blurred = surface.Snapshot();
            _blurred[layer] = blurred;
        }

        return blurred;
    }

    private static SKBlendMode Blend(string blend) => blend switch
    {
        "screen" => SKBlendMode.Screen,
        "multiply" => SKBlendMode.Multiply,
        "overlay" => SKBlendMode.Overlay,
        "soft-light" => SKBlendMode.SoftLight,
        "plus" => SKBlendMode.Plus,
        _ => SKBlendMode.SrcOver,
    };

    /// <summary>Pre-rendered tileable texture: grain (per-pixel) or fog (smooth value noise). Built once.</summary>
    private static SKImage CreateNoise(int size, bool grain)
    {
        var random = new Random(grain ? 7 : 11);
        using var bitmap = new SKBitmap(size, size, SKColorType.Bgra8888, SKAlphaType.Premul);
        var grid = 8;
        var lattice = new double[grid + 1, grid + 1];
        for (var y = 0; y <= grid; y++)
        {
            for (var x = 0; x <= grid; x++)
            {
                lattice[x, y] = random.NextDouble();
            }
        }

        for (var y = 0; y < grid; y++)
        {
            lattice[grid, y] = lattice[0, y];
        }

        for (var x = 0; x <= grid; x++)
        {
            lattice[x, grid] = lattice[x, 0];
        }

        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                byte value;
                if (grain)
                {
                    value = (byte)random.Next(0, 256);
                    bitmap.SetPixel(x, y, new SKColor(value, value, value, 40));
                }
                else
                {
                    var gx = (double)x / size * grid;
                    var gy = (double)y / size * grid;
                    var x0 = (int)gx;
                    var y0 = (int)gy;
                    var fx = Smooth(gx - x0);
                    var fy = Smooth(gy - y0);
                    var v = Lerp(Lerp(lattice[x0, y0], lattice[x0 + 1, y0], fx), Lerp(lattice[x0, y0 + 1], lattice[x0 + 1, y0 + 1], fx), fy);
                    value = (byte)(Math.Pow(v, 1.6) * 255);
                    bitmap.SetPixel(x, y, new SKColor(255, 255, 255, value));
                }
            }
        }

        return SKImage.FromBitmap(bitmap);

        static double Smooth(double t) => t * t * (3 - (2 * t));

        static double Lerp(double a, double b, double t) => a + ((b - a) * t);
    }

    private readonly record struct Particle(float X, float Y, float Size, float Speed, float Phase);

    private readonly record struct PreparedColors(SKColor? Color, SKColor? Color2, SKColor[]? Stops, float[]? Offsets);
}
